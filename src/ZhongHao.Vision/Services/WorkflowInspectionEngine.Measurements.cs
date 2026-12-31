using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

public sealed partial class WorkflowInspectionEngine
{
    private static IEnumerable<VisionToolConfig> InspectionTools(CameraProfile camera, string? onlyToolId)
    {
        if (onlyToolId is null) return camera.Tools.Where(tool => tool.Enabled);
        var selected = camera.Tools.FirstOrDefault(tool => tool.Id == onlyToolId);
        if (selected is null) return [];
        if (selected.Family is not ("FindAngle" or "Distance")) return [selected];
        bool lines = selected.Type == "FindAngle";
        string key = lines ? "LineTool" : "FeatureTool";
        string first = selected.GetString(key + "1").Trim(), second = selected.GetString(key + "2").Trim();
        return camera.Tools.TakeWhile(tool => tool != selected)
            .Where(tool => tool.Enabled && (lines ? tool.Type == "FindLine" : VisionToolCatalog.ProvidesCenter(tool.Type))
                && (first == "" || second == "" || first == tool.Id || second == tool.Id))
            .Append(selected);
    }

    internal static (ToolRunResult? First, ToolRunResult? Second, string? Error) FindMeasurements(
        VisionToolConfig tool, IReadOnlyList<ToolRunResult> previous)
    {
        bool lines = tool.Type == "FindAngle";
        bool pointLine = tool.GetString("DistanceMode").Equals("PointLine", StringComparison.OrdinalIgnoreCase);
        string feature = lines ? "直线" : "特征中心";
        string key = lines ? "LineTool" : "FeatureTool";
        string id1 = tool.GetString(key + "1").Trim(), id2 = tool.GetString(key + "2").Trim();
        if (id1.Length != 0 && id1 == id2) return (null, null, "请为两项选择不同的上游工具。");

        bool Valid(ToolRunResult value)
        {
            if (value.IsUndetected || value.ExecutionFailed || value.MissingPrerequisites || string.IsNullOrEmpty(value.ToolId)
                || !double.IsFinite(value.CenterRow) || !double.IsFinite(value.CenterColumn)) return false;
            if (value.ToolType == "FindLine")
                return double.IsFinite(value.Angle) && value.MeasuredEdgePoints >= 2;
            if (lines) return false;
            if (value.ToolType == "ShapeMatch") return value.IsOk;
            return VisionToolCatalog.ProvidesCenter(value.ToolType) && value.ContourCount > 0;
        }

        ToolRunResult? Get(string id, string exclude, bool lineOnly = false) => previous.FirstOrDefault(result =>
            (!lineOnly || result.ToolType == "FindLine") &&
            result.ToolId != exclude && (id.Length == 0 || result.ToolId == id) && Valid(result));
        string Missing(string id) => id.Length == 0
            ? $"需要两个不同的有效{feature}，请检查上游工具顺序、启用状态和定位结果。"
            : previous.FirstOrDefault(item => item.ToolId == id) is { } source
                ? $"「{source.ToolName}」未输出有效{feature}。{source.Detail}"
                : $"上游工具 {id} 没有执行，请检查工具绑定、顺序和启用状态。";
        // With an automatic pair, reserve the line for the perpendicular measurement.
        // An explicitly selected line is still a valid center for the first argument.
        var first = pointLine && id1.Length == 0 && id2.Length == 0
            ? previous.FirstOrDefault(result => result.ToolType != "FindLine" && Valid(result)) ?? Get(id1, id2)
            : Get(id1, id2);
        var second = Get(id2, first?.ToolId ?? id1, pointLine);
        if (first is null) return (null, null, Missing(id1));
        if (second is null) return (null, null, Missing(id2));
        return (first, second, null);
    }
}
