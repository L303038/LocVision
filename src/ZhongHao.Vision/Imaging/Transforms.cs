using System.IO;
using OpenCvSharp;
using V = LocVision.Imaging.VisionValues;
using O = LocVision.Imaging.VisionObject;

namespace LocVision.Imaging;

public static partial class VisionOps
{
    // 配方以 (行,列) 存储变换；OpenCV 以 (x,y) 访问像素。像素中心和边界坐标相差半个像素。
    public static void VectorAngleToRigid(V r0, V c0, V a0, V r1, V c1, V a1, out V result)
    {
        double angle = a1.D - a0.D, c = Math.Cos(angle), s = Math.Sin(angle);
        result = new V(c, -s, r1.D - c * r0.D + s * c0.D, s, c, c1.D - s * r0.D - c * c0.D);
    }
    public static void HomMat2dInvert(V matrix, out V result)
    {
        var m = matrix.DArr;
        double d = m[0] * m[4] - m[1] * m[3];
        if (!double.IsFinite(d) || Math.Abs(d) < 1e-12) throw new VisionException("图像坐标变换不可逆。");
        result = new V(m[4] / d, -m[1] / d, (m[1] * m[5] - m[4] * m[2]) / d,
            -m[3] / d, m[0] / d, (m[3] * m[2] - m[0] * m[5]) / d);
    }
    private static Point2d Transform(double[] m, double y, double x, double shift)
        => new(m[3] * (y + shift) + m[4] * (x + shift) + m[5] - shift, m[0] * (y + shift) + m[1] * (x + shift) + m[2] - shift);
    private static void Points(V matrix, V rows, V cols, double shift, out V nextRows, out V nextCols)
    {
        var m = matrix.DArr;
        var n = VectorCount(rows, cols);
        double[] y = new double[n], x = new double[n];
        for (int i = 0; i < n; i++)
        {
            var p = Transform(m, rows.Number(i), cols.Number(i), shift);
            y[i] = p.Y; x[i] = p.X;
        }
        nextRows = y; nextCols = x;
    }
    public static void AffineTransPixel(V matrix, V row, V col, out V y, out V x) => Points(matrix, row, col, .5, out y, out x);
    public static void AffineTransPoint2d(V matrix, V row, V col, out V y, out V x) => Points(matrix, row, col, 0, out y, out x);
    private static Mat AffineMatrix(double xx, double xy, double tx, double yx, double yy, double ty)
    {
        var result = new Mat(2, 3, MatType.CV_64FC1);
        result.SetArray<double>([xx, xy, tx, yx, yy, ty]);
        return result;
    }
    private static Mat PixelMatrix(double[] m, int x = 0, int y = 0, int destX = 0, int destY = 0)
    {
        var p = Transform(m, y, x, .5);
        return AffineMatrix(m[4], m[3], p.X - destX, m[1], m[0], p.Y - destY);
    }
    public static void AffineTransImageSize(O image, out O result, V matrix, string mode, V width, V height)
    {
        int w = width.I, h = height.I;
        RegionMask.ValidateSize(w, h);
        using var affine = PixelMatrix(matrix.DArr);
        var m = new Mat();
        Cv2.WarpAffine(image.Image, m, affine, new Size(w, h), mode == "nearest_neighbor" ? InterpolationFlags.Nearest : InterpolationFlags.Linear);
        result = new O(m);
    }
    public static void AffineTransImage(O input, out O output, V matrix, string mode, string adapt)
    {
        if (adapt != "false") throw new VisionException("请指定变换后的图像尺寸。");
        AffineTransImageSize(input, out output, matrix, mode, input.Image.Width, input.Image.Height);
    }
    public static void AffineTransRegion(O input, out O output, V matrix, string mode)
    {
        var m = matrix.DArr;
        output = Map(input, r =>
        {
            if (r.Empty) return new();
            Point2d[] p = [Transform(m,r.Y,r.X,.5),Transform(m,r.Y+r.H,r.X,.5),
                Transform(m,r.Y,r.X+r.W,.5),Transform(m,r.Y+r.H,r.X+r.W,.5)];
            int x = checked((int)Math.Floor(p.Min(v => v.X)) - 1), y = checked((int)Math.Floor(p.Min(v => v.Y)) - 1);
            int w = checked((int)Math.Ceiling(p.Max(v => v.X)) - x + 2), h = checked((int)Math.Ceiling(p.Max(v => v.Y)) - y + 2);
            RegionMask.ValidateSize(w, h);
            using var affine = PixelMatrix(m, r.X, r.Y, x, y);
            var result = new Mat();
            Cv2.WarpAffine(r.Pixels, result, affine, new Size(w, h), InterpolationFlags.Nearest);
            return new RegionMask(result, x, y);
        });
    }
    public static void AffineTransContourXld(O input, out O output, V matrix)
    {
        var m = matrix.DArr;
        output = new O(input.Curves.Select(c => Array.ConvertAll(c, p => Transform(m, p.Y, p.X, .5))).ToArray());
    }
    public static void GenContourRegionXld(O input, out O output, string mode)
    {
        output = new O(input.Regions.SelectMany(r => Outlines(r, mode == "border_holes", true)).Where(c => c.Length > 0)
            .Select(c => c.Append(c[0]).Select(p => new Point2d(p.X, p.Y)).ToArray()).ToArray());
    }
    public static void GenRegionContourXld(O input, out O output, string mode)
        => output = Generate(input.Count, i => Polygon(input.Curves[i], mode != "margin"));
    public static void GenContourPolygonXld(out O output, V rows, V cols) => output = new O(new[] { Coordinates(rows, cols) });
    public static void GenRectangle2ContourXld(out O output, V row, V col, V phi, V a, V b)
        => output = new O(Enumerable.Range(0, VectorCount(row, col, phi, a, b)).Select(i =>
            Corners(row.Number(i), col.Number(i), phi.Number(i), a.Number(i), b.Number(i))).ToArray());
    public static void GenCrossContourXld(out O output, V row, V col, V size, V phi)
    {
        var curves = new List<Point2d[]>();
        for (int i = 0; i < VectorCount(row, col, size, phi); i++)
        {
            double a = phi.Number(i), d = size.Number(i) * .5, x = col.Number(i), y = row.Number(i);
            double dx = d * Math.Cos(a), dy = d * Math.Sin(a);
            curves.Add([new(x - dx, y + dy), new(x + dx, y - dy)]);
            curves.Add([new(x - dy, y - dx), new(x + dy, y + dx)]);
        }
        output = new O(curves.ToArray());
    }
    public static void GenCircleContourXld(out O output, V row, V col, V radius, double start, double end, string order, double step)
    {
        double sweep = end - start;
        if (order == "negative" && sweep > 0) sweep -= Math.Tau;
        output = new O(Enumerable.Range(0, VectorCount(row, col, radius)).Select(i =>
        {
            double r = radius.Number(i), x = col.Number(i), y = row.Number(i);
            int n = Math.Clamp(Round(Math.Ceiling(Math.Abs(sweep) * r / Math.Max(.01, step))), 12, 100000);
            return Enumerable.Range(0, n + 1).Select(k => new Point2d(x + r * Math.Cos(start + sweep * k / n), y - r * Math.Sin(start + sweep * k / n))).ToArray();
        }).ToArray());
    }
    public static void GetContourXld(O input, out V rows, out V cols)
    {
        var c = input.Curves.FirstOrDefault() ?? [];
        rows = Array.ConvertAll(c, p => p.Y); cols = Array.ConvertAll(c, p => p.X);
    }

}
