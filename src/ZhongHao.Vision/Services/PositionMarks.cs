using LocVision.Imaging;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

internal static class PositionMarks
{
    // Region coordinates are pixels. Fitted contours are subpixel XLD coordinates.
    // Keep both in their native form, including holes and disconnected pieces.
    internal static DisplayOverlay Project(DisplayOverlay mark,double[]? toRaw,bool asOutline=false)
    {
        VisionObject obj;
        if (toRaw==null) obj=mark.Object.CopyObj(1,-1);
        else
        {
            using var matrix=new VisionValues(toRaw);
            VisionOps.GetObjClass(mark.Object,out var types);
            using var family=types;
            if(types.Length>0 && types[0].S=="region")
            {
                if(asOutline && mark.DrawMode!="fill")
                {
                    // The UI thread's temporary region clipping extent can be smaller than the camera.
                    // Extract the contours first, then move the unrestricted subpixel geometry.
                    VisionOps.GenContourRegionXld(mark.Object,out var local,"border_holes");
                    using(local) VisionOps.AffineTransContourXld(local,out obj,matrix);
                }
                else VisionOps.AffineTransRegion(mark.Object,out obj,matrix,"nearest_neighbor");
            }
            else if (types.Length>0 && types[0].S=="xld_cont")
                VisionOps.AffineTransContourXld(mark.Object,out obj,matrix);
            else obj=mark.Object.CopyObj(1,-1);
        }
        return new DisplayOverlay { Object=obj,Color=mark.Color,DrawMode=mark.DrawMode,LineWidth=mark.LineWidth,OriginalOnly=mark.OriginalOnly };
    }

    internal static DisplayOverlay Outline(VisionObject mask,double[] toRaw,bool ignore)
    {
        VisionOps.Threshold(mask,out var region,1,255);
        using var mark=new DisplayOverlay { Object=region,Color=ignore ? "red" : "green",LineWidth=3 };
        return Project(mark,toRaw,true);
    }

    internal static IEnumerable<DisplayOverlay> Axes(PositionReading position)
    {
        var p=position.Current;
        double length=Math.Clamp(Math.Min(position.Width,position.Height)*0.105,12,180);
        double t=p.Angle*Math.PI/180;
        yield return Arm("cyan",Math.Cos(t),-Math.Sin(t));
        yield return Arm("orange",Math.Sin(t),Math.Cos(t));
        DisplayOverlay Arm(string color,double dx,double dy)
        {
            double x=p.X+dx*length,y=p.Y+dy*length;
            double bx=x-dx*length*.22,by=y-dy*length*.22,span=length*.1;
            using var rows=new VisionValues(new[] { p.Y,y,by+dx*span,y,by-dx*span });
            using var cols=new VisionValues(new[] { p.X,x,bx-dy*span,x,bx+dy*span });
            VisionOps.GenContourPolygonXld(out var line,rows,cols);
            return new DisplayOverlay { Object=line,Color=color,LineWidth=3 };
        }
    }
}
