using System.Globalization;
using System.Text;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

internal static class ProjectWorkflowDataTools
{
    private const int MaxTextChars = 65_536;

    internal static string Format(string? template, FlowRunContext context)
    {
        if (string.IsNullOrEmpty(template)) return "";
        if (template.Length > MaxTextChars)
            throw new InvalidOperationException($"格式化模板超过 {MaxTextChars} 字符。");
        var output = new StringBuilder(template.Length);
        for (int index = 0; index < template.Length; index++)
        {
            if (output.Length >= MaxTextChars)
                throw new InvalidOperationException($"格式化文本超过 {MaxTextChars} 字符。");
            char character = template[index];
            if (character is not ('{' or '}'))
            {
                output.Append(character);
                continue;
            }
            if (index + 1 < template.Length && template[index + 1] == character)
            {
                output.Append(character);
                index++;
                continue;
            }
            if (character == '}') throw new InvalidOperationException("格式化文本中有未匹配的右花括号。");

            int end = template.IndexOf('}', index + 1);
            if (end < 0) throw new InvalidOperationException("格式化文本中有未匹配的左花括号。");

            string key = template[(index + 1)..end].Trim();
            string value = ProjectWorkflowBindings.Read(context, key);
            if (value.Length > MaxTextChars - output.Length)
                throw new InvalidOperationException($"格式化文本超过 {MaxTextChars} 字符。");
            output.Append(value);
            index = end;
        }
        return output.ToString();
    }

    internal static bool Evaluate(FlowNode node, FlowRunContext context)
    {
        string left = context.Inputs.TryGetValue("left", out var leftInput) ? leftInput : ProjectWorkflowBindings.Read(context, node.CompareSource?.Trim() ?? "");
        string right = context.Inputs.TryGetValue("right", out var rightInput) ? rightInput : Format(node.CompareValue, context);
        return node.Comparison switch
        {
            FlowComparison.Equal => string.Equals(left, right, StringComparison.OrdinalIgnoreCase),
            FlowComparison.NotEqual => !string.Equals(left, right, StringComparison.OrdinalIgnoreCase),
            FlowComparison.Contains => left.Contains(right, StringComparison.OrdinalIgnoreCase),
            FlowComparison.Greater => ReadNumber(left) > ReadNumber(right),
            FlowComparison.GreaterOrEqual => ReadNumber(left) >= ReadNumber(right),
            FlowComparison.Less => ReadNumber(left) < ReadNumber(right),
            FlowComparison.LessOrEqual => ReadNumber(left) <= ReadNumber(right),
            _ => throw new InvalidOperationException("请选择有效的条件比较方式。")
        };
    }

    private static decimal ReadNumber(string text)
    {
        if (decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal value)
            || decimal.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value))
            return value;
        throw new InvalidOperationException($"条件比较需要数值，收到「{ProjectWorkflowRunner.Preview(text)}」。");
    }
}
