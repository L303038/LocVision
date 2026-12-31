using LocVision.Imaging;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

public sealed partial class WorkflowInspectionEngine
{
    private static VisionObject SegmentColorRange(VisionToolConfig tool, VisionObject roi, VisionObject input)
    {
        VisionOps.CountChannels(input, out VisionValues channels);
        using var channelCount = channels;
        if (channels.I != 3)
            throw new InvalidOperationException("色差工具需要 RGB 彩色图，请导入彩色图或改用灰度缺陷工具。");

        double hueMin = ReadColorLimit("HueMin", 0, 360);
        double hueMax = ReadColorLimit("HueMax", 360, 360);
        double saturationMin = ReadColorLimit("SaturationMin", 0, 100);
        double saturationMax = ReadColorLimit("SaturationMax", 100, 100);
        double valueMin = ReadColorLimit("ValueMin", 0, 100);
        double valueMax = ReadColorLimit("ValueMax", 100, 100);
        if (saturationMin > saturationMax || valueMin > valueMax)
            throw new ArgumentException("饱和度和亮度的下限不能大于上限。");
        string rule = tool.GetString("ColorRule", "Outside");
        if (rule is not ("Inside" or "Outside"))
            throw new ArgumentException("请选择标记范围内或范围外的像素。");

        VisionOps.GetImageType(input, out VisionValues type);
        using var imageType = type;
        int maximum = type.S switch
        {
            "byte" => 255,
            "uint2" => 65535,
            _ => throw new InvalidOperationException("色差工具支持 8 位或 16 位无符号 RGB 彩色图。")
        };
        VisionOps.ReduceDomain(input, roi, out VisionObject reduced);
        using var source = reduced;
        VisionOps.Decompose3(source, out VisionObject red, out VisionObject green, out VisionObject blue);
        using var r = red;
        using var g = green;
        using var b = blue;
        VisionOps.TransFromRgb(r, g, b, out VisionObject hue, out VisionObject saturation, out VisionObject value, "hsv");
        using var h = hue;
        using var s = saturation;
        using var v = value;
        using var allowedHue = ThresholdHue(h, hueMin, hueMax, maximum);
        VisionOps.Threshold(s, out VisionObject saturationRegion, Scale(saturationMin, 100), Scale(saturationMax, 100));
        using var allowedSaturation = saturationRegion;
        VisionOps.Threshold(v, out VisionObject valueRegion, Scale(valueMin, 100), Scale(valueMax, 100));
        using var allowedValue = valueRegion;
        VisionOps.Intersection(allowedHue, allowedSaturation, out VisionObject overlap);
        using var matchingHueAndSaturation = overlap;
        VisionOps.Intersection(matchingHueAndSaturation, allowedValue, out VisionObject allowed);
        if (rule == "Inside") return allowed;
        using (allowed)
        {
            VisionOps.Difference(roi, allowed, out VisionObject outside);
            return outside;
        }

        int Scale(double inputValue, double cap) => (int)Math.Round(inputValue / cap * maximum);
        double ReadColorLimit(string key, double fallback, double cap)
        {
            double limit = tool.GetDouble(key, fallback);
            if (!double.IsFinite(limit) || limit < 0 || limit > cap)
                throw new ArgumentException($"色相需在 0～360°，饱和度与亮度需在 0～100%。");
            return limit;
        }
    }

    private static VisionObject ThresholdHue(VisionObject hue, double min, double max, int maximum)
    {
        int start = (int)Math.Round(min / 360 * maximum), end = (int)Math.Round(max / 360 * maximum);
        if (min <= max)
        {
            VisionOps.Threshold(hue, out VisionObject single, start, end);
            return single;
        }
        VisionOps.Threshold(hue, out VisionObject high, start, maximum);
        using var highHue = high;
        VisionOps.Threshold(hue, out VisionObject low, 0, end);
        using var lowHue = low;
        VisionOps.Union2(highHue, lowHue, out VisionObject wrapped);
        return wrapped;
    }
}
