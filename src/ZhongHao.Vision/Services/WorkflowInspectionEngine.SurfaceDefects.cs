using LocVision.Imaging;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

public sealed partial class WorkflowInspectionEngine
{
    private static VisionObject SegmentLocalContrast(VisionToolConfig tool, ToolContext context, VisionObject roi, VisionObject channel)
    {
        int width = tool.GetInt("LocalWindow", 25);
        int height = tool.GetInt("LocalWindowHeight", 0);
        height = height == 0 ? width : height;
        ValidateSurfaceWindow(width, context.Width);
        ValidateSurfaceWindow(height, context.Height);
        using var domain = GetSurfaceDomain(channel, roi);
        return FindLocalContrast(channel, domain, tool, width, height);
    }

    private static VisionObject SegmentScratches(VisionToolConfig tool, ToolContext context, VisionObject roi, VisionObject channel)
    {
        double minLength = tool.GetDouble("MinScratchLength", 18);
        double maxWidth = tool.GetDouble("MaxScratchWidth", 8);
        double minRatio = tool.GetDouble("MinScratchRatio", 3);
        if (!double.IsFinite(minLength) || minLength < 1 || !double.IsFinite(maxWidth) || maxWidth < 1
            || !double.IsFinite(minRatio) || minRatio < 1)
            throw new ArgumentException("划痕最短长度、最大宽度和最小长宽比均须为不小于 1 的有限值。");

        using var contrast = SegmentLocalContrast(tool, context, roi, channel);
        VisionOps.Connection(contrast, out VisionObject components);
        using (components)
        {
            VisionOps.CountObj(components, out VisionValues count);
            using (count)
            {
                if (count.I == 0)
                {
                    VisionOps.GenEmptyRegion(out VisionObject empty);
                    return empty;
                }
            }

            // Use rotated rectangle measurements so a diagonal scratch has the same criteria as a horizontal one.
            VisionOps.SmallestRectangle2(components, out VisionValues row, out VisionValues column,
                out VisionValues angle, out VisionValues halfLength, out VisionValues halfWidth);
            using (row)
            using (column)
            using (angle)
            using (halfLength)
            using (halfWidth)
            {
                var indexes = new List<int>();
                for (int i = 0; i < halfLength.Length; i++)
                {
                    double length = 2 * halfLength[i].D + 1;
                    double width = 2 * halfWidth[i].D + 1;
                    if (length >= minLength && width <= maxWidth && length / width >= minRatio)
                        indexes.Add(i + 1);
                }

                if (indexes.Count == 0)
                {
                    VisionOps.GenEmptyRegion(out VisionObject empty);
                    return empty;
                }
                using var selectedIndexes = new VisionValues(indexes.ToArray());
                VisionOps.SelectObj(components, out VisionObject selected, selectedIndexes);
                using (selected)
                {
                    VisionOps.Union1(selected, out VisionObject candidates);
                    return candidates;
                }
            }
        }
    }

    private static VisionObject SegmentTexture(VisionToolConfig tool, ToolContext context, VisionObject roi, VisionObject channel)
    {
        int window = tool.GetInt("TextureWindow", 15);
        ValidateSurfaceWindow(window, Math.Min(context.Width, context.Height));
        double minimum = tool.Type == "TextureRough" ? 0 : tool.GetDouble("MinTextureDeviation", 5);
        double maximum = tool.Type == "TextureSmooth" ? float.MaxValue / 2 : tool.GetDouble("MaxTextureDeviation", 28);
        if (!double.IsFinite(minimum) || !double.IsFinite(maximum) || minimum < 0 || maximum < minimum
            || maximum > float.MaxValue / 2)
            throw new ArgumentException("纹理标准差须非负，且下限不能大于上限。");

        var (low, high) = tool.GetString("TextureMode", "Rough") switch
        {
            "Rough" => (0, 2 * maximum),
            "Smooth" => (2 * minimum, (double)float.MaxValue),
            _ => throw new ArgumentException("请选择纹理粗糙或纹理缺失。")
        };

        using var domain = GetSurfaceDomain(channel, roi);
        // Convert before reducing the domain: the filter can read adjacent source pixels outside the ROI.
        VisionOps.ConvertImageType(channel, out VisionObject realImage, "real");
        using var source = realImage;
        VisionOps.ReduceDomain(source, domain, out VisionObject reduced);
        using var tested = reduced;
        VisionOps.DeviationImage(tested, out VisionObject deviation, window, window);
        using var measured = deviation;
        // OpenCV's deviation image encodes twice the standard deviation.
        VisionOps.Threshold(measured, out VisionObject within, low, high);
        using var acceptable = within;
        VisionOps.Difference(domain, acceptable, out VisionObject candidates);
        return candidates;
    }

    private static VisionObject FindLocalContrast(VisionObject image, VisionObject domain, VisionToolConfig tool, int width, int height)
    {
        double contrast = tool.GetDouble("LocalContrast", 15);
        if (!double.IsFinite(contrast) || contrast < 1)
            throw new ArgumentException("最小局部灰度差须为不小于 1 的有限值。");
        string polarity = tool.GetString("DefectPolarity", "Both");
        if (polarity is not ("Dark" or "Light" or "Both"))
            throw new ArgumentException("请选择暗缺陷、亮缺陷或亮暗皆检。");
        string mode = tool.GetString("LocalBackgroundMode", "Mean");
        if (mode is "PairX" or "PairY" or "PairXY")
            return OppositeContrast(image, domain, mode, width / 2, height / 2, contrast, polarity);
        if (mode is not ("Mean" or "Morphology"))
            throw new ArgumentException("请选择局部均值、形态背景或双侧对比。");

        VisionOps.ReduceDomain(image, domain, out VisionObject reduced);
        using var tested = reduced;
        VisionObject? mean = null;
        if (mode == "Mean") VisionOps.MeanImage(tested, out mean, width, height);
        using var average = mean;
        if (polarity != "Both") return Detect(polarity == "Dark");
        using var dark = Detect(true);
        using var light = Detect(false);
        VisionOps.Union2(dark, light, out VisionObject either);
        return either;

        VisionObject Detect(bool darker)
        {
            string side = darker ? "dark" : "light";
            if (average is not null)
            {
                VisionOps.DynThreshold(tested, average, out VisionObject candidates, contrast, side);
                return candidates;
            }
            // Closing fills narrow dark features and opening suppresses bright ones.
            // Compute on the source image so the two filter passes have full neighbors at ROI boundaries.
            VisionObject background;
            if (darker) VisionOps.GrayClosingRect(image, out background, height, width);
            else VisionOps.GrayOpeningRect(image, out background, height, width);
            using (background)
            {
                VisionOps.DynThreshold(tested, background, out VisionObject candidates, contrast, side);
                return candidates;
            }
        }
    }

    private static void ValidateSurfaceWindow(int window, int imageSide)
    {
        if (window is < 3 or > 255 || window % 2 == 0)
            throw new ArgumentException("局部窗口须为 3～255 之间的奇数像素。");
        if (window >= 2L * imageSide)
            throw new ArgumentException("局部窗口相对图像过大，请缩小窗口。");
    }

    private static VisionObject GetSurfaceDomain(VisionObject channel, VisionObject roi)
    {
        VisionOps.GetDomain(channel, out VisionObject sourceDomain);
        using var imageDomain = sourceDomain;
        VisionOps.Intersection(roi, imageDomain, out VisionObject domain);
        try
        {
            VisionOps.AreaCenter(domain, out VisionValues area, out VisionValues row, out VisionValues column);
            using (area)
            using (row)
            using (column)
            {
                if (area.Length == 0 || area[0].D == 0)
                    throw new InvalidOperationException("检测 ROI 与图像没有重叠区域。");
            }
            return domain;
        }
        catch
        {
            domain.Dispose();
            throw;
        }
    }
}
