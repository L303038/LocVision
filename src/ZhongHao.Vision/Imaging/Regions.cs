using System.IO;
using OpenCvSharp;
using V = LocVision.Imaging.VisionValues;
using O = LocVision.Imaging.VisionObject;

namespace LocVision.Imaging;

public static partial class VisionOps
{
    private static O Generate(int count, Func<int, RegionMask> create)
    {
        var result = new RegionMask[count];
        try { for (int i = 0; i < count; i++) result[i] = create(i); return new O(result); }
        catch { foreach (var region in result) region?.Dispose(); throw; }
    }
    private static O Map(O regions, Func<RegionMask, RegionMask> process)
        => Generate(regions.Count, i => process(regions.Regions[i]));
    public static void GenEmptyRegion(out O region) => region = new O(new RegionMask());
    public static void GenRectangle1(out O region, V r1, V c1, V r2, V c2)
    {
        region = Generate(VectorCount(r1, c1, r2, c2), i =>
        {
            var x = Round(c1.Number(i)); var y = Round(r1.Number(i));
            return RegionMask.Rectangle(x, y, checked(Round(c2.Number(i)) - x + 1), checked(Round(r2.Number(i)) - y + 1));
        });
    }
    private static Point2d[] Corners(double row, double col, double phi, double a, double b)
    {
        if (a < 0 || b < 0) throw new VisionException("旋转矩形的半长、半宽不可为负数。");
        double c = Math.Cos(phi), s = Math.Sin(phi);
        Point2d At(double u, double v) => new(col + c * u + s * v, row - s * u + c * v);
        return [At(-a, -b), At(a, -b), At(a, b), At(-a, b), At(-a, -b)];
    }
    private static RegionMask Polygon(Point2d[] points, bool fill = true)
    {
        if (points.Length == 0) return new();
        int x = Round(points.Min(p => p.X)), y = Round(points.Min(p => p.Y));
        int w = checked(Round(points.Max(p => p.X)) - x + 1), h = checked(Round(points.Max(p => p.Y)) - y + 1);
        RegionMask.ValidateSize(w, h);
        var m = new Mat(h, w, MatType.CV_8UC1, Scalar.All(0));
        var pts = Array.ConvertAll(points, p => new Point(Round((p.X - x) * 64), Round((p.Y - y) * 64)));
        if (fill) Cv2.FillPoly(m, [pts], Scalar.All(255), LineTypes.Link8, 6);
        else Cv2.Polylines(m, [pts], false, Scalar.All(255), 1, LineTypes.Link8, 6);
        return new(m, x, y);
    }
    public static void GenRectangle2(out O region, V row, V col, V phi, V a, V b)
        => region = Generate(VectorCount(row, col, phi, a, b), i => Polygon(Corners(row.Number(i), col.Number(i), phi.Number(i), a.Number(i), b.Number(i))));
    public static void GenCircle(out O region, V row, V col, V radius)
    {
        region = Generate(VectorCount(row, col, radius), i =>
        {
            double cx = col.Number(i), cy = row.Number(i), r = radius.Number(i);
            if (r < 0) throw new VisionException("圆半径不可为负数。");
            int x = (int)Math.Ceiling(cx - r), y = (int)Math.Ceiling(cy - r);
            int w = checked((int)Math.Floor(cx + r) - x + 1), h = checked((int)Math.Floor(cy + r) - y + 1);
            if (w <= 0 || h <= 0) return new();
            RegionMask.ValidateSize(w, h);
            var pixels = new byte[checked(w * h)];
            for (int v = 0; v < h; v++)
            {
                double dy = v + y - cy, dx = Math.Sqrt(Math.Max(0, r * r - dy * dy));
                int begin = Math.Max(0, (int)Math.Ceiling(cx - dx - 1e-9) - x), end = Math.Min(w - 1, (int)Math.Floor(cx + dx + 1e-9) - x);
                if (begin <= end) pixels.AsSpan(v * w + begin, end - begin + 1).Fill(255);
            }
            using var temp = Mat.FromPixelData(h, w, MatType.CV_8UC1, pixels);
            return new(temp.Clone(), x, y);
        });
    }
    private static Point2d[] Coordinates(V rows, V cols)
        => Enumerable.Range(0, VectorCount(rows, cols)).Select(i => new Point2d(cols.Number(i), rows.Number(i))).ToArray();
    public static void GenRegionPolygonFilled(out O result, V rows, V cols) => result = new O(Polygon(Coordinates(rows, cols)));
    public static void GenRegionPoints(out O result, V rows, V cols)
    {
        var points = Coordinates(rows, cols);
        if (points.Length == 0) { GenEmptyRegion(out result); return; }
        int l = Round(points.Min(p => p.X)), t = Round(points.Min(p => p.Y));
        int w = checked(Round(points.Max(p => p.X)) - l + 1), h = checked(Round(points.Max(p => p.Y)) - t + 1);
        RegionMask.ValidateSize(w, h);
        var m = new Mat(h, w, MatType.CV_8UC1, Scalar.All(0));
        foreach (var p in points) m.Set(Round(p.Y) - t, Round(p.X) - l, (byte)255);
        result = new O(new RegionMask(m, l, t, false));
    }
    public static void GetRegionPoints(O region, out V rows, out V cols)
    {
        using var r = Join(region.Regions);
        if (r.Empty) { rows = new V(); cols = new V(); return; }
        using var list = new Mat();
        Cv2.FindNonZero(r.Pixels, list);
        list.GetArray(out Point[] pts);
        rows = Array.ConvertAll(pts, p => p.Y + r.Y);
        cols = Array.ConvertAll(pts, p => p.X + r.X);
    }
    public static void TestRegionPoint(O region, V row, V col, out V inside)
    {
        using var mask = Join(region.Regions);
        inside = Enumerable.Range(0, VectorCount(row, col)).Select(i => mask.Contains(Round(col.Number(i)), Round(row.Number(i))) ? 1 : 0).ToArray();
    }
    public static void MoveRegion(O region, out O result, V dy, V dx)
        => result = Generate(region.Count, i => region.Regions[i].Share(Round(dx.Number(i)), Round(dy.Number(i))));
    internal static RegionMask Join(params RegionMask[] items)
    {
        Rect all = default;
        int count = 0;
        RegionMask? only = null;
        foreach (var r in items)
        {
            if (r.Empty) continue;
            all = count++ == 0 ? r.Bounds : Rect.Union(all, r.Bounds);
            only = r;
        }
        if (only == null) return new();
        if (count == 1) return only.Share();
        RegionMask.ValidateSize(all.Width, all.Height);
        var m = new Mat(all.Height, all.Width, MatType.CV_8UC1, Scalar.All(0));
        foreach (var r in items) if (!r.Empty) r.Blit(m, all.X, all.Y, true);
        return new(m, all.X, all.Y, false);
    }
    private static RegionMask Common(RegionMask a, RegionMask b)
    {
        var rect = Rect.Intersect(a.Bounds, b.Bounds);
        if (rect.Width <= 0 || rect.Height <= 0) return new();
        using var first = a.Local(rect); using var second = b.Local(rect);
        var dest = new Mat(); Cv2.BitwiseAnd(first, second, dest);
        return new(dest, rect.X, rect.Y);
    }
    private static RegionMask Minus(RegionMask a, RegionMask b)
    {
        var rect = Rect.Intersect(a.Bounds, b.Bounds);
        if (rect.Width <= 0 || rect.Height <= 0) return a.Share();
        var dest = a.Pixels.Clone();
        using var target = new Mat(dest, new Rect(rect.X - a.X, rect.Y - a.Y, rect.Width, rect.Height));
        using var mask = b.Local(rect);
        target.SetTo(Scalar.All(0), mask);
        return new(dest, a.X, a.Y);
    }
    public static void Union1(O input, out O output) => output = new O(Join(input.Regions));
    public static void Union2(O a, O b, out O output)
    {
        using var sum = Join(b.Regions); output = Map(a, r => Join(r, sum));
    }
    public static void Intersection(O a, O b, out O output)
    {
        using var sum = Join(b.Regions); output = Map(a, r => Common(r, sum));
    }
    public static void Difference(O a, O b, out O output)
    {
        using var sum = Join(b.Regions); output = Map(a, r => Minus(r, sum));
    }
    public static void RegionToBin(O regions, out O image, double yes, double no, V width, V height)
    {
        RegionMask.ValidateSize(width.I, height.I);
        var m = new Mat(height.I, width.I, MatType.CV_8UC1, Scalar.All(0));
        foreach (var r in regions.Regions) if (!r.Empty) r.Blit(m, merge: true);
        if (yes != 255 || no != 0) m.ConvertTo(m, MatType.CV_8U, (yes - no) / 255, no);
        image = new O(m);
    }
    public static void Connection(O regions, out O result)
    {
        var objects = new List<RegionMask>();
        try
        {
            foreach (var r in regions.Regions)
            {
                if (r.Empty) continue;
                using var labels = new Mat(); using var stats = new Mat(); using var centers = new Mat();
                var count = Cv2.ConnectedComponentsWithStats(r.Pixels, labels, stats, centers, PixelConnectivity.Connectivity8, MatType.CV_32SC1);
                if (count > 500001) throw new VisionException("连通域超过 50 万个，请调整阈值、滤波或框选范围。");
                for (int i = 1; i < count; i++)
                {
                    int x = stats.At<int>(i, 0), y = stats.At<int>(i, 1), w = stats.At<int>(i, 2), h = stats.At<int>(i, 3);
                    if (stats.At<int>(i, 4) == w * h)
                    {
                        objects.Add(RegionMask.Rectangle(x + r.X, y + r.Y, w, h)); continue;
                    }
                    using var local = new Mat(labels, new Rect(x, y, w, h));
                    var m = new Mat(); Cv2.InRange(local, Scalar.All(i), Scalar.All(i), m);
                    objects.Add(new RegionMask(m, r.X + x, r.Y + y, false));
                }
            }
            result = new O(objects.OrderBy(r => r.Y).ThenBy(r => r.X).ToArray());
        }
        catch { foreach (var mask in objects) mask.Dispose(); throw; }
    }

}
