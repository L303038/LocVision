using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

internal static class ProjectWorkflowValueTools
{
    private const int MaxDataChars = 65_536;
    private const int MaxPatternChars = 2_048;

    internal static IReadOnlyList<FlowToolDefinition> Definitions { get; } =
    [
        new(FlowNodeKind.CircleOffset, "两圆圆心距", "测量圆心偏移量。可选择两个上游圆，或分别填写两组圆心坐标。", "圆形测量", "⊚",
            [MeasurementTools.CircleParam("circleA","圆 A（可选）"),MeasurementTools.CircleParam("circleB","圆 B（可选）"),
             new("x1", "第一个圆心 X", ""), new("y1", "第一个圆心 Y", ""),
             new("x2", "第二个圆心 X", ""), new("y2", "第二个圆心 Y", ""),
             new("scale", "自定义倍率", "1", "标定后自动显示毫米并输出 distanceMm。自定义倍率只影响 value 与 distance。")],
            "eccentricityPx、deltaX、deltaY、distance、pixelDistance、value"),
        new(FlowNodeKind.SortMapping, "分选码映射", "将判定转换为自定义的分选码。只生成数据，发送时另接通信节点。", "工件追踪", "⇢",
            [new("status", "待映射结果", "{result}"), new("okCode", "OK 分选码", "OK"),
             new("ngCode", "NG 分选码", "NG"), new("invalidCode", "未检分选码", "未检")], "status、value"),
        new(FlowNodeKind.NumberCalculate, "数值运算", "计算测量差值、补偿量、比例和最值。", "计算与判定", "±",
            [new("left", "数值 A", "0"), new("operation", "运算", "加法", Options: ["加法", "减法", "乘法", "除法", "余数", "较小值", "较大值"]),
                new("right", "数值 B", "1")], "value 数值结果"),
        new(FlowNodeKind.LimitCheck, "上下限判定", "判断尺寸、灰度、面积或偏移量是否在允许范围内。", "计算与判定", "≤",
            [new("value", "测量值", "0"), new("minimum", "下限", "0"), new("maximum", "上限", "100"),
                new("bounds", "边界规则", "包含两端", Options: ["包含两端", "排除两端", "包含下限", "包含上限"])],
            "value 测量值，minimum 下限，maximum 上限，passed 是否在范围内，checkResult 为 OK 或 NG", HasBooleanBranches: true),
        new(FlowNodeKind.PointDistance, "两点距离", "测量两个定位点之间的直线距离，可将像素换算为毫米。", "测量与坐标", "↔",
            [MeasurementTools.PointParam("pointA","点 A（可选）"),MeasurementTools.PointParam("pointB","点 B（可选）"),
             new("x1", "点 1 X", "0"), new("y1", "点 1 Y", "0"), new("x2", "点 2 X", "0"), new("y2", "点 2 Y", "0"),
                new("scale", "自定义倍率", "1", "标定后自动显示毫米并输出 distanceMm。自定义倍率只影响 value 与 distance。")],
            "distance 距离，deltaX 和 deltaY 两轴差值，pixelDistance 换算前距离，value 同 distance"),
        new(FlowNodeKind.AffineCoordinates, "仿射坐标转换", "用已知的二维标定系数将定位点转成工装或设备坐标。", "测量与坐标", "↗",
            [new("x", "输入 X", "0"), new("y", "输入 Y", "0"),
                new("m11", "X′ 的 X 系数", "1"), new("m12", "X′ 的 Y 系数", "0"), new("tx", "X′ 的偏移", "0"),
                new("m21", "Y′ 的 X 系数", "0"), new("m22", "Y′ 的 Y 系数", "1"), new("ty", "Y′ 的偏移", "0")],
            "x 和 y 转换后的坐标，value 逗号分隔的 X,Y"),
        new(FlowNodeKind.RegexExtract, "正则提取", "从扫码结果、工件编号或设备报文中提取指定片段。", "数据与通信", "Rx",
            [new("source", "待解析文本", "", "留空时读取当前流程文本。可填 {变量名}。", Multiline: true),
                new("pattern", "正则表达式", "[0-9]+", "例如 SN=(?<serial>[A-Z0-9]+)。"),
                new("group", "捕获组", "0", "0 取整个匹配，也可填写捕获组序号或名称。")],
            "value 提取内容，matched 是否提取，error 失败原因", HasBooleanBranches: true),
        new(FlowNodeKind.JsonExtract, "JSON 取字段", "从 PLC 网关、MES 或脚本返回的 JSON 中读取对象字段和数组元素。", "数据与通信", "{}",
            [new("source", "JSON 文本", "", "留空时读取当前流程文本。动态报文可绑定 source 输入。", Multiline: true),
                new("pointer", "字段路径", "/value", "例如 /items/0/id。键名中的 ~ 写成 ~0，/ 写成 ~1。留空读取整个 JSON。")],
            "value 字段值，found 是否存在，type JSON 值类型，error 失败原因", HasBooleanBranches: true),
        new(FlowNodeKind.ResultCombine, "综合判定", "汇总多工位结果，更新本流程判定并按 OK、NG、未检分流。", "计算与判定", "Σ",
            [new("statuses", "参与判定的结果", "{result}", "填写 OK、NG、未检。多个结果用逗号、分号或竖线分隔，可引用 {变量名}。", Multiline: true),
                new("rule", "汇总规则", "全部 OK", Options: ["全部 OK", "任一 OK"])],
            "result 综合结果，okCount、ngCount、undetectedCount 各结果数量，count 总数")
    ];

    internal static FlowStepResult Execute(FlowNode node, FlowRunContext context) => SplitFlowTools.Family(node.Kind) switch
    {
        FlowNodeKind.SortMapping => SortMapping(node, context),
        FlowNodeKind.NumberCalculate => Calculate(node, context),
        FlowNodeKind.LimitCheck => CheckLimit(node, context),
        FlowNodeKind.PointDistance or FlowNodeKind.CircleOffset => MeasureDistance(node, context),
        FlowNodeKind.AffineCoordinates => TransformCoordinates(node, context),
        FlowNodeKind.RegexExtract => ExtractRegex(node, context),
        FlowNodeKind.JsonExtract => ExtractJson(node, context),
        FlowNodeKind.ResultCombine => CombineResults(node, context),
        _ => throw new InvalidOperationException("无法执行此数据工具。")
    };

    private static FlowStepResult SortMapping(FlowNode node, FlowRunContext context)
    {
        var status = Read(node, context, "status").Trim().ToUpperInvariant();
        if (status is not ("OK" or "NG")) status = "未检";
        string value = Read(node, context, status switch { "OK" => "okCode", "NG" => "ngCode", _ => "invalidCode" });
        if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("请设置对应的分选码。");
        context.Values["status"] = status;
        context.Text = context.Values["value"] = value;
        return new(Detail: $"{status} → {ProjectWorkflowRunner.Preview(value)}");
    }

    internal static string? ValidateLimitSettings(FlowNode node)
    {
        var definition = ProjectFlowToolCatalog.Find(FlowNodeKind.LimitCheck)!;
        double? minimum = null, maximum = null;
        foreach (var parameter in definition.Parameters)
        {
            var input = node.Inputs.FirstOrDefault(item => string.Equals(item.Name?.Trim(), parameter.Key, StringComparison.OrdinalIgnoreCase));
            if (input?.Source == FlowInputSource.Variable) continue;

            string text = input is null ? ProjectFlowToolCatalog.Configured(node, parameter) : input.Value ?? "";
            if (text.Contains('{')) continue;
            if (parameter.Options is { } options)
            {
                if (!options.Contains(text, StringComparer.Ordinal)) return $"请选择有效的{parameter.Label}。";
                continue;
            }

            if (!TryReadNumber(text, out double value)) return InvalidNumberMessage(parameter.Label);
            if (parameter.Key == "minimum") minimum = value;
            if (parameter.Key == "maximum") maximum = value;
        }
        return minimum > maximum ? "下限不能大于上限。" : null;
    }

    private static FlowStepResult Calculate(FlowNode node, FlowRunContext context)
    {
        double left = Number(node, context, "left", "数值 A");
        double right = Number(node, context, "right", "数值 B");
        string operation = Read(node, context, "operation");
        if (right == 0 && operation is "除法" or "余数")
            throw new InvalidOperationException("除数不能为零。");

        double result = operation switch
        {
            "加法" => left + right,
            "减法" => left - right,
            "乘法" => left * right,
            "除法" => left / right,
            "余数" => left % right,
            "较小值" => Math.Min(left, right),
            "较大值" => Math.Max(left, right),
            _ => throw new InvalidOperationException("请选择有效的数值运算。")
        };
        context.Text = context.Values["value"] = NumericText(result);
        return new(Detail: $"{operation}结果 {context.Text}");
    }

    private static FlowStepResult CheckLimit(FlowNode node, FlowRunContext context)
    {
        double value = Number(node, context, "value", "测量值");
        double minimum = Number(node, context, "minimum", "下限");
        double maximum = Number(node, context, "maximum", "上限");
        if (minimum > maximum) throw new InvalidOperationException("下限不能大于上限。");

        bool passed = Read(node, context, "bounds") switch
        {
            "包含两端" => minimum <= value && value <= maximum,
            "排除两端" => minimum < value && value < maximum,
            "包含下限" => minimum <= value && value < maximum,
            "包含上限" => minimum < value && value <= maximum,
            _ => throw new InvalidOperationException("请选择有效的边界规则。")
        };
        context.Values["value"] = NumericText(value);
        context.Values["minimum"] = NumericText(minimum);
        context.Values["maximum"] = NumericText(maximum);
        context.Values["passed"] = BoolText(passed);
        context.Values["checkResult"] = passed ? "OK" : "NG";
        return new(Branch: MatchPort(passed), Detail: $"{NumericText(value)}{(passed ? "在" : "超出")}设定范围");
    }

    private static FlowStepResult MeasureDistance(FlowNode node, FlowRunContext context)
    {
        bool circle = node.Kind == FlowNodeKind.CircleOffset;
        MeasurementGeometry.Point Center(string suffix,string i)
        {
            string text = Read(node,context,(circle ? "circle" : "point")+suffix);
            if (string.IsNullOrWhiteSpace(text)) return new(Number(node,context,"x"+i,"点 "+i+" X"),Number(node,context,"y"+i,"点 "+i+" Y"));
            return circle ? MeasurementGeometry.ReadCircle(text,"圆 "+suffix).Center : MeasurementGeometry.ReadPoint(text,"点 "+suffix);
        }
        var second = Center("B","2");
        var first = Center("A","1");
        var delta = second-first;
        double deltaX=delta.X, deltaY=delta.Y;
        double scale = Number(node, context, "scale", "单位比例");
        if (scale <= 0) throw new InvalidOperationException("单位比例必须大于零。");

        double distance = double.Hypot(deltaX, deltaY);
        string rawDistance = NumericText(distance);
        string scaledDistance = NumericText(distance * scale);
        context.Values["distance"] = scaledDistance;
        context.Values["pixelDistance"] = rawDistance;
        if (node.Kind == FlowNodeKind.CircleOffset) context.Values["eccentricityPx"] = rawDistance;
        context.Values["deltaX"] = NumericText(deltaX);
        context.Values["deltaY"] = NumericText(deltaY);
        context.Text = context.Values["value"] = scaledDistance;
        context.Results?.UseCurrentImage();
        if (context.DrawMeasurement!=null)
        {
            var diagram=new MeasurementDrawing();
            diagram.ShowSpan(first,second);
            context.DrawMeasurement(node,diagram);
        }
        return new(Detail: $"{(node.Kind == FlowNodeKind.CircleOffset ? "圆心偏移量" : "两点距离")} {scaledDistance}");
    }

    private static FlowStepResult TransformCoordinates(FlowNode node, FlowRunContext context)
    {
        double x = Number(node, context, "x", "输入 X");
        double y = Number(node, context, "y", "输入 Y");
        double first = Number(node, context, "m11", "X′ 的 X 系数") * x + Number(node, context, "m12", "X′ 的 Y 系数") * y
            + Number(node, context, "tx", "X′ 的偏移");
        double second = Number(node, context, "m21", "Y′ 的 X 系数") * x + Number(node, context, "m22", "Y′ 的 Y 系数") * y
            + Number(node, context, "ty", "Y′ 的偏移");
        string outputX = NumericText(first);
        string outputY = NumericText(second);
        context.Values["x"] = outputX;
        context.Values["y"] = outputY;
        context.Text = context.Values["value"] = $"{outputX},{outputY}";
        return new(Detail: $"转换坐标 X={outputX}，Y={outputY}");
    }

    private static FlowStepResult ExtractRegex(FlowNode node, FlowRunContext context)
    {
        string source = SourceText(node, context, expandVariables: true);
        string pattern = Read(node, context, "pattern", expandVariables: false);
        string groupName = Read(node, context, "group").Trim();
        var (regex, group) = ParseRegex(pattern, groupName);
        try
        {
            var capture = regex.Match(source).Groups[group];
            return FinishExtract(context, "matched", capture.Success, capture.Success ? capture.Value : "", "没有匹配到指定捕获组。");
        }
        catch (RegexMatchTimeoutException)
        {
            return FinishExtract(context, "matched", false, "", "正则提取超时，请缩小输入范围或简化表达式。");
        }
    }

    internal static (Regex Expression, int Group) ParseRegex(string pattern, string groupName)
    {
        if (pattern.Length is 0 or > MaxPatternChars)
            throw new InvalidOperationException($"正则表达式须为 1～{MaxPatternChars} 字符。");
        Regex regex;
        try { regex = new Regex(pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)); }
        catch (ArgumentException ex) { throw new InvalidOperationException("正则表达式无效。", ex); }
        int group = regex.GroupNumberFromName(groupName);
        if (group < 0) throw new InvalidOperationException($"正则表达式中没有捕获组「{groupName}」。");
        return (regex, group);
    }

    private static FlowStepResult ExtractJson(FlowNode node, FlowRunContext context)
    {
        string source = SourceText(node, context, expandVariables: false);
        string[] path = ParseJsonPointer(Read(node, context, "pointer", expandVariables: false));
        string type = "";
        try
        {
            using var document = JsonDocument.Parse(source);
            JsonElement value = document.RootElement;
            foreach (string token in path)
            {
                if (!TryGetChild(value, token, out JsonElement child))
                    return FinishJson(false, "", "JSON 中没有指定字段。");
                value = child;
            }
            type = value.ValueKind.ToString().ToLowerInvariant();
            return FinishJson(true, value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.GetRawText());
        }
        catch (JsonException) { return FinishJson(false, "", "待解析文本不是有效 JSON。"); }

        FlowStepResult FinishJson(bool found, string value, string error = "")
        {
            context.Values["type"] = type;
            return FinishExtract(context, "found", found, value, error);
        }
    }

    internal static string[] ParseJsonPointer(string path)
    {
        if (path.Length == 0) return [];
        if (path[0] != '/' || path.Length > 2_048)
            throw new InvalidOperationException("JSON 字段路径须以 / 开头，最长 2048 字符。");
        string[] tokens = path[1..].Split('/');
        for (int index = 0; index < tokens.Length; index++)
        {
            string token = tokens[index];
            for (int position = 0; position < token.Length; position++)
                if (token[position] == '~' && (++position >= token.Length || token[position] is not ('0' or '1')))
                    throw new InvalidOperationException("JSON 路径中的 ~ 须写成 ~0。键名中的 / 须写成 ~1。");
            tokens[index] = token.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
        }
        return tokens;
    }

    internal static bool TryGetChild(JsonElement parent, string token, out JsonElement child)
    {
        if (parent.ValueKind == JsonValueKind.Object) return parent.TryGetProperty(token, out child);
        if (parent.ValueKind == JsonValueKind.Array && token.Length > 0 && (token.Length == 1 || token[0] != '0')
            && int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out int index) && index < parent.GetArrayLength())
        {
            child = parent[index];
            return true;
        }
        child = default;
        return false;
    }

    private static FlowStepResult FinishExtract(FlowRunContext context, string flag, bool succeeded, string value, string error)
    {
        context.Values[flag] = BoolText(succeeded);
        context.Values["error"] = succeeded ? "" : error;
        context.Values["value"] = value;
        if (succeeded) context.Text = value;
        return new(Branch: MatchPort(succeeded), Detail: succeeded ? $"提取到 {ProjectWorkflowRunner.Preview(value)}" : error);
    }

    private static FlowStepResult CombineResults(FlowNode node, FlowRunContext context)
    {
        string statuses = Read(node, context, "statuses");
        if (statuses.Length > MaxDataChars) throw new InvalidOperationException("参与判定的结果过长。");
        string[] items = statuses.Split([',', ';', '|', '，', '；', '\n'], StringSplitOptions.TrimEntries);
        int ok = 0, ng = 0, undetected = 0;
        foreach (string status in items)
        {
            switch (status.ToUpperInvariant())
            {
                case "OK": ok++; break;
                case "NG": ng++; break;
                case "未检" or "UNDETECTED": undetected++; break;
                default: throw new InvalidOperationException($"无法识别结果「{ProjectWorkflowRunner.Preview(status)}」。请填写 OK、NG 或未检。");
            }
        }
        FlowJudgement judgement = Read(node, context, "rule") switch
        {
            "全部 OK" => ng > 0 ? FlowJudgement.Ng : undetected > 0 ? FlowJudgement.Undetected : FlowJudgement.Ok,
            "任一 OK" => ok > 0 ? FlowJudgement.Ok : undetected > 0 ? FlowJudgement.Undetected : FlowJudgement.Ng,
            _ => throw new InvalidOperationException("请选择有效的汇总规则。")
        };
        context.Values["okCount"] = ok.ToString(CultureInfo.InvariantCulture);
        context.Values["ngCount"] = ng.ToString(CultureInfo.InvariantCulture);
        context.Values["undetectedCount"] = undetected.ToString(CultureInfo.InvariantCulture);
        context.Values["count"] = items.Length.ToString(CultureInfo.InvariantCulture);
        string label = ProjectWorkflowRunner.JudgementLabel(judgement);
        return new(Judgement: judgement, Detail: $"{label} · OK {ok}／NG {ng}／未检 {undetected}", ReplacesResult: true);
    }

    private static string SourceText(FlowNode node, FlowRunContext context, bool expandVariables)
    {
        string source = Read(node, context, "source", expandVariables);
        if (source.Length == 0) source = context.Text;
        if (source.Length > MaxDataChars) throw new InvalidOperationException($"待解析文本超过 {MaxDataChars} 字符。");
        return source;
    }

    private static string Read(FlowNode node, FlowRunContext context, string key, bool expandVariables = true) =>
        ProjectFlowToolCatalog.Read(node, context, key, expandVariables);

    private static double Number(FlowNode node, FlowRunContext context, string key, string label)
    {
        string text = Read(node, context, key);
        if (TryReadNumber(text, out double value)) return value;
        throw new InvalidOperationException(InvalidNumberMessage(label));
    }

    private static bool TryReadNumber(string text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);

    private static string InvalidNumberMessage(string label) => $"「{label}」须填写有限数值，小数点用英文句点。";

    private static string NumericText(double value) => double.IsFinite(value)
        ? value.ToString("G", CultureInfo.InvariantCulture) : throw new InvalidOperationException("运算结果超过了有效数值范围。");

    private static FlowPort MatchPort(bool succeeded) => succeeded ? FlowPort.True : FlowPort.False;

    private static string BoolText(bool value) => value ? "true" : "false";
}
