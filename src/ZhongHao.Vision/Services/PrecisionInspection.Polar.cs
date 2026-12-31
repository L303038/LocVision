using ZhongHao.Vision.Models;

using K = ZhongHao.Vision.Models.FlowNodeKind;

namespace ZhongHao.Vision.Services;

internal sealed partial class PrecisionInspection
{
    private const int PolarSamples = 1440;
    private readonly record struct PolarResult(int Spots, int Breaks, int Offsets, bool Poor);

    // Unwrap a band around the located centre. Compare each position with both angular neighbours
    // at the same radius. This rejects the ordinary radial brightness changes between turns.
    private PolarResult InspectPolar(Ring c, double start, double end, bool bore, Func<int, bool>? excluded)
    {
        bool dark = node.Kind == K.RingDarkSpot;
        bool ridge = node.Kind is K.RidgeBreak or K.RidgeDisplacement;
        if (!dark && !ridge) return default;
        const int n = PolarSamples;
        int inner = (int)Math.Ceiling(c.R * start), outer = (int)Math.Floor(c.R * end);
        int size = outer - inner + 1;
        if (size is < 8 or > 2048) throw new ArgumentException("展开环带宽度需在 8～2048 像素之间。");
        double arc = Math.Tau * (inner + outer) * .5 / n;
        int hop = Math.Clamp((int)Math.Round(Num("reach", 3, 200) / arc), 2, n / 12);
        int darkLevel = dark ? Int("darkLevel") : 0, contrast = dark ? Int("darkContrast", 1) : 0;
        double darkSize = dark ? Num("darkSize", 1, 1000000) : 1;
        int bright = ridge ? Int("ridgeLevel", 1) : 0, loss = ridge ? Int("ridgeLoss", 1) : 0;
        int shift = ridge ? Int("ridgeShift", 3, 50) : 0;
        double ridgeArea = ridge ? Num("ridgeArea", 1, 1000000) : 1;
        int length = n * size;
        // Every valid row is fully written. Never read excluded rows or pooled tails.
        using var samples = new Plane(length);
        var gray = samples.Data;
        var valid = new bool[n];
        var cos = new double[n];
        var sin = new double[n];
        int visible = 0;
        for (int i = 0; i < n; i++)
        {
            if (i % 64 == 0) token.ThrowIfCancellationRequested();
            double a = Math.Tau * i / n;
            double x = cos[i] = Math.Cos(a), y = sin[i] = Math.Sin(a);
            if (excluded?.Invoke(i) == true) continue;
            bool hasPeak = false;
            for (int k = 0; k < size; k++)
            {
                int u = (int)Math.Round(c.X + x * (k + inner)), v = (int)Math.Round(c.Y + y * (k + inner));
                if (u < 0 || v < 0 || u >= w || v >= h) throw new ArgumentException("检测环带超出画面。");
                byte value = gray[i * size + k] = pixels[v * w + u];
                if (value >= bright) hasPeak = true;
            }
            valid[i] = true;
            if (hasPeak) visible++;
        }
        using var marks = new Plane(length);
        var mask = marks.Data;
        Array.Clear(mask, 0, length);
        for (int i = 0; i < n; i++)
        {
            int left = (i - hop + n) % n, right = (i + hop) % n;
            if (!valid[i] || !valid[left] || !valid[right]) continue;
            int l = left * size, r = right * size;
            for (int k = 2; k < size - 2; k++)
            {
                int pos = i * size + k;
                int shoulder = Math.Min(gray[l + k], gray[r + k]);
                int value = gray[pos];
                if (dark && value <= darkLevel && shoulder - value >= contrast) mask[pos] = 1;
                if (!ridge || shoulder < bright || shoulder - value < loss) continue;
                int local = Math.Max(Math.Max(gray[pos - 1], gray[pos + 1]), Math.Max(gray[pos - 2], gray[pos + 2]));
                if (shoulder - local < loss) continue;
                // Require a real off-axis bright ridge near the interruption for an offset candidate.
                bool moved = false;
                for (int d = shift; d <= shift * 2 && !moved; d++)
                    moved = (k >= d && gray[pos - d] >= bright) || (k + d < size && gray[pos + d] >= bright);
                mask[pos] = moved ? (byte)3 : (byte)2;
            }
        }

        int spots = 0, breaks = 0, offsets = 0;
        var queue = new Queue<int>();
        // Eight-connected components in polar coordinates, including across the 0°/360° seam.
        for (int i = 0; i < length; i++)
        {
            if (mask[i] == 0) continue;
            token.ThrowIfCancellationRequested();
            int top = h, left = w, right = 0, bottom = 0, off = 0, interrupted = 0;
            double area = 0;
            void Enqueue(int p)
            {
                byte m = mask[p];
                if (m == 0) return;
                if (m >= 2) interrupted++;
                if (m == 3) off++;
                mask[p] = 0;
                queue.Enqueue(p);
            }
            Enqueue(i);
            while (queue.TryDequeue(out var p))
            {
                int j = p / size, k = p % size;
                double radius = inner + k;
                area += Math.Tau * radius / n;
                int x = (int)Math.Round(c.X + cos[j] * radius), y = (int)Math.Round(c.Y + sin[j] * radius);
                left = Math.Min(x, left); right = Math.Max(x, right); top = Math.Min(y, top); bottom = Math.Max(y, bottom);
                for (int q = -1; q <= 1; q++)
                {
                    int center = ((j + q + n) % n) * size + k;
                    // Outermost two columns are never marked, so neighbours stay inside this row.
                    Enqueue(center - 1); Enqueue(center); Enqueue(center + 1);
                }
            }
            if (area < (interrupted >= 2 ? ridgeArea : darkSize)) continue;
            if (interrupted >= 2)
            {
                bool offset = off * 2 >= interrupted;
                if (offset != (node.Kind == K.RidgeDisplacement)) continue;
                if (offset) offsets++; else breaks++;
            }
            else if (dark) spots++;
            else continue;
            int padding = Math.Max(1, (int)Math.Ceiling(arc / 2));
            Mark(new DefectBox(Math.Max(0, top - padding), Math.Max(0, left - padding),
                Math.Min(h - 1, bottom + padding), Math.Min(w - 1, right + padding)), interrupted >= 2 ? "red" : "orange");
        }
        if (dark) Value("darkSpots", spots);
        if (!ridge) return new(spots, 0, 0, false);
        double coverage = 100.0 * visible / n;
        if (node.Kind == K.RidgeBreak) Value("interruptions", breaks);
        if (node.Kind == K.RidgeDisplacement) Value("indentations", offsets);
        Value("visible", coverage);
        return new(spots, breaks, offsets, coverage < Num("visible", 0, 100));
    }
}
