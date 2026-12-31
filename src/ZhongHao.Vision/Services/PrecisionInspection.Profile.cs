using LocVision.Imaging;

namespace ZhongHao.Vision.Services;

internal sealed partial class PrecisionInspection
{
    // Local frame. U is along the part, V crosses its axis. X in the line fit
    // denotes transverse position; Y is the edge coordinate along the part.
    private readonly record struct Line(double Slope, double Intercept, double Error, int Samples)
    {
        internal double At(double t) => Slope * t + Intercept;
    }
    private static Line? FitEdge(List<Point> samples, double tolerance)
    {
        if (samples.Count < 6) return null;
        var slopes = new List<double>();
        for (int i = 0; i < samples.Count; i++)
            for (int j = i + 1; j < samples.Count; j++)
            {
                double d = samples[i].X - samples[j].X;
                if (Math.Abs(d) > 1) slopes.Add((samples[i].Y - samples[j].Y) / d);
            }
        double slope = Median(slopes);
        if (!double.IsFinite(slope)) return null;
        double intercept = Median(samples.Select(p => p.Y - p.X * slope));
        var inliers = samples.Where(p => Math.Abs(p.Y - slope * p.X - intercept) <= tolerance).ToArray();
        if (inliers.Length < 6 || inliers.Length < samples.Count * .65) return null;
        double x = inliers.Average(p => p.X), y = inliers.Average(p => p.Y), varX = inliers.Sum(p => (p.X - x) * (p.X - x));
        if (varX < 1e-6) return null;
        slope = inliers.Sum(p => (p.X - x) * (p.Y - y)) / varX;
        intercept = y - slope * x;
        return new Line(slope, intercept, Math.Sqrt(inliers.Average(p => Math.Pow(p.Y - p.X * slope - intercept, 2))), inliers.Length);
    }
}
