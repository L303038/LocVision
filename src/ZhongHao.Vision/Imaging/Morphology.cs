using System.IO;
using OpenCvSharp;
using V = LocVision.Imaging.VisionValues;
using O = LocVision.Imaging.VisionObject;

namespace LocVision.Imaging;

public static partial class VisionOps
{
    private static O Morph(O regions, Mat kernel, MorphTypes operation)
    {
        using (kernel)
        {
            int px = kernel.Cols / 2 + 1, py = kernel.Rows / 2 + 1;
            return Map(regions, r =>
            {
                if (r.Empty) return new();
                using var padded = r.Fit(r.W + 2 * px, r.H + 2 * py, r.X - px, r.Y - py);
                var m = new Mat();
                Cv2.MorphologyEx(padded, m, operation, kernel, borderType: BorderTypes.Constant, borderValue: Scalar.All(0));
                return new RegionMask(m, r.X - px, r.Y - py);
            });
        }
    }
    private static Mat Disk(double radius)
    {
        if (!double.IsFinite(radius) || radius < 0 || radius > 2047) throw new VisionException("圆形结构元素的半径超出范围。");
        int d = (int)Math.Floor(radius), n = d * 2 + 1;
        var kernel = new Mat(n, n, MatType.CV_8UC1, Scalar.All(0));
        for (int y = -d; y <= d; y++)
        {
            int dx = (int)Math.Floor(Math.Sqrt(radius * radius - y * y));
            Cv2.Line(kernel, new Point(d - dx, d + y), new Point(d + dx, d + y), Scalar.All(1));
        }
        return kernel;
    }
    private static Mat BoxKernel(int width, int height)
        => Cv2.GetStructuringElement(MorphShapes.Rect, new Size(MaskSize(width), MaskSize(height)));
    public static void OpeningCircle(O a, out O result, double radius) => result = Morph(a, Disk(radius), MorphTypes.Open);
    public static void ClosingCircle(O a, out O result, double radius) => result = Morph(a, Disk(radius), MorphTypes.Close);
    public static void DilationCircle(O a, out O result, double radius) => result = Morph(a, Disk(radius), MorphTypes.Dilate);
    public static void ErosionCircle(O a, out O result, double radius) => result = Morph(a, Disk(radius), MorphTypes.Erode);
    public static void OpeningRectangle1(O a, out O result, int w, int h) => result = Morph(a, BoxKernel(w, h), MorphTypes.Open);
    public static void ClosingRectangle1(O a, out O result, int w, int h) => result = Morph(a, BoxKernel(w, h), MorphTypes.Close);
    public static void ErosionRectangle1(O a, out O result, int w, int h) => result = Morph(a, BoxKernel(w, h), MorphTypes.Erode);
    public static void Boundary(O regions, out O result, string kind)
    {
        if (kind != "inner") throw new VisionException("不支持的边界类型 " + kind);
        using var kernel = BoxKernel(3, 3);
        result = Map(regions, r =>
        {
            if (r.Empty) return new();
            var m = new Mat();
            Cv2.Erode(r.Pixels, m, kernel, borderType: BorderTypes.Constant, borderValue: Scalar.All(0));
            Cv2.Subtract(r.Pixels, m, m);
            return new RegionMask(m, r.X, r.Y, false);
        });
    }
    public static void FillUp(O regions, out O result)
    {
        result = Map(regions, r =>
        {
            if (r.Empty) return new();
            using var m = r.Fit(r.W + 2, r.H + 2, r.X - 1, r.Y - 1);
            Cv2.FloodFill(m, new Point(0, 0), Scalar.All(255));
            using var inside = new Mat(m, new Rect(1, 1, r.W, r.H));
            var filled = new Mat(); Cv2.BitwiseNot(inside, filled); Cv2.BitwiseOr(filled, r.Pixels, filled);
            return new(filled, r.X, r.Y, false);
        });
    }
    internal static Point[][] Outlines(RegionMask r, bool holes = false, bool dense = false)
    {
        if (r.Empty) return [];
        Cv2.FindContours(r.Pixels, out Point[][] contours, out _, holes ? RetrievalModes.List : RetrievalModes.External,
            dense ? ContourApproximationModes.ApproxNone : ContourApproximationModes.ApproxSimple, new Point(r.X, r.Y));
        return contours;
    }
    public static void ShapeTrans(O regions, out O result, string operation)
    {
        if (operation != "convex") throw new VisionException("不支持的区域变换 " + operation);
        result = Map(regions, r =>
        {
            if (r.Empty) return new();
            var pts = Outlines(r).SelectMany(c => c).ToArray();
            if (pts.Length < 3) return r.Share();
            return Polygon(Array.ConvertAll(Cv2.ConvexHull(pts), p => new Point2d(p.X, p.Y)));
        });
    }
    public static void DistanceTransform(O regions, out O image, string metric, string foreground, V width, V height)
    {
        if (metric != "euclidean") throw new VisionException("仅支持欧氏距离。");
        RegionToBin(regions, out var mask, foreground == "true" ? 255 : 0, foreground == "true" ? 0 : 255, width, height);
        using (mask)
        {
            var d = new Mat(); Cv2.DistanceTransform(mask.Image, d, DistanceTypes.L2, DistanceTransformMasks.Precise);
            image = new O(d);
        }
    }

}
