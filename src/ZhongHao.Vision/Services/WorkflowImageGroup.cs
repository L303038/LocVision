using System.IO;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

// Single-use overrides for one physical workpiece. Never select by file order or fill an absent station with a demo.
internal sealed partial record WorkflowImageGroup(string Part, IReadOnlyDictionary<string, string> Paths)
{
    // A group is isolated unless the operator explicitly selects the active batch.
    internal string? TargetBatch { get; init; }
    private readonly string _trialBatch = "整组试跑_" + DateTime.Now.ToString("yyyyMMddHHmmssfff", System.Globalization.CultureInfo.InvariantCulture);
    internal string Batch => TargetBatch ?? _trialBatch;

    internal static ProjectFlow? DashboardFlow(ProjectWorkflow project) => DashboardFlow(project, out _);

    internal static ProjectFlow? DashboardFlow(ProjectWorkflow project, out string[] stations)
    {
        stations = [];
        var roots = project.Flows.Where(project.IsActiveFlow).Take(2).ToArray();
        if (roots is not [var flow] || flow.FindEntry()?.Kind != FlowNodeKind.PartBegin) return null;
        try { stations = Bindings(project, flow.Id).Required; return flow; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return null; }
    }

    private static (string[] Required, Dictionary<string, string> Cameras) Bindings(ProjectWorkflow project, string flowId)
    {
        static bool Bound(FlowNode node, params string[] fields) =>
            node.Inputs.Any(i => fields.Contains(i.Name.Trim(), StringComparer.OrdinalIgnoreCase));
        var flow = project.Flows.Single(f => f.Id == flowId);
        var nodes = ProjectWorkflowRunner.ReachableFlows(project, flowId).SelectMany(ProjectWorkflowRunner.ReachableNodes).ToArray();
        if (flow.FindEntry() is not { Kind: FlowNodeKind.PartBegin } begin || nodes.Count(n => n.Kind == FlowNodeKind.PartBegin) != 1 ||
            nodes.Count(n => n.Kind == FlowNodeKind.PartComplete) != 1 || Bound(begin, "part", "batch", "stations") ||
            nodes.Any(n => n.Kind is FlowNodeKind.Camera or FlowNodeKind.ReceiveData or FlowNodeKind.SendData or FlowNodeKind.PartMessage
                or FlowNodeKind.PartCapture || ProjectWorkflowScriptTools.IsScript(n.Kind)))
            throw new InvalidOperationException("整组试跑需要单次建档、齐站判定和固定离线工位。请在离线主流程使用。");
        var bindings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var cameras = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in nodes.Where(n => n.Kind == FlowNodeKind.PartRecord))
        {
            string key = entry.ToolSettings.GetValueOrDefault("station", "S1").Trim();
            if (!bindings.TryAdd(key, entry.CameraId) || !cameras.Add(entry.CameraId) || string.IsNullOrWhiteSpace(entry.CameraId) ||
                Bound(entry, "cameraId", "station"))
                throw new InvalidOperationException("整组试跑需要不同工位与相机一一对应。");
        }
        using var context = new FlowRunContext();
        var required = PartTracking.RequiredList(ProjectFlowToolCatalog.Read(begin, context, "stations", false));
        var sources = nodes.Where(n => n.Kind == FlowNodeKind.ImageSource).ToArray();
        if (!cameras.SetEquals(sources.Select(n => n.CameraId)) || sources.Length != cameras.Count ||
            !new HashSet<string>(required, StringComparer.OrdinalIgnoreCase).SetEquals(bindings.Keys) ||
            sources.Any(n => n.ToolSettings.GetValueOrDefault("sourcePolicy") != "仅离线图片" ||
                Bound(n, "sourcePolicy", "cameraId")))
            throw new InvalidOperationException("请逐站设置「仅离线图片」的采集节点，登记工位与必检清单须一致。");

        return (required, bindings);
    }

    internal static WorkflowImageGroup Read(ProjectWorkflow project, string flowId, IEnumerable<string> paths)
    {
        var (required, bindings) = Bindings(project, flowId);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        string? part = null, folder = null;
        foreach (string path in paths)
        {
            if (!Path.IsPathFullyQualified(path) || !File.Exists(path)) throw new IOException("未找到选中的待检图。");
            string name = Path.GetFileNameWithoutExtension(path);
            int split = name.LastIndexOf('_');
            if (split <= 0 || !PartTracking.Identifier(name[..split]) || !bindings.TryGetValue(name[(split + 1)..], out string? camera))
                throw new InvalidOperationException("文件名请用 件号_工位，例如 A001_S1.bmp。无效文件为 " + Path.GetFileName(path));
            part ??= name[..split];
            string parent = Path.GetDirectoryName(Path.GetFullPath(path))!;
            folder ??= parent;
            if (name[..split] != part || !string.Equals(folder, parent, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("检测到不同件号或目录，已阻止混件试跑。");
            if (!map.TryAdd(camera, path)) throw new InvalidOperationException("同一工位选择了多张图。请每站只保留一张。");
        }
        string missing = string.Join("、", required.Where(s => !map.ContainsKey(bindings[s])));
        if (missing != "" || part == null) throw new InvalidOperationException("整组缺图，请补齐 " + missing + " 后再运行。不会使用默认图片补位。");
        return new(part, map);
    }
}
