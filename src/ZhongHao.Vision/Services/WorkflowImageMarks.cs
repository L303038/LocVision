using LocVision.Imaging;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

// Save the latest inspection overlay on demand without a desktop capture or a hidden window.
// OpenCV copies here are shared object references. A full RGB raster is allocated only on save.
internal sealed class WorkflowImageMarks : IDisposable
{
    private readonly VisionObject _source;
    private readonly VisionObject? _mask;
    private readonly List<DisplayOverlay> _items=[];

    internal WorkflowImageMarks(VisionObject source,VisionObject? mask,IReadOnlyList<DisplayOverlay> overlays)
    {
        _source=source.CopyObj(1,1);
        try
        {
            _mask=mask?.CopyObj(1,1);
            foreach (var item in overlays)
                _items.Add(new() { Object=item.Object.CopyObj(1,-1), Color=item.Color, DrawMode=item.DrawMode, LineWidth=item.LineWidth });
        }
        catch { Dispose(); throw; }
    }

    internal VisionObject Render(VisionObject? raw=null,double[]? toRaw=null,int maskColor=2)
    {
        using var rgb=_mask==null ? ProjectImageLayerComposer.ToDisplayRgb(raw ?? _source)
            : ProjectImageLayerComposer.Compose(raw ?? _source,[new(_mask,true,toRaw,maskColor)]);
        if (_items.Count==0) return rgb.CopyObj(1,1);
        // Compose3 on a grayscale image can share one plane across all three channels.
        // Own a deep copy of each plane before painting. This also keeps source frames immutable.
        VisionOps.Decompose3(rgb,out var r,out var g,out var b);
        using var sourceR=r;
        using var sourceG=g;
        using var sourceB=b;
        using var red=ClonePlane(r);
        using var green=ClonePlane(g);
        using var blue=ClonePlane(b);
        foreach (var mark in _items)
        {
            using var projected=toRaw==null ? null : PositionMarks.Project(mark,toRaw);
            using var stroke=Stroke(projected ?? mark);
            if (stroke==null) continue;
            var color=mark.Color.ToLowerInvariant() switch
            {
                "red" or "orange red" => (255,64,60),
                "magenta" or "pink" => (255,70,183),
                "cyan" or "blue" or "dodger blue" => (20,200,255),
                "yellow" or "orange" => (255,204,20),
                _ => (44,235,110)
            };
            VisionOps.OverpaintRegion(red,stroke,color.Item1,"fill");
            VisionOps.OverpaintRegion(green,stroke,color.Item2,"fill");
            VisionOps.OverpaintRegion(blue,stroke,color.Item3,"fill");
        }
        VisionOps.Compose3(red,green,blue,out var result);
        return result;

        static VisionObject ClonePlane(VisionObject channel)
        {
            VisionOps.CopyImage(channel,out var plane);
            return plane;
        }
    }

    private static VisionObject? Stroke(DisplayOverlay item)
    {
        VisionOps.GetObjClass(item.Object,out var kinds);
        using var types=kinds;
        if (types.Length==0) return null;
        VisionObject line;
        if (types[0].S=="region")
        {
            if (item.DrawMode=="fill") return item.Object.CopyObj(1,-1);
            VisionOps.Boundary(item.Object,out line,"inner");
        }
        else if (types[0].S=="xld_cont") VisionOps.GenRegionContourXld(item.Object,out line,"margin");
        else return null;
        using var source=line;
        VisionOps.Union1(line,out var all);
        using var merged=all;
        if (item.LineWidth<=1) return all.CopyObj(1,1);
        VisionOps.DilationCircle(all,out var thick,Math.Clamp(Math.Floor(item.LineWidth*.5)+.5,1.5,10.5));
        return thick;
    }

    public void Dispose()
    {
        _source.Dispose();
        _mask?.Dispose();
        foreach (var mark in _items) mark.Dispose();
        _items.Clear();
    }
}
