using System.IO;
using System.Text.Json;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

internal sealed record MonitorSource(string Id, string Name)
{
    public override string ToString() => Name;
}
internal sealed record MonitorCamera(string Id, string Name, string Station, MonitorSource[] Sources, string[] Faults)
{
    public override string ToString() => Name;
}
internal sealed record MonitorBinding(string Name, string CameraId, string NodeId = "", string Metric = "");

internal sealed class OperatorOptions
{
    public string ManualBatch { get; set; } = "";
    public List<MonitorBinding> Stations { get; set; } = [];
    public static string DirectoryFor(string recipe)
    {
        string folder = Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(recipe));
        return Path.Combine(App.DataRoot, "Operator", folder.Length == 0 ? "Default" : folder);
    }
    internal static OperatorOptions ReadLayout(string path)
    {
        var layout = Read<OperatorOptions>(path);
        if (layout.Stations == null || layout.Stations.Count > 32 ||
            layout.Stations.Any(s => s == null || s.Name == null || s.CameraId == null || s.NodeId == null || s.Metric == null))
            throw new InvalidDataException("工位设置文件格式不正确。");
        return layout;
    }

    // Only copy the visual bindings. Camera IDs change, graph node IDs do not.
    internal static void CopyLayout(string from, string to, IReadOnlyDictionary<string, string> ids, List<string> notices)
    {
        var layout = ReadLayout(Path.Combine(DirectoryFor(from), "stations.json"));
        if (layout.Stations.Count == 0) return;
        var copy = new OperatorOptions();
        foreach (var station in layout.Stations)
        {
            if (ids.TryGetValue(station.CameraId, out string? id))
                copy.Stations.Add(station with { CameraId = id });
            else
            {
                copy.Stations.Add(new(station.Name, ""));
                if (station.CameraId.Length > 0)
                    notices.Add($"工位「{station.Name}」的原相机已不存在，请重新绑定。");
            }
        }
        Save(Path.Combine(DirectoryFor(to), "stations.json"), copy);
    }

    public static string IoFile => Path.Combine(App.DataRoot, "Operator", "modbus-io.json");
    public static T Read<T>(string path) where T : new() =>
        File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllBytes(path)) ?? new() : new();
    public static void Save<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(value, new JsonSerializerOptions(ProductionStore.Json) { WriteIndented = true }));
            File.Move(tmp, path, true);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    internal static MonitorCamera[] Cameras(ProjectWorkflow graph, IEnumerable<CameraProfile> cameras)
    {
        var nodes = graph.Flows.SelectMany(f => f.Nodes.Select(n => (flow: f, n))).ToArray();
        return cameras.Select((cam, i) =>
        {
            var mine = nodes.Where(p => p.n.CameraId == cam.Id || (IsVisual(p.n.Kind) &&
                p.n.Inputs.Any(input => input.Name.Trim().Equals("cameraId", StringComparison.OrdinalIgnoreCase) &&
                    (input.Source == FlowInputSource.Variable || input.Value.Contains('{') || input.Value.Trim() == cam.Id)))).ToArray();
            var record = mine.FirstOrDefault(p => p.n.Kind == FlowNodeKind.PartRecord).n;
            string station = record == null ? $"S{i + 1}" : record.ToolSettings.GetValueOrDefault("station", "S1").Trim().ToUpperInvariant();
            List<MonitorSource> sources = [new("", "自动 · 优先检测标记")];
            var defects = new List<string>();
            foreach (var (flow, node) in mine)
            {
                if (IsVisual(node.Kind)) sources.Add(new(node.Id, $"{flow.Name} / {node.Name}"));
                if (PrecisionInspection.Fault(node.Kind) is { } fault) defects.Add(fault);
            }
            if (defects.Count == 0) defects.AddRange(cam.Tools.Where(t => t.Enabled).Select(t => t.Name));
            return new MonitorCamera(cam.Id, cam.Name, station, sources.ToArray(), defects.Distinct().ToArray());
        }).ToArray();
    }
    internal static bool IsVisual(FlowNodeKind k) => FlowNode.UsesCamera(k)
        && SplitFlowTools.Family(k) is not (FlowNodeKind.PartRecord or FlowNodeKind.PartCapture
            or FlowNodeKind.SaveImage or FlowNodeKind.SaveInspectionView);
    internal static List<MonitorBinding> Defaults(IReadOnlyList<MonitorCamera> cameras)
    {
        var used = cameras.Where(c => c.Sources.Length > 1).ToArray();
        return (used.Length == 0 ? cameras : used).Take(32).Select(c => new MonitorBinding(c.Name, c.Id)).ToList();
    }
    internal static string[] Columns(IReadOnlyList<MonitorCamera> cameras, DashboardTotals counts) =>
        cameras.SelectMany(c => c.Faults).Concat(counts.Cameras.Values.SelectMany(c => c.ByPart.Keys)).Where(k => k.Length > 0).Distinct().ToArray();
}
