using System.Diagnostics;
using System.Globalization;
using System.IO;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

internal enum FlowRunArtifactKind { Image, Csv, Excel, Text }

internal sealed record FlowRunArtifact(FlowRunArtifactKind Kind, string Path,
    IReadOnlyList<KeyValuePair<string, string>>? Fields = null);

internal sealed record FlowRunEvent(string FlowId, string NodeId, FlowJudgement? Judgement, string Message,
    double? ElapsedMs = null, FlowPort? Branch = null, FlowRunArtifact? Artifact = null,
    string? OutputText = null, string RootId = "", IReadOnlyList<KeyValuePair<string, string>>? Fields = null,
    IReadOnlyDictionary<string, string>? StationFields = null, bool AffectsResult = true,
    bool ReplacesResult = false, FlowJudgement? CompletedCycle = null, string TrackedPartId = "",
    bool ConfigurationError = false, CalibrationSeed? Calibration = null, string? MeasurementCameraId = null,
    PositionReading? Position = null, long StepId = 0);

internal sealed class FlowNodeException(string flowId, string nodeId, string message, Exception cause)
    : InvalidOperationException(message, cause)
{
    internal string FlowId { get; } = flowId;
    internal string NodeId { get; } = nodeId;
}

internal sealed class FlowRunContext : IDisposable
{
    internal Action<FlowNode,MeasurementDrawing?>? DrawMeasurement { get; set; }
    internal MeasurementResults? Results { get; set; }
    internal ProductRecipe? OutputRecipe { get; set; }
    internal string ActiveFlowId { get; set; } = "";
    internal string ActiveFlowName { get; set; } = "";
    internal string ActiveNodeName { get; set; } = "";
    // 同一节点可以在循环、并发子流程和相同文件的多次采集中重复执行。
    private static long _lastStep;
    internal long ActiveStepId { get; private set; }
    internal long BeginStep()=>ActiveStepId=Interlocked.Increment(ref _lastStep);
    internal PartTracking.Session Parts { get; } = new();
    internal string RootImageId { get; set; } = "";
    internal string RootImageName { get; set; } = "";
    internal string Text { get; set; } = "";
    internal FlowJudgement? LastJudgement { get; set; }
    internal string Camera { get; set; } = "";
    internal Dictionary<string, string> Values { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<string, string> Variables { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal IReadOnlySet<string> GlobalVariableNames { get; set; } = NoGlobalVariables;
    internal IReadOnlySet<string> LocalNames { get; set; } = NoGlobalVariables;
    internal IReadOnlyDictionary<string, FlowVariableType> VariableTypes { get; set; } = new Dictionary<string, FlowVariableType>();
    internal string? ReceivedText { get; set; }
    internal string? ReceivedRaw { get; set; }
    internal string? ReceivedEndpoint { get; set; }
    internal Guid? ReceivedPeerId { get; set; }
    internal long ReceivedAt { get; set; }
    internal string? QrText { get; set; }
    internal Dictionary<string, string>? RecipeGlobalValues { get; set; }
    internal bool ShareLiveGlobals { get; set; }
    internal IReadOnlySet<string> LiveGlobalNames { get; set; } = NoGlobalVariables;
    internal IReadOnlyDictionary<string, string> Inputs { get; set; } = NoInputs;
    internal IReadOnlyDictionary<string, string> InheritedInputs { get; set; } = NoInputs;
    internal int? LoopIndex { get; set; }
    internal Dictionary<string, long> CycleTimers { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal ProjectWorkflowScriptTools.BuildWorkspace Scripts { get; } = new();
    internal static IReadOnlyDictionary<string, string> NoInputs { get; } = new Dictionary<string, string>();
    private static readonly IReadOnlySet<string> NoGlobalVariables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    public void Dispose() => Scripts.Dispose();
}

internal sealed record FlowStepResult(FlowJudgement? Judgement = null, FlowPort? Branch = null,
    bool AffectsResult = true, string Detail = "", bool ReplacesResult = false, FlowRunArtifact? Artifact = null,
    string? DisplayOutput = null, IReadOnlyList<string>? ScriptFields = null);

internal static class ProjectWorkflowRunner
{
    private const int MaxFlows = 128;
    private const int MaxNodesPerFlow = 256;
    private const int MaxCallDepth = 32;
    private static readonly TimeSpan MinimumCycleInterval = TimeSpan.FromMilliseconds(20);
    internal const int MaxDelayMs = 60_000;
    internal const int MaxToolTimeoutMs = 120_000;
    internal const int MaxLoopCount = 1000;

    internal static IReadOnlyList<string> Validate(ProjectWorkflow project, string flowId, IReadOnlySet<string> cameraIds,
        Action<int, string, string>? locate = null)
        => ValidateNormalized(project.Clone(), flowId, cameraIds, locate);

    private static IReadOnlyList<string> ValidateNormalized(ProjectWorkflow project, string flowId, IReadOnlySet<string> cameraIds,
        Action<int, string, string>? locate = null)
    {
        var problems = new List<string>();
        if (project.Flows is null || project.Flows.Count > MaxFlows)
            return [$"项目最多可保存 {MaxFlows} 个流程。"];
        if (ProjectWorkflowBindings.ValidateGlobalVariables(project.GlobalVariables) is string variableProblem)
            return [variableProblem];

        var flows = new Dictionary<string, ProjectFlow>(StringComparer.Ordinal);
        foreach (var flow in project.Flows)
        {
            if (flow is null || string.IsNullOrWhiteSpace(flow.Id) || !flows.TryAdd(flow.Id, flow))
                problems.Add("项目中有重复或缺失的流程标识。");
        }
        if (string.IsNullOrWhiteSpace(flowId) || !flows.ContainsKey(flowId))
            problems.Add("请先选择要执行的流程。");
        if (problems.Count > 0) return problems;

        var blockedTargets = project.Flows.Where(target => target.IsActive)
            .Select(target => target.Id).ToHashSet(StringComparer.Ordinal);
        var active = new HashSet<string>(StringComparer.Ordinal);
        var globals = project.GlobalVariables.Select(item => item.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var heights = new Dictionary<string, int>(StringComparer.Ordinal);
        if (CheckFlow(flows[flowId]) > MaxCallDepth)
            problems.Add($"子流程调用超过 {MaxCallDepth} 层。");
        return problems;

        int CheckFlow(ProjectFlow flow)
        {
            if (active.Contains(flow.Id))
            {
                problems.Add($"流程「{flow.Name}」存在循环调用。");
                return 0;
            }
            if (heights.TryGetValue(flow.Id, out int cachedHeight)) return cachedHeight;
            if (active.Count >= MaxCallDepth) return 1;

            active.Add(flow.Id);
            int height = 1;
            foreach (var call in ValidateGraph(flow, flows, blockedTargets, cameraIds, globals, problems, locate))
                height = Math.Max(height, 1 + CheckFlow(call));
            active.Remove(flow.Id);
            heights.Add(flow.Id, height);
            return height;
        }
    }

    private static IReadOnlyList<ProjectFlow> ValidateGraph(ProjectFlow flow,
        IReadOnlyDictionary<string, ProjectFlow> flows, IReadOnlySet<string> blockedTargets,
        IReadOnlySet<string> cameraIds, IReadOnlySet<string> globals, List<string> problems, Action<int, string, string>? locate)
    {
        string prefix = $"流程「{flow.Name}」";
        if (flow.Nodes is null || flow.Links is null || flow.Nodes.Count > MaxNodesPerFlow || flow.Links.Count > MaxNodesPerFlow * 4)
        {
            problems.Add($"{prefix}节点或连线无效，每个流程最多 {MaxNodesPerFlow} 个节点。");
            return [];
        }

        var nodes = new Dictionary<string, FlowNode>(StringComparer.Ordinal);
        foreach (var node in flow.Nodes)
        {
            if (node is null || string.IsNullOrWhiteSpace(node.Id) || !nodes.TryAdd(node.Id, node))
                problems.Add($"{prefix}有重复或缺失的节点标识。");
            else if (!SplitFlowTools.IsOperation(node.Kind))
                problems.Add($"{prefix}节点「{node.Name}」的工具类型无效。");
        }
        var outgoing = nodes.Keys.ToDictionary(id => id, _ => new Dictionary<FlowPort, string>(), StringComparer.Ordinal);
        foreach (var link in flow.Links)
        {
            if (link is null || string.IsNullOrWhiteSpace(link.FromNodeId) || string.IsNullOrWhiteSpace(link.ToNodeId)
                || !nodes.TryGetValue(link.FromNodeId, out var from) || !nodes.TryGetValue(link.ToNodeId, out var to))
            {
                problems.Add($"{prefix}有连线指向不存在的节点。");
                continue;
            }
            if (!CanConnect(from.Kind, to.Kind, link.Port))
            {
                locate?.Invoke(problems.Count, flow.Id, from.Id);
                problems.Add($"{prefix}的节点「{NodeName(from)}」到「{NodeName(to)}」的连线无效。");
                continue;
            }
            if (!outgoing[from.Id].TryAdd(link.Port, to.Id))
            {
                locate?.Invoke(problems.Count, flow.Id, from.Id);
                problems.Add($"{prefix}的节点「{NodeName(from)}」的同一个出口只能连接一个节点。");
            }
        }

        var calls = new List<ProjectFlow>();
        foreach (var node in ReachableNodes(flow))
        {
            int previous = problems.Count;
            string name = $"{prefix}的节点「{NodeName(node)}」";
            if (ProjectWorkflowBindings.Validate(node) is string bindingProblem)
                problems.Add($"{name}：{bindingProblem}");
            else if (FlowVariableValues.ValidateScope(node, globals) is string scopeProblem)
                problems.Add($"{name}：{scopeProblem}");
            if (PositionBinding.Validate(flow,node) is { } positionProblem)
                problems.Add($"{name}：{positionProblem}");
            if (node.Kind is FlowNodeKind.SendData or FlowNodeKind.ReceiveData && WorkflowTcpAddress.Validate(node) is string tcpProblem)
                problems.Add($"{name}：{tcpProblem}");
            if (ProjectFlowToolCatalog.Find(node.Kind) is not null && node.ToolSettings.Values.Any(value => value is null || value.Length > 65_536))
                problems.Add($"{name}的参数内容无效或超过 65,536 个字符。");
            foreach (var pair in node.ToolSettings)
                if (MeasurementLink.TryParse(pair.Value,out var reference) && !HasInput(node,pair.Key)
                    && (node.Id == reference.NodeId || !nodes.ContainsKey(reference.NodeId)))
                    problems.Add($"{name}引用的测量工具已删除或无效，请重新选择上游结果。");
            if (RequiresCamera(node.Kind) && !HasInput(node, "cameraId")
                && (string.IsNullOrWhiteSpace(node.CameraId) || !cameraIds.Contains(node.CameraId)))
                problems.Add($"{name}绑定的相机不存在，请重新选择。");
            if (ProjectWorkflowScriptTools.IsScript(node.Kind) &&
                (string.IsNullOrWhiteSpace(node.ScriptPath)
                    || !Path.IsPathFullyQualified(node.ScriptPath)
                    || !string.Equals(Path.GetExtension(node.ScriptPath), ProjectWorkflowScriptTools.GetExtension(node.Kind), StringComparison.OrdinalIgnoreCase)))
                problems.Add($"{name}需要选择本地 {ProjectWorkflowScriptTools.GetExtension(node.Kind)} 脚本。");
            switch (node.Kind)
            {
                case FlowNodeKind.CallFlow or FlowNodeKind.Repeat or FlowNodeKind.While:
                    if (!string.IsNullOrWhiteSpace(node.TargetFlowId) && flows.TryGetValue(node.TargetFlowId, out var target))
                    {
                        if (blockedTargets.Contains(target.Id))
                            problems.Add($"{name}绑定了主动流程「{target.Name}」，请改为绑定被动流程。");
                        if (target.FindEntry() is null)
                            problems.Add($"{name}绑定的流程「{target.Name}」没有入口，请先为它添加工具。");
                        calls.Add(target);
                    }
                    else
                        problems.Add($"{name}需要选择要调用的被动流程。");
                    if (node.Kind is FlowNodeKind.Repeat or FlowNodeKind.While
                        && !HasInput(node, "count") && (node.LoopCount < (node.Kind == FlowNodeKind.While ? 1 : 0) || node.LoopCount > MaxLoopCount))
                        problems.Add($"{name}的循环次数超出范围，上限为 {MaxLoopCount}。");
                    if (node.Kind == FlowNodeKind.While) ValidateCondition();
                    break;
                case FlowNodeKind.Delay when (node.DelayMs is < 0 or > MaxDelayMs) && !HasInput(node, "milliseconds"):
                    problems.Add($"{name}的等待时间须在 0 至 {MaxDelayMs} 毫秒之间。");
                    break;
                case FlowNodeKind.InspectionTool when string.IsNullOrWhiteSpace(node.ToolId) && !HasInput(node, "toolId"):
                    problems.Add($"{name}需要选择相机下已配置的检测工具。");
                    break;
                case FlowNodeKind.LimitCheck when ProjectWorkflowValueTools.ValidateLimitSettings(node) is string limitProblem:
                    problems.Add($"{name}：{limitProblem}");
                    break;
                case FlowNodeKind.Condition:
                    ValidateCondition();
                    break;
                case FlowNodeKind.SetVariable when !ProjectWorkflowBindings.IsName(node.VariableName?.Trim()):
                    problems.Add($"{name}需要填写有效的流程变量名。");
                    break;
                case FlowNodeKind.ReceiveData when !Enum.IsDefined(node.TcpMatch) ||
                    (node.TcpMatch != FlowTcpMatch.Any && string.IsNullOrEmpty(node.TcpPattern) && !HasInput(node, "filter")):
                    problems.Add($"{name}需要填写接收匹配内容，或选择任意消息。");
                    break;
                case FlowNodeKind.SendData when !Enum.IsDefined(node.TcpSendEnding):
                    problems.Add($"{name}的发送结束符无效。");
                    break;
                case var kind when !Enum.IsDefined(kind):
                    problems.Add($"{name}的节点类型无效。");
                    break;
            }
            if (ProjectWorkflowScriptTools.IsScript(node.Kind)
                && (node.TimeoutMs is < 1 or > MaxToolTimeoutMs) && !HasInput(node, "timeoutMs"))
                problems.Add($"{name}的超时须在 1 至 {MaxToolTimeoutMs} 毫秒之间。");

            void ValidateCondition()
            {
                if ((!HasInput(node, "left") && string.IsNullOrWhiteSpace(node.CompareSource)) || !Enum.IsDefined(node.Comparison))
                    problems.Add($"{name}需要选择比较字段和条件。");
            }

            if (locate is not null)
                for (int i = previous; i < problems.Count; i++) locate(i, flow.Id, node.Id);
        }
        return calls;
    }


    internal static bool RequiresCamera(FlowNodeKind kind) => FlowNode.UsesCamera(kind);

    internal static bool IsJudgementNode(FlowNodeKind kind) => RequiresCamera(kind) || MeasurementTools.Handles(kind)
        || SplitFlowTools.Family(kind) is FlowNodeKind.CallFlow or FlowNodeKind.ResultCombine or FlowNodeKind.PointResults or FlowNodeKind.PointSettings
            or FlowNodeKind.PartBegin or FlowNodeKind.PartComplete or FlowNodeKind.PartReadiness or FlowNodeKind.PartMessage;
    internal static bool HasBooleanBranches(FlowNodeKind kind) => kind == FlowNodeKind.Condition
        || ProjectFlowToolCatalog.Find(kind)?.HasBooleanBranches == true;
    internal static bool CallsSubflow(FlowNodeKind kind) => kind is FlowNodeKind.CallFlow or FlowNodeKind.Repeat or FlowNodeKind.While;
    internal static bool HasInput(FlowNode node, string name) =>
        node.Inputs?.Any(binding => string.Equals(binding?.Name?.Trim(), name, StringComparison.OrdinalIgnoreCase)) == true;

    internal static bool CanConnect(FlowNodeKind from, FlowNodeKind to, FlowPort port) =>
        Enum.IsDefined(from) && Enum.IsDefined(to)
            && (HasBooleanBranches(from)
                ? port is FlowPort.True or FlowPort.False
                : port == FlowPort.Next
                    || (IsJudgementNode(from) && port is (FlowPort.Ok or FlowPort.Ng or FlowPort.Undetected)));

    internal static bool UsesNode(ProjectWorkflow project, string flowId, FlowNodeKind kind) =>
        ReachableFlows(project, flowId).Any(flow => ReachableNodes(flow).Any(node => node.Kind == kind || SplitFlowTools.Family(node.Kind) == kind));

    internal static IEnumerable<ProjectFlow> ReachableFlows(ProjectWorkflow project, string flowId)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>();
        pending.Push(flowId);
        while (pending.TryPop(out string? id))
        {
            if (!visited.Add(id)) continue;
            var flow = project.Flows.FirstOrDefault(candidate => candidate.Id == id);
            if (flow is null) continue;
            yield return flow;
            foreach (var node in ReachableNodes(flow).Where(node => CallsSubflow(node.Kind)))
                pending.Push(node.TargetFlowId);
        }
    }

    internal static bool UsesScripts(ProjectWorkflow project, string flowId) =>
        ReachableFlows(project, flowId).Any(flow => ReachableNodes(flow).Any(node => ProjectWorkflowScriptTools.IsScript(node.Kind)));

    internal static IEnumerable<FlowNode> ReachableNodes(ProjectFlow flow)
    {
        if (flow.FindEntry() is not { } entry) yield break;
        var nodes = flow.Nodes.ToLookup(node => node.Id, StringComparer.Ordinal);
        var links = flow.Links.ToLookup(link => link.FromNodeId, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>();
        pending.Push(entry.Id);
        while (pending.TryPop(out string? id))
        {
            if (!seen.Add(id) || nodes[id].FirstOrDefault() is not { } node) continue;
            yield return node;
            foreach (var link in links[id]) pending.Push(link.ToNodeId);
        }
    }

    internal static async Task<FlowJudgement> RunAsync(ProjectWorkflow project, string flowId,
        IReadOnlySet<string> cameraIds, Func<FlowNode, FlowRunContext, CancellationToken, Task<FlowStepResult>> executeTool,
        Action<FlowRunEvent>? report, CancellationToken token, bool allowScripts = false,
        FlowRunContext? initialContext = null)
    {
        using var context = initialContext ?? new FlowRunContext();
        token.ThrowIfCancellationRequested();
        var graph = project.Clone();
        var problems = ValidateNormalized(graph, flowId, cameraIds);
        if (problems.Count > 0) throw new InvalidOperationException(string.Join(Environment.NewLine, problems));
        if (!allowScripts && UsesScripts(graph, flowId))
            throw new InvalidOperationException("此流程包含本地脚本。请确认来源后授权本次运行。");

        ProjectWorkflowBindings.InitializeGlobals(context, graph);
        if (context.ShareLiveGlobals)
        {
            // Let all roots take their initial snapshots before any synchronous node writes outputs.
            await Task.Yield();
            token.ThrowIfCancellationRequested();
        }

        var flows = graph.Flows.ToDictionary(flow => flow.Id, StringComparer.Ordinal);
        if (flows[flowId].FindEntry() is null) return FlowJudgement.Undetected;
        var executions = new Dictionary<string, FlowExecution>(StringComparer.Ordinal);
        int stepsSinceYield = 0;
        return await ExecuteFlow(flowId, depth: 1, FlowRunContext.NoInputs) ?? FlowJudgement.Completed;

        async Task<FlowJudgement?> ExecuteFlow(string id, int depth, IReadOnlyDictionary<string, string> inherited)
        {
            if (depth > MaxCallDepth) throw new InvalidOperationException($"子流程调用超过 {MaxCallDepth} 层。");
            if (!executions.TryGetValue(id, out var execution))
            {
                var flow = flows[id];
                execution = new FlowExecution(flow.FindEntry()?.Id,
                    flow.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal),
                    flow.Links.ToDictionary(link => (link.FromNodeId, link.Port), link => link.ToNodeId),
                    FlowVariableValues.LocalNames(flow));
                executions.Add(id, execution);
            }

            if (execution.EntryId is not { } nodeId) return null;
            using var locals = new FlowVariableValues.LocalFrame(context, execution.LocalNames);
            using var measurements = new MeasurementResults(context, flows[id]);
            var visits = new Dictionary<string, long>(StringComparer.Ordinal);
            FlowJudgement? combined = null, cycle = null;
            // A back edge completes one pass of an active workflow. Keep cycle state
            // separate from execution pacing and the workflow's cumulative judgement.
            HashSet<string>? path = (depth == 1 && report != null) || measurements.InUse ? new(StringComparer.Ordinal) : null;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (++stepsSinceYield >= 64)
                {
                    stepsSinceYield = 0;
                    await Task.Delay(1, token);
                }
                if (visits.TryGetValue(nodeId, out long previous))
                {
                    TimeSpan pace = MinimumCycleInterval - Stopwatch.GetElapsedTime(previous);
                    if (pace > TimeSpan.Zero) await Task.Delay(pace, token);
                }
                visits[nodeId] = Stopwatch.GetTimestamp();
                path?.Add(nodeId);

                var node = execution.Nodes[nodeId];
                string name = NodeName(node);
                long stepId=context.BeginStep();
                report?.Invoke(new FlowRunEvent(id, nodeId, null, $"执行「{name}」。",StepId:stepId));
                long started = Stopwatch.GetTimestamp();
                FlowStepResult step;
                FlowStepResult? transferred = null;
                FlowPort output;
                double elapsed;
                try
                {
                    context.ActiveFlowId = id;
                    context.ActiveFlowName = flows[id].Name;
                    context.ActiveNodeName = name;
                    context.InheritedInputs = inherited;
                    context.Inputs = FlowRunContext.NoInputs;
                    ProjectWorkflowBindings.RefreshLiveGlobals(context);
                    var inputs = ProjectWorkflowBindings.ResolveInputs(node, context);
                    context.Inputs = inputs;
                    if (node.Kind is FlowNodeKind.ImageSource or FlowNodeKind.Camera)
                        context.Parts.NewCapture();
                    measurements.Begin(node);
                    try
                    {
                        step = await ExecuteNode(node, depth, inputs);
                        if (node.Kind is FlowNodeKind.ReceiveData or FlowNodeKind.SendData) transferred = step;
                    }
                    catch (MeasurementUnavailable ex)
                    {
                        context.DrawMeasurement?.Invoke(node,null);
                        context.Text = "";
                        foreach (var field in WorkflowNodeOutputs.For(node.Kind)) context.Values[field] = "";
                        step = new(FlowJudgement.Undetected, Detail: ex.Message);
                    }
                    step=CalibratedMeasurements.Apply(node,context,step,measurements.Frame);
                    measurements.Capture(node, step);
                    token.ThrowIfCancellationRequested();
                    context.InheritedInputs = inherited;
                    context.Inputs = inputs;
                    if (step.Judgement is { } judgement)
                    {
                        context.LastJudgement = judgement;
                        if (step.AffectsResult)
                        {
                            combined = step.ReplacesResult ? judgement : Merge(combined, judgement);
                            if (path != null) cycle = step.ReplacesResult ? judgement : Merge(cycle, judgement);
                        }
                    }
                    output = step.Branch ?? PortFor(step.Judgement);
                    elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    context.Values["node"] = name;
                    context.Values["branch"] = output.ToString();
                    context.Values["elapsedMs"] = elapsed.ToString("F3", CultureInfo.InvariantCulture);
                    ProjectWorkflowBindings.CaptureOutputs(node, context,
                        allowMissing: step.Judgement == FlowJudgement.Undetected &&
                            (node.Kind == FlowNodeKind.ImageSource || ProjectFlowToolCatalog.IsImageTool(node.Kind)
                                || ProjectWorkflowPointTools.IsVision(node.Kind) || RegionMeasurements.Handles(node.Kind)
                                || MeasurementTools.Handles(node.Kind)));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    if (report != null && node.Kind is FlowNodeKind.ReceiveData or FlowNodeKind.SendData)
                    {
                        // 发送已经写入、随后输出变量绑定失败时，必须显示原报文，避免操作员重复发送。
                        string error = transferred == null ? ex.Message : $"{transferred.Detail} · 输出绑定失败，{ex.Message}";
                        report(new FlowRunEvent(id, nodeId, FlowJudgement.Undetected, error,
                            Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                            OutputText: transferred == null ? null : node.Kind == FlowNodeKind.SendData ? transferred.DisplayOutput : context.ReceivedText,
                            Fields: transferred == null ? null : WorkflowNodeOutputs.Preview(node, context, transferred),
                            AffectsResult: false, StepId: stepId));
                    }
                    throw new FlowNodeException(id, nodeId, $"节点「{name}」失败：{ex.Message}", ex);
                }
                string detail = string.IsNullOrWhiteSpace(step.Detail)
                    ? step.Judgement is { } result ? $"结果 {JudgementLabel(result)}" : "完成"
                    : step.Detail;
                bool continues = execution.Links.TryGetValue((nodeId, output), out var target)
                    || execution.Links.TryGetValue((nodeId, FlowPort.Next), out target);
                FlowJudgement? completedCycle = null;
                var calibration=measurements.Seed;
                if (continues && path != null && path.Contains(target!))
                {
                    completedCycle = cycle ?? FlowJudgement.Completed;
                    cycle = null;
                    path.Clear();
                }
                string message = $"「{name}」 · {detail} · {elapsed:F1} ms";
                if (!continues)
                    message += combined is { } final
                        ? $" · 「{flows[id].Name}」完成，结果 {JudgementLabel(final)}。"
                        : $" · 「{flows[id].Name}」已执行完毕。";
                report?.Invoke(new FlowRunEvent(id, nodeId, step.Judgement, message, elapsed, output, step.Artifact,
                    OutputText: SplitFlowTools.Family(node.Kind) switch
                    {
                        FlowNodeKind.Read2DCode => context.QrText,
                        FlowNodeKind.Camera or FlowNodeKind.InspectionTool => step.DisplayOutput,
                        FlowNodeKind.ReceiveData => context.ReceivedText,
                        _ => step.DisplayOutput
                    }, Fields: WorkflowNodeOutputs.Preview(node, context, step),
                    StationFields: PartTracking.Handles(node.Kind) || FlowNode.UsesCamera(node.Kind)
                        ? new Dictionary<string, string>(context.Values, StringComparer.OrdinalIgnoreCase) : null,
                    AffectsResult: step.AffectsResult, ReplacesResult: step.ReplacesResult, CompletedCycle: completedCycle,
                    TrackedPartId: context.Parts.Current?.Id ?? "",Calibration:calibration,MeasurementCameraId:measurements.Frame?.Camera.Id,
                    Position:measurements.Position,StepId:stepId));
                if (completedCycle!=null) measurements.Clear();
                if (!continues) return combined;
                nodeId = target!;
            }
        }

        async Task<FlowStepResult> ExecuteNode(FlowNode node, int depth, IReadOnlyDictionary<string, string> inputs)
        {
            if (PartTracking.Handles(node.Kind)) return PartTracking.Execute(node, context);
            if (ProjectWorkflowScriptTools.IsScript(node.Kind))
            {
                context.Text = await ProjectWorkflowScriptTools.RunAsync(node, context, token);
                var keys = ProjectWorkflowBindings.ReadScriptOutputs(context);
                return new FlowStepResult(Detail: Preview(context.Text), ScriptFields: keys);
            }
            if (MeasurementTools.Handles(node.Kind)) return MeasurementTools.Execute(node,context);
            if (ProjectFlowToolCatalog.IsValueTool(node.Kind))
                return ProjectWorkflowValueTools.Execute(node, context);
            if (ProjectFlowToolCatalog.IsProductionTool(node.Kind))
                return await ProjectWorkflowProductionTools.ExecuteAsync(node, context, token);
            switch (SplitFlowTools.Family(node.Kind))
            {
                case FlowNodeKind.PointSettings or FlowNodeKind.PointResults or FlowNodeKind.AppendText:
                    return await ProjectWorkflowPointTools.ExecuteAsync(node, context, token);
                case FlowNodeKind.Delay:
                    await Task.Delay(ProjectWorkflowBindings.Integer(context, "milliseconds", node.DelayMs, 0, MaxDelayMs), token);
                    return new FlowStepResult();
                case FlowNodeKind.GridPosition:
                    return ProjectWorkflowMotionTools.GridPosition(node, context);
                case FlowNodeKind.CycleTimer:
                    return ProjectWorkflowMotionTools.CycleTimer(node, context);
                case FlowNodeKind.CallFlow:
                    return await ExecuteFlow(node.TargetFlowId, depth + 1, InheritedForChild(inputs)) is { } called
                        ? new FlowStepResult(called)
                        : new FlowStepResult(Branch: FlowPort.Undetected, Detail: "子流程完成，无检测结果");
                case FlowNodeKind.Repeat or FlowNodeKind.While:
                    return await ExecuteLoop(node, depth, inputs);
                case FlowNodeKind.Condition:
                    bool matched = ProjectWorkflowDataTools.Evaluate(node, context);
                    return new FlowStepResult(Branch: matched ? FlowPort.True : FlowPort.False,
                        Detail: matched ? "条件成立" : "条件不成立");
                case FlowNodeKind.FormatText:
                    context.Text = context.Inputs.TryGetValue("payload", out string? formatted)
                        ? formatted : ProjectWorkflowDataTools.Format(node.TextTemplate, context);
                    return new FlowStepResult(Detail: Preview(context.Text));
                case FlowNodeKind.SetVariable:
                    string name = node.VariableName.Trim();
                    string value = context.Inputs.TryGetValue("value", out string? assigned)
                        ? assigned : ProjectWorkflowDataTools.Format(node.TextTemplate, context);
                    if (string.IsNullOrWhiteSpace(value) && context.VariableTypes.GetValueOrDefault(name) is FlowVariableType.Number or FlowVariableType.Integer)
                        throw new InvalidOperationException($"数值变量「{name}」的赋值内容为空。请填写数值或引用有值的变量。若测量节点已直接绑定此变量，无需再次设置。");
                    value = ProjectWorkflowBindings.SetVariable(context, name, value);
                    context.Values["value"] = value;
                    return new FlowStepResult(Detail: $"{name} = {Preview(value)}");
                default:
                    return await executeTool(node, context, token);
            }
        }

        async Task<FlowStepResult> ExecuteLoop(FlowNode node, int depth, IReadOnlyDictionary<string, string> inputs)
        {
            bool conditional = node.Kind == FlowNodeKind.While;
            int limit = ProjectWorkflowBindings.Integer(context, "count", node.LoopCount, conditional ? 1 : 0, MaxLoopCount);
            int? outerIndex = context.LoopIndex;
            var outerInherited = context.InheritedInputs;
            FlowJudgement? outcome = null;
            int count = 0;
            try
            {
                context.LoopIndex = 0;
                while (count < limit)
                {
                    token.ThrowIfCancellationRequested();
                    if (conditional && !ProjectWorkflowDataTools.Evaluate(node, context)) break;
                    context.LoopIndex = ++count;
                    outcome = Merge(outcome, await ExecuteFlow(node.TargetFlowId, depth + 1, InheritedForChild(context.Inputs)));
                    context.InheritedInputs = outerInherited;
                    context.Inputs = FlowRunContext.NoInputs;
                    if (conditional && count < limit)
                    {
                        ProjectWorkflowBindings.RefreshLiveGlobals(context);
                        context.Inputs = ProjectWorkflowBindings.ResolveInputs(node, context);
                    }
                    else context.Inputs = inputs;
                }
            }
            finally { context.LoopIndex = outerIndex; }
            context.Values["loopCount"] = count.ToString(CultureInfo.InvariantCulture);
            context.Values["loopIndex"] = context.Values["loopCount"];
            string detail = conditional && count == limit ? $"达到上限，执行 {count} 次" : $"执行 {count} 次";
            return new FlowStepResult(outcome, Branch: FlowPort.Next, Detail: detail);
        }

        IReadOnlyDictionary<string, string> InheritedForChild(IReadOnlyDictionary<string, string> inputs)
        {
            if (context.InheritedInputs.Count == 0) return inputs;
            var inherited = new Dictionary<string, string>(context.InheritedInputs, StringComparer.OrdinalIgnoreCase);
            foreach (var pair in inputs) inherited[pair.Key] = pair.Value;
            return inherited;
        }
    }

    private static FlowPort PortFor(FlowJudgement? result) => result switch
    {
        FlowJudgement.Ok => FlowPort.Ok,
        FlowJudgement.Ng => FlowPort.Ng,
        FlowJudgement.Undetected => FlowPort.Undetected,
        _ => FlowPort.Next
    };

    private static FlowJudgement? Merge(FlowJudgement? left, FlowJudgement? right) => (left, right) switch
    {
        (FlowJudgement.Ng, _) or (_, FlowJudgement.Ng) => FlowJudgement.Ng,
        (FlowJudgement.Undetected, _) or (_, FlowJudgement.Undetected) => FlowJudgement.Undetected,
        _ => left ?? right
    };

    internal static string Preview(string value) => value.Length <= 180 ? value : value[..180] + "…";

    internal static string NodeName(FlowNode node)
    {
        if (!string.IsNullOrWhiteSpace(node.Name)) return node.Name;
        return node.Kind switch
        {
            FlowNodeKind.Camera => "相机检测",
            FlowNodeKind.Delay => "等待",
            FlowNodeKind.CallFlow => "调用子流程",
            FlowNodeKind.ImageSource => "图像源",
            FlowNodeKind.TemplateMatch => "模板定位",
            FlowNodeKind.PositionCorrection => "位置修正",
            FlowNodeKind.InspectionTool => "检测工具",
            FlowNodeKind.Condition => "条件分支",
            FlowNodeKind.FormatText => "数据格式化",
            FlowNodeKind.SendData => "发送数据",
            FlowNodeKind.ReceiveData => "接收数据",
            FlowNodeKind.PythonScript => "Python 脚本",
            FlowNodeKind.AiInspect => "AI 识别",
            FlowNodeKind.SetVariable => "设置变量",
            FlowNodeKind.Repeat => "计次循环",
            FlowNodeKind.While => "条件循环",
            FlowNodeKind.CSharpScript => "C# 脚本",
            FlowNodeKind.CppScript => "C++ 脚本",
            FlowNodeKind.PowerShellScript => "PowerShell 脚本",
            _ => ProjectFlowToolCatalog.Find(node.Kind)?.Title ?? node.Id
        };
    }

    internal static string JudgementLabel(FlowJudgement judgement) => judgement switch
    {
        FlowJudgement.Completed => "执行完成",
        FlowJudgement.Ok => "OK",
        FlowJudgement.Ng => "NG",
        _ => "未检"
    };

    private sealed record FlowExecution(string? EntryId, IReadOnlyDictionary<string, FlowNode> Nodes,
        IReadOnlyDictionary<(string, FlowPort), string> Links, IReadOnlySet<string> LocalNames);
}
