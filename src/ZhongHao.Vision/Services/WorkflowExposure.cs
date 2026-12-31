using System.Globalization;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

internal static class WorkflowExposure
{
    internal static double? Resolve(FlowNode node, FlowRunContext context, CameraProfile camera)
    {
        if (context.Inputs.TryGetValue("exposureUs", out string? input))
            return Parse(input, "节点输入 exposureUs");
        if (node.ToolSettings.TryGetValue("exposureUs", out var configured) && !string.IsNullOrWhiteSpace(configured))
            return Parse(ProjectWorkflowDataTools.Format(configured, context), "节点曝光");
        if (string.IsNullOrWhiteSpace(camera.ExposureVariable)) return null;
        string name = camera.ExposureVariable.Trim();
        if (!context.VariableTypes.TryGetValue(name, out var type) || !FlowVariableValues.CanBeExposure(type))
            throw Missing(name);
        return Parse(context.Variables.GetValueOrDefault(name), $"全局变量「{name}」");
    }

    internal static double? ResolveCamera(CameraProfile camera, ProjectWorkflow workflow, IReadOnlyDictionary<string, string> current)
    {
        if (string.IsNullOrWhiteSpace(camera.ExposureVariable)) return null;
        string name = camera.ExposureVariable.Trim();
        var definition = workflow.GlobalVariables.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
        if (definition is null || !FlowVariableValues.CanBeExposure(definition.Type)) throw Missing(name);
        return Parse(current.GetValueOrDefault(name, definition.InitialValue), $"全局变量「{name}」");
    }

    private static InvalidOperationException Missing(string name) =>
        new($"工位曝光变量「{name}」不存在或类型不支持，请在相机配置中重新选择。");

    internal static double Parse(string? text, string source)
    {
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            && double.IsFinite(value) && value > 0 && value <= 60_000_000) return value;
        throw new InvalidOperationException($"{source} 的曝光时间无效，请输入大于 0 且不超过 60,000,000 的微秒数。");
    }
}
