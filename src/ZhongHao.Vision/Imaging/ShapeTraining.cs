using System.IO;
using OpenCvSharp;
using V = LocVision.Imaging.VisionValues;
using O = LocVision.Imaging.VisionObject;

namespace LocVision.Imaging;

public static partial class VisionOps
{
    private readonly record struct Feature(double X, double Y, double Nx, double Ny, double Broad);
    private static double ProbeDistance(double radius) => Math.Clamp(radius / 24, 3, 32);
    private sealed class Shape : IDisposable
    {
        internal required RegionMask Edges;
        internal required Feature[] Points;
        internal required double OriginX, OriginY, Start, Extent;
        internal required int Levels, Contrast, Minimum;
        internal required string Polarity;
        internal int Timeout = -1;
        internal bool Border;
        private bool _checked;
        private Point2d? _pivot;
        internal Point2d? Pivot
        {
            get { if (!_checked) { _pivot = FindPivot(this); _checked = true; } return _pivot; }
        }
        internal double Radius => Math.Max(Edges.W, Edges.H) * .5;
        public void Dispose() => Edges.Dispose();
    }
    private static Mat GrayBytes(O gray)
    {
        if (gray.Image.Channels() != 1) throw new VisionException("轮廓模板训练和搜索需要单通道图。");
        if (gray.Image.Depth() == 0) return RegionMask.Header(gray.Image);
        var b = new Mat();
        gray.Image.ConvertTo(b, MatType.CV_8U, gray.Image.Depth() == 2 ? 1 / 257d : 1); return b;
    }
    private static (int weak, int strong, int size) EdgeSettings(V parameters)
    {
        if (parameters.IsText) return (12, 30, 0);
        int weak = parameters.I;
        int strong = parameters.Length > 1 ? Round(parameters.Number(1)) : weak;
        return (Math.Max(1, weak), Math.Max(1, strong), parameters.Length > 2 ? Math.Max(0, Round(parameters.Number(2))) : 0);
    }
    private static Mat EdgeMap(Mat pixels, double weak, double strong)
    {
        using var filtered = new Mat();
        Cv2.GaussianBlur(pixels, filtered, new Size(3, 3), .7);
        var binary = new Mat(); Cv2.Canny(filtered, binary, weak * 2.5, strong * 2.5, 3, true);
        return binary;
    }
    private static RegionMask TrainingEdges(O image, V contrast)
    {
        var (weak, strong, minimum) = EdgeSettings(contrast);
        using var gray = GrayBytes(image);
        var edges = Restrict(EdgeMap(gray, weak, strong), image);
        if (edges.Empty || minimum <= 1) return edges;
        using var region = new O(edges);
        Connection(region, out var connected);
        using (connected) return Join(connected.Regions.Where(c => Area(c) >= minimum).ToArray());
    }
    public static void InspectShapeModel(O image, out O models, out O edges, int level, V contrast)
    {
        edges = new O(TrainingEdges(image, contrast));
        models = image.CopyObj(1, 1);
    }
    public static void DetermineShapeModelParams(O image, int levels, double angle, double extent, double minScale, double maxScale,
        string optimization, string metric, string contrast, int minimum, V desired, out V names, out V values)
    {
        using var gray = GrayBytes(image);
        using var gx = new Mat(); using var gy = new Mat(); using var gradient = new Mat();
        Cv2.Sobel(gray, gx, MatType.CV_32F, 1, 0); Cv2.Sobel(gray, gy, MatType.CV_32F, 0, 1);
        Cv2.Magnitude(gx, gy, gradient);
        using var mask = image.Domain?.Fit(gray.Width, gray.Height) ?? new Mat();
        Cv2.MeanStdDev(gradient, out Scalar mean, out Scalar sd, mask);
        int strong = Math.Clamp(Round((mean.Val0 + sd.Val0) * .32), Math.Clamp(minimum, 5, 255), 255);
        int weak = Math.Max(1, Round(.45 * strong));
        var frame = image.Domain?.Bounds ?? image.Frame;
        names = new V("contrast_low", "contrast_high", "min_size");
        values = new V(weak, strong, Math.Clamp(Math.Min(frame.Width, frame.Height) / 60, 4, 40));
    }

    public static void CreateShapeModel(O image, V levels, V start, V extent, V angleStep, string optimization, string polarity,
        V contrast, V minimum, out V handle)
    {
        using var gray = GrayBytes(image);
        using var edges = TrainingEdges(image, contrast);
        if (Area(edges) < 10) throw new VisionException("模板内没有足够的轮廓，请放宽边缘阈值或调整训练区域。", 8510);
        double ox = (gray.Width - 1) * .5, oy = (gray.Height - 1) * .5;
        if (image.Domain != null) (_, oy, ox) = Centroid(image.Domain);
        // 法向由原始图像求得，避免把 ROI 边框当成工件轮廓。
        using var blur = new Mat();
        Cv2.GaussianBlur(gray, blur, new Size(5, 5), 1.1);
        using var gx = new Mat(); using var gy = new Mat();
        Cv2.Sobel(blur, gx, MatType.CV_32F, 1, 0);
        Cv2.Sobel(blur, gy, MatType.CV_32F, 0, 1);
        using var raw = new Mat();
        Cv2.FindNonZero(edges.Pixels, raw); raw.GetArray(out Point[] points);
        gray.GetArray(out byte[] bytes);
        var trained = new List<Feature>();
        int n = Math.Min(3600, points.Length);
        int minContrast = minimum.IsText ? 10 : Math.Clamp(minimum.I, 1, 255);
        double probe = ProbeDistance(Math.Max(edges.W, edges.H) * .5);
        bool InSample(double x, double y) => x >= 0 && x < gray.Width - 1 && y >= 0 && y < gray.Height - 1 &&
            (image.Domain == null || image.Domain.Contains(Round(x), Round(y)));
        for (int i = 0; i < n; i++)
        {
            var at = points[(int)((long)i * points.Length / n)];
            int x = at.X + edges.X, y = at.Y + edges.Y;
            if (x < 1 || y < 1 || x >= gray.Width - 1 || y >= gray.Height - 1) continue;
            double a = gx.At<float>(y, x), b = gy.At<float>(y, x);
            double mag = Math.Sqrt(a * a + b * b);
            if (mag < 1e-5) continue;
            double nx = a / mag, ny = b / mag;
            // 同一亚像素取峰方法用于训练与在线测量，减少斜边的半像素偏差。
            double delta = 0;
            if (x >= 4 && x < gray.Width - 4 && y >= 4 && y < gray.Height - 4)
            {
                double Response(double d) => Bilinear(bytes, gray.Width, x + nx * (d + 1.1), y + ny * (d + 1.1)) -
                    Bilinear(bytes, gray.Width, x + nx * (d - 1.1), y + ny * (d - 1.1));
                delta = Peak(Response(-1), Response(0), Response(1));
            }
            // 额外记录粗尺度上仍有稳定明暗方向的特征。训练区以外、细线两侧同色时只用精细边缘。
            double px = x + nx * delta, py = y + ny * delta;
            double dx = nx * probe, dy = ny * probe, broad = 0;
            if (InSample(px + dx, py + dy) && InSample(px - dx, py - dy))
            {
                double diff = Bilinear(bytes, gray.Width, px + dx, py + dy) - Bilinear(bytes, gray.Width, px - dx, py - dy);
                if (diff >= Math.Max(minContrast, 12)) broad = Math.Min(255, diff);
            }
            trained.Add(new Feature(px - ox, py - oy, nx, ny, broad));
        }
        if (trained.Count < 10) throw new VisionException("模板的有效边缘点不足，请重新框选。", 8510);
        int autoLevels = Math.Clamp((int)Math.Log2(Math.Max(1, Math.Max(edges.W, edges.H) / 24d)) + 1, 1, 9);
        handle = new V(new Shape
        {
            Edges = edges.Share(),
            Points = trained.ToArray(),
            OriginX = ox,
            OriginY = oy,
            Start = start.D,
            Extent = extent.D,
            Levels = levels.IsText ? autoLevels : Math.Clamp(levels.I, 1, 12),
            Contrast = EdgeSettings(contrast).strong,
            Minimum = minContrast,
            Polarity = polarity
        });
    }
    public static void GetShapeModelParams(V handle, out V levels, out V start, out V extent, out V step, out V minScale,
        out V maxScale, out V scaleStep, out V metric, out V contrast)
    {
        var s = handle.Require<Shape>();
        levels = s.Levels; start = s.Start; extent = s.Extent; step = Math.Min(.015, 1 / Math.Max(1, s.Radius));
        minScale = 1; maxScale = 1; scaleStep = 0; metric = s.Polarity; contrast = s.Contrast;
    }
    public static void SetShapeModelParam(V handle, string name, V value)
    {
        var s = handle.Require<Shape>();
        switch (name)
        {
            case "timeout": s.Timeout = value.I; break;
            case "border_shape_models": s.Border = value.S == "true"; break;
            default: throw new VisionException("未知的模板参数 " + name);
        }
    }
    public static void GetShapeModelContours(out O contours, V handle, int level)
    {
        var s = handle.Require<Shape>();
        contours = new O(Outlines(s.Edges, true).Where(c => c.Length >= 2)
            .Select(c => c.Append(c[0]).Select(p => new Point2d(p.X - s.OriginX, p.Y - s.OriginY)).ToArray()).ToArray());
    }
    public static void ClearShapeModel(V handle) => handle.Dispose();
    // 独立版本号的 OpenCV 轮廓模型，只保存相对坐标、法向、训练参数和二值轮廓。
    private const int ModelMagic = 0x4D56434C;
    public static void WriteShapeModel(V handle, string path)
    {
        var s = handle.Require<Shape>();
        using var file = File.Create(path); using var w = new BinaryWriter(file);
        w.Write(ModelMagic); w.Write(2);
        w.Write(s.OriginX); w.Write(s.OriginY); w.Write(s.Start); w.Write(s.Extent);
        w.Write(s.Levels); w.Write(s.Contrast); w.Write(s.Minimum); w.Write(s.Polarity);
        w.Write(s.Points.Length);
        foreach (var p in s.Points) { w.Write(p.X); w.Write(p.Y); w.Write(p.Nx); w.Write(p.Ny); w.Write(p.Broad); }
        using var shape = new O(s.Edges.Share()); shape.Serialize(file);
    }
    public static void ReadShapeModel(string path, out V handle)
    {
        using var file = File.OpenRead(path);
        if (file.Length > 128L * 1024 * 1024) throw new InvalidDataException("模板文件过大。");
        using var reader = new BinaryReader(file);
        int magic = reader.ReadInt32(), version = reader.ReadInt32();
        if (magic != ModelMagic || version != 2)
            throw new InvalidDataException("不是当前版本的 OpenCV 轮廓模板，请用原底图重新训练。");
        double ox = reader.ReadDouble(), oy = reader.ReadDouble(), start = reader.ReadDouble(), extent = reader.ReadDouble();
        int levels = reader.ReadInt32(), contrast = reader.ReadInt32(), minimum = reader.ReadInt32();
        string polarity = reader.ReadString();
        int n = reader.ReadInt32();
        if (!double.IsFinite(ox + oy + start + extent) || Math.Abs(extent - Math.Tau) > 1e-3 || levels is < 1 or > 12 || minimum is < 1 or > 255 ||
           polarity is not ("use_polarity" or "ignore_global_polarity") || n is < 10 or > 3600)
            throw new InvalidDataException("轮廓模板参数无效。");
        var points = new Feature[n];
        for (int i = 0; i < n; i++)
        {
            var p = points[i] = new Feature(reader.ReadDouble(), reader.ReadDouble(), reader.ReadDouble(), reader.ReadDouble(),
                reader.ReadDouble());
            if (!double.IsFinite(p.X + p.Y + p.Nx + p.Ny + p.Broad) || p.Broad is < 0 or > 255 ||
                Math.Abs(p.Nx * p.Nx + p.Ny * p.Ny - 1) > .01 || Math.Max(Math.Abs(p.X), Math.Abs(p.Y)) > 1000000)
                throw new InvalidDataException("模板特征点损坏。");
        }
        using var shape = O.Deserialize(file);
        if (!shape.IsRegion || shape.Count != 1 || shape.Regions[0].Empty || shape.Regions[0].Pixels.Type() != MatType.CV_8UC1 || file.Position != file.Length)
            throw new InvalidDataException("模板轮廓数据无效。");
        handle = new V(new Shape
        {
            Edges = shape.Regions[0].Share(),
            Points = points,
            OriginX = ox,
            OriginY = oy,
            Start = start,
            Extent = extent,
            Levels = levels,
            Contrast = contrast,
            Minimum = minimum,
            Polarity = polarity
        });
    }

}
