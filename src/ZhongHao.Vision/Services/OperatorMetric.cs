using System.Globalization;

namespace ZhongHao.Vision.Services;

internal static class OperatorMetric
{
    private static readonly Dictionary<string, (string Name, string Unit)> Known = new()
    {
        ["lengthMm"] = ("长度", "mm"), ["innerMm"] = ("内径", "mm"), ["outerMm"] = ("外径", "mm"),
        ["distanceMm"] = ("距离","mm"), ["diameterMm"] = ("直径","mm"), ["radiusMm"] = ("半径","mm"),
        ["widthMm"] = ("宽度","mm"), ["heightMm"] = ("高度","mm"), ["areaMm2"] = ("面积","mm²"),
        ["perimeterMm"]=("周长","mm"), ["totalAreaMm2"]=("总面积","mm²"), ["maxAreaMm2"]=("最大面积","mm²"),
        ["angleA"] = ("A 端角度", "°"), ["angleB"] = ("B 端角度", "°"), ["grindDeg"] = ("磨面覆盖", "°"),
        ["widthMinMm"] = ("倒角最小值", "mm"), ["widthMedianMm"] = ("倒角中位数", "mm"), ["widthMaxMm"] = ("倒角最大值", "mm"),
        ["coverage"] = ("覆盖率", "%"), ["count"] = ("候选数", ""), ["edgeContrast"] = ("边缘对比度", ""),
        ["score"] = ("匹配分数", ""), ["area"] = ("面积", "px²"), ["defects"] = ("缺陷数", ""),
        ["decodedText"] = ("读码", ""), ["deviceFrame"] = ("设备帧号", ""), ["elapsedMs"] = ("节点用时", "ms")
    };

    internal static string Caption(string key)
    {
        if (Known.TryGetValue(key, out var metric)) return $"{metric.Name} {metric.Unit}".Trim();
        if (CalibratedMeasurements.Title(key) is { } title) return title;
        return key switch
        {
            "result" => "判定", "valid" => "结果有效", "value" => "输出值", "code" => "结果代码", "text" => "文本",
            "batchId" => "批次号", "partId" => "工件号", "cameraId" => "相机编号", "station" => "工位",
            "frameId" => "采图号", "imagePath" => "留档路径", "source" => "图像来源", "slot" => "格位",
            "action" => "动作", "reply" => "应答", "snapshot" => "逐站快照", "boxes" => "候选框 xywh",
            "cameraName" => "相机", "node" => "节点", "codes" => "工位代码", "ng" => "不良工位",
            "rawCount" => "原始候选数", "saturation" => "饱和占比 %", "visible" => "可见度 %",
            "trigger" => "触发号", "evidence" => "判定依据", "summary" => "汇总", "detail" => "说明",
            "stationResult" => "工位判定", "missing" => "缺站", "invalid" => "未检工位", "ngStations" => "不良工位",
            "checkResult" => "公差判定", "minimum" => "下限", "maximum" => "上限", "distance" => "距离",
            "row" => "行坐标", "column" => "列坐标", "branch" => "分支", "angle" => "角度",
            "calibratedLimits" => "启用尺寸判定", "innerPx" => "内径 px", "outerPx" => "外径 px",
            "grindDeg" => "磨面覆盖 °", "lengthPx" => "长度 px", "durationMs" => "整件用时 ms",
            "found" => "已找到", "seen" => "已登记站数", "stationCount" => "工位总数", "eventTime" => "发生时间",
            _ => DashboardFaults.Map.GetValueOrDefault(key, key)
        };
    }

    internal static Dictionary<string,string> Options(DashboardSession.Station? latest, string saved)
    {
        var list = new Dictionary<string,string> { [""] = "自动选择", ["-"] = "不显示" };
        // Prioritize fields that actually produced a reading on this camera, but
        // allow preconfiguration for a later part or a branch that hasn't run yet.
        if (latest != null)
        {
            foreach (var key in Known.Keys)
                if (Text(latest, key).Length > 0) list[key] = Caption(key);
            foreach (var key in latest.Fields.Keys.Where(IsCustom))
                if (Text(latest, key).Length > 0) list[key] = Label(key);
        }
        string pending = latest == null ? "" : "  ·  暂无值";
        foreach (var key in Known.Keys) list.TryAdd(key, Caption(key) + pending);
        if (latest != null)
            foreach (var key in latest.Fields.Keys.Where(IsCustom)) list.TryAdd(key, Label(key) + pending);
        if (saved.Length > 0) list.TryAdd(saved, Label(saved));
        return list;
    }

    private static bool IsCustom(string key) => key.StartsWith("trace.", StringComparison.Ordinal)
        || key.StartsWith("变量 · ", StringComparison.Ordinal);
    private static string Label(string key) => key.StartsWith("trace.", StringComparison.Ordinal) ? key[6..] : key;

    internal static string Text(DashboardSession.Station? station, string field)
    {
        if (field == "-" || station == null || station.Result == "未检") return "";
        bool valid = station.Get("valid") != "false";
        string Read(string name)
        {
            if (!valid && !IsCustom(name)) return "";
            var value = station.Get(name);
            if (value == "") return "";
            var (title, unit) = Known.GetValueOrDefault(name, (Label(name), ""));
            foreach (string suffix in new[] { "mm", "px", "°", "%" })
                if (unit == "" && title.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    title = title[..^suffix.Length].TrimEnd(' ', '/', '_');
                    unit = suffix;
                }
            if (name != "deviceFrame" && name != "decodedText" && !name.StartsWith("变量 · ", StringComparison.Ordinal)
                && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double n) && double.IsFinite(n)
                && (Known.ContainsKey(name) || unit.Length > 0 || title.Contains("分数")))
                value = n.ToString("0.####", CultureInfo.InvariantCulture);
            return $"{title}  {value.ReplaceLineEndings(" ")} {unit}".Trim();
        }
        if (field.Length > 0) return Read(field);
        foreach (var name in new[] { "lengthMm", "innerMm", "outerMm", "grindDeg", "decodedText", "distanceMm", "diameterMm", "widthMm", "heightMm", "perimeterMm", "totalAreaMm2", "areaMm2" })
            if (valid && station.Get(name).Length > 0) return Read(name);
        foreach (var key in station.Fields.Keys.Where(k => k.StartsWith("trace.", StringComparison.Ordinal)))
            if ((key.EndsWith("px", StringComparison.OrdinalIgnoreCase) || key.EndsWith("mm", StringComparison.OrdinalIgnoreCase) ||
                key.Contains("分数") || key.Contains("得分") || key.Contains("距离")) && station.Get(key) != "") return Read(key);
        if (station.Get("count") != "") return Read("count");
        return "";
    }
}
