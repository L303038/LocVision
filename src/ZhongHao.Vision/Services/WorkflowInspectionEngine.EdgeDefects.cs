using System.Buffers;
using System.Runtime.InteropServices;
using LocVision.Imaging;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

public sealed partial class WorkflowInspectionEngine
{
    private const int MaxScanPixels = 32_000_000;

    private static VisionObject SegmentStraightEdge(VisionToolConfig tool, ToolContext context, VisionObject roi, VisionObject channel)
    {
        bool fromEnd = tool.GetString("EdgeSide", "Top") switch
        {
            "Top" => false,
            "Bottom" => true,
            _ => throw new ArgumentException("请选择有效的直边检测侧。")
        };
        double tolerance = tool.GetDouble("EdgeTolerance", 2);
        if (!double.IsFinite(tolerance) || tolerance < 0)
            throw new ArgumentException("直边偏差容许值必须是非负像素数。");

        var scan = CreateDefectScan(tool, context);
        int minRun = ReadScanMinRun(tool, "EdgeMinRun", scan.Length);
        CrossSpan[] segments = ReadScanCrossSections(tool, scan, roi, channel, firstEdge: true, fromEnd);
        int boundary = fromEnd ? scan.Width - 1 : 0;
        int Position(CrossSpan span) => fromEnd ? span.End : span.Start;
        var found = Enumerable.Range(0, scan.Length)
            .Where(index => segments[index].Exists && Position(segments[index]) != boundary)
            .Select(index => (Index: index, Position: Position(segments[index]))).ToArray();
        if (found.Length < Math.Max(5, scan.Length / 4))
            throw new InvalidOperationException("直边采样不足。请让 ROI 横跨工件边缘，并检查灰度阈值、明暗和检测侧。");

        var (intercept, slope) = FitTypicalEdge(found, scan.Length);
        var defects = new CrossSpan[scan.Length];
        Array.Fill(defects, CrossSpan.Empty);
        for (int index = 0; index < scan.Length; index++)
        {
            int expected = Math.Clamp((int)Math.Round(intercept + slope * index), 0, scan.Width - 1);
            var span = segments[index];
            int measured = span.Exists ? Position(span) : scan.Width - 1 - boundary;
            double inward = (measured - (intercept + slope * index)) * (fromEnd ? -1 : 1);
            bool report = tool.Type switch
            {
                "EdgeChip" => !span.Exists || inward > tolerance,
                "EdgeBurr" => span.Exists && inward < -tolerance,
                _ => throw new ArgumentException("请选择直边崩口或直边毛刺。")
            };
            if (report)
                defects[index] = new(Math.Min(expected, measured), Math.Max(expected, measured));
        }
        return CreateScanDefectRegion(scan, roi, defects, minRun);
    }

    private static VisionObject SegmentStrip(VisionToolConfig tool, ToolContext context, VisionObject roi, VisionObject channel)
    {
        bool gaps = tool.Type == "StripGap";
        bool narrow = tool.Type == "StripNarrow";
        bool wide = tool.Type == "StripWide";
        double minWidth = narrow ? tool.GetDouble("StripMinWidth", 4) : 1;
        double maxWidth = wide ? tool.GetDouble("StripMaxWidth", 30) : double.MaxValue;
        if (!double.IsFinite(minWidth) || !double.IsFinite(maxWidth) || minWidth < 1 || maxWidth < minWidth)
            throw new ArgumentException("条带宽度下限须至少为 1 像素，并且不能大于上限。");

        var scan = CreateDefectScan(tool, context);
        if (minWidth >= scan.Width - 1)
            throw new ArgumentException("ROI 短边应宽于条带宽度下限，并留出两侧背景。");
        int minRun = ReadScanMinRun(tool, "StripMinRun", scan.Length);
        CrossSpan[] segments = ReadScanCrossSections(tool, scan, roi, channel, firstEdge: false, fromEnd: false);
        var inside = segments.Where(span => span.Exists && span.Start > 0 && span.End < scan.Width - 1).ToArray();
        if (segments.Count(span => span.Exists && span.Width <= maxWidth && (span.Start == 0 || span.End == scan.Width - 1)) > scan.Length / 2)
            throw new InvalidOperationException("大部分条带接触 ROI 的侧边。请扩大 ROI 短边，让条带两侧都有背景。");

        double center = inside.Length == 0 ? (scan.Width - 1) / 2.0 : Median(inside.Select(span => (span.Start + span.End) / 2.0).ToArray());
        int missingWidth = inside.Length == 0 ? (int)Math.Ceiling(minWidth)
            : (int)Math.Round(Math.Clamp(Median(inside.Select(span => (double)span.Width).ToArray()), minWidth, Math.Min(maxWidth, scan.Width)));
        int missingStart = Math.Clamp((int)Math.Round(center - (missingWidth - 1) / 2.0), 0, scan.Width - missingWidth);
        var missingBand = new CrossSpan(missingStart, missingStart + missingWidth - 1);
        var defects = new CrossSpan[scan.Length];
        Array.Fill(defects, CrossSpan.Empty);
        for (int index = 0; index < segments.Length; index++)
        {
            var span = segments[index];
            if (!span.Exists)
            {
                if (gaps) defects[index] = missingBand;
            }
            else if (narrow && span.Width < minWidth)
                defects[index] = new(Math.Min(span.Start, missingBand.Start), Math.Max(span.End, missingBand.End));
            else if (wide && (span.Width > maxWidth))
                defects[index] = span;
        }
        return CreateScanDefectRegion(scan, roi, defects, minRun);
    }

    private static int ReadScanMinRun(VisionToolConfig tool, string key, int scanLength)
    {
        int minimum = tool.GetInt(key, 3);
        if (minimum < 1 || minimum > scanLength)
            throw new ArgumentException("最短连续缺陷长度应在 1 像素与 ROI 长边之间。");
        return minimum;
    }

    // 角度从图像正下方开始，正角度朝右。取样、编辑器方向和预览箭头共用同一坐标约定。
    internal static double ScanAngle(double angleRad, double width, double height, bool fromEnd = false) =>
        angleRad - (height > width ? Math.PI / 2 : 0) + (fromEnd ? Math.PI : 0);

    private static ScanGrid CreateDefectScan(VisionToolConfig tool, ToolContext context)
    {
        if (!tool.Roi.Enabled) throw new ArgumentException("请框选细长矩形 ROI，让长边沿待检直边或条带方向。");
        var roi = GetRoiGeometry(tool, context);
        double length = Math.Max(tool.Roi.Width, tool.Roi.Height), width = Math.Min(tool.Roi.Width, tool.Roi.Height);
        if (!double.IsFinite(roi.CenterRow) || !double.IsFinite(roi.CenterColumn) || !double.IsFinite(roi.AngleRad)
            || !double.IsFinite(length) || !double.IsFinite(width) || length < 7 || width < 3
            || length > Math.Sqrt((double)context.Width * context.Width + (double)context.Height * context.Height))
            throw new ArgumentException("ROI 长边至少为 7 像素、短边至少为 3 像素，且必须完整落在图像内。");

        double angle = ScanAngle(roi.AngleRad, tool.Roi.Width, tool.Roi.Height);
        double sin = Math.Sin(angle), cos = Math.Cos(angle);
        double rowRadius = (Math.Abs(sin) * length + Math.Abs(cos) * width) / 2.0;
        double columnRadius = (Math.Abs(cos) * length + Math.Abs(sin) * width) / 2.0;
        if (roi.CenterRow - rowRadius < -0.5 || roi.CenterRow + rowRadius >= context.Height - 0.5
            || roi.CenterColumn - columnRadius < -0.5 || roi.CenterColumn + columnRadius >= context.Width - 0.5)
            throw new ArgumentException("ROI 必须完整落在待检图像内。");

        return new ScanGrid(roi.CenterRow, roi.CenterColumn, sin, cos,
            (int)Math.Floor(length) + 1, (int)Math.Floor(width) + 1);
    }

    private static CrossSpan[] ReadScanCrossSections(VisionToolConfig tool, ScanGrid scan, VisionObject roi,
        VisionObject channel, bool firstEdge, bool fromEnd)
    {
        double threshold = tool.GetDouble("ScanThreshold", 128);
        if (!double.IsFinite(threshold) || threshold is < 0 or > 65535)
            throw new ArgumentException("扫描灰度阈值须在 0～65535 之间。");
        bool light = tool.GetString("ScanPolarity", "Light") switch
        {
            "Light" => true,
            "Dark" => false,
            _ => throw new ArgumentException("请选择正确的条带或边缘明暗极性。")
        };

        VisionOps.SmallestRectangle1(roi, out VisionValues top, out VisionValues left, out VisionValues bottom, out VisionValues right);
        using (top)
        using (left)
        using (bottom)
        using (right)
        {
            if (top.Length == 0) throw new InvalidOperationException("ROI 内没有可用像素。");

            int tileTop = top.I, tileLeft = left.I;
            int tileWidth = right.I - tileLeft + 1, tileHeight = bottom.I - tileTop + 1;
            if ((long)tileWidth * tileHeight > MaxScanPixels)
                throw new ArgumentException("扫描区域过大，请缩小 ROI 至待检边缘或条带。");

            VisionOps.GetDomain(channel, out VisionObject domain);
            using (domain)
            {
                VisionOps.Difference(roi, domain, out VisionObject outside);
                using (outside)
                {
                    VisionOps.AreaCenter(outside, out VisionValues area, out VisionValues row, out VisionValues column);
                    using (area)
                    using (row)
                    using (column)
                    {
                        if (area.Length > 0 && area.D > 0)
                            throw new InvalidOperationException("ROI 必须完整落在待检图像内。");
                    }
                }
            }

            VisionOps.ReduceDomain(channel, roi, out VisionObject reduced);
            using (reduced)
            using (var lower = light ? new VisionValues(threshold) : new VisionValues("min"))
            using (var upper = light ? new VisionValues("max") : new VisionValues(threshold))
            {
                VisionOps.Threshold(reduced, out VisionObject foreground, lower, upper);
                using (foreground)
                {
                    VisionOps.MoveRegion(foreground, out VisionObject shifted, -tileTop, -tileLeft);
                    using (shifted)
                    {
                        VisionOps.RegionToBin(shifted, out VisionObject binary, 1, 0, tileWidth, tileHeight);
                        using (binary)
                        {
                            return ReadScanMask(scan, binary, tileTop, tileLeft, tileWidth, tileHeight, firstEdge, fromEnd);
                        }
                    }
                }
            }
        }
    }

    private static CrossSpan[] ReadScanMask(ScanGrid scan, VisionObject binary, int top, int left, int tileWidth, int tileHeight,
        bool firstEdge, bool fromEnd)
    {
        int tilePixels = checked(tileWidth * tileHeight);
        byte[] mask = ArrayPool<byte>.Shared.Rent(tilePixels);
        try
        {
            VisionOps.GetImagePointer1(binary, out VisionValues pointer, out VisionValues type, out VisionValues width, out VisionValues height);
            using (pointer)
            using (type)
            using (width)
            using (height)
                Marshal.Copy(new IntPtr(pointer.L), mask, 0, tilePixels);

            var results = new CrossSpan[scan.Length];
            for (int along = 0; along < scan.Length; along++)
            {
                var best = CrossSpan.Empty;
                int runStart = -1;
                for (int step = 0; step <= scan.Width; step++)
                {
                    int across = fromEnd ? scan.Width - 1 - step : step;
                    if (step < scan.Width && IsForeground(along, across))
                    {
                        if (runStart < 0) runStart = step;
                    }
                    else if (runStart >= 0)
                    {
                        int length = step - runStart;
                        if (length > best.Width && (!firstEdge || length >= 2))
                        {
                            best = fromEnd ? new(scan.Width - step, scan.Width - 1 - runStart) : new(runStart, step - 1);
                            if (firstEdge) break;
                        }
                        runStart = -1;
                    }
                }
                results[along] = best;
            }
            return results;
        }
        finally { ArrayPool<byte>.Shared.Return(mask); }

        bool IsForeground(int along, int across)
        {
            var (row, column) = scan.Position(along, across);
            int r = (int)Math.Floor(row + 0.5) - top, c = (int)Math.Floor(column + 0.5) - left;
            return (uint)r < (uint)tileHeight && (uint)c < (uint)tileWidth && mask[r * tileWidth + c] != 0;
        }
    }

    private static (double Intercept, double Slope) FitTypicalEdge((int Index, int Position)[] found, int scanLength)
    {
        // Use distant point pairs so a single rough pixel or a short defect does not set the edge direction.
        int sampleCount = Math.Min(32, found.Length);
        var samples = Enumerable.Range(0, sampleCount).Select(i => found[i * (found.Length - 1) / (sampleCount - 1)]).ToArray();
        var slopes = new List<double>();
        for (int a = 0; a < samples.Length; a++)
            for (int b = a + 1; b < samples.Length; b++)
            {
                int distance = samples[b].Index - samples[a].Index;
                if (distance >= Math.Max(1, scanLength / 6))
                    slopes.Add((samples[b].Position - samples[a].Position) / (double)distance);
            }
        double slope = slopes.Count == 0 ? 0 : Median(slopes.ToArray());
        double intercept = Median(found.Select(point => point.Position - slope * point.Index).ToArray());
        return (intercept, slope);
    }

    private static double Median(double[] values)
    {
        Array.Sort(values);
        int middle = values.Length / 2;
        return values.Length % 2 == 0 ? (values[middle - 1] + values[middle]) / 2 : values[middle];
    }

    private static VisionObject CreateScanDefectRegion(ScanGrid scan, VisionObject roi, CrossSpan[] defects, int minRun)
    {
        VisionOps.GenEmptyRegion(out VisionObject result);
        try
        {
            int start = 0;
            while (start < defects.Length)
            {
                if (!defects[start].Exists)
                {
                    start++;
                    continue;
                }
                int end = start + 1;
                while (end < defects.Length && defects[end].Exists) end++;
                if (end - start >= minRun)
                {
                    using VisionObject region = CreateScanRunPolygon(scan, defects, start, end);
                    VisionOps.Union2(result, region, out VisionObject combined);
                    result.Dispose();
                    result = combined;
                }
                start = end;
            }
            VisionOps.Intersection(result, roi, out VisionObject contained);
            return contained;
        }
        finally { result.Dispose(); }
    }

    private static VisionObject CreateScanRunPolygon(ScanGrid scan, CrossSpan[] defects, int start, int end)
    {
        // Add half a cell at each side to cover a one-pixel-wide or rotated defect continuously.
        int count = 2 * (end - start + 2);
        var rows = new double[count];
        var cols = new double[count];
        int point = 0;
        Add(start - 0.49, defects[start].Start - 0.49);
        for (int i = start; i < end; i++) Add(i, defects[i].Start - 0.49);
        Add(end - 0.51, defects[end - 1].Start - 0.49);
        Add(end - 0.51, defects[end - 1].End + 0.49);
        for (int i = end - 1; i >= start; i--) Add(i, defects[i].End + 0.49);
        Add(start - 0.49, defects[start].End + 0.49);
        using var rowTuple = new VisionValues(rows);
        using var colTuple = new VisionValues(cols);
        VisionOps.GenRegionPolygonFilled(out VisionObject region, rowTuple, colTuple);
        return region;

        void Add(double along, double across)
        {
            (rows[point], cols[point]) = scan.Position(along, across);
            point++;
        }
    }

    private readonly record struct ScanGrid(double CenterRow, double CenterColumn, double Sin, double Cos, int Length, int Width)
    {
        internal (double Row, double Column) Position(double along, double across)
        {
            along -= (Length - 1) / 2.0;
            across -= (Width - 1) / 2.0;
            return (CenterRow - Sin * along + Cos * across, CenterColumn + Cos * along + Sin * across);
        }
    }

    private readonly record struct CrossSpan(int Start, int End)
    {
        internal static CrossSpan Empty => new(0, -1);
        internal bool Exists => End >= Start;
        internal int Width => End - Start + 1;
    }
}
