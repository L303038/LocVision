using System.Runtime.InteropServices;
using LocVision.Imaging;

namespace ZhongHao.Vision.Services;

internal sealed class OcrImage
{
    private readonly byte[] _gray;
    private readonly int _threshold;
    private readonly bool _binary;
    private readonly bool _hasContrast;
    private readonly int[] _inkPerRow;

    public int Width { get; }
    public int Height { get; }

    public OcrImage(VisionObject image, string polarity, string processing, int manualThreshold)
    {
        VisionOps.GetImageType(image, out VisionValues type);
        using (type)
        {
            if (type.S == "byte")
                (_gray, Width, Height) = CopyBytes(image);
            else
            {
                VisionOps.GetDomain(image, out VisionObject domain);
                using (domain)
                {
                    VisionOps.MinMaxGray(domain, image, 0, out VisionValues min, out VisionValues max, out VisionValues range);
                    using (min)
                    using (max)
                    using (range)
                    {
                        double scale = range.D > 0 ? 255 / range.D : 1;
                        VisionOps.ScaleImage(image, out VisionObject scaled, scale, -min.D * scale);
                        using (scaled)
                        {
                            VisionOps.ConvertImageType(scaled, out VisionObject converted, "byte");
                            using (converted) (_gray, Width, Height) = CopyBytes(converted);
                        }
                    }
                }
            }
        }

        int[] histogram = new int[256];
        foreach (byte pixel in _gray) histogram[pixel]++;
        _hasContrast = Array.FindLastIndex(histogram, count => count > 0) -
            Array.FindIndex(histogram, count => count > 0) >= 12;
        _binary = processing is "AutoBinary" or "FixedBinary";
        _threshold = processing == "FixedBinary" ? manualThreshold : Otsu(histogram, _gray.Length);
        if (polarity == "Light" || (polarity == "Auto" && !DarkTextOnBorder(_threshold)))
        {
            for (int i = 0; i < _gray.Length; i++) _gray[i] = (byte)(255 - _gray[i]);
            _threshold = 254 - _threshold;
        }

        _inkPerRow = new int[Height];
        for (int row = 0; row < Height; row++)
        for (int col = 0; col < Width; col++)
            if (IsInk(col, row)) _inkPerRow[row]++;
    }

    internal readonly record struct Crop(int X, int Y, int Width, int Height);

    public IReadOnlyList<Crop> TextLines(bool multiple, bool tight)
    {
        var lines = new List<Crop>();
        if (!_hasContrast) return lines;
        int minPixels = Math.Max(1, Width / 240);
        int allowedGap = multiple ? Math.Clamp(Height / 36, 2, 8) : Height;
        int first = -1, last = -1;
        for (int row = 0; row < Height; row++)
        {
            if (_inkPerRow[row] < minPixels) continue;
            if (first >= 0 && row - last > allowedGap) AddLine(first, last);
            if (first < 0 || row - last > allowedGap) first = row;
            last = row;
        }
        if (first >= 0) AddLine(first, last);
        return lines;

        void AddLine(int from, int through)
        {
            int left = Width, right = -1, ink = 0;
            for (int y = from; y <= through; y++)
            for (int x = 0; x < Width; x++)
            {
                if (!IsInk(x, y)) continue;
                left = Math.Min(left, x);
                right = Math.Max(right, x);
                ink++;
            }
            int size = through - from + 1;
            if (ink < 5 || (!tight && size < 3) || (!tight && ink > 0.92 * Width * size)) return;
            int pad = tight ? 0 : Math.Clamp(size / 9, 2, 16);
            int x0 = Math.Max(0, left - pad), x1 = Math.Min(Width, right + 1 + pad);
            int y0 = Math.Max(0, from - pad), y1 = Math.Min(Height, through + 1 + pad);
            lines.Add(new Crop(x0, y0, x1 - x0, y1 - y0));
        }
    }

    public bool IsInk(int x, int y) => _gray[y * Width + x] <= _threshold;

    public float Sample(Crop crop, double x, double y)
    {
        x = Math.Clamp(x, 0, crop.Width - 1);
        y = Math.Clamp(y, 0, crop.Height - 1);
        int x0 = (int)x, y0 = (int)y;
        int x1 = Math.Min(x0 + 1, crop.Width - 1), y1 = Math.Min(y0 + 1, crop.Height - 1);
        double fx = x - x0, fy = y - y0;
        int upper = (crop.Y + y0) * Width + crop.X;
        int lower = (crop.Y + y1) * Width + crop.X;
        double a = Value(upper + x0) * (1 - fx) + Value(upper + x1) * fx;
        double b = Value(lower + x0) * (1 - fx) + Value(lower + x1) * fx;
        return (float)((a * (1 - fy) + b * fy) / 127.5 - 1);

        int Value(int i) => !_binary ? _gray[i] : _gray[i] <= _threshold ? 0 : 255;
    }

    private bool DarkTextOnBorder(int threshold)
    {
        int dark = 0, count = 0;
        for (int x = 0; x < Width; x++)
        {
            dark += (_gray[x] <= threshold ? 1 : 0) + (_gray[(Height - 1) * Width + x] <= threshold ? 1 : 0);
            count += 2;
        }
        for (int y = 1; y < Height - 1; y++)
        {
            dark += (_gray[y * Width] <= threshold ? 1 : 0) + (_gray[(y + 1) * Width - 1] <= threshold ? 1 : 0);
            count += 2;
        }
        return dark * 2 <= count;
    }

    private static (byte[] Data, int Width, int Height) CopyBytes(VisionObject image)
    {
        VisionOps.GetImagePointer1(image, out VisionValues pointer, out VisionValues type, out VisionValues width, out VisionValues height);
        using (pointer)
        using (type)
        using (width)
        using (height)
        {
            long size = (long)width.I * height.I;
            if (size > 16_000_000) throw new ArgumentException("字符 ROI 太大，请框选文字所在区域。");
            byte[] data = new byte[(int)size];
            Marshal.Copy(new IntPtr(pointer.L), data, 0, data.Length);
            return (data, width.I, height.I);
        }
    }

    private static int Otsu(int[] histogram, int count)
    {
        double sum = histogram.Select((n, gray) => (double)n * gray).Sum();
        double leftSum = 0, maximum = -1;
        int leftCount = 0, threshold = 127;
        for (int gray = 0; gray < 255; gray++)
        {
            leftCount += histogram[gray];
            leftSum += (double)histogram[gray] * gray;
            int rightCount = count - leftCount;
            if (leftCount == 0 || rightCount == 0) continue;
            double delta = leftSum / leftCount - (sum - leftSum) / rightCount;
            double separation = leftCount * (double)rightCount * delta * delta;
            if (separation > maximum)
            {
                maximum = separation;
                threshold = gray;
            }
        }
        return threshold;
    }
}
