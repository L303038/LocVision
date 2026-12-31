using System.Globalization;

namespace ZhongHao.Vision.Models;

internal static class ToolParameterValidation
{
    private static readonly (string Low, string High)[] Ranges =
    [
        ("MinGray","MaxGray"), ("SubjectMinGray","SubjectMaxGray"), ("MinArea","MaxArea"),
        ("MinTotalArea","MaxTotalArea"), ("MinMean","MaxMean"), ("MinRadius","MaxRadius"),
        ("MinDistance","MaxDistance"), ("MinTextureDeviation","MaxTextureDeviation"),
        ("StripMinWidth","StripMaxWidth"), ("SaturationMin","SaturationMax"), ("ValueMin","ValueMax")
        // Hue can cross 360° through red. Its endpoints are intentionally unordered.
    ];

    internal static (string Key, string Message)? Check(VisionToolConfig tool, IReadOnlyList<ToolParameterItem> items)
    {
        if (string.IsNullOrWhiteSpace(tool.Name)) return ("Name", "请填写工具名称。");
        if (VisionToolCatalog.UsesRoi(tool.Type) && !ValidGeometry(tool.Roi)) return ("Roi", "ROI 的坐标和角度必须为有限数值。");
        if (VisionToolCatalog.UsesRoi(tool.Type) && tool.Roi.Enabled && (tool.Roi.Height <= 0 || tool.Roi.Width <= 0))
            return ("Roi", "ROI 的宽度和高度必须大于 0，请重新框选或调整起止坐标。");
        if (!tool.Roi.Enabled && (tool.Type is "EdgePointCaliper" or "CircleCaliper" || tool.Type=="FindLine"))
            return ("Roi","请先在图像上绘制卡尺。");
        if (tool.Family is "StraightEdgeDefect" or "StripDefect")
        {
            if (!tool.Roi.Enabled) return ("Roi", "直边和条带检测需要启用 ROI，请沿工件边缘画一个长框。");
            if (Math.Max(tool.Roi.Height, tool.Roi.Width) < 7 || Math.Min(tool.Roi.Height, tool.Roi.Width) < 3)
                return ("Roi", "请放大检测框，长边至少 7 像素、短边至少 3 像素。");
        }
        var numbers = new Dictionary<string, double>();
        foreach (var field in items)
        {
            var def = field.Definition;
            string key = def.Key;
            if (!double.TryParse(def.DefaultValue, NumberStyles.Float, CultureInfo.InvariantCulture, out _)) continue;
            if (!double.TryParse(field.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                || !double.IsFinite(number)) return (key, $"「{def.Label}」请填写有限数值，小数点用英文句点。");
            numbers[key] = number;
            bool integer = key is "ExpectedCount" or "MaxAllowedDefects" or "OcrThreshold" or "BoxMargin" or "Profiles"
                or "ExcludeBorderPx" or "MinBoxWidth" or "MaxBoxWidth" or "MinBoxHeight" or "MaxBoxHeight" or "GoodShift" or "GoodDelta"
                or "MinEdgePoints" or "LocalWindow" or "LocalWindowHeight" or "TextureWindow" or "EdgeMinRun" or "StripMinRun"
                || key == "EdgeTolerance" && tool.Type == "ReferenceDefect";
            if (integer && !int.TryParse(field.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                return (key, $"「{def.Label}」需要填写整数。");
            if (number < 0 && key is not ("ExpectedAngle" or "DefectRedWeight" or "DefectGreenWeight" or "DefectBlueWeight"))
                return (key, $"「{def.Label}」不能为负数。");
            double max = key switch
            {
                "MinGray" or "MaxGray" or "MinMean" or "MaxMean" or "SubjectMinGray" or "SubjectMaxGray"
                    or "OcrThreshold" or "ScanThreshold" => 255,
                "MinCircularity" or "OcrMinConfidence" => 1,
                "HueMin" or "HueMax" => 360,
                "SaturationMin" or "SaturationMax" or "ValueMin" or "ValueMax" => 100,
                "BoxMargin" => 64,
                "ExcludeBorderPx" or "Threshold" or "GoodDelta" => 255,
                "GoodAngle" => 10,
                "GoodShift" => 24,
                "DetailRadius" => 8,
                "EdgeTolerance" when tool.Type == "ReferenceDefect" => 16,
                _ => double.MaxValue
            };
            if (number > max) return (key, $"「{def.Label}」的范围是 0～{max}。");
            if (key is "Threshold" or "GoodDelta" && number < 1) return (key, "最小灰度差应为 1～255。");
            if (key is "TextureWindow" or "LocalWindow" or "LocalWindowHeight"
                && !(key == "LocalWindowHeight" && number == 0) && (number is < 3 or > 255 || number % 2 == 0))
                return (key, $"「{def.Label}」应为 3～255 的奇数。" + (key == "LocalWindowHeight" ? "填 0 则跟随窗口宽度。" : ""));
            if (key=="MinEdgePoints" && tool.Type=="EdgePointCaliper" && number<1) return (key,"找点至少需要 1 个有效点。");
            if (key=="MinEdgePoints" && tool.Type!="EdgePointCaliper" && number < 2) return (key, "一条直线至少需要 2 个边缘点。");
            int least=tool.Type=="EdgePointCaliper" ? 1 : 3;
            if (key=="Profiles" && (number<least || number>128)) return (key,$"卡尺数量应为 {least}～128 的整数。");
            if (key=="MinEdgePoints" && tool.Type=="CircleCaliper" && number<3) return (key,"圆至少需要 3 个边缘点。");
            if (key=="Sweep" && number is <15 or >360) return (key,"圆弧角度应为 15～360°。");
            if (key=="SampleWidth" && number is <1 or >256) return (key,"采样宽度应为 1～256 px。");
            if (key=="SearchRange" && (number is <4 or >1024 || number>=Math.Min(tool.Roi.Width,tool.Roi.Height)/2))
                return (key,"搜索半宽应为 4～1024 px 且小于半径。");
            if (key is "EdgeMinRun" or "StripMinRun")
            {
                double samples = Math.Floor(Math.Max(tool.Roi.Height, tool.Roi.Width)) + 1;
                if (number < 1 || number > samples) return (key, $"「{def.Label}」应为 1～{samples} 像素，请调整长度或放大检测框。");
            }
            if (key == "StripMinWidth" && (number < 1 || number >= Math.Floor(Math.Min(tool.Roi.Height, tool.Roi.Width))))
                return (key, "条带宽度下限至少为 1 像素，ROI 短边应更宽，留出两侧背景。");
            if (key == "LocalContrast" && number is < 1 or > 255) return (key, "最小局部灰度差应为 1～255。");
        }
        if(numbers.TryGetValue("MinEdgePoints",out var points) && numbers.TryGetValue("Profiles",out var profiles) && points>profiles)
            return ("MinEdgePoints","最少有效点数不能大于卡尺数量。");
        foreach (var (low, high) in Ranges)
        {
            if (!numbers.TryGetValue(low, out var min) || !numbers.TryGetValue(high, out var max) || min <= max) continue;
            string Label(string key) => items.First(i => i.Definition.Key == key).Definition.Label;
            return (low, $"「{Label(low)}」不能大于「{Label(high)}」。");
        }
        foreach (var (low, high, label) in new[] { ("MinBoxWidth", "MaxBoxWidth", "宽度"), ("MinBoxHeight", "MaxBoxHeight", "高度") })
            if (numbers.GetValueOrDefault(high) > 0 && numbers.GetValueOrDefault(low) > numbers[high])
                return (low, $"缺陷{label}下限不能大于上限。上限填 0 表示不限制。");
        return null;
    }

    internal static bool ValidGeometry(RoiSettings roi) =>
        double.IsFinite(roi.Row1) && double.IsFinite(roi.Row2) && double.IsFinite(roi.Column1)
        && double.IsFinite(roi.Column2) && double.IsFinite(roi.Angle)
        && double.IsFinite(roi.Width) && double.IsFinite(roi.Height)
        && double.IsFinite(roi.CenterColumn) && double.IsFinite(roi.CenterRow);
}
