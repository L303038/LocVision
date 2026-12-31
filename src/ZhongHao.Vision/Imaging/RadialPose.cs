using System.IO;
using OpenCvSharp;
using V = LocVision.Imaging.VisionValues;
using O = LocVision.Imaging.VisionObject;

namespace LocVision.Imaging;

public static partial class VisionOps
{
    // 接近圆形的零件会在许多角度得到相近的粗匹配响应。先从边法线稳健估计旋转中心，
    // 以该中心为支点检查整段角度，避免沿近似圆周的局部最优值锁住姿态。
    private static Point2d? FindPivot(Shape model)
    {
        if (model.Points.Length < 32 || model.Radius < 8) return null;
        double cx = 0, cy = 0, scale = .065 * model.Radius;
        for (int i = 0; i < 5; i++)
        {
            double a = 0, b = 0, c = 0, u = 0, v = 0;
            foreach (var p in model.Points)
            {
                double nx = p.Ny, ny = -p.Nx, proj = p.X * nx + p.Y * ny;
                double residual = (proj - cx * nx - cy * ny) / scale;
                double w = i == 0 ? 1 : 1 / (1 + residual * residual);
                a += nx * nx * w; b += nx * ny * w; c += ny * ny * w; u += nx * proj * w; v += ny * proj * w;
            }
            double det = a * c - b * b;
            if (det < .06 * (a + c) * (a + c)) return null;
            cx = (c * u - b * v) / det; cy = (a * v - b * u) / det;
        }
        int parallel = model.Points.Count(p => Math.Abs((p.X - cx) * p.Ny - (p.Y - cy) * p.Nx) < scale);
        return parallel >= model.Points.Length * .80 ? new Point2d(cx, cy) : null;
    }
    internal static bool NearlyCircular(V model) => model.Require<Shape>().Pivot.HasValue;
    private static Pose AdjustCircular(Scan src, Shape shape, Pose seed, Point2d pivot, double start, double extent, int sign,
        int points, int tolerance, MatchClock clock)
    {
        double x = seed.X + pivot.X * Math.Cos(seed.Angle) + pivot.Y * Math.Sin(seed.Angle);
        double y = seed.Y - pivot.X * Math.Sin(seed.Angle) + pivot.Y * Math.Cos(seed.Angle);
        var best = seed;
        var trial = seed;
        double delta = Math.Clamp(8 / shape.Radius, .012, .055);
        int steps = Math.Max(1, (int)Math.Ceiling(extent / delta));
        double pitch = extent / steps;
        void Check(double angle, int n)
        {
            var at = new Pose(x - pivot.X * Math.Cos(angle) - pivot.Y * Math.Sin(angle), y + pivot.X * Math.Sin(angle) - pivot.Y * Math.Cos(angle), angle);
            var candidate = Align(src, shape, at, start, extent, 3, n, sign, true, 0);
            if (candidate.Score > trial.Score) trial = candidate;
        }
        trial = Align(src, shape, seed, start, extent, 3, 150, sign, true, 0);
        for (int i = 0; i <= steps; i++)
        {
            if (i % 20 == 0) clock.Check();
            Check(start + i * pitch, 150);
        }
        double center = trial.Angle;
        trial = Align(src, shape, trial, start, extent, 3, 600, sign, true, 0);
        for (int i = -8; i <= 8; i++)
            Check(ConstrainAngle(center + i * pitch / 8, start, extent), 600);
        var corrected = trial;
        for (int i = 0; i < 5; i++)
            corrected = Align(src, shape, corrected, start, extent, 3, points, sign, false, 0);
        foreach (var pose in new[] { corrected, trial })
        {
            var precise = Align(src, shape, pose, start, extent, Math.Max(3, tolerance + 2), points, sign, true, tolerance);
            if (precise.Score > best.Score) best = precise;
        }
        return best;
    }

}
