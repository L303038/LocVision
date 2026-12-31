using System.IO;
using OpenCvSharp;
using V = LocVision.Imaging.VisionValues;
using O = LocVision.Imaging.VisionObject;

namespace LocVision.Imaging;

public static partial class VisionOps
{
    private sealed record Profile(double Row, double Col, double Phi, double Length, double HalfWidth, int Width, int Height) : IDisposable
    {
        public void Dispose() { }
    }
    public static void GenMeasureRectangle2(double row, double col, double phi, double length, double halfWidth, V width, V height,
        string interpolation, out V handle)
    {
        if (!double.IsFinite(row + col + phi + length + halfWidth) || length < 1 || halfWidth < 0 || length > 100000 || halfWidth > 10000)
            throw new VisionException("卡尺的坐标、角度或扫描尺寸无效。");
        handle = new V(new Profile(row, col, phi, length, halfWidth, width.I, height.I));
    }
    public static void CloseMeasure(V measure) => measure.Dispose();

    // 令 u 沿卡尺箭头增长。先在垂直方向平均，抑制单点噪声，再寻找高斯一阶导数的亚像素峰值。
    public static void MeasurePos(O image, V handle, double sigma, double threshold, string transition, string select,
        out V rows, out V cols, out V strengths, out V distances)
    {
        var p = handle.Require<Profile>();
        if (image.Image.Channels() != 1 || p.Width != image.Image.Width || p.Height != image.Image.Height)
            throw new VisionException("卡尺需要与原始尺寸一致的灰度图。");
        if (!double.IsFinite(sigma + threshold) || sigma <= 0 || sigma > 1000 || threshold < 0)
            throw new VisionException("请检查卡尺平滑系数和边缘强度阈值。");
        int half = (int)Math.Ceiling(p.Length), breadth = (int)Math.Floor(p.HalfWidth);
        double dx = Math.Cos(p.Phi), dy = -Math.Sin(p.Phi);
        int w = 2 * half + 1, h = 2 * breadth + 1;
        RegionMask.ValidateSize(w, h);
        using var affine = AffineMatrix(dx, -dy, p.Col - dx * half + dy * breadth, dy, dx, p.Row - dy * half - dx * breadth);
        using var strip = new Mat();
        Cv2.WarpAffine(image.Image, strip, affine, new Size(w, h), InterpolationFlags.WarpInverseMap | InterpolationFlags.Linear, BorderTypes.Replicate);
        using var average = new Mat();
        Cv2.Reduce(strip, average, ReduceDimension.Row, ReduceTypes.Avg, MatType.CV_64F);
        average.GetArray(out double[] line);
        int span = Math.Min(half, Math.Max(1, (int)Math.Ceiling(3 * sigma)));
        double[] kernel = new double[2 * span + 1];
        for (int j = -span; j <= span; j++) kernel[j + span] = Math.Exp(-j * j / (2 * sigma * sigma));
        double[] slopes = new double[w - 1];
        for (int i = 0; i < w - 1; i++)
        {
            double sum = 0;
            for (int j = -span; j <= span; j++) if (i + j >= 0 && i + j + 1 < w)
                    sum += (line[i + j + 1] - line[i + j]) * kernel[j + span];
            slopes[i] = sum;
        }
        var hits = new List<(double offset, double force)>();
        for (int i = 1; i < slopes.Length - 1; i++)
        {
            double v = slopes[i];
            if (Math.Abs(v) < Math.Max(.001, threshold) || (transition == "positive" && v < 0) || (transition == "negative" && v > 0)) continue;
            double sign = Math.Sign(v), left = sign * slopes[i - 1], right = sign * slopes[i + 1], center = Math.Abs(v);
            if (center <= left || center < right) continue;
            double den = left + right - 2 * center;
            double offset = i + .5 - half + (Math.Abs(den) < 1e-12 ? 0 : Math.Clamp(.5 * (left - right) / den, -.5, .5));
            // 对陡峭的阶跃用同向差分重心消除抛物线插值的相位偏差。
            // 附近有第二个边缘时仍使用独立的高斯峰，以免跨越相邻轮廓。
            double sumWeight = 0, weightedCenter = 0;
            int leftIndex = Math.Max(0, i - 2), rightIndex = Math.Min(line.Length - 2, i + 2);
            for (int k = leftIndex; k <= rightIndex; k++)
            {
                double change = sign * (line[k + 1] - line[k]);
                if (change <= Math.Abs(v) * .005) continue;
                sumWeight += change;
                weightedCenter += (k + .5 - half) * change;
            }
            if (sumWeight > 0 && Math.Abs(weightedCenter / sumWeight - offset) < .35) offset = weightedCenter / sumWeight;
            double x = p.Col + dx * offset, y = p.Row + dy * offset;
            if (Math.Abs(offset) > p.Length || x < 0 || x >= p.Width || y < 0 || y >= p.Height) continue;
            hits.Add((offset, v));
        }
        if (hits.Count > 1) hits = select switch
        {
            "first" => [hits[0]],
            "last" => [hits[^1]],
            "strongest" => [hits.MaxBy(t => Math.Abs(t.force))],
            _ => hits
        };
        rows = hits.Select(t => p.Row + dy * t.offset).ToArray(); cols = hits.Select(t => p.Col + dx * t.offset).ToArray();
        strengths = hits.Select(t => t.force).ToArray();
        distances = hits.Zip(hits.Skip(1), (a, b) => b.offset - a.offset).ToArray();
    }

    public static void FitLineContourXld(O input, string method, int maxPoints, int clip, int iterations, double factor,
        out V rowBegin, out V colBegin, out V rowEnd, out V colEnd, out V normalY, out V normalX, out V distance)
    {
        var pts = input.Curves.FirstOrDefault();
        if (pts == null || pts.Length < 2) throw new VisionException("拟合直线至少需要两个不同的边缘点。");
        var weights = Enumerable.Repeat(1d, pts.Length).ToArray();
        double x = 0, y = 0, dx = 0, dy = 0;
        for (int step = 0; step <= iterations; step++)
        {
            double sw = weights.Sum();
            if (sw < 1) break;
            x = y = 0;
            for (int i = 0; i < pts.Length; i++) { x += pts[i].X * weights[i]; y += pts[i].Y * weights[i]; }
            x /= sw; y /= sw;
            double xx = 0, xy = 0, yy = 0;
            for (int i = 0; i < pts.Length; i++)
            {
                double u = pts[i].X - x, v = pts[i].Y - y, w = weights[i];
                xx += w * u * u; xy += w * u * v; yy += w * v * v;
            }
            if (xx + yy < 1e-10) throw new VisionException("无法从重复的点拟合直线。");
            double angle = .5 * Math.Atan2(2 * xy, xx - yy);
            dx = Math.Cos(angle); dy = Math.Sin(angle);
            if (method != "tukey" || step == iterations) break;
            double[] errors = Array.ConvertAll(pts, p => Math.Abs((p.X - x) * dy - (p.Y - y) * dx));
            double scale = Math.Max(.08, errors.Order().ElementAt(pts.Length / 2) * 1.4826 * factor);
            for (int i = 0; i < pts.Length; i++)
            {
                double t = errors[i] / scale;
                weights[i] = t < 1 ? Math.Pow(1 - t * t, 2) : 0;
            }
        }
        double min = double.PositiveInfinity, max = double.NegativeInfinity;
        foreach (var p in pts) { double s = (p.X - x) * dx + (p.Y - y) * dy; min = Math.Min(s, min); max = Math.Max(s, max); }
        rowBegin = y + dy * min; colBegin = x + dx * min; rowEnd = y + dy * max; colEnd = x + dx * max;
        normalY = dx; normalX = -dy; distance = y * dx - x * dy;
    }

}
