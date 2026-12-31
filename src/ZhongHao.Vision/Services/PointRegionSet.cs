using System.IO;
using LocVision.Imaging;

namespace ZhongHao.Vision.Services;

// Each point stores rings as [x0,y0,x1,y1,...]. The first ring is the exterior, subsequent rings are holes.
internal sealed class PointRegionSet : IDisposable
{
    private readonly int _width;
    private readonly int _height;

    internal VisionObject Detection { get; }
    internal VisionObject Ignore { get; }
    internal VisionObject Effective { get; }

    private PointRegionSet(VisionObject detection, VisionObject ignore, int width, int height)
    {
        _width = width;
        _height = height;
        Detection = detection;
        Ignore = ignore;
        VisionOps.Difference(detection, ignore, out VisionObject effective);
        Effective = effective;
    }

    internal static PointRegionSet Load(string path, string point, VisionObject image, bool scaleToImage = false) =>
        FromDocument(new PointRegionStore(path).Read(point), image, scaleToImage);

    internal static PointRegionSet FromDocument(PointRegionDocument file, VisionObject image, bool scaleToImage = false)
    {
        VisionOps.GetImageSize(image, out VisionValues width, out VisionValues height);
        using var imageWidth = width;
        using var imageHeight = height;
        if (!scaleToImage && (width.I != file.Width || height.I != file.Height))
            throw new ArgumentException($"点位区域按 {file.Width} × {file.Height} 配置，当前图像为 {width.I} × {height.I}。请确认图像尺寸或选择「按图像缩放」。");

        VisionOps.GetDomain(image, out VisionObject domain);
        using var valid = domain;
        double sx = (double)width.I / file.Width;
        double sy = (double)height.I / file.Height;
        VisionObject? detection = null;
        VisionObject? ignore = null;
        try
        {
            detection = BuildRegion(file.Detection, valid, sx, sy);
            if (PixelCount(detection) == 0)
                throw new ArgumentException($"点位「{file.Point}」检测区与图像有效范围没有交集。");
            ignore = BuildRegion(file.Ignore, valid, sx, sy);
            return new PointRegionSet(detection, ignore, width.I, height.I);
        }
        catch
        {
            detection?.Dispose();
            ignore?.Dispose();
            throw;
        }
    }

    private static VisionObject BuildRegion(RegionShape[] shapes, VisionObject domain, double sx, double sy)
    {
        if (shapes.Length == 1) return BuildShape(shapes[0], domain, sx, sy);
        VisionOps.GenEmptyRegion(out VisionObject result);
        try
        {
            foreach (var shape in shapes)
            {
                using var island = BuildShape(shape, domain, sx, sy);
                VisionOps.Union2(result, island, out VisionObject merged);
                result.Dispose();
                result = merged;
            }
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    private static VisionObject BuildShape(RegionShape shape, VisionObject domain, double sx, double sy)
    {
        using var exterior = Polygon(shape.Outline, sx, sy);
        VisionOps.Intersection(exterior, domain, out VisionObject result);
        try
        {
            foreach (var inner in shape.Holes)
            {
                using var hole = Polygon(inner, sx, sy);
                VisionOps.Difference(result, hole, out VisionObject remaining);
                result.Dispose();
                result = remaining;
            }
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    private static VisionObject Polygon(float[] coordinates, double sx, double sy)
    {
        if (coordinates is not { Length: >= 6 } || coordinates.Length % 2 != 0)
            throw new InvalidDataException("区域轮廓至少需要三个完整的 XY 坐标。");
        var columns = new double[coordinates.Length / 2];
        var rows = new double[columns.Length];
        for (int i = 0; i < columns.Length; i++)
        {
            columns[i] = coordinates[2 * i] * sx;
            rows[i] = coordinates[2 * i + 1] * sy;
            if (!double.IsFinite(rows[i]) || !double.IsFinite(columns[i]))
                throw new InvalidDataException("区域轮廓中存在无效坐标。");
        }
        using var rowTuple = new VisionValues(rows);
        using var columnTuple = new VisionValues(columns);
        VisionOps.GenRegionPolygonFilled(out VisionObject polygon, rowTuple, columnTuple);
        return polygon;
    }

    private VisionObject Select(string mode) => mode switch
    {
        "检测区" => Detection,
        "屏蔽区" => Ignore,
        "有效区" => Effective,
        _ => throw new ArgumentException("请选择检测区、屏蔽区或有效区。")
    };

    internal VisionObject Reduce(VisionObject image, string mode = "有效区")
    {
        var region = Select(mode);
        if (PixelCount(region) == 0) throw new ArgumentException($"当前点位的{mode}为空。");
        VisionOps.ReduceDomain(image, region, out VisionObject reduced);
        return reduced;
    }

    internal VisionObject Mask(string mode = "有效区")
    {
        VisionOps.RegionToBin(Select(mode), out VisionObject mask, 255, 0, _width, _height);
        return mask;
    }

    internal double Area(string mode = "有效区") => PixelCount(Select(mode));

    // The entire candidate is rejected on any overlap with the ignore zone.
    internal bool Accepts(VisionObject candidateRegion) =>
        Overlaps(Detection, candidateRegion) && !Overlaps(Ignore, candidateRegion);

    internal static bool Overlaps(VisionObject region, VisionObject candidate)
    {
        VisionOps.Intersection(region, candidate, out VisionObject overlap);
        using (overlap) return PixelCount(overlap) > 0;
    }

    private static double PixelCount(VisionObject region)
    {
        VisionOps.AreaCenter(region, out VisionValues area, out VisionValues row, out VisionValues column);
        using (area)
        using (row)
        using (column) return area.Length == 0 ? 0 : area.D;
    }

    public void Dispose()
    {
        Detection.Dispose();
        Ignore.Dispose();
        Effective.Dispose();
    }
}
