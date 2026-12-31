using System.Globalization;
using System.IO;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;
using ZhongHao.Vision.Services.Cameras;

namespace ZhongHao.Vision.ViewModels;

public sealed partial class MainViewModel
{
    private readonly Dictionary<string, RecipeVariableState> _workflowGlobalsByRecipe = new(StringComparer.Ordinal);

    // A test run may use an unsaved draft. Reset only the variables whose declared type changed,
    // and remember that transition so saving the draft never clears a value just written by the run.
    private sealed class RecipeVariableState
    {
        private readonly Dictionary<string, FlowVariableType> _types = new(StringComparer.OrdinalIgnoreCase);
        internal Dictionary<string, string> Values { get; } = new(StringComparer.OrdinalIgnoreCase);

        internal void Prepare(ProjectWorkflow graph, bool saved = false)
        {
            lock (Values)
            {
                if (saved)
                {
                    var names = ProjectWorkflowBindings.GetGlobalVariableNames(graph);
                    foreach (string removed in Values.Keys.Where(name => !names.Contains(name)).ToArray()) Values.Remove(removed);
                    var declared = graph.GlobalVariables.Select(item => item.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    foreach (string removed in _types.Keys.Where(name => !declared.Contains(name)).ToArray()) _types.Remove(removed);
                }
                foreach (var variable in graph.GlobalVariables)
                {
                    if (!_types.TryGetValue(variable.Name, out var type) || type != variable.Type)
                        Values.Remove(variable.Name);
                    _types[variable.Name] = variable.Type;
                }
            }
        }
    }

    internal ProjectWorkflow CreateProjectWorkflowDraft() => Workspace.ProjectWorkflow.Clone();

    internal IReadOnlyDictionary<string, string> CurrentWorkflowValues()
    {
        if (!_workflowGlobalsByRecipe.TryGetValue(ActiveProductRecipe.Id, out var state))
            return new Dictionary<string, string>();
        lock (state.Values) return new Dictionary<string, string>(state.Values, StringComparer.OrdinalIgnoreCase);
    }

    internal void SaveProjectWorkflow(ProjectWorkflow draft)
    {
        if (!CanChangeProductRecipe)
            throw new InvalidOperationException("请先停止检测，再保存项目流程。");

        var previous = Workspace.ProjectWorkflow;
        Workspace.ProjectWorkflow = draft.Clone();
        try { _productRecipes.Save(ActiveProductRecipe.Id, Workspace); }
        catch
        {
            Workspace.ProjectWorkflow = previous;
            throw;
        }
        if (_workflowGlobalsByRecipe.TryGetValue(ActiveProductRecipe.Id, out var state))
            state.Prepare(Workspace.ProjectWorkflow, saved: true);
        DisarmReceiveEvents();
        StatusText = $"已保存「{ActiveProductRecipe.Name}」的项目流程";
        AppLog.Info(StatusText);
    }

    internal IReadOnlyList<string> ValidateProjectWorkflow(ProjectWorkflow draft, string flowId, Action<int, string, string>? locate = null) =>
        CheckProjectWorkflow(draft, flowId, Cameras.ToDictionary(camera => camera.Id, StringComparer.Ordinal), locate);

    internal bool ProjectWorkflowUsesScripts(ProjectWorkflow draft, string flowId) =>
        ProjectWorkflowRunner.UsesScripts(draft, flowId);

    private static string MissingTemplate(CameraProfile camera) =>
        $"「{camera.Name}」缺少模板文件。请在相机配置 → 模板 / 通道恢复或重建。";

    private static IReadOnlyList<string> CheckProjectWorkflow(ProjectWorkflow draft, string flowId,
        IReadOnlyDictionary<string, CameraProfile> profiles, Action<int, string, string>? locate = null)
    {
        var problems = ProjectWorkflowRunner.Validate(draft, flowId, profiles.Keys.ToHashSet(StringComparer.Ordinal), locate);
        if (problems.Count > 0) return problems;
        var issues = new List<string>();
        foreach (var flow in ProjectWorkflowRunner.ReachableFlows(draft, flowId))
        foreach (var node in ProjectWorkflowRunner.ReachableNodes(flow))
        {
            if (node.Kind is not (FlowNodeKind.TemplateMatch or FlowNodeKind.InspectionTool)
                || ProjectWorkflowRunner.HasInput(node, "cameraId") || !profiles.TryGetValue(node.CameraId, out var camera))
                continue;

            string issue;
            if (node.Kind == FlowNodeKind.TemplateMatch)
            {
                // Missing configuration must never enter the recipe's ordinary "not found" branch.
                try
                {
                    if (File.Exists(PositionBinding.ForMatch(node,camera).ShapeModelPath)) continue;
                    string hint=node.ToolSettings.ContainsKey(PositionBinding.Template) ? "独立模板文件丢失，请重新训练本节点模板。" : MissingTemplate(camera);
                    issue = $"{hint}流程「{flow.Name}」节点「{node.Name}」。";
                }
                catch(InvalidDataException ex) { issue=ex.Message; }
            }
            else if (!string.IsNullOrWhiteSpace(node.ToolId) && !ProjectWorkflowRunner.HasInput(node, "toolId")
                && !camera.Tools.Any(tool => tool.Id == node.ToolId
                    ))
                issue = $"流程「{flow.Name}」的节点「{node.Name}」绑定的检测工具不存在，请重新选择。";
            else continue;

            locate?.Invoke(issues.Count, flow.Id, node.Id);
            issues.Add(issue);
        }
        return issues;
    }

    internal Task<FlowJudgement> RunProjectWorkflowAsync(ProjectWorkflow draft, string flowId,
        Action<FlowRunEvent> report, CancellationToken token, bool allowScripts = false) =>
        RunProjectWorkflowCoreAsync(draft, flowId, report, token, allowScripts, null);

    internal Task<FlowJudgement> RunProjectWorkflowOnImageAsync(ProjectWorkflow draft, string flowId,
        Action<FlowRunEvent> report, CancellationToken token, WorkflowRunImageInput selectedImage, bool allowScripts = false) =>
        RunProjectWorkflowCoreAsync(draft, flowId, report, token, allowScripts, null, selectedImage);

    internal Task<FlowJudgement> RunProjectWorkflowOnGroupAsync(ProjectWorkflow draft, string flowId,
        Action<FlowRunEvent> report, CancellationToken token, WorkflowImageGroup group, ReplayVisionScheduler? worker = null) =>
        RunProjectWorkflowCoreAsync(draft, flowId, report, token, false, null, group: group, worker: worker);

    private async Task<FlowJudgement> RunProjectWorkflowCoreAsync(ProjectWorkflow draft, string flowId,
        Action<FlowRunEvent> report, CancellationToken token, bool allowScripts, ReceiveTrigger? trigger,
        WorkflowRunImageInput? selectedImage = null, ActiveFlowBatch? batch = null, WorkflowImageGroup? group = null,
        ReplayVisionScheduler? worker = null)
    {
        if (batch is null && !CanChangeProductRecipe)
            throw new InvalidOperationException("当前正在检测，请停止后再运行项目流程。");

        var graph = batch?.Graph ?? draft.Clone();
        var profiles = batch?.Profiles ?? Cameras.ToDictionary(camera => camera.Id, _workspaceService.Snapshot, StringComparer.Ordinal);
        if (selectedImage is not null && (!profiles.ContainsKey(selectedImage.CameraId) || !Path.IsPathFullyQualified(selectedImage.Path)))
            throw new InvalidOperationException("请选择有效的采集工位和待检图像。");
        if (batch is null)
        {
            var problems = CheckProjectWorkflow(graph, flowId, profiles);
            if (problems.Count > 0) throw new InvalidOperationException(string.Join(Environment.NewLine, problems));
        }
        var flow = graph.Flows.FirstOrDefault(item => item.Id == flowId);
        if (group != null)
        {
            if (selectedImage != null || batch != null || flow?.FindEntry() is not { Kind: FlowNodeKind.PartBegin } entry ||
                group.Paths.Any(p => !profiles.ContainsKey(p.Key)))
                throw new InvalidOperationException("当前流程不支持整组试跑，请核对相机绑定。");
            entry.ToolSettings["part"] = group.Part;
            entry.ToolSettings["batch"] = group.Batch;
        }
        string name = flow?.Name ?? "项目流程";
        var initialMessage = flow?.FindEntry()?.Kind == FlowNodeKind.ReceiveData ? trigger?.Frame : null;
        bool trackStations = ProjectWorkflowRunner.UsesNode(graph, flowId, FlowNodeKind.PartRecord);
        bool namedPositions=ProjectWorkflowRunner.ReachableFlows(graph,flowId).SelectMany(ProjectWorkflowRunner.ReachableNodes)
            .Any(WorkflowPositions.UsesNamedPosition);
        bool retainCameraInput = trackStations || namedPositions || ProjectWorkflowRunner.ReachableFlows(graph, flowId).SelectMany(ProjectWorkflowRunner.ReachableNodes)
            .Any(node => ProjectFlowToolCatalog.IsImageTool(node.Kind) || ProjectWorkflowPointTools.IsVision(node.Kind)
                || PrecisionInspection.Handles(node.Kind) || RegionMeasurements.Handles(node.Kind)
                || node.Kind is FlowNodeKind.TemplateMatch or FlowNodeKind.PositionCorrection or FlowNodeKind.InspectionTool);
        bool previewEnabled = ProjectImageUpdated is not null;
        bool saveMarks = ProjectWorkflowRunner.UsesNode(graph,flowId,FlowNodeKind.SaveInspectionView);
        using var visualState = new ProjectVisionState(namedPositions || previewEnabled || saveMarks || ProjectWorkflowRunner.UsesNode(graph, flowId, FlowNodeKind.SaveImage),saveMarks);
        using var temporaryImage = selectedImage is null ? null : new TemporaryWorkflowImage(selectedImage.Path);
        using var overrides = group == null ? null : new TemporaryWorkflowGroup(group);
        var existingPool = batch?.Connections ?? Volatile.Read(ref _receiveEvents)?.Connections;
        using var ownPool = existingPool is null ? new ReceiveEventConnections(_tcpServer) : null;
        using var communication = new WorkflowTcpSession(existingPool ?? ownPool!,
            ProjectWorkflowRunner.UsesNode(graph, flowId, FlowNodeKind.ReceiveData), trigger?.Connection, trigger?.Frame);
        if (batch is null) IsBusy = true;
        if (ownPool != null) _runningConnections = ownPool;
        StatusText = $"正在运行「{name}」…";
        try
        {
            string recipeId = ActiveProductRecipe.Id;
            if (!_workflowGlobalsByRecipe.TryGetValue(recipeId, out var state))
                _workflowGlobalsByRecipe.Add(recipeId, state = new());
            state.Prepare(graph);
            var context = trigger?.CreateContext() ?? new FlowRunContext();
            if (previewEnabled || saveMarks)
                context.DrawMeasurement = (node,drawing) =>
                {
                    var results=context.Results!;
                    var view=results.Positions.BySpace(visualState,results.Space);
                    results.Positions.LastMarks=null;
                    if (drawing == null) { (view ?? visualState).ClearMarks(); return; }
                    view?.ClearMarks();
                    if (view?.Image is not { } image || !profiles.TryGetValue(view.CameraId,out var camera)) return;
                    try
                    {
                        using var sketch=drawing.Render(image,camera);
                        if (sketch.Overlays.Count==0) return;
                        view.Remember(node,sketch);
                        results.Positions.LastMarks=view;
                        if (previewEnabled)
                            PublishProjectImage(context,node,view.SourceName,sketch,view.RawImage,view.AcquisitionId,
                                toRawTransform:view.ToRawTransform,positionId:view.PositionId);
                    }
                    catch (LocVision.Imaging.VisionException ex) { AppLog.Error($"{node.Name} 几何标记生成失败",ex); }
                };
            if (batch is not null) context.Parts.Book = batch.Parts;
            context.RecipeGlobalValues = state.Values;
            context.OutputRecipe = ActiveProductRecipe;
            if (batch is not null && batch.Multiple)
            {
                context.ShareLiveGlobals = true;
                context.RootImageId = flowId;
                context.RootImageName = name;
            }
            var result = await ProjectWorkflowRunner.RunAsync(graph, flowId,
                profiles.Keys.ToHashSet(StringComparer.Ordinal), ExecuteTool, report, token, allowScripts, context);
            string status = ProjectWorkflowRunner.JudgementLabel(result);
            StatusText = $"项目流程「{name}」完成 · {status}";
            AppLog.Info(StatusText);
            return result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            StatusText = $"项目流程「{name}」已停止";
            throw;
        }
        catch (Exception ex)
        {
            StatusText = $"项目流程「{name}」未完成";
            AppLog.Error(StatusText, ex);
            throw;
        }
        finally
        {
            if (ownPool != null) _runningConnections = null;
            if (batch is null) IsBusy = false;
        }

        async Task<FlowStepResult> ExecuteTool(FlowNode node, FlowRunContext context, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (node.Kind == FlowNodeKind.ReceiveData)
            {
                string endpoint = WorkflowTcpAddress.Resolve(node, context);
                string pattern = context.Inputs.TryGetValue("filter", out var filter) ? filter
                    : node.TcpMatch == FlowTcpMatch.Regex ? node.TcpPattern : ProjectWorkflowDataTools.Format(node.TcpPattern, context);
                var process = ProjectWorkflowReception.CreateProcessor(node);
                StatusText = $"项目流程「{name}」等待 TCP 报文 · {(endpoint.Length > 0 ? endpoint : "任意对端")}";
                var firstFrame = initialMessage;
                initialMessage = null;
                var message = await communication.ReceiveAsync(node, endpoint, pattern ?? "", firstFrame, cancellationToken);
                ProjectWorkflowReception.Publish(context, message, process(message.Payload));
                return new FlowStepResult(Detail: $"收到 {message.Endpoint} · {ProjectWorkflowRunner.Preview(context.Text)}");
            }
            if (node.Kind == FlowNodeKind.SendData)
            {
                string payload = context.Inputs.TryGetValue("payload", out var data) ? data
                    : string.IsNullOrEmpty(node.TextTemplate) ? context.Text : ProjectWorkflowDataTools.Format(node.TextTemplate, context);
                string endpoint = WorkflowTcpAddress.Resolve(node, context);
                if (payload.Length == 0) throw new InvalidOperationException("待发送的数据为空，请填写发送内容或先格式化数据。");
                if (node.TcpConnectToEndpoint) StatusText = $"项目流程「{name}」等待连接 · {endpoint}";
                var sent = await communication.SendAsync(node, context, payload, endpoint, cancellationToken);
                context.Values["payload"] = payload;
                context.Values["sentCount"] = sent.Count.ToString(CultureInfo.InvariantCulture);
                context.Values["sentTo"] = sent.Destination;
                context.Values["sentBytes"] = sent.BytesPerPeer.ToString(CultureInfo.InvariantCulture);
                context.Values["sendEnding"] = sent.Ending;
                return new FlowStepResult(Detail: $"已发送 · {sent.Summary} · {ProjectWorkflowRunner.Preview(payload)}", DisplayOutput: payload);
            }

            // 每个实时采集节点都独立取一帧。采集时不占用共享检测锁，
            // 其他主动流程及其被动子流程仍能检测已到达的图像。
            LiveFrame? received=null;
            if(group==null && node.Kind is FlowNodeKind.Camera or FlowNodeKind.ImageSource)
            {
                var id=ProjectWorkflowBindings.Input(context,"cameraId",node.CameraId);
                if(selectedImage?.CameraId!=id && profiles.TryGetValue(id,out var source) &&
                    source.SourceMode=="实时相机" &&
                    (node.Kind==FlowNodeKind.Camera || ProjectFlowToolCatalog.Read(node,context,"sourcePolicy")
                        is "工位配置" or "仅实时相机" or "优先复用本轮图像"))
                {
                    var exposure=WorkflowExposure.Resolve(node,context,source);
                    StatusText=CaptureMessage(source);
                    report(new FlowRunEvent(context.ActiveFlowId,node.Id,null,StatusText,AffectsResult:false));
                    received=await ReadLiveFrameAsync(source,exposure,cancellationToken);
                }
            }
            using(received)
            {
                if (batch is null) return await ExecuteVision(node,context,cancellationToken,received);
                await batch.Vision.WaitAsync(cancellationToken);
                try { return await ExecuteVision(node,context,cancellationToken,received); }
                finally { batch.Vision.Release(); }
            }
        }

        async Task<FlowStepResult> ExecuteVision(FlowNode node, FlowRunContext context, CancellationToken cancellationToken,LiveFrame? received)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string cameraId = ProjectWorkflowBindings.Input(context, "cameraId", node.CameraId);
            if (string.IsNullOrWhiteSpace(cameraId) || !profiles.TryGetValue(cameraId, out var profile))
                throw new InvalidOperationException($"输入相机工位不存在，请核对绑定或 cameraId。");
            // Parameters inherited from another flow or read from a variable are only
            // known here. Check the resolved camera, never the editor's fallback ID.
            if (node.Kind==FlowNodeKind.TemplateMatch) profile=PositionBinding.ForMatch(node,profile);
            if (node.Kind == FlowNodeKind.TemplateMatch && !File.Exists(profile.ShapeModelPath))
            {
                string problem = node.ToolSettings.ContainsKey(PositionBinding.Template)
                    ? "独立模板文件丢失，请重新训练本节点模板。" : MissingTemplate(profile);
                report(new FlowRunEvent(context.ActiveFlowId, node.Id, null, problem, ElapsedMs: 0,
                    AffectsResult: false, ConfigurationError: true));
                throw new InvalidOperationException(problem);
            }
            context.Camera = profile.Name;
            context.Values.Clear();
            context.Values["cameraId"] = profile.Id;
            var overrideInput = group != null ? overrides!.For(cameraId)
                : selectedImage?.CameraId == cameraId ? temporaryImage : null;
            if (node.Kind != FlowNodeKind.Camera)
            {
                var visual = await RunProjectVisionNodeAsync(node, profile, visualState, context, overrideInput, cancellationToken, worker,received);
                foreach (var pair in visual.Values) context.Values[pair.Key] = pair.Value;
                WorkflowNodeOutputs.CompleteVision(node.Kind, context.Values,
                    visualState.CameraId == profile.Id ? visualState.SourceName : "", visual.Judgement != FlowJudgement.Undetected);
                if (node.Kind == FlowNodeKind.ImageSource)
                {
                    var frameId = visual.Judgement == FlowJudgement.Ok && visualState.CameraId == profile.Id
                        ? visualState.AcquisitionId : Guid.Empty;
                    var isLive = profile.SourceMode == "实时相机" && overrideInput is null;
                    var deviceFrame = isLive && frameId != Guid.Empty ? received?.Number ?? GetRuntime(cameraId).CameraService.FrameNumber : "";
                    context.Values["deviceFrame"] = deviceFrame;
                    context.Parts.Capture = new(profile.Id, frameId, isLive, visual.Judgement, context.Values["source"],
                        frameId != Guid.Empty ? "CAPTURED" : "NO_FRAME", visual.Detail, "", deviceFrame);
                    context.Values["frameId"] = frameId == Guid.Empty ? "" : frameId.ToString("N");
                }
                string? display = null;
                if (SplitFlowTools.Family(node.Kind) == FlowNodeKind.Read2DCode)
                {
                    string code = visual.Judgement == FlowJudgement.Ok ? visual.Values.GetValueOrDefault("value") ?? "" : "";
                    context.Text = context.Values["value"] = code;
                    PublishCode(code);
                }
                else if (node.Kind == FlowNodeKind.InspectionTool)
                {
                    string toolId = ProjectWorkflowBindings.Input(context, "toolId", node.ToolId);
                    if (profile.Tools.Any(tool => tool.Id == toolId && tool.Family == "DataCode"))
                    {
                        PublishCode(visual.Judgement == FlowJudgement.Undetected ? "" : visual.Values.GetValueOrDefault("value") ?? "");
                        display = context.QrText;
                    }
                    else
                    {
                        var value = context.Values.GetValueOrDefault("value");
                        display = string.IsNullOrWhiteSpace(value) || visual.Judgement == FlowJudgement.Undetected
                            ? visual.Detail : value;
                    }
                }
                context.Values["summary"] = visual.Detail;
                if (RegionMeasurements.Handles(node.Kind)) display = visual.Detail;
                if (PrecisionInspection.Handles(node.Kind))
                {
                    display = visual.Detail;
                    context.Parts.Observe(new PartTracking.Observation(cameraId,
                        visualState.CameraId == cameraId ? visualState.AcquisitionId : Guid.Empty,
                        profile.SourceMode == "实时相机" && overrideInput is null,
                        visual.Judgement, context.Values.GetValueOrDefault("source", ""),
                        context.Values.GetValueOrDefault("code", "INVALID"), visual.Detail,
                        context.Values.GetValueOrDefault("evidence", ""), Metrics: PartTracking.Values(context.Values)));
                }
                if ((ProjectFlowToolCatalog.IsImageTool(node.Kind) || node.Kind == FlowNodeKind.SaveInspectionView) && visual.Judgement == FlowJudgement.Ok)
                {
                    var artifact = SplitFlowTools.Family(node.Kind) is FlowNodeKind.SaveImage or FlowNodeKind.SaveInspectionView && visual.Values.TryGetValue("path", out var path)
                        ? new FlowRunArtifact(FlowRunArtifactKind.Image, path) : null;
                    return new FlowStepResult(Branch: FlowPort.Ok, Detail: visual.Detail, Artifact: artifact);
                }
                bool countsAsInspection = SplitFlowTools.Family(node.Kind) is FlowNodeKind.InspectionTool or FlowNodeKind.AiInspect
                    or FlowNodeKind.FeatureCheck or FlowNodeKind.RegionAreaCheck or FlowNodeKind.RegionCountCheck
                    or FlowNodeKind.RegionLabelCheck or FlowNodeKind.Read2DCode || PrecisionInspection.Handles(node.Kind);
                if (trackStations && countsAsInspection && !PrecisionInspection.Handles(node.Kind))
                {
                    var state = visual.Judgement;
                    string code = state == FlowJudgement.Ok ? "OK" : node.Kind + "_" + state;
                    string facts = string.Join(" | ", context.Values.Where(v => v.Key is "count" or "area" or "score" or "value")
                        .Select(v => node.Kind + "." + v.Key + "=" + v.Value));
                    context.Parts.Observe(new(cameraId, visualState.CameraId == cameraId ? visualState.AcquisitionId : Guid.Empty,
                        profile.SourceMode == "实时相机" && overrideInput is null, state, visualState.SourceName, code, visual.Detail, facts));
                }
                return new FlowStepResult(visual.Judgement,
                    AffectsResult: countsAsInspection || visual.Judgement != FlowJudgement.Ok, Detail: visual.Detail, DisplayOutput: display);
            }

            visualState.Reset();
            CurrentCamera = Cameras.First(camera => camera.Id == cameraId);
            StatusText = $"「{name}」正在检测 · {profile.Name}";
            double? exposure = received!=null ? received.Exposure : WorkflowExposure.Resolve(node, context, profile);
            var result = await RunSingleCameraAsync(profile, fromContinuous: false,
                requireConfiguredSource: true, token: cancellationToken,
                retainInput: retainCameraInput
                    ? (input, source, index) => visualState.RetainSource(input, profile.Id, source, index, overrideInput is not null,
                        exposure ?? profile.ExposureTime) : null,
                publishPreview: previewEnabled || saveMarks || profile.Calibration!=null ? (frame, raw, source) =>
                {
                    context.Results?.SetFrame(profile,frame.Width,frame.Height,retainCameraInput ? visualState.SpaceId : Guid.Empty,
                        retainCameraInput ? visualState.AcquisitionId : Guid.Empty);
                    if (saveMarks) visualState.Remember(node,frame);
                    if (previewEnabled) PublishProjectImage(context, node, source, frame, raw,
                        retainCameraInput ? visualState.AcquisitionId : Guid.NewGuid());
                } : null,
                overrideInput: overrideInput, exposureUs: exposure,liveFrame:received);
            context.Values["requestedExposureUs"] = (exposure ?? profile.ExposureTime).ToString("R", CultureInfo.InvariantCulture);
            context.Values["summary"] = result.Summary;
            context.Values["source"] = result.SourceName;
            context.Values["value"] = result.DecodedText;
            if (profile.Tools.Any(tool => tool.Enabled && tool.Family == "DataCode"))
                PublishCode(string.Join(" | ", result.ToolResults.Where(tool => CameraToolVariants.Family(tool.ToolType) == "DataCode" && tool.HasDecodedText)
                    .Select(tool => tool.ValueText)));
            context.Values["area"] = result.AreaPx.ToString(CultureInfo.InvariantCulture);
            if (result.WidthPx>0 && result.HeightPx>0)
            {
                context.Values["resultWidth"] = result.WidthPx.ToString(CultureInfo.InvariantCulture);
                context.Values["resultHeight"] = result.HeightPx.ToString(CultureInfo.InvariantCulture);
            }
            context.Values["score"] = result.Score.ToString(CultureInfo.InvariantCulture);
            context.Values["count"] = result.ComponentCount.ToString(CultureInfo.InvariantCulture);
            context.Values["defects"] = result.DefectCount.ToString(CultureInfo.InvariantCulture);
            context.Values["capturedDefects"] = result.CapturedDefectCount.ToString(CultureInfo.InvariantCulture);
            context.Values["excludedCount"] = result.ToolResults.Sum(r => r.ExcludedCount).ToString(CultureInfo.InvariantCulture);
            WorkflowNodeOutputs.CompleteVision(node.Kind, context.Values, result.SourceName,
                !result.IsUndetected && result.ToolResults.All(item => !item.ExecutionFailed && !item.MissingPrerequisites));
            var toolFaults = result.ToolResults.Where(t => !t.IsOk && !t.IsUndetected && !t.ExecutionFailed)
                .GroupBy(t => string.IsNullOrWhiteSpace(t.ToolName) ? t.ToolType : t.ToolName)
                .ToDictionary(g => g.Key, g => g.Sum(t => Math.Max(1, t.DefectBoxes.Count)));
            context.Values["toolFaults"] = toolFaults.Count == 0 ? "" : System.Text.Json.JsonSerializer.Serialize(toolFaults);
            if (trackStations)
            {
                var live = profile.SourceMode == "实时相机" && overrideInput is null;
                var status = result.IsUndetected || context.Values["valid"] != "true" ? FlowJudgement.Undetected :
                    result.IsOk ? FlowJudgement.Ok : FlowJudgement.Ng;
                var current = new PartTracking.Observation(profile.Id, visualState.AcquisitionId, live, status, result.SourceName,
                    status == FlowJudgement.Ok ? "OK" : "CAMERA_" + status, result.Summary,
                    $"count={result.ComponentCount} | defects={result.DefectCount} | score={result.Score}",
                    live && visualState.AcquisitionId != Guid.Empty ? received?.Number ?? GetRuntime(cameraId).CameraService.FrameNumber : "",
                    toolFaults.Count == 0 ? null : new() { ["toolFaults"] = context.Values["toolFaults"] });
                context.Parts.Capture = current;
                context.Parts.Observe(current);
            }
            return new FlowStepResult(result.IsUndetected ? FlowJudgement.Undetected
                : result.IsOk ? FlowJudgement.Ok : FlowJudgement.Ng, Detail: result.Summary,
                DisplayOutput: profile.Tools.Any(tool => tool.Enabled && tool.Family == "DataCode") ? context.QrText : null);

            void PublishCode(string value)
            {
                context.QrText = context.Values["code"] = value;
                context.Values["found"] = value.Length > 0 ? "true" : "false";
            }
        }
    }
}
