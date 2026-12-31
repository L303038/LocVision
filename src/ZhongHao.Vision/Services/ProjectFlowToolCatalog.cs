using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

internal sealed record FlowToolParameter(string Key, string Label, string DefaultValue, string Hint = "",
    string[]? Options = null, bool Multiline = false, MeasurementInput Input = MeasurementInput.None);

internal sealed record FlowToolDefinition(FlowNodeKind Kind, string Title, string Description, string Category,
    string Glyph, FlowToolParameter[] Parameters, string Outputs, bool HasBooleanBranches = false);

internal static class ProjectFlowToolCatalog
{
    internal static IReadOnlyList<FlowToolDefinition> Definitions { get; } =
        SplitFlowTools.Expand([..ProjectWorkflowImageTools.Definitions, ..ProjectWorkflowValueTools.Definitions,
            ..ProjectWorkflowProductionTools.Definitions, ..ProjectWorkflowMotionTools.Definitions,
            ..ProjectWorkflowPointTools.Definitions, ..PrecisionInspection.Definitions, ..PartTracking.Definitions,
            ..MeasurementTools.Definitions, ..RegionMeasurements.Definitions]).ToArray();

    private static readonly IReadOnlyDictionary<FlowNodeKind, FlowToolDefinition> ByKind = Definitions.ToDictionary(tool => tool.Kind);
    private static readonly HashSet<FlowNodeKind> ImageKinds = ProjectWorkflowImageTools.Definitions.Select(tool => tool.Kind).ToHashSet();
    private static readonly HashSet<FlowNodeKind> ValueKinds = ProjectWorkflowValueTools.Definitions.Select(tool => tool.Kind).ToHashSet();
    private static readonly HashSet<FlowNodeKind> ProductionKinds = ProjectWorkflowProductionTools.Definitions.Select(tool => tool.Kind).ToHashSet();

    private static readonly FlowToolDefinition Acquisition = new(FlowNodeKind.ImageSource, "图像采集",
        "实时相机每次采集都取一张新图。软触发由软件发出命令，硬触发会等待来图。离线图片可复用本轮同一工位的图像。", "采集与视觉", "▣",
        [new("sourcePolicy", "图像来源", "工位配置", Options: ["工位配置", "仅实时相机", "仅离线图片", "优先复用本轮图像"]),
         new("exposureUs", "曝光时间（微秒）", "", "留空使用工位设置。支持点位参数表输出的曝光变量。")], "source、width、height、requestedExposureUs（本次请求的曝光微秒数）");

    internal static FlowToolDefinition? Find(FlowNodeKind kind) =>
        kind == FlowNodeKind.ImageSource ? Acquisition : ByKind.GetValueOrDefault(kind);
    internal static bool IsImageTool(FlowNodeKind kind) => ImageKinds.Contains(SplitFlowTools.Family(kind));
    internal static bool IsValueTool(FlowNodeKind kind) => ValueKinds.Contains(SplitFlowTools.Family(kind));
    internal static bool IsProductionTool(FlowNodeKind kind) => ProductionKinds.Contains(SplitFlowTools.Family(kind));

    internal static string Configured(FlowNode node, FlowToolParameter parameter)
    {
        string value=node.ToolSettings.GetValueOrDefault(parameter.Key) ?? parameter.DefaultValue;
        return value;
    }

    internal static string Read(FlowNode node, FlowRunContext context, string key, bool expandVariables = true)
    {
        if (SplitFlowTools.FixedValue(node.Kind, key) is { } operation) return operation;
        if (context.Inputs.TryGetValue(key, out string? input)) return input;
        var parameter = Find(node.Kind)?.Parameters.FirstOrDefault(item => item.Key == key)
            ?? throw new InvalidOperationException($"工具未定义参数「{key}」。");
        string value = Configured(node, parameter);
        if (expandVariables && MeasurementLink.TryParse(value, out var link))
            return context.Results?.Resolve(link, parameter.Label) ?? throw new MeasurementUnavailable("当前没有上游测量结果。");
        return expandVariables ? ProjectWorkflowDataTools.Format(value, context) : value;
    }
}
