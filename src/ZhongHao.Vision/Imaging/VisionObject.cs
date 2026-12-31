using System.IO;
using OpenCvSharp;

namespace LocVision.Imaging;

/// <summary>以实际包围框存放掩膜。连通域分割后，不为每个小斑点复制整幅相机图像。</summary>
internal sealed class RegionMask : IDisposable
{
    internal readonly Mat Pixels;
    internal readonly int X, Y;
    internal int W => Pixels.Cols;
    internal int H => Pixels.Rows;
    internal Rect Bounds => new(X, Y, W, H);
    internal bool Empty => W == 0 || H == 0;
    internal static void ValidateSize(int w, int h)
    {
        if (w <= 0 || h <= 0 || w > 1000000 || h > 1000000 || (long)w * h > 268435456L)
            throw new VisionException($"图像或区域范围无效 ({w} × {h})。请检查点位和坐标。");
    }
    internal static Mat Header(Mat mat, Rect rect) => rect.Width <= 0 || rect.Height <= 0 ? new Mat() : new Mat(mat, rect);
    internal static Mat Header(Mat mat) => Header(mat, new Rect(0, 0, mat.Cols, mat.Rows));
    internal RegionMask() { Pixels = new Mat(); }
    internal RegionMask(Mat pixels, int x = 0, int y = 0, bool trim = true)
    {
        if (!pixels.Empty() && trim)
        {
            var area = Cv2.BoundingRect(pixels);
            if (area.Width != pixels.Width || area.Height != pixels.Height)
            {
                using (pixels)
                using (var part = Header(pixels, area)) Pixels = part.Clone();
                X = x + area.X; Y = y + area.Y;
                return;
            }
        }
        Pixels = pixels; X = x; Y = y;
    }
    internal static RegionMask Rectangle(int x, int y, int w, int h)
    {
        if (w <= 0 || h <= 0) return new();
        ValidateSize(w, h);
        return new(new Mat(h, w, MatType.CV_8UC1, Scalar.All(255)), x, y, false);
    }
    internal RegionMask Share(int dx = 0, int dy = 0) => new(Header(Pixels), X + dx, Y + dy, false);
    internal Mat Local(Rect rect) => Header(Pixels, new Rect(rect.X - X, rect.Y - Y, rect.Width, rect.Height));
    internal RegionMask Clip(Rect frame)
    {
        var a = Rect.Intersect(Bounds, frame);
        if (a.Width <= 0 || a.Height <= 0) return new();
        if (a == Bounds) return Share();
        using var m = Local(a);
        return new(m.Clone(), a.X, a.Y);
    }
    internal void Blit(Mat destination, int x = 0, int y = 0, bool merge = false)
    {
        var a = Rect.Intersect(Bounds, new Rect(x, y, destination.Width, destination.Height));
        if (a.Width <= 0 || a.Height <= 0) return;
        using var view = new Mat(destination, new Rect(a.X - x, a.Y - y, a.Width, a.Height));
        using var local = Local(a);
        if (merge) Cv2.BitwiseOr(view, local, view);
        else local.CopyTo(view);
    }
    internal Mat Fit(int w, int h, int x = 0, int y = 0)
    {
        ValidateSize(w, h);
        var mat = new Mat(h, w, MatType.CV_8UC1, Scalar.All(0));
        Blit(mat, x, y);
        return mat;
    }
    internal bool Contains(int x, int y) => x >= X && y >= Y && x < X + W && y < Y + H && Pixels.At<byte>(y - Y, x - X) != 0;
    public void Dispose() => Pixels.Dispose();
}

/// <summary>一幅图像及其有效域、一组区域或一组亚像素轮廓。每个图像引用独立持有 OpenCV 引用计数。</summary>
public sealed class VisionObject : IDisposable
{
    private readonly Mat? _image;
    private readonly RegionMask[]? _regions;
    private readonly Point2d[][]? _curves;
    private Mat[]? _planes;
    private bool _closed;
    internal RegionMask? Domain { get; }
    internal bool IsImage => _image != null;
    internal bool IsRegion => _regions != null;
    internal Mat Image => !_closed && _image != null ? _image : throw new VisionException("需要有效的图像。");
    internal RegionMask[] Regions => !_closed && _regions != null ? _regions :
        Count == 0 ? [] : throw new VisionException("此处需要区域。");
    internal Point2d[][] Curves => !_closed && _curves != null ? _curves :
        Count == 0 ? [] : throw new VisionException("此处需要轮廓。");
    internal int Count => _closed ? 0 : _image != null ? 1 : _regions?.Length ?? _curves?.Length ?? 0;
    internal Rect Frame => new(0, 0, Image.Width, Image.Height);
    internal VisionObject(Mat owned, RegionMask? domain = null)
    {
        if (owned.Empty()) { owned.Dispose(); domain?.Dispose(); throw new VisionException("图像没有像素数据。"); }
        if (!owned.IsContinuous()) { using (owned) _image = owned.Clone(); } else _image = owned;
        Domain = domain;
    }
    internal VisionObject(params RegionMask[] regions) => _regions = regions;
    internal VisionObject(Point2d[][] curves) => _curves = curves;
    internal VisionObject With(Mat image) => new(image, Domain?.Share());
    internal Mat[] Planes()
    {
        lock (this)
        {
            if (_planes == null) Cv2.Split(Image, out _planes);
            return _planes;
        }
    }
    public bool IsInitialized() => !_closed;
    public VisionObject CopyObj(int start, int count)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        var offset = start - 1;
        if (count == -1) count = Count - offset;
        if (offset < 0 || count < 0 || offset > Count - count) throw new VisionException("选择的图像对象序号超出范围。");
        if (IsImage && count == 1) return With(RegionMask.Header(Image));
        if (_curves != null) return new(_curves.AsSpan(offset, count).ToArray());
        return new((_regions ?? []).Skip(offset).Take(count).Select(x => x.Share()).ToArray());
    }
    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        if (_planes != null) foreach (var m in _planes) m.Dispose();
        _image?.Dispose(); Domain?.Dispose();
        if (_regions != null) foreach (var r in _regions) r.Dispose();
    }
    public void DispObj(ImageSurface surface) => surface.DispObj(this);
    // 检测标记和缓存使用独立格式。过期缓存直接失效，不解释其他软件的二进制模型。
    public void Serialize(Stream stream)
    {
        using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, true);
        writer.Write(0x3143564c); writer.Write(IsImage ? 1 : IsRegion ? 2 : 3); writer.Write(Count);
        void SavePixels(Mat m)
        {
            if (m.Empty()) { writer.Write(0); return; }
            Cv2.ImEncode(".png", m, out byte[] bytes);
            writer.Write(bytes.Length); writer.Write(bytes);
        }
        if (IsImage) SavePixels(Image);
        else if (IsRegion) foreach (var region in Regions)
            {
                writer.Write(region.X); writer.Write(region.Y); SavePixels(region.Pixels);
            }
        else foreach (var curve in Curves)
            {
                writer.Write(curve.Length);
                foreach (var p in curve) { writer.Write(p.X); writer.Write(p.Y); }
            }
    }
    public static VisionObject Deserialize(Stream stream)
    {
        using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, true);
        if (reader.ReadInt32() != 0x3143564c) throw new InvalidDataException("标记格式无效，请重新检测。");
        var kind = reader.ReadInt32();
        int CountLimit(int limit)
        {
            var n = reader.ReadInt32();
            if (n < 0 || n > limit) throw new InvalidDataException("标记数据范围无效。");
            return n;
        }
        Mat Pixels()
        {
            int n = CountLimit(268435456);
            if (n == 0) return new();
            var bytes = reader.ReadBytes(n);
            if (bytes.Length != n) throw new EndOfStreamException();
            return Cv2.ImDecode(bytes, ImreadModes.Unchanged);
        }
        int count = CountLimit(1000000);
        if (kind == 1 && count == 1) return new(Pixels());
        if (kind == 2)
        {
            var regions = new List<RegionMask>();
            try
            {
                for (int i = 0; i < count; i++)
                {
                    int x = reader.ReadInt32(), y = reader.ReadInt32();
                    regions.Add(new(Pixels(), x, y, false));
                }
                return new(regions.ToArray());
            }
            catch { foreach (var mask in regions) mask.Dispose(); throw; }
        }
        if (kind != 3) throw new InvalidDataException("标记数据类型无效。");
        var curves = new Point2d[count][];
        for (int i = 0; i < count; i++)
        {
            var c = curves[i] = new Point2d[CountLimit(16000000)];
            for (int j = 0; j < c.Length; j++) c[j] = new(reader.ReadDouble(), reader.ReadDouble());
        }
        return new(curves);
    }
}
