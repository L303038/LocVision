using System.Globalization;
using System.Text.Json;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

// Values remain UTF-8 text at the script, TCP and recipe boundaries. Validate at the single write boundary.
internal static class FlowVariableValues
{
    internal static string Label(FlowVariableType type) => type switch
    {
        FlowVariableType.Text => "文本",
        FlowVariableType.Integer => "整数",
        FlowVariableType.Number => "浮点数",
        FlowVariableType.Boolean => "布尔值",
        FlowVariableType.Json => "JSON",
        _ => "未知类型"
    };

    internal static bool CanBeExposure(FlowVariableType type) =>
        type is FlowVariableType.Integer or FlowVariableType.Number or FlowVariableType.Text;

    internal static string Normalize(string name, FlowVariableType type, string? value)
    {
        value ??= "";
        if (type == FlowVariableType.Text) return value;
        var invariant = CultureInfo.InvariantCulture;
        string hint;
        switch (type)
        {
            case FlowVariableType.Integer:
                if (long.TryParse(value, NumberStyles.Integer, invariant, out var integer)) return integer.ToString(invariant);
                hint = "请填写 64 位整数，如 1200";
                break;
            case FlowVariableType.Number:
                if (double.TryParse(value, NumberStyles.Float, invariant, out var number) && double.IsFinite(number))
                    return number.ToString("R", invariant);
                hint = "请填写有限数值，如 12.5";
                break;
            case FlowVariableType.Boolean:
                if (bool.TryParse(value, out var flag)) return flag ? "true" : "false";
                if (value.Trim() is "1" or "0") return value.Trim() == "1" ? "true" : "false";
                hint = "请填写 true、false、1 或 0";
                break;
            case FlowVariableType.Json:
                try
                {
                    using var json = JsonDocument.Parse(value);
                    return json.RootElement.GetRawText();
                }
                catch (JsonException) { hint = "请填写有效的 JSON，如 {} 或 []"; }
                break;
            default:
                hint = "请重新选择类型";
                break;
        }
        throw new InvalidOperationException($"全局变量「{name}」需要{Label(type)}，{hint}。");
    }

    internal static string? ValidateScope(FlowNode node, IReadOnlySet<string> globals)
    {
        if (node.Kind == FlowNodeKind.SetVariable && Check(node.VariableName, node.VariableScope) is { } issue) return issue;
        foreach (var item in node.Outputs)
            if (Check(item.Variable, item.Scope) is { } error) return error;
        return null;

        string? Check(string? name, FlowVariableScope scope)
        {
            name = name?.Trim() ?? "";
            if (!Enum.IsDefined(scope)) return "请选择有效的变量范围。";
            if (ProjectWorkflowBindings.IsBuiltIn(name)) return $"「{name}」为内置字段，请更换变量名。";
            if (scope == FlowVariableScope.Global && !globals.Contains(name)) return $"全局变量「{name}」不存在，请重新绑定。";
            if (scope == FlowVariableScope.Local && globals.Contains(name)) return $"局部变量「{name}」与全局变量同名，请重新选择或改名。";
            return null;
        }
    }

    internal static IReadOnlySet<string> LocalNames(ProjectFlow flow)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in flow.Nodes)
        {
            if (node.Kind == FlowNodeKind.SetVariable && node.VariableScope == FlowVariableScope.Local)
                names.Add(node.VariableName.Trim());
            foreach (var item in node.Outputs.Where(item => item.Scope == FlowVariableScope.Local))
                names.Add(item.Variable.Trim());
        }
        return names;
    }

    // A call or a loop body gets a fresh set of locals. Child calls still see explicitly passed inputs.
    internal sealed class LocalFrame : IDisposable
    {
        private readonly FlowRunContext _context;
        private readonly IReadOnlySet<string> _outer;
        private readonly Dictionary<string, string> _saved = new(StringComparer.OrdinalIgnoreCase);

        internal LocalFrame(FlowRunContext context, IReadOnlySet<string> names)
        {
            _context = context;
            _outer = context.LocalNames;
            foreach (string name in _outer.Concat(names))
                if (context.Variables.Remove(name, out var value)) _saved[name] = value;
            context.LocalNames = names;
        }

        public void Dispose()
        {
            foreach (string name in _context.LocalNames) _context.Variables.Remove(name);
            foreach (var pair in _saved) _context.Variables[pair.Key] = pair.Value;
            _context.LocalNames = _outer;
        }
    }
}
