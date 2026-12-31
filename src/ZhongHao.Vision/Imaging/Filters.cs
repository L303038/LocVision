using System.IO;
using OpenCvSharp;
using V = LocVision.Imaging.VisionValues;
using O = LocVision.Imaging.VisionObject;

namespace LocVision.Imaging;

public static partial class VisionOps
{
    public static void ScaleImage(O input, out O output, V scale, V offset)
    {
        var m = new Mat(); input.Image.ConvertTo(m, -1, scale.D, offset.D); output = input.With(m);
    }
    public static void ScaleImageMax(O input, out O output)
    {
        using var mask = input.Domain?.Fit(input.Image.Width, input.Image.Height) ?? new Mat();
        using var pixels = input.Image.Reshape(1);
        double lo, hi;
        if (input.Image.Channels() == 1) Cv2.MinMaxLoc(pixels, out lo, out hi, out _, out _, mask);
        else Cv2.MinMaxLoc(pixels, out lo, out hi, out _, out _);
        double scale = hi <= lo ? 1 : 255 / (hi - lo);
        var result = new Mat();
        input.Image.ConvertTo(result, MatType.CV_8U, scale, hi <= lo ? 0 : -lo * scale);
        output = input.With(result);
    }
    public static void AddImage(O a, O b, out O result, double scale, double offset)
    {
        var m = new Mat(); Cv2.AddWeighted(a.Image, scale, b.Image, scale, offset, m); result = a.With(m);
    }
    public static void MaxImage(O a, O b, out O result)
    {
        var m = new Mat(); Cv2.Max(a.Image, b.Image, m); result = a.With(m);
    }
    public static void AbsDiffImage(O a, O b, out O result, double scale)
    {
        var m = new Mat(); Cv2.Absdiff(a.Image, b.Image, m);
        if (scale != 1) m.ConvertTo(m, -1, scale); result = a.With(m);
    }
    public static void InvertImage(O a, out O result)
    {
        var m = new Mat();
        a.Image.ConvertTo(m, -1, -1, a.Image.Depth() == 2 ? 65535 : a.Image.Depth() == 0 ? 255 : 0);
        result = a.With(m);
    }
    public static void AddNoiseWhite(O input, out O output, double amplitude, int? seed = null)
    {
        using var noise = new Mat(input.Image.Size(), MatType.CV_32FC(input.Image.Channels()));
        if (seed is int initial)
        {
            var rng = new Random(initial);
            var samples = new float[checked(noise.Rows * noise.Cols * noise.Channels())];
            for (int i = 0; i < samples.Length; i++) samples[i] = (float)((rng.NextDouble() * 2 - 1) * amplitude);
            using var flat = noise.Reshape(1);
            flat.SetArray(samples);
        }
        else Cv2.Randu(noise, Scalar.All(-amplitude), Scalar.All(amplitude));
        var m = new Mat(); Cv2.Add(input.Image, noise, m, dtype: input.Image.Depth());
        output = input.With(m);
    }
    private static int MaskSize(int n)
    {
        if (n is < 1 or > 4095) throw new VisionException("滤波窗口大小应为 1 至 4095。");
        return n;
    }
    public static void GaussFilter(O input, out O output, int size)
    {
        int n = MaskSize(size | 1);
        var m = new Mat(); Cv2.GaussianBlur(input.Image, m, new Size(n, n), 0);
        output = input.With(m);
    }
    public static void MedianImage(O input, out O output, string shape, int radius, string border)
    {
        int n = MaskSize(checked(2 * radius + 1));
        if (n == 1) { output = input.CopyObj(1, 1); return; }
        if (n > 255) throw new VisionException("中值滤波半径过大。");
        using var padded = new Mat();
        Cv2.CopyMakeBorder(input.Image, padded, radius, radius, radius, radius, BorderTypes.Reflect101);
        if (shape == "circle") { output = input.With(MedianDisk(padded, radius)); return; }
        using var filtered = new Mat(); Cv2.MedianBlur(padded, filtered, n);
        using var view = new Mat(filtered, new Rect(radius, radius, input.Image.Width, input.Image.Height));
        output = input.With(view.Clone());
    }
    public static void MeanImage(O input, out O output, int width, int height)
    {
        var m = new Mat(); Cv2.Blur(input.Image, m, new Size(MaskSize(width), MaskSize(height)));
        output = input.With(m);
    }
    public static void Emphasize(O input, out O output, int width, int height, double factor)
    {
        MeanImage(input, out var mean, width, height);
        using (mean) { var result = new Mat(); Cv2.AddWeighted(input.Image, 1 + factor, mean.Image, -factor, 0, result); output = input.With(result); }
    }
    public static void DeviationImage(O input, out O output, int width, int height)
    {
        var size = new Size(MaskSize(width), MaskSize(height));
        using var f = new Mat(); input.Image.ConvertTo(f, MatType.CV_32F);
        using var mean = new Mat(); Cv2.Blur(f, mean, size);
        Cv2.Multiply(f, f, f); Cv2.Blur(f, f, size);
        Cv2.Multiply(mean, mean, mean); Cv2.Subtract(f, mean, f);
        Cv2.Max(f, 0, f); Cv2.Sqrt(f, f);
        var m = new Mat(); f.ConvertTo(m, input.Image.Type(), 2);
        output = input.With(m);
    }
    private static O GrayMorph(O input, int height, int width, MorphTypes operation)
    {
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(MaskSize(width), MaskSize(height)));
        var result = new Mat();
        Cv2.MorphologyEx(input.Image, result, operation, kernel, borderType: BorderTypes.Reflect101);
        return input.With(result);
    }
    public static void GrayErosionRect(O input, out O output, int height, int width) => output = GrayMorph(input, height, width, MorphTypes.Erode);
    public static void GrayDilationRect(O input, out O output, int height, int width) => output = GrayMorph(input, height, width, MorphTypes.Dilate);
    public static void GrayOpeningRect(O input, out O output, int height, int width) => output = GrayMorph(input, height, width, MorphTypes.Open);
    public static void GrayClosingRect(O input, out O output, int height, int width) => output = GrayMorph(input, height, width, MorphTypes.Close);

    private static RegionMask Restrict(Mat binary, O input)
    {
        if (input.Domain == null) return new RegionMask(binary);
        using (binary)
        {
            var d = input.Domain;
            if (d.Empty) return new();
            using var view = new Mat(binary, d.Bounds);
            var masked = new Mat(); Cv2.BitwiseAnd(view, d.Pixels, masked);
            return new(masked, d.X, d.Y);
        }
    }
    public static void Threshold(O input, out O result, V min, V max)
    {
        var m = new Mat();
        // 8/16 位 InRange 的边界要在整数可表示范围内。传入 float.MaxValue 会在内部转换时溢出。
        double lower = min.IsText && min.S == "min" ? double.NegativeInfinity : min.D;
        double upper = max.IsText && max.S == "max" ? double.PositiveInfinity : max.D;
        if (input.Image.Depth() < 5)
        {
            lower = Math.Ceiling(Math.Clamp(lower, int.MinValue + 1d, int.MaxValue - 1d));
            upper = Math.Floor(Math.Clamp(upper, int.MinValue + 1d, int.MaxValue - 1d));
        }
        else
        {
            lower = Math.Max(lower, -float.MaxValue); upper = Math.Min(upper, float.MaxValue);
        }
        Cv2.InRange(input.Image, Scalar.All(lower), Scalar.All(upper), m);
        result = new O(Restrict(m, input));
    }
    public static void BinaryThreshold(O input, out O output, string method, string mode, out V threshold)
    {
        if (method != "max_separability") throw new VisionException("不支持的直方图分割方式。");
        using var mask = input.Domain?.Fit(input.Image.Width, input.Image.Height) ?? new Mat();
        int bins = input.Image.Depth() == 2 ? 65536 : 256;
        using var hist = new Mat();
        Cv2.CalcHist([input.Image], [0], mask, hist, 1, [bins], [new Rangef(0, bins)]);
        hist.GetArray(out float[] data);
        // 仅对有效域内的像素执行 Otsu，不能把屏蔽区当成黑色背景计入直方图。
        double total = 0, weighted = 0, below = 0, partial = 0, best = -1;
        int cut = 0;
        for (int i = 0; i < bins; i++) { total += data[i]; weighted += i * data[i]; }
        for (int i = 0; i < bins; i++)
        {
            below += data[i]; partial += data[i] * i;
            if (below == 0) continue;
            if (below == total) break;
            double difference = partial / below - (weighted - partial) / (total - below);
            double objective = below * (total - below) * difference * difference;
            if (objective > best) { cut = i; best = objective; }
        }
        threshold = cut;
        if (best <= 0) { GenEmptyRegion(out output); return; }
        Threshold(input, out output, mode == "dark" ? 0 : cut + 1, mode == "dark" ? cut : bins - 1);
    }
    public static void DynThreshold(O image, O reference, out O result, double contrast, string mode)
    {
        using var diff = new Mat();
        Cv2.Subtract(image.Image, reference.Image, diff, dtype: MatType.CV_32F);
        var binary = new Mat();
        switch (mode)
        {
            case "dark": Cv2.InRange(diff, Scalar.All(-float.MaxValue), Scalar.All(-contrast), binary); break;
            case "light": Cv2.InRange(diff, Scalar.All(contrast), Scalar.All(float.MaxValue), binary); break;
            case "equal":
            case "not_equal":
                Cv2.InRange(diff, Scalar.All(-contrast), Scalar.All(contrast), binary);
                if (mode == "not_equal") Cv2.BitwiseNot(binary, binary);
                break;
            default: binary.Dispose(); throw new VisionException("不支持的动态阈值模式 " + mode);
        }
        if (reference.Domain != null)
        {
            using var roi = reference.Domain.Fit(diff.Width, diff.Height); Cv2.BitwiseAnd(binary, roi, binary);
        }
        result = new O(Restrict(binary, image));
    }

}
