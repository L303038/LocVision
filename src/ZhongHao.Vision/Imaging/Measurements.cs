using System.IO;
using OpenCvSharp;
using V = LocVision.Imaging.VisionValues;
using O = LocVision.Imaging.VisionObject;

namespace LocVision.Imaging;

public static partial class VisionOps
{
    private static double Area(RegionMask r) => r.Empty ? 0 : Cv2.CountNonZero(r.Pixels);
    private static (double area, double y, double x) Centroid(RegionMask r)
    {
        if (r.Empty) return (0, 0, 0);
        var moments = Cv2.Moments(r.Pixels, true);
        if (moments.M00 <= 0) return (0, 0, 0);
        return (moments.M00, r.Y + moments.M01 / moments.M00, r.X + moments.M10 / moments.M00);
    }
    public static void AreaCenter(O regions, out V area, out V y, out V x)
    {
        var data = regions.Regions.Select(Centroid).ToArray();
        area = data.Select(d => d.area).ToArray(); y = data.Select(d => d.y).ToArray(); x = data.Select(d => d.x).ToArray();
    }
    public static void SmallestRectangle1(O regions, out V y1, out V x1, out V y2, out V x2)
    {
        var rs = regions.Regions;
        y1 = Array.ConvertAll(rs, r => r.Y); x1 = Array.ConvertAll(rs, r => r.X);
        y2 = Array.ConvertAll(rs, r => r.Empty ? 0 : r.Y + r.H - 1); x2 = Array.ConvertAll(rs, r => r.Empty ? 0 : r.X + r.W - 1);
    }
    private static (double y, double x, double phi, double a, double b) MinBox(RegionMask mask)
    {
        if (mask.Empty) return default;
        var points = Outlines(mask).SelectMany(c => c).ToArray();
        if (points.Length == 0) return default;
        var box = Cv2.MinAreaRect(points);
        double w = box.Size.Width, h = box.Size.Height, angle = -box.Angle * Math.PI / 180;
        if (w < h) { (w, h) = (h, w); angle -= Math.PI / 2; }
        while (angle < -Math.PI / 2) angle += Math.PI;
        while (angle >= Math.PI / 2) angle -= Math.PI;
        return (box.Center.Y, box.Center.X, angle, w * .5, h * .5);
    }
    public static void SmallestRectangle2(O regions, out V row, out V col, out V phi, out V len1, out V len2)
    {
        var boxes = regions.Regions.Select(MinBox).ToArray();
        row = boxes.Select(b => b.y).ToArray(); col = boxes.Select(b => b.x).ToArray(); phi = boxes.Select(b => b.phi).ToArray();
        len1 = boxes.Select(b => b.a).ToArray(); len2 = boxes.Select(b => b.b).ToArray();
    }
    private static (double y, double x, double rad) Enclosing(RegionMask mask)
    {
        if (mask.Empty) return default;
        var points = Outlines(mask).SelectMany(c => c).ToArray();
        if (points.Length == 0) return default;
        Cv2.MinEnclosingCircle(points, out var center, out var radius);
        // OpenCV 返回最外围像素中心的半径；区域覆盖到像素边界。
        return (center.Y, center.X, radius + .5);
    }
    private static (double y, double x, double rad) Interior(RegionMask mask)
    {
        if (mask.Empty) return default;
        using var padded = mask.Fit(mask.W + 2, mask.H + 2, mask.X - 1, mask.Y - 1);
        using var d = new Mat();
        Cv2.DistanceTransform(padded, d, DistanceTypes.L2, DistanceTransformMasks.Precise);
        Cv2.MinMaxLoc(d, out _, out double radius, out _, out var center);
        return (mask.Y + center.Y - 1, mask.X + center.X - 1, Math.Max(0, radius - .5));
    }
    private static void Circles(O input, bool inner, out V y, out V x, out V radius)
    {
        var data = input.Regions.Select(r => inner ? Interior(r) : Enclosing(r)).ToArray();
        y = data.Select(t => t.y).ToArray(); x = data.Select(t => t.x).ToArray(); radius = data.Select(t => t.rad).ToArray();
    }
    public static void SmallestCircle(O input, out V row, out V column, out V rad) => Circles(input, false, out row, out column, out rad);
    public static void InnerCircle(O input, out V row, out V column, out V rad) => Circles(input, true, out row, out column, out rad);
    private static double Roundness(RegionMask r)
    {
        var (area, y, x) = Centroid(r);
        if (area == 0) return 0;
        double squared = 0;
        foreach (var arr in Outlines(r)) foreach (var p in arr)
                squared = Math.Max(squared, (p.X - x) * (p.X - x) + (p.Y - y) * (p.Y - y));
        return squared < 1 ? 1 : Math.Min(1, area / (Math.PI * squared));
    }
    private static double Rectangular(RegionMask r)
    {
        var box = MinBox(r);
        return Math.Min(1, Area(r) / ((box.a * 2 + 1) * (box.b * 2 + 1)));
    }
    public static void Circularity(O input, out V result) => result = Array.ConvertAll(input.Regions, Roundness);
    public static void Rectangularity(O input, out V result) => result = Array.ConvertAll(input.Regions, Rectangular);
    public static void Contlength(O input, out V result) => result = input.Regions.Select(r => Outlines(r).Sum(c => Cv2.ArcLength(c, true))).ToArray();
    private static double Property(RegionMask r, string id) => id switch
    {
        "area" => Area(r),
        "width" => r.W,
        "height" => r.H,
        "row1" => r.Y,
        "column1" => r.X,
        "row2" => r.Y + r.H - 1,
        "column2" => r.X + r.W - 1,
        "circularity" => Roundness(r),
        "rectangularity" => Rectangular(r),
        _ => throw new VisionException("未知的区域特征 " + id)
    };
    private static O Select(O input, Func<RegionMask, bool> predicate)
        => new O(input.Regions.Where(predicate).Select(r => r.Share()).ToArray());
    public static void SelectShape(O input, out O result, string feature, string mode, V minimum, V maximum)
    {
        double min = minimum.D, max = maximum.D;
        result = Select(input, r => { double value = Property(r, feature); return value >= min && value <= max; });
    }
    public static void SelectShapeStd(O input, out O result, string mode, double percent)
    {
        if (mode != "max_area") throw new VisionException("不支持该筛选方式 " + mode);
        var largest = input.Regions.MaxBy(Area);
        result = largest == null ? new O(Array.Empty<RegionMask>()) : new O(largest.Share());
    }
    public static void SelectShapeProto(O input, O reference, out O result, string feature, double min, double max)
    {
        if (feature != "overlaps_abs") throw new VisionException("不支持的相交特征 " + feature);
        using var joined = Join(reference.Regions);
        result = Select(input, r => { using var overlap = Common(r, joined); double a = Area(overlap); return a >= min && a <= max; });
    }

}
