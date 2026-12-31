using LocVision.Imaging;
using ZhongHao.Vision.Models;
using static ZhongHao.Vision.Services.MeasurementGeometry;
using K = ZhongHao.Vision.Models.FlowNodeKind;

namespace ZhongHao.Vision.Services;

// A drawing contains coordinates only. The caller owns the source image and the rendered frame.
internal sealed class MeasurementDrawing
{
    private readonly List<(Point A,Point B,double Radius,string Color)> _items = [];
    internal bool Any => _items.Count>0;
    internal void Mark(Point p,string color="yellow")=>_items.Add((p,p,0,color));
    internal void Line(Point a,Point b,string color="green")=>_items.Add((a,b,-1,color));
    internal void Ring(Circle c,string color="cyan")=>_items.Add((c.Center,c.Center,c.R,color));
    internal void ShowSpan(Point a,Point b)
    {
        Line(a,b);
        Mark(a); Mark(b);
    }
    internal void ParallelGaps(Segment a,Segment b)
    {
        Point u=a.Unit;
        double first=(b.A-a.A).Dot(u), second=(b.B-a.A).Dot(u);
        double lo=Math.Max(0,Math.Min(first,second)), hi=Math.Min(a.Length,Math.Max(first,second));
        if (hi<=lo) return;
        for (int i=0;i<=4;i++)
        {
            double s=lo+(hi-lo)*i/4;
            Line(a.A+u*s,b.A+(b.B-b.A)*((s-first)/(second-first)));
        }
    }
    internal void Circles(Circle a,Circle b,K kind)
    {
        if (a.R<b.R) (a,b)=(b,a);
        var delta=b.Center-a.Center;
        double d=delta.Length;
        var axis=d<1e-9 ? new Point(1,0) : delta*(1/d);
        if (kind==K.WallMean)
        {
            for (int i=0;i<12;i++)
            {
                double angle=i*Math.PI/6;
                Point direction=new(Math.Cos(angle),Math.Sin(angle));
                double projection=direction.Dot(delta);
                double outer=-projection+Math.Sqrt(Math.Max(0,projection*projection+a.R*a.R-d*d));
                Line(b.Center+direction*b.R,b.Center+direction*outer);
            }
        }
        else if (kind==K.WallMaximum) ShowSpan(a.Center-axis*a.R,b.Center-axis*b.R);
        else if (kind==K.CircleFarthestDistance) ShowSpan(a.Center-axis*a.R,b.Center+axis*b.R);
        else if (d<=a.R-b.R) ShowSpan(a.Center+axis*a.R,b.Center+axis*b.R);
        else if (d>=a.R+b.R) ShowSpan(a.Center+axis*a.R,b.Center-axis*b.R);
        else
        {
            double x=(a.R*a.R-b.R*b.R+d*d)/(2*d);
            var offset=axis.Left*Math.Sqrt(Math.Max(0,a.R*a.R-x*x));
            Mark(a.Center+axis*x+offset); Mark(a.Center+axis*x-offset);
        }
    }

    internal InspectionFrame Render(VisionObject image,CameraProfile camera)
    {
        VisionOps.GetImageSize(image,out var w,out var h);
        using var width=w; using var height=h;
        int cols=w.I, rows=h.I;
        int lineWidth=Math.Clamp(Math.Min(cols,rows)/550+1,2,6);
        double crossSize=Math.Clamp(Math.Min(cols,rows)*.018,4,36);
        List<DisplayOverlay> overlays=[];
        try
        {
            foreach (var (a,b,radius,color) in _items)
            {
                if (radius>4*Math.Max(cols,rows) || !Visible(a,b,radius,cols,rows)) continue;
                VisionObject shape;
                if (radius>0)
                    VisionOps.GenCircleContourXld(out shape,a.Y,a.X,radius,0,Math.Tau,"positive",1);
                else if (radius==0 || (a-b).Length<1e-8)
                    VisionOps.GenCrossContourXld(out shape,a.Y,a.X,crossSize,Math.PI/4);
                else
                {
                    using var ys=new VisionValues(new[]{a.Y,b.Y});
                    using var xs=new VisionValues(new[]{a.X,b.X});
                    VisionOps.GenContourPolygonXld(out shape,ys,xs);
                }
                overlays.Add(new() { Object=shape,Color=color,LineWidth=lineWidth });
            }
            return new() { Original=image.CopyObj(1,1),CameraId=camera.Id,CameraName=camera.Name,
                Width=cols,Height=rows,Overlays=overlays };
        }
        catch { foreach (var item in overlays) item.Dispose(); throw; }
    }

    private static bool Visible(Point a,Point b,double radius,int width,int height)
    {
        double r=Math.Max(0,radius);
        if (Math.Max(Math.Abs(a.X),Math.Abs(b.X))>8d*width+r ||
            Math.Max(Math.Abs(a.Y),Math.Abs(b.Y))>8d*height+r) return false;
        return Math.Max(a.X,b.X)+r>=0 && Math.Min(a.X,b.X)-r<width
            && Math.Max(a.Y,b.Y)+r>=0 && Math.Min(a.Y,b.Y)-r<height;
    }
}
