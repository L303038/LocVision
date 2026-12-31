using OpenCvSharp;

namespace LocVision.Imaging;

public static partial class VisionOps
{
    // 圆形半径 1 的邻域是十字形。普通 3×3 方形中值会裁掉直角处的 4 个像素。
    private static Mat MedianCross(Mat padded)
    {
        int w = padded.Width - 2, h = padded.Height - 2;
        Mat Plane(int x, int y) => new(padded, new Rect(x, y, w, h));
        using var left = Plane(0, 1); using var right = Plane(2, 1);
        using var up = Plane(1, 0); using var down = Plane(1, 2); using var center = Plane(1, 1);
        using var smaller = new Mat(); using var larger = new Mat(); using var temp = new Mat();
        Cv2.Min(left, right, smaller); Cv2.Min(up, down, temp); Cv2.Max(smaller, temp, smaller);
        Cv2.Max(left, right, larger); Cv2.Max(up, down, temp); Cv2.Min(larger, temp, larger);
        Cv2.Min(smaller, larger, temp); Cv2.Max(smaller, larger, larger);
        Cv2.Min(center, larger, larger);
        var result = new Mat(); Cv2.Max(temp, larger, result);
        return result;
    }

    private static Mat MedianDisk(Mat padded, int radius)
    {
        if (radius == 1) return MedianCross(padded);
        int w = padded.Width - radius * 2, h = padded.Height - radius * 2, n = radius * 2 + 1;
        int[] sides = Enumerable.Range(-radius, n).Select(j => (int)Math.Sqrt(radius * radius - j * j)).ToArray();
        int count = sides.Sum(i => i * 2 + 1);
        if (padded.Channels() != 1) throw new VisionException("大半径圆形中值滤波需要先提取单通道。");
        var settings = new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 4) };
        int stride = padded.Width;
        if (padded.Depth() != 0)
        {
            using var numeric = new Mat(); padded.ConvertTo(numeric, MatType.CV_32F);
            numeric.GetArray(out float[] pixels); var output = new float[w * h];
            Parallel.For(0, h, settings, y =>
            {
                var values = new float[count];
                for (int x = 0; x < w; x++)
                {
                    int i = 0;
                    for (int j = 0; j < n; j++)
                    {
                        int width = sides[j] * 2 + 1;
                        Array.Copy(pixels, (y + j) * stride + x + radius - sides[j], values, i, width);
                        i += width;
                    }
                    Array.Sort(values); output[y * w + x] = values[count / 2];
                }
            });
            using var plane = Mat.FromPixelData(h, w, MatType.CV_32FC1, output);
            var converted = new Mat(); plane.ConvertTo(converted, padded.Type()); return converted;
        }
        // 逐行滑动直方图；只更新圆盘两侧进出窗口的像素。
        padded.GetArray(out byte[] src); var dst = new byte[w * h];
        Parallel.For(0, h, settings, y =>
        {
            Span<int> bins = stackalloc int[256]; Span<int> groups = stackalloc int[16];
            bins.Clear(); groups.Clear();
            for (int j = 0; j < n; j++)
            {
                int middle = (y + j) * stride + radius;
                for (int k = middle - sides[j]; k <= middle + sides[j]; k++) { int v = src[k]; bins[v]++; groups[v >> 4]++; }
            }
            for (int x = 0; x < w; x++)
            {
                int k = count / 2, group = 0;
                while (k >= groups[group]) k -= groups[group++];
                int v = group * 16;
                while (k >= bins[v]) k -= bins[v++];
                dst[y * w + x] = (byte)v;
                if (x + 1 == w) break;
                for (int j = 0; j < n; j++)
                {
                    int middle = (y + j) * stride + radius + x;
                    int a = src[middle - sides[j]], b = src[middle + sides[j] + 1];
                    if (a == b) continue;
                    bins[a]--; groups[a >> 4]--; bins[b]++; groups[b >> 4]++;
                }
            }
        });
        using var data = Mat.FromPixelData(h, w, MatType.CV_8UC1, dst);
        return data.Clone();
    }
}
