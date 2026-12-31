using System.IO;
using OpenCvSharp;
using V = LocVision.Imaging.VisionValues;
using O = LocVision.Imaging.VisionObject;

namespace LocVision.Imaging;

public static partial class VisionOps
{
    private readonly record struct Pose(double X, double Y, double Angle, double Score = 0);
    private readonly record struct Scan(byte[] Data, int Width, int Height, RegionMask? Domain);
    private sealed class MatchClock(int budget)
    {
        private readonly System.Diagnostics.Stopwatch _timer = System.Diagnostics.Stopwatch.StartNew();
        public void Check()
        {
            if (budget > 0 && _timer.ElapsedMilliseconds >= budget) throw new VisionException("模板搜索超过设定的时间。", 9400);
        }
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static double Bilinear(byte[] bytes, int width, double x, double y)
    {
        int ix = (int)x, iy = (int)y, index = iy * width + ix;
        double u = x - ix, v = y - iy;
        double top = bytes[index] + u * (bytes[index + 1] - bytes[index]);
        double bottom = bytes[index + width] + u * (bytes[index + width + 1] - bytes[index + width]);
        return top + v * (bottom - top);
    }
    private static double Peak(double left, double center, double right)
    {
        double d = left - 2 * center + right;
        return d >= -1e-7 ? 0 : Math.Clamp(.5 * (left - right) / d, -.75, .75);
    }
    private static double ConstrainAngle(double angle, double start, double length)
    {
        double center = start + length * .5;
        return center + Math.Clamp(Math.IEEERemainder(angle - center, Math.Tau), -length * .5, length * .5);
    }
    private static Mat EdgeField(Mat src, int width, int height)
    {
        // 细边先作面积缩小，再在金字塔顶层扩大响应范围，避免角度采样跳过细长轮廓。
        using var small = new Mat();
        Cv2.Resize(src, small, new Size(width, height), 0, 0, InterpolationFlags.Area);
        var map = new Mat(); small.ConvertTo(map, MatType.CV_32F);
        Cv2.GaussianBlur(map, map, new Size(7, 7), 1.18, borderType: BorderTypes.Constant);
        return map;
    }
    private static Mat? SearchCenters(RegionMask? domain, Mat image, int w, int h)
    {
        if (domain == null) return null;
        using var input = domain.Fit(image.Width, image.Height);
        if (Cv2.CountNonZero(input) == image.Width * image.Height) return null;
        using var small = new Mat();
        if ((long)image.Width * image.Height > 240L * w * h)
        {
            // 极窄的定位窗在强缩小时可能只占粗像素的百分之一，保留每个非零源像素。
            using var f = new Mat();
            input.ConvertTo(f, MatType.CV_32F);
            Cv2.Resize(f, small, new Size(w, h), 0, 0, InterpolationFlags.Area);
        }
        else Cv2.Resize(input, small, new Size(w, h), 0, 0, InterpolationFlags.Area);
        using var center = new Mat();
        Cv2.Compare(small, 0, center, CmpTypes.GT);
        using var window = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(5, 5));
        var allowed = new Mat();
        Cv2.Dilate(center, allowed, window);
        return allowed;
    }
    private static List<Pose> Coarse(Mat image, RegionMask? domain, Shape model, double from, double length,
        int count, int levels, double greed, MatchClock clock, out double scale)
    {
        var e = model.Edges;
        double span = Math.Max(e.W, e.H), shortSide = Math.Max(1, Math.Min(e.W, e.H));
        int maxSide = greed > .7 ? 390 : 490;
        double requested = span / (greed > .7 ? 48d : 62d);
        double byLevels = Math.Pow(2, Math.Clamp((levels <= 0 ? model.Levels : levels) - 1, 0, 10));
        scale = Math.Max(1, Math.Max(Math.Max(image.Width, image.Height) / (double)maxSide,
            Math.Max(span / (greed > .7 ? 76 : 84), Math.Min(requested, byLevels))));
        int w = Math.Max(1, Round(image.Width / scale)), h = Math.Max(1, Round(image.Height / scale));
        double sx = image.Width / (double)w, sy = image.Height / (double)h;
        int tw = Math.Max(1, Round(e.W / sx)), th = Math.Max(1, Round(e.H / sy));
        if (tw < 2 && th < 2) return [];
        int radius = (int)Math.Ceiling(Math.Sqrt(tw * tw + th * th) / 2) + 6, side = radius * 2 + 1;
        // 避免传感器细噪点挤占粗搜索峰。末级仍按配方的最低对比度逐点复核。
        double contrast = Math.Max(model.Minimum, model.Contrast * (greed > .7 ? .30 : .14));
        using var found = EdgeMap(image, Math.Max(1, contrast * .62), contrast);
        if (Cv2.CountNonZero(found) < 6) return [];
        clock.Check();
        using var source = EdgeField(found, w, h);
        using var padded = new Mat(); Cv2.CopyMakeBorder(source, padded, radius, radius, radius, radius, BorderTypes.Constant);
        // 训练区域的质心可能与轮廓包围框中心不同。旋转时始终保留原配方的定位基准。
        double deltaX = e.X + (e.W - 1) * .5 - model.OriginX, deltaY = e.Y + (e.H - 1) * .5 - model.OriginY;
        using var template = EdgeField(e.Pixels, tw, th);
        using var rotated = new Mat(); using var scores = new Mat();
        using var centers = SearchCenters(domain, image, w, h);
        var grid = new Rect(0, 0, w, h);
        var bounds = centers == null ? grid : Cv2.BoundingRect(centers);
        var seeds = new List<Pose>();
        double angleStep = Math.Clamp(6.0 / Math.Max(tw, th), Math.PI / 50, Math.PI / 15);
        int steps = Math.Max(1, (int)Math.Ceiling(length / angleStep));
        var angles = Enumerable.Range(0, length < 1e-8 ? 1 : length >= Math.Tau - .00001 ? steps : steps + 1)
            .Select(i => from + i * length / steps).ToList();
        if (Math.Abs(ConstrainAngle(0, from, length) % Math.Tau) < 1e-8 && !angles.Any(a => Math.Abs(a) < 1e-8)) angles.Add(0);
        foreach (double angle in angles.OrderBy(a => Math.Abs(Math.IEEERemainder(a, Math.Tau))))
        {
            clock.Check();
            double c = Math.Cos(angle), s = Math.Sin(angle);
            double cx = (tw - 1) * .5, cy = (th - 1) * .5;
            using var matrix = AffineMatrix(c, s, radius - c * cx - s * cy, -s, c, radius + s * cx - c * cy);
            Cv2.WarpAffine(template, rotated, matrix, new Size(side, side), InterpolationFlags.Linear);
            // 搜索窗约束模板原点。先在候选图上应用旋转偏移后的掩膜，避免窗外强目标占满候选名额。
            int ox = centers == null ? 0 : Round((c * deltaX + s * deltaY) / sx);
            int oy = centers == null ? 0 : Round((-s * deltaX + c * deltaY) / sy);
            var scan = Rect.Intersect(grid, new Rect(bounds.X + ox, bounds.Y + oy, bounds.Width, bounds.Height));
            if (scan.Width <= 0 || scan.Height <= 0) continue;
            using var patch = new Mat(padded, new Rect(scan.X, scan.Y, scan.Width + 2 * radius, scan.Height + 2 * radius));
            using var mask = centers == null ? new Mat() : new Mat(centers, new Rect(scan.X - ox, scan.Y - oy, scan.Width, scan.Height));
            Cv2.MatchTemplate(patch, rotated, scores, TemplateMatchModes.CCorrNormed);
            int keep = Math.Clamp(count + 2, 3, 75);
            int block = Math.Max(2, Round(.24 * shortSide / scale));
            for (int k = 0; k < keep; k++)
            {
                Cv2.MinMaxLoc(scores, out _, out double strength, out _, out Point where, mask);
                if (!double.IsFinite(strength) || strength < .095) break;
                double x = (scan.X + where.X + .5) * sx - .5 - c * deltaX - s * deltaY;
                double y = (scan.Y + where.Y + .5) * sy - .5 + s * deltaX - c * deltaY;
                Cv2.Rectangle(scores, new Rect(where.X - block, where.Y - block, 2 * block + 1, 2 * block + 1), Scalar.All(-1), -1);
                seeds.Add(new Pose(x, y, angle, strength));
            }
        }
        double spacing = Math.Max(3, shortSide * .18);
        var selected = new List<Pose>();
        foreach (var item in seeds.OrderByDescending(p => p.Score))
        {
            if (selected.Any(p => Math.Abs(p.X - item.X) < spacing && Math.Abs(p.Y - item.Y) < spacing &&
                Math.Abs(Math.IEEERemainder(p.Angle - item.Angle, Math.Tau)) < angleStep * 1.52)) continue;
            selected.Add(item);
            if (selected.Count >= Math.Clamp(count * 4 + (greed > .7 ? 2 : 6), 5, 160)) break;
            if (selected.Count >= Math.Max(3, count * 2) && item.Score < selected[0].Score * .62) break;
        }
        return selected;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static double Response(Scan src, double x, double y, double nx, double ny, double distance, double delta)
    {
        double first = distance - delta, last = distance + delta;
        return Bilinear(src.Data, src.Width, x + nx * last, y + ny * last) - Bilinear(src.Data, src.Width, x + nx * first, y + ny * first);
    }

    // 沿每个模板点的法线查找最接近的同极性边。由法线残差同时更新 X、Y、旋转量。
    // 不允许逐点翻转极性。全局反色时整组法线一起反转。
    private static Pose Align(Scan src, Shape model, Pose pose, double from, double length, double radius, int samples,
        int sign, bool scoreOnly, int tolerance)
    {
        double c = Math.Cos(pose.Angle), s = Math.Sin(pose.Angle), weight = 0, support = 0;
        int n = Math.Min(model.Points.Length, samples);
        double a = 0, b = 0, d = 0, e = 0, f = 0, g = 0, u = 0, v = 0, z = 0;
        double sharp = radius > 6 ? Math.Min(10, .10 * radius + .75) : 1.1;
        double modelRadius = Math.Max(1, model.Radius);
        double probe = scoreOnly && tolerance > 0 ? ProbeDistance(modelRadius) : 0;
        double directional = 0;
        int reliable = 0;
        double inc = Math.Max(1, Math.Floor(radius / 7)), limit = Math.Ceiling(radius / inc) * inc;
        double distanceScale = scoreOnly ? 1.55 + tolerance : Math.Max(2, .78 * radius);
        for (int i = 0; i < n; i++)
        {
            var pt = model.Points[i * model.Points.Length / n];
            bool sampleWide = probe > 0 && pt.Broad > 0;
            if (sampleWide) reliable++;
            double rx = c * pt.X + s * pt.Y, ry = -s * pt.X + c * pt.Y;
            double x = pose.X + rx, y = pose.Y + ry;
            if (x < -.5 || y < -.5 || x >= src.Width - .5 || y >= src.Height - .5)
            {
                if (scoreOnly && !model.Border) return pose with { Score = 0 };
                continue;
            }
            double nx = sign * (c * pt.Nx + s * pt.Ny), ny = sign * (-s * pt.Nx + c * pt.Ny);
            if (sampleWide)
            {
                double padX = probe * Math.Abs(nx) + .001, padY = probe * Math.Abs(ny) + .001;
                if (x >= padX && x < src.Width - 1 - padX && y >= padY && y < src.Height - 1 - padY)
                {
                    double diff = Response(src, x, y, nx, ny, 0, probe);
                    directional += Math.Clamp(diff / Math.Max(model.Minimum, pt.Broad * .5), 0, 1);
                }
            }
            double reachX = (limit + sharp + inc) * Math.Abs(nx) + .01, reachY = (limit + sharp + inc) * Math.Abs(ny) + .01;
            bool safe = x >= reachX && x < src.Width - 1 - reachX && y >= reachY && y < src.Height - 1 - reachY;
            double best = 0, displacement = 0, peak = 0;
            for (double trial = -limit; trial <= limit; trial += inc)
            {
                if (!safe)
                {
                    double tx = x + trial * nx, ty = y + trial * ny, ex = (inc + sharp) * Math.Abs(nx) + .01, ey = (inc + sharp) * Math.Abs(ny) + .01;
                    if (tx < ex || tx >= src.Width - 1 - ex || ty < ey || ty >= src.Height - 1 - ey) continue;
                }
                double response = Response(src, x, y, nx, ny, trial, sharp);
                if (response < model.Minimum * .52) continue;
                double merit = response / (1 + .65 * trial * trial / (radius * radius));
                if (merit > best) { best = merit; displacement = trial; peak = response; }
            }
            if (best == 0) continue;
            double l = Response(src, x, y, nx, ny, displacement - inc, sharp), r = Response(src, x, y, nx, ny, displacement + inc, sharp);
            if (peak < l || peak < r)
            {
                if (Math.Abs(displacement) >= limit - .001) continue;
                displacement += l > r ? -inc * .7 : inc * .7;
            }
            else displacement += inc * Peak(l, peak, r);
            double error = Math.Max(0, Math.Abs(displacement) - (scoreOnly ? tolerance : 0));
            double q = Math.Min(1, peak / Math.Max(1, model.Minimum)) / (1 + error * error / (distanceScale * distanceScale));
            if (scoreOnly)
            {
                double px = x + displacement * nx, py = y + displacement * ny;
                if (px >= 2 && py >= 2 && px < src.Width - 3 && py < src.Height - 3)
                {
                    double tangent = Response(src, px, py, -ny, nx, 0, 1.1);
                    q *= peak / Math.Sqrt(peak * peak + tangent * tangent);
                }
                support += q;
                continue;
            }
            double j = (nx * ry - ny * rx) / modelRadius;
            a += nx * nx * q; b += nx * ny * q; d += nx * j * q; e += ny * ny * q; f += ny * j * q; g += j * j * q;
            u += nx * displacement * q; v += ny * displacement * q; z += j * displacement * q;
            weight += q;
        }
        if (scoreOnly)
        {
            // 仅在允许局部形变时，按两个精细尺度权重和一个粗尺度权重合并。
            // 局部明暗必须与训练特征一致，噪声和宽色带本身不能替代真实边沿。
            double fine = support / n;
            double score = reliable >= Math.Max(12, .3 * n) ? Math.Cbrt(fine * fine * (directional / reliable)) : fine;
            return pose with { Score = Math.Clamp(score, 0, 1) };
        }
        if (weight < 3) return pose with { Score = 0 };
        double regularizer = .001 * weight;
        a += regularizer; e += regularizer; g += regularizer;
        double det = a * (e * g - f * f) - b * (b * g - d * f) + d * (b * f - e * d);
        if (Math.Abs(det) < 1e-9) return pose;
        double dx = ((e * g - f * f) * u + (d * f - b * g) * v + (b * f - e * d) * z) / det;
        double dy = ((d * f - b * g) * u + (a * g - d * d) * v + (b * d - a * f) * z) / det;
        double da = ((b * f - e * d) * u + (b * d - a * f) * v + (a * e - b * b) * z) / det / Math.Max(1, model.Radius);
        return new Pose(pose.X + Math.Clamp(dx, -radius, radius), pose.Y + Math.Clamp(dy, -radius, radius),
            ConstrainAngle(pose.Angle + Math.Clamp(da, -.16, .16), from, length), weight / n);
    }
    private static bool Overlaps(Pose a, Pose b, Shape model, double threshold)
    {
        RotatedRect Box(Pose p)
        {
            var r = model.Edges;
            double cx = (r.W - 1) * .5 + r.X - model.OriginX, cy = (r.H - 1) * .5 + r.Y - model.OriginY;
            double c = Math.Cos(p.Angle), s = Math.Sin(p.Angle);
            return new RotatedRect(new Point2f((float)(p.X + cx * c + cy * s), (float)(p.Y + cy * c - cx * s)),
                new Size2f(r.W, r.H), (float)(-p.Angle * 180 / Math.PI));
        }
        if (Math.Abs(a.X - b.X) < 2 && Math.Abs(a.Y - b.Y) < 2 && Math.Abs(Math.IEEERemainder(a.Angle - b.Angle, Math.Tau)) < .025) return true;
        var hit = Cv2.RotatedRectangleIntersection(Box(a), Box(b), out Point2f[] polygon);
        if (hit == RectanglesIntersectTypes.None || polygon.Length < 3) return false;
        return Cv2.ContourArea(polygon) > threshold * model.Edges.W * model.Edges.H;
    }
    private static List<Pose> Match(O input, Shape shape, double from, double length, double floor, int count,
        double overlap, V subpixel, int levels, double greed)
    {
        var clock = new MatchClock(shape.Timeout);
        using var image = GrayBytes(input);
        if (input.Domain?.Empty == true || image.Width < 6 || image.Height < 6) return [];
        image.GetArray(out byte[] data);
        var src = new Scan(data, image.Width, image.Height, input.Domain);
        bool Allowed(Pose p) => p.X >= 0 && p.Y >= 0 && p.X < src.Width && p.Y < src.Height &&
            (src.Domain == null || src.Domain.Contains(Round(p.X), Round(p.Y)));
        int tolerance = 0;
        if (subpixel.Length > 1) int.TryParse(subpixel.Text(1).Split(' ').Last(), out tolerance);
        tolerance = Math.Clamp(tolerance, 0, 32);
        int points = subpixel.S switch { "least_squares_very_high" => 3600, "least_squares_high" => 2400, _ => 1300 };
        double finalRadius = Math.Max(3, tolerance + 2);
        int[] signs = shape.Polarity == "ignore_global_polarity" ? [1, -1] : [1];
        var result = new List<Pose>();
        void Record(Pose pose)
        {
            if (!Allowed(pose) || pose.Score < floor || pose.Score <= 0) return;
            pose = pose with { Angle = Math.IEEERemainder(pose.Angle, Math.Tau) };
            if (result.Any(p => p.Score >= pose.Score && Overlaps(pose, p, shape, overlap))) return;
            result.RemoveAll(p => Overlaps(pose, p, shape, overlap)); result.Add(pose);
        }
        double zero = ConstrainAngle(0, from, length);
        if (Math.Abs(Math.IEEERemainder(zero, Math.Tau)) < 1e-7 && count == 1)
        {
            var initial = new Pose(shape.OriginX, shape.OriginY, zero);
            if (Allowed(initial)) foreach (int sign in signs)
                {
                    var direct = Align(src, shape, initial, from, length, finalRadius, points, sign, true, tolerance);
                    if (direct.Score >= .985 && shape.Pivot == null) { Record(direct); if (result.Count > 0) { clock.Check(); return result; } }
                    // 小搜索窗常用于已粗定位的精密对位。保留基准附近的精细候选，防止重复线路在粗层跳到相邻周期。
                    if (src.Domain is { } local && Math.Max(local.W, local.H) <= Math.Max(48, shape.Radius * .65))
                    {
                        clock.Check();
                        var fine = initial;
                        for (int iter = 0; iter < 8; iter++)
                        {
                            var next = Align(src, shape, fine, from, length, iter < 3 ? 6 : 3, iter < 3 ? 550 : 900, sign, false, 0);
                            double change = Math.Abs(next.X - fine.X) + Math.Abs(next.Y - fine.Y) + shape.Radius * Math.Abs(next.Angle - fine.Angle);
                            fine = next;
                            if (fine.Score < .06 || iter >= 3 && change < .01) break;
                        }
                        if (Allowed(fine) && fine.Score >= .06)
                        {
                            if (subpixel.S == "none") fine = fine with { X = Round(fine.X), Y = Round(fine.Y) };
                            Record(Align(src, shape, fine, from, length, finalRadius, points, sign, true, tolerance));
                        }
                    }
                }
        }
        var candidates = Coarse(image, src.Domain, shape, from, length, count, levels, greed, clock, out double scale);
        double broad = Math.Clamp(2.3 * scale + shape.Radius * .045, 4, 125);
        foreach (var seed in candidates)
        {
            clock.Check();
            foreach (int sign in signs)
            {
                Pose now = seed;
                for (int step = 0; step < 11; step++)
                {
                    double span = step < 2 ? broad : step < 4 ? Math.Max(4, broad * .55) : step < 6 ? Math.Max(3, broad * .25) : step < 8 ? 4 : 3;
                    int sampleCount = step < 4 ? 185 : step < 8 ? 320 : Math.Min(points, 900);
                    var next = Align(src, shape, now, from, length, span, sampleCount, sign, false, 0);
                    double change = Math.Abs(next.X - now.X) + Math.Abs(next.Y - now.Y) + shape.Radius * Math.Abs(next.Angle - now.Angle);
                    now = next;
                    if (now.Score < .07 || step >= 8 && change < .01) break;
                    if (step == 4 && now.Score < .16 && seed.Score < candidates[0].Score * .72) break;
                }
                if (!Allowed(now) || now.Score < .06) continue;
                if (subpixel.S == "none") now = now with { X = Round(now.X), Y = Round(now.Y) };
                var measured = Align(src, shape, now, from, length, finalRadius, points, sign, true, tolerance);
                Record(measured);
            }
            if (count == 1 && result.Any(r => r.Score > .99)) break;
        }
        if (shape.Pivot is { } pivot && length > 1e-6 && subpixel.S != "none")
        {
            foreach (var hit in result.OrderByDescending(p => p.Score).Take(count).ToArray())
                foreach (int sign in signs) Record(AdjustCircular(src, shape, hit, pivot, from, length, sign, points, tolerance, clock));
        }
        clock.Check();
        return result.OrderByDescending(p => p.Score).Take(count).ToList();
    }
    public static void FindShapeModel(O input, V model, V from, V extent, double minScore, int requested, double overlap, V subpixel,
        int levels, double greed, out V rows, out V columns, out V angles, out V scores)
    {
        var s = model.Require<Shape>();
        var hits = Match(input, s, from.D, Math.Clamp(extent.D, 0, Math.Tau), minScore, Math.Clamp(requested, 1, 101), overlap, subpixel, levels, greed);
        // 匹配内部迭代的是像素中心。流程储存的是刚体变换原点，旋转时须补偿半像素中心。
        rows = hits.Select(p => p.Y + .5 * (1 - Math.Cos(p.Angle) + Math.Sin(p.Angle))).ToArray();
        columns = hits.Select(p => p.X + .5 * (1 - Math.Cos(p.Angle) - Math.Sin(p.Angle))).ToArray();
        angles = hits.Select(p => p.Angle).ToArray(); scores = hits.Select(p => p.Score).ToArray();
    }

}
