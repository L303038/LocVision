using LocVision.Imaging;

namespace ZhongHao.Vision.Services;

public sealed partial class WorkflowInspectionEngine
{
    // For a dark line, both neighbours must be brighter than the centre by the
    // requested contrast. A one-sided step therefore does not produce a halo.
    // Restrict candidate centres to the ROI, keep reference pixels in the image.
    private static VisionObject OppositeContrast(VisionObject image, VisionObject domain, string mode, int radiusX, int radiusY,
        double contrast, string polarity)
    {
        VisionOps.GetImageSize(image, out var width, out var height);
        using var w = width;
        using var h = height;
        VisionOps.SmallestRectangle1(domain, out var top, out var left, out var bottom, out var right);
        using var y1 = top;
        using var x1 = left;
        using var y2 = bottom;
        using var x2 = right;
        ArgumentException NoSample() => new("当前 ROI 没有可做双侧对比的像素。请缩小背景窗口或将 ROI 移向图像内部。");
        if (mode == "PairX") return Compare(0, radiusX) ?? throw NoSample();
        if (mode == "PairY") return Compare(radiusY, 0) ?? throw NoSample();
        using var x = Compare(0, radiusX);
        using var y = Compare(radiusY, 0);
        if (x is null && y is null) throw NoSample();
        VisionOps.Union2(x ?? y!, y ?? x!, out var candidates);
        return candidates;

        VisionObject? Compare(int dy, int dx)
        {
            int r1 = Math.Max(dy, y1.I), r2 = Math.Min(h.I - 1 - dy, y2.I);
            int c1 = Math.Max(dx, x1.I), c2 = Math.Min(w.I - 1 - dx, x2.I);
            if (r2 < r1 || c2 < c1) return null;
            VisionObject Sample(int rows, int cols)
            {
                VisionOps.CropRectangle1(image, out var crop, r1 + rows, c1 + cols, r2 + rows, c2 + cols);
                return crop;
            }
            using var first = Sample(-dy, -dx);
            using var second = Sample(dy, dx);
            using var center = Sample(0, 0);
            VisionOps.MoveRegion(domain, out var local, -r1, -c1);
            using var roi = local;
            VisionOps.ReduceDomain(center, roi, out var reduced);
            using var test = reduced;
            VisionOps.GetDomain(test, out var centralDomain);
            using var centers = centralDomain;
            VisionOps.GetDomain(first, out var firstDomain);
            using var a = firstDomain;
            VisionOps.GetDomain(second, out var secondDomain);
            using var b = secondDomain;
            VisionOps.Intersection(a, b, out var refs);
            using var references = refs;
            VisionOps.Intersection(centers, references, out var overlap);
            using var usable = overlap;
            VisionOps.AreaCenter(usable, out var count, out var row, out var col);
            using (count)
            using (row)
            using (col)
                if (count.Length == 0 || count.D <= 0) return null;
            VisionObject Detect(string side)
            {
                VisionOps.DynThreshold(test, first, out var before, contrast, side);
                using var p = before;
                VisionOps.DynThreshold(test, second, out var after, contrast, side);
                using var q = after;
                VisionOps.Intersection(p, q, out var pair);
                using var both = pair;
                VisionOps.Intersection(both, usable, out var valid);
                using var filtered = valid;
                VisionOps.MoveRegion(filtered, out var global, r1, c1);
                return global;
            }
            if (polarity != "Both") return Detect(polarity == "Dark" ? "dark" : "light");
            using var low = Detect("dark");
            using var high = Detect("light");
            VisionOps.Union2(low, high, out var combined);
            return combined;
        }
    }
}
