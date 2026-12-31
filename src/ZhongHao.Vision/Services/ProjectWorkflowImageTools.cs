using System.Globalization;
using System.IO;
using LocVision.Imaging;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

internal static class ProjectWorkflowImageTools
{
    private const string ImageCategory = "图像处理";
    private const string CommonOutputs = "width、height、channels";

    internal static IReadOnlyList<FlowToolDefinition> Definitions { get; } =
    [
        new(FlowNodeKind.ImageChannel, "提取图像通道", "从彩色源图选取亮度或单个颜色通道。", ImageCategory, "RGB",
            [new("channel", "通道", "灰度", "选择灰度或红、绿、蓝通道。", ["灰度", "红色 R", "绿色 G", "蓝色 B"])],
            CommonOutputs),
        new(FlowNodeKind.ImageCrop, "矩形 ROI", "只在指定矩形区域内处理，保留原图尺寸和坐标。", ImageCategory, "▱",
            [new("top", "顶边行", "0", "从原图顶端起算，第一行为 0。"),
             new("left", "左边列", "0", "从原图左端起算，第一列为 0。"),
             new("width", "区域宽度", "0", "像素数。0 表示到图像右边缘。"),
             new("height", "区域高度", "0", "像素数。0 表示到图像下边缘。")],
            $"{CommonOutputs}、roiTop、roiLeft、roiWidth、roiHeight、roiArea"),
        new(FlowNodeKind.ImageFilter, "图像滤波", "对图像做均值、中值或高斯滤波。", ImageCategory, "≈",
            [new("mode", "滤波方式", "中值", "中值适合去除孤立亮点，均值和高斯适合平滑。", ["均值", "中值", "高斯"]),
             new("size", "滤波窗口", "3", "使用奇数窗口。均值和中值支持 1 至 31，高斯支持 1、3、5、7、9、11。")],
            CommonOutputs),
        new(FlowNodeKind.ImageThreshold, "阈值二值化", "把指定灰度区间转为二值图，输出前景面积和比例。", ImageCategory, "01",
            [new("minGray", "灰度下限", "128"), new("maxGray", "灰度上限", "255", "高位深图像可设置超过 255 的灰度值。"),
             new("polarity", "前景取值", "区间内", "前景为白色，背景为黑色。", ["区间内", "区间外"])],
            $"{CommonOutputs}、area、coverage（0～1）"),
        new(FlowNodeKind.ImageMorphology, "二值形态学", "对二值前景做开运算、闭运算、膨胀、腐蚀或填孔。", ImageCategory, "⊕",
            [new("mode", "操作", "开运算", "对白色前景操作，建议接在阈值二值化后。", ["开运算", "闭运算", "膨胀", "腐蚀", "填孔"]),
             new("radius", "圆形半径", "1.5", "单位为像素。填孔无需设置半径。")],
            $"{CommonOutputs}、area、coverage（0～1）"),
        new(FlowNodeKind.ImageStatistics, "灰度统计", "统计有效图像区域内的最小值、最大值、均值与标准差，可检查曝光和光照。", ImageCategory, "σ",
            [], $"{CommonOutputs}、area、minGray、maxGray、mean、deviation"),
        new(FlowNodeKind.SaveImage, "保存流程图像", "在流程指定位置留存当前图像，可接在 OK、NG 或未检分支后。", "生产与追溯", "▣",
            [WorkflowOutputPath.ImageDirectory, WorkflowOutputPath.ImageName,
             new("imageSource", "保存内容", "当前图像", "可在图像处理之后另存本次采集的原图。", Options: ["当前图像", "采集原图"]),
             new("pngMode", "PNG 无损压缩", "默认", "快速优先缩短存图时间，文件可能更大。仅对 PNG 生效。", Options: ["默认", "快速", "不压缩", "最小文件"])],
            $"{CommonOutputs}、path、bytes")
    ];

    internal static ImageToolResult Run(FlowNode node, FlowRunContext context, VisionObject image)
    {
        VisionOps.GetImageSize(image, out VisionValues width, out VisionValues height);
        using var imageWidth = width;
        using var imageHeight = height;
        VisionOps.CountChannels(image, out VisionValues channels);
        using var imageChannels = channels;
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["width"] = Number(imageWidth.I), ["height"] = Number(imageHeight.I), ["channels"] = Number(imageChannels.I)
        };

        string Read(string key) => ProjectFlowToolCatalog.Read(node, context, key);

        switch (SplitFlowTools.Family(node.Kind))
        {
            case FlowNodeKind.ImageChannel:
                string channel = Read("channel");
                int index = channel switch
                {
                    "灰度" => 0, "红色 R" => 1, "绿色 G" => 2, "蓝色 B" => 3,
                    _ => throw new ArgumentException("请选择有效的图像通道。")
                };
                if (index > 0 && imageChannels.I != 3)
                    throw new ArgumentException("红、绿、蓝通道需要三通道彩色图像。");
                values["channels"] = "1";
                if (index == 0)
                    return new($"已提取{channel}", values, MonoImage(image, imageChannels.I));
                VisionOps.AccessChannel(image, out VisionObject plane, index);
                return new($"已提取{channel}通道", values, plane);

            case FlowNodeKind.ImageCrop:
                int top = ReadInt(Read("top"), "顶边行", 0, imageHeight.I - 1);
                int left = ReadInt(Read("left"), "左边列", 0, imageWidth.I - 1);
                int roiWidth = ReadInt(Read("width"), "区域宽度", 0, imageWidth.I - left);
                int roiHeight = ReadInt(Read("height"), "区域高度", 0, imageHeight.I - top);
                return Crop(image, values, top, left, roiWidth == 0 ? imageWidth.I - left : roiWidth,
                    roiHeight == 0 ? imageHeight.I - top : roiHeight);

            case FlowNodeKind.ImageFilter:
                string filter = Read("mode");
                int size = ReadInt(Read("size"), "滤波窗口", 1, 31);
                return new($"{filter}滤波 · {size} × {size}", values, Filter(image, filter, size));

            case FlowNodeKind.ImageThreshold:
                double minimum = ReadDouble(Read("minGray"), "灰度下限");
                double maximum = ReadDouble(Read("maxGray"), "灰度上限");
                if (maximum < minimum) throw new ArgumentException("灰度下限不能大于上限。");
                bool invert = Read("polarity") switch
                {
                    "区间内" => false, "区间外" => true, _ => throw new ArgumentException("请选择有效的前景取值方式。")
                };
                return Threshold(image, imageChannels.I, imageWidth.I, imageHeight.I, values, minimum, maximum, invert);

            case FlowNodeKind.ImageMorphology:
                string mode = Read("mode");
                double radius = mode == "填孔" ? 0 : ReadDouble(Read("radius"), "圆形半径");
                if (mode != "填孔" && (radius < .5 || radius > 64))
                    throw new ArgumentException("圆形半径须为 0.5 至 64 像素。");
                return Morphology(image, imageChannels.I, imageWidth.I, imageHeight.I, values, mode, radius);

            case FlowNodeKind.ImageStatistics:
                return Statistics(image, imageChannels.I, values, node.Kind);

            case FlowNodeKind.SaveImage:
                string path = Save(image, Read("path"), Read("pngMode"), context.OutputRecipe, Read("directory"));
                values["path"] = path;
                values["bytes"] = new FileInfo(path).Length.ToString(CultureInfo.InvariantCulture);
                return new($"已保存 {Path.GetFileName(path)}", values);

            default:
                throw new ArgumentException("无法执行此图像处理节点。");
        }
    }

    private static VisionObject MonoImage(VisionObject image, int channels)
    {
        VisionObject mono;
        if (channels == 1) VisionOps.CopyObj(image, out mono, 1, 1);
        else if (channels == 3) VisionOps.Rgb1ToGray(image, out mono);
        else throw new ArgumentException("需要单通道灰度图像或三通道彩色图像。");
        return mono;
    }

    private static ImageToolResult Crop(VisionObject image, Dictionary<string, string> values, int top, int left, int width, int height)
    {
        VisionOps.GenRectangle1(out VisionObject rectangle, top, left, top + height - 1, left + width - 1);
        using var requested = rectangle;
        VisionOps.GetDomain(image, out VisionObject original);
        using var sourceDomain = original;
        VisionOps.Intersection(sourceDomain, requested, out VisionObject selected);
        using var domain = selected;
        double area = Area(domain);
        if (area == 0) throw new ArgumentException("所选矩形与图像的有效区域没有重叠。");
        VisionOps.SmallestRectangle1(domain, out VisionValues firstRow, out VisionValues firstColumn, out VisionValues lastRow, out VisionValues lastColumn);
        using var roiTop = firstRow;
        using var roiLeft = firstColumn;
        using var roiBottom = lastRow;
        using var roiRight = lastColumn;
        values["roiTop"] = Number(roiTop.I);
        values["roiLeft"] = Number(roiLeft.I);
        values["roiWidth"] = Number(roiRight.I - roiLeft.I + 1);
        values["roiHeight"] = Number(roiBottom.I - roiTop.I + 1);
        values["roiArea"] = Number(area);
        VisionOps.ReduceDomain(image, domain, out VisionObject reduced);
        return new($"有效区域 {area:G} px²", values, reduced);
    }

    private static VisionObject Filter(VisionObject image, string mode, int size)
    {
        if (mode is not ("均值" or "中值" or "高斯")) throw new ArgumentException("请选择有效的滤波方式。");
        if (size % 2 == 0 || (mode == "高斯" && size > 11))
            throw new ArgumentException("滤波窗口须为奇数，高斯滤波支持 1、3、5、7、9、11。");
        if (size == 1)
        {
            VisionOps.CopyObj(image, out VisionObject unchanged, 1, 1);
            return unchanged;
        }

        VisionOps.GetDomain(image, out VisionObject previous);
        using var domain = previous;
        VisionOps.FullDomain(image, out VisionObject full);
        using var fullImage = full;
        VisionObject filtered;
        switch (mode)
        {
            case "均值": VisionOps.MeanImage(fullImage, out filtered, size, size); break;
            case "中值": VisionOps.MedianImage(fullImage, out filtered, "circle", size / 2, "mirrored"); break;
            default: VisionOps.GaussFilter(fullImage, out filtered, size); break;
        }
        using var allPixels = filtered;
        VisionOps.ReduceDomain(allPixels, domain, out VisionObject constrained);
        return constrained;
    }

    private static ImageToolResult Threshold(VisionObject image, int channels, int width, int height,
        Dictionary<string, string> values, double minimum, double maximum, bool invert)
    {
        using var gray = MonoImage(image, channels);
        VisionOps.GetDomain(gray, out VisionObject sourceDomain);
        using var domain = sourceDomain;
        VisionOps.Threshold(gray, out VisionObject selected, minimum, maximum);
        using var range = selected;
        if (!invert) return BinaryResult(range, domain, width, height, values, "阈值二值化");
        VisionOps.Difference(domain, range, out VisionObject remaining);
        using var inverse = remaining;
        return BinaryResult(inverse, domain, width, height, values, "反向阈值二值化");
    }

    private static ImageToolResult Morphology(VisionObject image, int channels, int width, int height,
        Dictionary<string, string> values, string mode, double radius)
    {
        VisionOps.GetImageType(image, out VisionValues type);
        using var pixelType = type;
        if (channels != 1 || pixelType.S != "byte")
            throw new ArgumentException("二值形态学需要 8 位单通道图像。请先执行阈值二值化。");
        VisionOps.GetDomain(image, out VisionObject sourceDomain);
        using var domain = sourceDomain;
        VisionOps.Threshold(image, out VisionObject selected, 128, 255);
        using var foreground = selected;
        VisionObject processed;
        switch (mode)
        {
            case "开运算": VisionOps.OpeningCircle(foreground, out processed, radius); break;
            case "闭运算": VisionOps.ClosingCircle(foreground, out processed, radius); break;
            case "膨胀": VisionOps.DilationCircle(foreground, out processed, radius); break;
            case "腐蚀": VisionOps.ErosionCircle(foreground, out processed, radius); break;
            case "填孔": VisionOps.FillUp(foreground, out processed); break;
            default: throw new ArgumentException("请选择有效的形态学操作。");
        }
        using var changed = processed;
        VisionOps.Intersection(changed, domain, out VisionObject clipped);
        using var clippedForeground = clipped;
        return BinaryResult(clippedForeground, domain, width, height, values, mode);
    }

    private static ImageToolResult BinaryResult(VisionObject region, VisionObject domain, int width, int height,
        Dictionary<string, string> values, string title)
    {
        double area = Area(region);
        double pixels = Area(domain);
        double portion = pixels > 0 ? area / pixels : 0;
        values["channels"] = "1";
        values["area"] = Number(area);
        values["coverage"] = Number(portion);
        VisionObject mask;
        if (area == 0) VisionOps.GenImageConst(out mask, "byte", width, height);
        else VisionOps.RegionToBin(region, out mask, 255, 0, width, height);
        using var binary = mask;
        VisionOps.ReduceDomain(binary, domain, out VisionObject restricted);
        return new($"{title} · 前景 {area:G} px² · 占有效区域 {portion:P1}", values, restricted);
    }

    private static ImageToolResult Statistics(VisionObject image, int channels, Dictionary<string, string> values, FlowNodeKind kind)
    {
        using var gray = MonoImage(image, channels);
        VisionOps.GetDomain(gray, out VisionObject selected);
        using var domain = selected;
        double area = Area(domain);
        if (area == 0) throw new ArgumentException("图像没有可统计的有效区域。");
        if (SplitFlowTools.FixedValue(kind, "statistic") is { } key)
        {
            values["area"] = Number(area);
            if (key is "minGray" or "maxGray")
            {
                VisionOps.MinMaxGray(domain, gray, 0, out var lo, out var hi, out var delta);
                using (lo) using (hi) using (delta) values[key] = Number(key == "minGray" ? lo.D : hi.D);
            }
            else
            {
                VisionOps.Intensity(domain, gray, out var avg, out var deviationValue);
                using (avg) using (deviationValue) values[key] = Number(key == "mean" ? avg.D : deviationValue.D);
            }
            return new($"{ProjectFlowToolCatalog.Find(kind)!.Title} {values[key]}", values);
        }
        VisionOps.Intensity(domain, gray, out VisionValues average, out VisionValues spread);
        using var mean = average;
        using var deviation = spread;
        VisionOps.MinMaxGray(domain, gray, 0, out VisionValues minimum, out VisionValues maximum, out VisionValues span);
        using var min = minimum;
        using var max = maximum;
        using var range = span;
        values["area"] = Number(area);
        values["minGray"] = Number(min.D);
        values["maxGray"] = Number(max.D);
        values["mean"] = Number(mean.D);
        values["deviation"] = Number(deviation.D);
        return new($"灰度 {min.D:F1}～{max.D:F1} · 均值 {mean.D:F1} · 标准差 {deviation.D:F1}", values);
    }

    private static double Area(VisionObject region)
    {
        VisionOps.AreaCenter(region, out VisionValues size, out VisionValues row, out VisionValues column);
        using var area = size;
        using var centerRow = row;
        using var centerColumn = column;
        if (area.Length == 0) return 0;
        using var total = area.TupleSum();
        return total.D;
    }

    internal static string Save(VisionObject image, string configured, string pngMode = "默认", ProductRecipe? recipe = null,
        string outputDirectory = "")
    {
        string export = Path.Combine(App.DataRoot, "Exports", "流程图像", recipe?.ExportFolder ?? "");
        string input = configured.Trim();
        if (input.Length == 0) input = $"{DateTime.Now:yyyyMMdd_HHmmss_fff}_{Guid.NewGuid():N}.png";
        string target = WorkflowOutputPath.Resolve(export, outputDirectory, input);
        var (format, suffix) = Path.GetExtension(target).ToLowerInvariant() switch
        {
            ".png" => (pngMode switch
            {
                "默认" => "png", "快速" => "png fastest", "不压缩" => "png none", "最小文件" => "png best",
                _ => throw new ArgumentException("请选择有效的 PNG 压缩策略。")
            }, ".png"),
            ".jpg" or ".jpeg" => ("jpeg 90", ".jpg"),
            ".bmp" => ("bmp", ".bmp"),
            ".tif" or ".tiff" => ("tiff", ".tif"),
            _ => throw new ArgumentException("保存路径须以 .png、.jpg、.jpeg、.bmp、.tif 或 .tiff 结尾。")
        };
        string directory = Path.GetDirectoryName(target)!;
        WorkflowOutputPath.Prepare(target);
        if (File.Exists(target)) throw new IOException($"图像已存在。请为文件名加入序列号或时间变量。{target}");
        string temporary = Path.Combine(directory, $".locvison-{Guid.NewGuid():N}{suffix}");
        try
        {
            VisionOps.WriteImage(image, format, 0, temporary);
            File.Move(temporary, target);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
        return target;
    }

    private static int ReadInt(string text, string label, int minimum, int maximum)
    {
        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number)
            && number >= minimum && number <= maximum) return number;
        throw new ArgumentException($"{label}须为 {minimum} 至 {maximum} 的整数。");
    }

    private static double ReadDouble(string text, string label)
    {
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) && double.IsFinite(number))
            return number;
        throw new ArgumentException($"{label}须为有效数值。");
    }

    private static string Number(double value) => value.ToString("G", CultureInfo.InvariantCulture);

    internal sealed record ImageToolResult(string Detail, Dictionary<string, string> Values, VisionObject? Image = null);
}
