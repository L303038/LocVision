using System.Globalization;
using LocVision.Imaging;

namespace ZhongHao.Vision.Services;

// The segmentation and all derived measurements belong to one upstream image.
internal sealed partial class PointSegmentation : IDisposable
{
    internal VisionObject Regions { get; }
    internal InspectionFeature[] Features { get; private set; }
    internal string? ReviewedPoint { get; private set; }
    internal PointDecision? Decision { get; set; }
    private readonly double _xScale;
    private readonly double _yScale;
    internal double ReferenceX => _xScale;
    internal double ReferenceY => _yScale;
    private readonly int _width;
    private readonly int _height;

    internal PointSegmentation(VisionObject regions, int width, int height, int referenceWidth, int referenceHeight)
    {
        if (referenceWidth < 0 || referenceHeight < 0 || (referenceWidth == 0) != (referenceHeight == 0))
            throw new ArgumentException("标定宽高应同时为正数或同时为 0。");
        _width = width;
        _height = height;
        _xScale = referenceWidth > 0 ? (double)referenceWidth / width : 1;
        _yScale = referenceHeight > 0 ? (double)referenceHeight / height : 1;
        Regions = regions.CopyObj(1, -1);
        try
        {
            VisionOps.CountObj(Regions, out VisionValues count);
            using var size = count;
            Features = new InspectionFeature[count.I];
            if (Features.Length == 0) return;
            VisionOps.AreaCenter(Regions, out VisionValues areas, out VisionValues rows, out VisionValues columns);
            using var a = areas;
            using var y = rows;
            using var x = columns;
            VisionOps.SmallestRectangle1(Regions, out VisionValues r1, out VisionValues c1, out VisionValues r2, out VisionValues c2);
            using var top = r1;
            using var left = c1;
            using var bottom = r2;
            using var right = c2;
            for (int i = 0; i < Features.Length; i++)
            {
                Features[i] = new InspectionFeature((x[i].D + .5) * _xScale - .5, (y[i].D + .5) * _yScale - .5,
                    a[i].D * _xScale * _yScale, (bottom[i].D - top[i].D + 1) * _yScale,
                    (right[i].D - left[i].D + 1) * _xScale);
            }
        }
        catch { Regions.Dispose(); throw; }
    }

    internal void Measurements(Dictionary<string,string> values)
    {
        values["count"] = Features.Length.ToString(CultureInfo.InvariantCulture);
        values["areas"] = Series(f => f.Area);
        values["lengths"] = Series(f => f.Length);
        values["widths"] = Series(f => f.Width);
        string Series(Func<InspectionFeature, double> field) =>
            string.Join(",", Features.Select(f => field(f).ToString("0.###", CultureInfo.InvariantCulture)));
    }

    internal VisionObject Mask(bool rejectedOnly = false)
    {
        if (Features.Length == 0 || rejectedOnly && (Decision is null || Decision.RejectedIndices.Length == 0))
        {
            VisionOps.GenImageConst(out VisionObject empty, "byte", _width, _height);
            return empty;
        }
        VisionObject selected;
        if (rejectedOnly && Decision is { } decision)
        {
            using var indices = new VisionValues(decision.RejectedIndices);
            VisionOps.SelectObj(Regions, out selected, indices);
        }
        else selected = Regions.CopyObj(1, -1);
        using var objects = selected;
        VisionOps.Union1(objects, out VisionObject union);
        using var merged = union;
        VisionOps.RegionToBin(merged, out VisionObject mask, 255, 0, _width, _height);
        return mask;
    }

    public void Dispose()
    {
        ClearCrops();
        Regions.Dispose();
    }
}
