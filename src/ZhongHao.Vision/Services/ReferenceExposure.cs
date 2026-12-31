using LocVision.Imaging;

namespace ZhongHao.Vision.Services;

internal static class ReferenceExposure
{
    internal static (double Gain, double Offset) Estimate(VisionObject reference, VisionObject tested, int width, int height, int margin,
        VisionObject? valid = null)
    {
        int border = Math.Max(margin, Math.Min(width, height) / 12);
        int usableWidth = width - 2 * border, usableHeight = height - 2 * border;
        if (usableWidth < 8 || usableHeight < 8) return (1, 0);
        VisionOps.GetImageType(reference, out VisionValues refType);
        VisionOps.GetImageType(tested, out VisionValues testType);
        using (refType)
        using (testType)
        {
            if (refType.S != "byte" || testType.S != "byte")
                throw new InvalidOperationException("曝光补偿需要 8 位检测通道。");
        }

        int nx = Math.Min(36, usableWidth), ny = Math.Min(36, usableHeight);
        int[] rows = new int[nx * ny], columns = new int[rows.Length];
        for (int y = 0; y < ny; y++)
        for (int x = 0; x < nx; x++)
        {
            rows[y * nx + x] = border + (2 * y + 1) * usableHeight / (2 * ny);
            columns[y * nx + x] = border + (2 * x + 1) * usableWidth / (2 * nx);
        }

        using var rowTuple = new VisionValues(rows);
        using var colTuple = new VisionValues(columns);
        if (valid is null) return EstimateAt(rowTuple, colTuple);
        // Avoid padded pixels when the reference was mapped onto a differently sized canvas.
        VisionOps.GenRegionPoints(out VisionObject sampleRegion, rowTuple, colTuple);
        using var sites = sampleRegion;
        VisionOps.Intersection(sites, valid, out VisionObject inside);
        using var eligible = inside;
        VisionOps.GetRegionPoints(eligible, out VisionValues validRows, out VisionValues validColumns);
        using (validRows)
        using (validColumns)
            return validRows.Length >= 32 ? EstimateAt(validRows, validColumns) : (1, 0);

        (double Gain, double Offset) EstimateAt(VisionValues sampleRows, VisionValues sampleColumns)
        {
            VisionOps.GetGrayval(reference, sampleRows, sampleColumns, out VisionValues referenceSamples);
            using (referenceSamples)
            {
                VisionOps.GetGrayval(tested, sampleRows, sampleColumns, out VisionValues testedSamples);
                using (testedSamples)
                    return Fit(referenceSamples.LArr, testedSamples.LArr);
            }
        }
    }

    private static (double Gain, double Offset) Fit(long[] reference, long[] tested)
    {
        var (gain, offset, _) = FitSamples(double.PositiveInfinity, 1, 0);
        if (gain == 0)
        {
            long[] differences = new long[reference.Length];
            for (int i = 0; i < differences.Length; i++) differences[i] = tested[i] - reference[i];
            Array.Sort(differences);
            double shift = differences[differences.Length / 2];
            return Math.Abs(shift) is >= 3 and <= 96 ? (1, shift) : (1, 0);
        }
        for (int i = 0; i < 2; i++)
        {
            // 局部缺陷或反光不能作为全图曝光变化的依据。
            var (nextGain, nextOffset, samples) = FitSamples(14, gain, offset);
            if (samples < 0.7 * reference.Length) return (1, 0);
            if (nextGain == 0) break;
            (gain, offset) = (nextGain, nextOffset);
        }
        if (gain is < 0.30 or > 1.75 || Math.Abs(offset) > 96) return (1, 0);
        return Math.Abs(gain - 1) < 0.025 && Math.Abs(offset) < 3 ? (1, 0) : (gain, offset);

        (double Gain, double Offset, int Count) FitSamples(double maxError, double centerGain, double centerOffset)
        {
            double r = 0, t = 0, rr = 0, rt = 0;
            int count = 0;
            for (int i = 0; i < reference.Length; i++)
            {
                long a = reference[i], b = tested[i];
                if (Math.Abs(b - centerGain * a - centerOffset) > maxError) continue;
                r += a;
                t += b;
                rr += a * a;
                rt += a * b;
                count++;
            }
            if (count == 0) return (0, 0, 0);
            double variation = rr - r * r / count;
            if (variation < 100 * count) return (0, 0, count);
            double slope = (rt - r * t / count) / variation;
            return (slope, (t - slope * r) / count, count);
        }
    }
}
