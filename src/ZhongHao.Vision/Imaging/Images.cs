using System.IO;
using OpenCvSharp;
using V = LocVision.Imaging.VisionValues;
using O = LocVision.Imaging.VisionObject;

namespace LocVision.Imaging;

public static partial class VisionOps
{
    public static void Initialize()
    {
        // 多相机并发时避免每张图再占用所有内核。主动加载原生库，启动阶段即可报告缺少依赖。
        Cv2.SetNumThreads(Math.Clamp(Environment.ProcessorCount / 2, 1, 4));
        using var probe = new Mat(1, 1, MatType.CV_8UC1, Scalar.All(1));
        if (Cv2.CountNonZero(probe) != 1) throw new VisionException("无法初始化 OpenCV。");
    }
    private static int Round(double v) => checked((int)Math.Round(v, MidpointRounding.AwayFromZero));
    private static int VectorCount(params V[] vs)
    {
        if (vs.Any(v => v.Length == 0)) return 0;
        int n = vs.Max(v => v.Length);
        if (vs.Any(v => v.Length != 1 && v.Length != n)) throw new VisionException("图像坐标数组的长度不一致。");
        return n;
    }
    private static string TypeName(Mat m) => m.Depth() switch
    {
        0 => "byte",
        1 => "int1",
        2 => "uint2",
        3 => "int2",
        4 => "int4",
        5 => "real",
        6 => "real",
        _ => throw new VisionException("暂不支持该像素类型。")
    };
    private static MatType PixelType(string type) => type switch
    {
        "byte" => MatType.CV_8UC1,
        "int1" => MatType.CV_8SC1,
        "uint2" => MatType.CV_16UC1,
        "int2" => MatType.CV_16SC1,
        "int4" => MatType.CV_32SC1,
        "real" => MatType.CV_32FC1,
        _ => throw new VisionException("不支持的像素类型 " + type)
    };
    public static void CountObj(O input, out V result) => result = input.Count;
    public static void GetObjClass(O input, out V result) => result = Enumerable.Repeat(
        input.IsImage ? "image" : input.IsRegion ? "region" : "xld_cont", input.Count).ToArray();
    public static void GenEmptyObj(out O result) => result = new O(Array.Empty<RegionMask>());
    public static void CopyObj(O input, out O output, int start, int count) => output = input.CopyObj(start, count);
    public static void CopyImage(O input, out O output) => output = input.With(input.Image.Clone());
    public static void SelectObj(O input, out O output, V indices)
    {
        if (indices.Length == 1) { output = input.CopyObj(indices.I, 1); return; }
        var offsets = indices.DArr.Select(n => Round(n) - 1).ToArray();
        if (offsets.Any(i => i < 0 || i >= input.Count)) throw new VisionException("图像对象序号超出范围。");
        if (input.IsRegion) output = new O(offsets.Select(i => input.Regions[i].Share()).ToArray());
        else output = new O(offsets.Select(i => input.Curves[i]).ToArray());
    }
    public static void ConcatObj(O left, O right, out O output)
    {
        if (left.Count == 0) { output = right.CopyObj(1, -1); return; }
        if (right.Count == 0) { output = left.CopyObj(1, -1); return; }
        output = left.IsRegion ? new O(left.Regions.Concat(right.Regions).Select(r => r.Share()).ToArray())
            : new O(left.Curves.Concat(right.Curves).ToArray());
    }
    public static void GetImageSize(O input, out V width, out V height) { width = input.Image.Cols; height = input.Image.Rows; }
    public static void CountChannels(O input, out V channels) => channels = input.Image.Channels();
    public static void GetImageType(O input, out V type) => type = TypeName(input.Image);
    public static void GenImageConst(out O image, string type, V width, V height)
    {
        RegionMask.ValidateSize(width.I, height.I);
        image = new O(new Mat(height.I, width.I, PixelType(type), Scalar.All(0)));
    }
    public static void GenImage1(out O image, string type, V width, V height, V ptr)
    {
        RegionMask.ValidateSize(width.I, height.I);
        if (ptr.IP == IntPtr.Zero) throw new VisionException("相机返回了空的图像缓冲区。");
        using var src = Mat.FromPixelData(height.I, width.I, PixelType(type), ptr.IP);
        image = new O(src.Clone());
    }
    public static void GenImageInterleaved(out O image, V ptr, string order, int w, int h, int alignment,
        string type, int width, int height, int startRow, int startCol, int bits, int shift)
    {
        RegionMask.ValidateSize(w, h);
        if (ptr.IP == IntPtr.Zero || type != "byte" || order is not ("rgb" or "bgr") || bits is not (-1 or 8) || shift != 0)
            throw new VisionException("相机像素缓冲区或颜色格式不受支持。");
        long stride = alignment <= 1 ? w * 3L : ((w * 3L + alignment - 1) / alignment) * alignment;
        using var src = Mat.FromPixelData(h, w, MatType.CV_8UC3, ptr.IP, stride);
        using var slice = new Mat(src, new Rect(startCol, startRow, width, height));
        image = new O(order == "rgb" ? slice.CvtColor(ColorConversionCodes.RGB2BGR) : slice.Clone());
    }
    public static void GetImagePointer1(O image, out V ptr, out V type, out V width, out V height)
    {
        var m = image.Image;
        ptr = m.Channels() == 1 ? m.Data : image.Planes()[2].Data;
        type = TypeName(m); width = m.Cols; height = m.Rows;
    }
    public static void GetImagePointer3(O image, out V r, out V g, out V b, out V type, out V width, out V height)
    {
        var planes = image.Planes();
        if (planes.Length != 3) throw new VisionException("需要三通道图像。");
        r = planes[2].Data; g = planes[1].Data; b = planes[0].Data;
        type = TypeName(planes[0]); width = image.Image.Width; height = image.Image.Height;
    }
    public static void ReadImage(out O image, string path)
    {
        try
        {
            using var raw = Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Unchanged);
            if (raw.Empty()) throw new VisionException("无法解码或图像格式不受支持。");
            RegionMask.ValidateSize(raw.Width, raw.Height);
            image = raw.Channels() switch
            {
                1 or 3 => new O(RegionMask.Header(raw)),
                4 => new O(raw.CvtColor(ColorConversionCodes.BGRA2BGR)),
                _ => throw new VisionException("仅读取单通道、三通道或带透明度的图像。")
            };
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        { throw new VisionException($"读取图像失败 {path}。{e.Message}", inner: e); }
    }
    public static void WriteImage(O image, string format, V fill, string path)
    {
        var tokens = format.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var suffix = tokens[0] switch
        {
            "jpeg" or "jpg" => ".jpg",
            "png" => ".png",
            "tif" or "tiff" => ".tif",
            "bmp" => ".bmp",
            "webp" => ".webp",
            _ => throw new VisionException($"不支持保存为 {format}。")
        };
        if (!Path.HasExtension(path)) path += suffix;
        int[] parameters = [];
        if (tokens.Length > 1 && int.TryParse(tokens[1], out int n))
            parameters = suffix switch
            {
                ".png" => [(int)ImwriteFlags.PngCompression, Math.Clamp(n, 0, 9)],
                ".jpg" => [(int)ImwriteFlags.JpegQuality, Math.Clamp(n, 0, 100)],
                _ => []
            };
        using var m = image.Domain == null ? RegionMask.Header(image.Image) : new Mat(image.Image.Size(), image.Image.Type(), Scalar.All(fill.D));
        if (image.Domain != null)
        {
            using var mask = image.Domain.Fit(m.Width, m.Height);
            image.Image.CopyTo(m, mask);
        }
        if (!Cv2.ImEncode(suffix, m, out byte[] bytes, parameters)) throw new VisionException($"图像编码失败 {path}。");
        File.WriteAllBytes(path, bytes);
    }
    public static void Rgb1ToGray(O input, out O output) => output = input.Image.Channels() == 1 ?
        input.CopyObj(1, 1) : input.With(input.Image.CvtColor(ColorConversionCodes.BGR2GRAY));
    public static void AccessChannel(O input, out O output, V index)
    {
        int ch = input.Image.Channels() - index.I;
        if (ch < 0 || ch >= input.Image.Channels()) throw new VisionException($"当前图像没有第 {index.I} 个通道。");
        var plane = new Mat(); Cv2.ExtractChannel(input.Image, plane, ch); output = input.With(plane);
    }
    public static void Compose3(O r, O g, O b, out O output)
    {
        var m = new Mat(); Cv2.Merge([b.Image, g.Image, r.Image], m); output = r.With(m);
    }
    public static void Decompose3(O input, out O r, out O g, out O b)
    {
        if (input.Image.Channels() != 3) throw new VisionException("需要 RGB 彩色图像。");
        Cv2.Split(input.Image, out Mat[] channels);
        r = input.With(channels[2]); g = input.With(channels[1]); b = input.With(channels[0]);
    }
    public static void TransFromRgb(O r, O g, O b, out O h, out O s, out O v, string mode)
    {
        if (mode != "hsv") throw new VisionException("不支持的颜色空间 " + mode);
        Compose3(r, g, b, out var rgb);
        using (rgb)
        using (var hsv = rgb.With(rgb.Image.CvtColor(ColorConversionCodes.BGR2HSV_FULL)))
        {
            Cv2.Split(hsv.Image, out Mat[] c);
            h = r.With(c[0]); s = r.With(c[1]); v = r.With(c[2]);
        }
    }
    public static void ConvertImageType(O input, out O output, string type)
    {
        var m = new Mat(); input.Image.ConvertTo(m, PixelType(type)); output = input.With(m);
    }
    public static void GetGrayval(O image, V rows, V cols, out V values)
    {
        int n = VectorCount(rows, cols);
        using var m = image.Image.Reshape(1);
        int ch = image.Image.Channels();
        double[] a = new double[n * ch];
        for (int i = 0; i < n; i++)
        {
            int y = Round(rows.Number(i)), x = Round(cols.Number(i));
            if ((uint)x >= image.Image.Width || (uint)y >= m.Height) throw new VisionException($"采样点 ({x},{y}) 超出图像。");
            for (int j = 0; j < ch; j++)
            {
                int p = x * ch + ch - j - 1;
                a[i * ch + j] = m.Depth() switch
                {
                    0 => m.At<byte>(y, p),
                    1 => m.At<sbyte>(y, p),
                    2 => m.At<ushort>(y, p),
                    3 => m.At<short>(y, p),
                    4 => m.At<int>(y, p),
                    5 => m.At<float>(y, p),
                    6 => m.At<double>(y, p),
                    _ => throw new VisionException("无法读取此像素类型。")
                };
            }
        }
        values = a;
    }
    public static void FullDomain(O input, out O output) => output = new O(RegionMask.Header(input.Image));
    public static void GetDomain(O input, out O domain) => domain = new O(input.Domain?.Share() ??
        RegionMask.Rectangle(0, 0, input.Image.Width, input.Image.Height));
    public static void ReduceDomain(O input, O roi, out O output)
    {
        using var mask = Join(roi.Regions);
        using var part = mask.Clip(input.Frame);
        output = new O(RegionMask.Header(input.Image), input.Domain == null ? part.Share() : Common(input.Domain, part));
    }
    public static void CropRectangle1(O input, out O output, V r1, V c1, V r2, V c2)
    {
        var area = Rect.Intersect(input.Frame, new Rect(c1.I, r1.I, c2.I - c1.I + 1, r2.I - r1.I + 1));
        if (area.Width <= 0 || area.Height <= 0) throw new VisionException("裁剪区域超出图像。");
        using var view = new Mat(input.Image, area);
        using var d = input.Domain?.Clip(area);
        output = new O(view.Clone(), d?.Share(-area.X, -area.Y));
    }
    public static void CropRectangle2(O input, out O output, double row, double col, double angle, double a, double b, string align, string interpolation)
    {
        int w = Round(a * 2) + 1, h = Round(b * 2) + 1;
        RegionMask.ValidateSize(w, h);
        double c = Math.Cos(angle), s = Math.Sin(angle);
        using var trans = AffineMatrix(c, s, col - a * c - b * s, -s, c, row + a * s - b * c);
        var result = new Mat();
        Cv2.WarpAffine(input.Image, result, trans, new Size(w, h), InterpolationFlags.Linear | InterpolationFlags.WarpInverseMap);
        output = new O(result);
    }
    public static void ZoomImageSize(O input, out O output, V width, V height, string mode)
    {
        int w = width.I, h = height.I;
        RegionMask.ValidateSize(w, h);
        var m = new Mat();
        var method = mode == "nearest_neighbor" ? InterpolationFlags.Nearest :
            mode == "constant" && w < input.Image.Width && h < input.Image.Height ? InterpolationFlags.Area : InterpolationFlags.Linear;
        Cv2.Resize(input.Image, m, new Size(w, h), 0, 0, method);
        if (input.Domain == null) { output = new O(m); return; }
        using var mask = input.Domain.Fit(input.Image.Width, input.Image.Height);
        var dest = new Mat();
        Cv2.Resize(mask, dest, m.Size(), 0, 0, InterpolationFlags.Nearest);
        output = new O(m, new RegionMask(dest));
    }
    public static void ZoomImageFactor(O input, out O output, double x, double y, string mode)
        => ZoomImageSize(input, out output, Round(x * input.Image.Width), Round(y * input.Image.Height), mode);
    public static void PaintGray(O foreground, O background, out O output)
    {
        var m = background.Image.Clone();
        using var mask = foreground.Domain?.Fit(m.Width, m.Height);
        if (mask == null) foreground.Image.CopyTo(m); else foreground.Image.CopyTo(m, mask);
        output = background.With(m);
    }
    public static void PaintRegion(O regions, O input, out O output, V gray, string mode)
    {
        CopyImage(input, out output);
        OverpaintRegion(output, regions, gray, mode);
    }
    public static void OverpaintRegion(O input, O regions, V gray, string mode)
    {
        if (mode != "fill") throw new VisionException("绘制区域时需要填充模式。");
        var color = input.Image.Channels() == 3 && gray.Length >= 3 ? new Scalar(gray.Number(2), gray.Number(1), gray.Number(0)) : Scalar.All(gray.D);
        foreach (var region in regions.Regions)
        {
            var a = Rect.Intersect(region.Bounds, input.Frame);
            if (a.Width <= 0 || a.Height <= 0) continue;
            using var local = region.Local(a);
            using var dest = new Mat(input.Image, a);
            dest.SetTo(color, local);
        }
    }
    public static void Intensity(O regions, O input, out V mean, out V deviation)
    {
        double[] averages = new double[regions.Count], dev = new double[regions.Count];
        for (int i = 0; i < regions.Count; i++)
        {
            var r = regions.Regions[i];
            var a = Rect.Intersect(r.Bounds, input.Frame);
            if (a.Width <= 0 || a.Height <= 0) continue;
            using var mask = r.Local(a);
            using var clip = new Mat(input.Image, a);
            Cv2.MeanStdDev(clip, out Scalar avg, out Scalar std, mask);
            averages[i] = avg.Val0; dev[i] = std.Val0;
        }
        mean = averages; deviation = dev;
    }
    public static void MinMaxGray(O regions, O input, double percent, out V min, out V max, out V range)
    {
        if (percent != 0) throw new VisionException("当前只支持完整范围的最小、最大灰度。");
        double[] lo = new double[regions.Count], hi = new double[regions.Count], span = new double[regions.Count];
        for (int i = 0; i < regions.Count; i++)
        {
            var r = regions.Regions[i];
            var a = Rect.Intersect(r.Bounds, input.Frame);
            if (a.Width <= 0 || a.Height <= 0) continue;
            using var mask = r.Local(a);
            using var clip = new Mat(input.Image, a);
            Cv2.MinMaxLoc(clip, out lo[i], out hi[i], out _, out _, mask);
            span[i] = hi[i] - lo[i];
        }
        min = lo; max = hi; range = span;
    }

}
