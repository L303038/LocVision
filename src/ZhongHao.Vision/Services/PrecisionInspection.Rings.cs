using LocVision.Imaging;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

internal sealed partial class PrecisionInspection
{
    private readonly record struct Point(double X, double Y);
    private readonly record struct Ring(double X, double Y, double R)
    {
        internal double Residual(Point p) => Math.Abs(Hypot(p.X - X, p.Y - Y) - R);
    }

    // Fit in centred coordinates to avoid subtracting large raw image moments.
    private static Ring? Fit(IReadOnlyList<Point> samples, double maxResidual)
    {
        if (samples.Count < 10) return null;
        var pts = samples.ToList();
        Ring circle = default;
        for (int pass = 0; pass < 4; pass++)
        {
            double x = pts.Average(p => p.X), y = pts.Average(p => p.Y);
            double xx = 0, yy = 0, xy = 0, sx = 0, sy = 0;
            foreach (var p in pts)
            {
                double a = p.X - x, b = p.Y - y, l2 = a * a + b * b;
                xx += a * a; yy += b * b; xy += a * b; sx += a * l2; sy += b * l2;
            }
            double det = xx * yy - xy * xy;
            if (det < 1e-6) return null;
            x += (sx * yy - sy * xy) / (2 * det); y += (sy * xx - sx * xy) / (2 * det);
            circle = new(x, y, Median(pts.Select(p => Hypot(p.X - x, p.Y - y))));
            if (!double.IsFinite(circle.R) || circle.R <= 0) return null;
            double cutoff = Math.Clamp(3.5 * Median(pts.Select(circle.Residual)), .25, maxResidual);
            var rest = pts.Where(p => circle.Residual(p) <= cutoff).ToList();
            if (rest.Count < 10) return null;
            if (rest.Count == pts.Count) break;
            pts = rest;
        }
        return circle;
    }
    private static (int Start, int Count) LongestArc(bool[] flags)
    {
        int best = 0, start = 0, n = flags.Length, current = 0;
        for (int j = 0; j < 2 * n; j++)
        {
            current = flags[j % n] ? Math.Min(n, current + 1) : 0;
            if (current > best) { best = current; start = (j - current + 1) % n; }
        }
        return (start, best);
    }
}
