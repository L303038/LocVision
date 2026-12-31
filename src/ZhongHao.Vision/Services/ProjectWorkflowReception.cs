using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

internal static class ProjectWorkflowReception
{
    internal sealed record Processed(string Text, IReadOnlyDictionary<string, string>? Fields = null);

    internal static Func<string, Processed> CreateProcessor(FlowNode node)
    {
        string argument = node.ReceiveArgument ?? "";
        string field = node.ReceiveField?.Trim() ?? "";
        string[] Extras(string prefix) => node.Outputs.Select(o => o.Source?.Trim() ?? "")
            .Where(key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && key.Length > prefix.Length)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        switch (node.ReceiveProcessing)
        {
            case FlowReceiveProcessing.Raw:
                return raw => new(raw);
            case FlowReceiveProcessing.Trim:
                return raw => new(raw.Trim());
            case FlowReceiveProcessing.Field:
                if (argument.Length is 0 or > 128)
                    throw new InvalidOperationException("请填写 1 至 128 个字符的分隔符。");
                if (!int.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out int number) || number is < 1 or > 4096)
                    throw new InvalidOperationException("字段序号从 1 开始，最大为 4096。");
                string separator = argument switch { @"\t" => "\t", @"\r" => "\r", @"\n" => "\n", _ => argument };
                var positions = Extras("field").Where(key => char.IsAsciiDigit(key[5])).ToDictionary(key => key,
                    key => int.TryParse(key[5..], NumberStyles.None, CultureInfo.InvariantCulture, out int position)
                        && position is >= 1 and <= 4096 ? position : throw new InvalidOperationException($"无效的接收字段「{key}」。"));
                int last = positions.Values.Append(number).Max();
                return raw =>
                {
                    var parts = raw.Split(separator, last + 1, StringSplitOptions.None);
                    if (last > parts.Length) throw new InvalidOperationException($"收到 {parts.Length} 个字段，无法读取第 {last} 个。");
                    return new(parts[number - 1].Trim(), positions.ToDictionary(p => p.Key, p => parts[p.Value - 1].Trim()));
                };
            case FlowReceiveProcessing.Regex:
                var (expression, group) = ProjectWorkflowValueTools.ParseRegex(argument, field.Length == 0 ? "0" : field);
                var groups = Extras("regex.").ToDictionary(key => key, key => expression.GroupNumberFromName(key[6..]));
                foreach (var pair in groups)
                    if (pair.Value < 0) throw new InvalidOperationException($"没有名为「{pair.Key[6..]}」的捕获组。");
                return raw =>
                {
                    try
                    {
                        var match = expression.Match(raw);
                        var capture = match.Groups[group];
                        if (!capture.Success) throw new InvalidOperationException("报文中没有匹配到指定捕获组。");
                        return new(capture.Value, groups.ToDictionary(p => p.Key, p => match.Groups[p.Value].Success
                            ? match.Groups[p.Value].Value : throw new InvalidOperationException($"报文中没有匹配到捕获组「{p.Key[6..]}」。")));
                    }
                    catch (RegexMatchTimeoutException ex)
                    {
                        throw new InvalidOperationException("报文正则提取超时，请简化表达式。", ex);
                    }
                };
            case FlowReceiveProcessing.Json:
                var path = ProjectWorkflowValueTools.ParseJsonPointer(argument);
                var keys = Extras("json.");
                return raw =>
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(raw);
                        var item = doc.RootElement;
                        foreach (var part in path)
                        {
                            if (!ProjectWorkflowValueTools.TryGetChild(item, part, out var child))
                                throw new InvalidOperationException($"报文中不存在 JSON 字段「{argument}」。");
                            item = child;
                        }
                        return new(JsonText(item), keys.ToDictionary(key => key, key =>
                            ProjectWorkflowValueTools.TryGetChild(doc.RootElement, key[5..], out var child)
                                ? JsonText(child) : throw new InvalidOperationException($"报文中不存在 JSON 字段「{key[5..]}」。")));
                    }
                    catch (JsonException ex) { throw new InvalidOperationException("收到的报文不是有效的 JSON。", ex); }
                };
            default:
                throw new InvalidOperationException("请重新选择接收处理方式。");
        }

        static string JsonText(JsonElement item) => item.ValueKind == JsonValueKind.String ? item.GetString() ?? "" : item.GetRawText();
    }

    // Preview only information present in the supplied sample. A socket's address, framing and
    // execution metadata are unavailable here. No live recipe/session values are touched.
    internal static string Preview(FlowNode node, string raw, IReadOnlyList<FlowGlobalVariable> globals)
    {
        var result = CreateProcessor(node)(raw);
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["text"] = result.Text, ["processed"] = result.Text, ["rx.text"] = result.Text,
            ["rawText"] = raw, ["rx.raw"] = raw
        };
        if (node.TcpMatch != FlowTcpMatch.Regex) fields["value"] = result.Text;
        if (result.Fields is not null)
            foreach (var pair in result.Fields) fields[pair.Key] = pair.Value;

        bool mainBound = false;
        var lines = new List<string>();
        foreach (var output in node.Outputs)
        {
            string source = output.Source.Trim();
            string name = output.Variable.Trim();
            if (!fields.TryGetValue(source, out var value))
            {
                lines.Add($"{name} = （运行时获取 {source}）");
                continue;
            }
            var variable = globals.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
            if (variable is not null) value = FlowVariableValues.Normalize(variable.Name, variable.Type, value);
            if (source.ToLowerInvariant() is "text" or "rx.text" or "processed") mainBound = true;
            lines.Add($"{name} = {Show(value)}");
        }
        if (!mainBound) lines.Insert(0, Show(result.Text));
        return string.Join(Environment.NewLine, lines);

        static string Show(string value) => value.Length == 0 ? "（空文本）" : value;
    }

    internal static void Publish(FlowRunContext context, ProjectWorkflowTcpTools.Received message, Processed? result = null)
    {
        string processed = result?.Text ?? message.Payload;
        context.ReceivedPeerId = message.PeerId;
        context.ReceivedAt = message.ArrivalTick;
        context.ReceivedEndpoint = message.Endpoint;
        context.ReceivedRaw = message.Payload;
        context.Text = context.ReceivedText = processed;
        context.Values.Clear();
        context.Values["error"] = "";
        foreach (var capture in message.Captures) context.Values[capture.Key] = capture.Value;
        if (result?.Fields is { } fields)
            foreach (var pair in fields) context.Values[pair.Key] = pair.Value;
        context.Values["rawText"] = message.Payload;
        context.Values["processed"] = processed;
        context.Values.TryAdd("value", processed); // An explicit capture or field named value takes precedence over the processed text.
        context.Values["endpoint"] = message.Endpoint;
        if (IPEndPoint.TryParse(message.Endpoint, out var endpoint))
        {
            context.Values["peerIp"] = endpoint.Address.ToString();
            context.Values["peerPort"] = endpoint.Port.ToString(CultureInfo.InvariantCulture);
        }
        context.Values["bytes"] = message.ByteCount.ToString(CultureInfo.InvariantCulture);
    }
}
