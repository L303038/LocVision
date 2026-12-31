using System.Diagnostics;
using LocVision.Imaging;
using OpenCvSharp;
using ZXing;
using ZXing.Common;

namespace ZhongHao.Vision.Services;

internal static class WorkflowCodeReader
{
    private static readonly SemaphoreSlim Slots = new(Math.Clamp(Environment.ProcessorCount / 2, 1, 4));
    private sealed record Frame(byte[] Bytes, int Width, int Height, int X, int Y);
    private static Frame? Prepare(VisionObject image)
    {
        VisionOps.Rgb1ToGray(image, out var gray);
        using var owner = gray;
        using var bytes = ToBytes(gray);
        var rect = bytes.Domain?.Bounds ?? bytes.Frame;
        if (rect.Width < 2 || rect.Height < 2) return null;
        using var roi = new Mat(bytes.Image, rect);
        using var masked = new Mat(roi.Size(), MatType.CV_8UC1, Scalar.All(255));
        if (bytes.Domain is { } d) roi.CopyTo(masked, d.Pixels);
        else roi.CopyTo(masked);
        Cv2.MinMaxLoc(masked, out double min, out double max);
        if (max - min < 2) return null;
        masked.GetArray(out byte[] data);
        return new(data, rect.Width, rect.Height, rect.X, rect.Y);
    }
    private static VisionObject ToBytes(VisionObject input)
    {
        if (input.Image.Depth() == 0) return input.CopyObj(1, 1);
        VisionOps.ScaleImageMax(input, out var bytes);
        return bytes;
    }
    private static IList<BarcodeFormat> Formats(string name) => name switch
    {
        "QR Code" => [BarcodeFormat.QR_CODE],
        "Data Matrix ECC 200" => [BarcodeFormat.DATA_MATRIX],
        "BarCode" => [BarcodeFormat.CODE_128,BarcodeFormat.CODE_39,BarcodeFormat.CODE_93,
            BarcodeFormat.CODABAR,BarcodeFormat.EAN_13,BarcodeFormat.EAN_8,BarcodeFormat.ITF,
            BarcodeFormat.UPC_A,BarcodeFormat.UPC_E,BarcodeFormat.RSS_14,BarcodeFormat.RSS_EXPANDED],
        "自动" => [BarcodeFormat.QR_CODE, BarcodeFormat.DATA_MATRIX],
        _ => throw new ArgumentException("请选择自动、QR Code、Data Matrix ECC 200 或 BarCode。")
    };
    private static Result[] Decode(Frame f, IList<BarcodeFormat> formats, bool multiple)
    {
        var reader = new BarcodeReaderGeneric
        {
            AutoRotate = true,
            Options = new DecodingOptions { PossibleFormats = formats, TryHarder = true, TryInverted = true }
        };
        var src = new RGBLuminanceSource(f.Bytes, f.Width, f.Height, RGBLuminanceSource.BitmapFormat.Gray8);
        if (multiple)
        {
            var many = reader.DecodeMultiple(src);
            if (many is { Length: > 0 }) return many;
        }
        var one = reader.Decode(src);
        return one == null ? [] : [one];
    }
    internal static string ReadSymbols(VisionObject gray, string format, string separator, out VisionObject symbols)
    {
        var list = Formats(format);
        var f = Prepare(gray);
        if (f == null) { VisionOps.GenEmptyObj(out symbols); return ""; }
        var hits = Decode(f, list, true);
        var boxes = new List<Point2d[]>();
        foreach (var hit in hits)
        {
            if (hit.ResultPoints is not { Length: > 0 } p) continue;
            double l = f.X + p.Min(t => t.X), r = f.X + p.Max(t => t.X), t0 = f.Y + p.Min(t => t.Y), b = f.Y + p.Max(t => t.Y);
            double xPad = Math.Clamp((r - l) * .12, 3, 40), yPad = Math.Clamp((b - t0) * .12, 4, 40);
            l = Math.Max(f.X, l - xPad); r = Math.Min(f.X + f.Width - 1, r + xPad);
            t0 = Math.Max(f.Y, t0 - yPad); b = Math.Min(f.Y + f.Height - 1, b + yPad);
            boxes.Add([new(l, t0), new(r, t0), new(r, b), new(l, b), new(l, t0)]);
        }
        symbols = new VisionObject(boxes.ToArray());
        return string.Join(separator, hits.Select(t => t.Text));
    }

    internal static string Read(VisionObject image, string codeType, int timeoutMs)
    {
        if (timeoutMs < 0) throw new ArgumentException("识码超时时间须为非负整数，0 表示不限时。");
        var timer = Stopwatch.StartNew();
        var formats = Formats(codeType);
        var f = Prepare(image);
        if (f == null) return "";
        string Scan() => Decode(f, formats, false).FirstOrDefault()?.Text ?? "";
        if (timeoutMs == 0) return Scan();
        int Remaining() => Math.Max(0, timeoutMs - (int)timer.ElapsedMilliseconds);
        if (Remaining() == 0 || !Slots.Wait(Remaining())) return "";
        // ZXing 的同步识码没有取消接口。任务只持有字节副本，过时结果不能进入下一帧，限制同时运行的数量。
        var job = Task.Run(() => { try { return Scan(); } finally { Slots.Release(); } });
        try { return job.WaitAsync(TimeSpan.FromMilliseconds(Remaining())).GetAwaiter().GetResult(); }
        catch (TimeoutException)
        {
            _ = job.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return "";
        }
    }
}
