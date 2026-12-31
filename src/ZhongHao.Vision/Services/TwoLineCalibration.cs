using LocVision.Imaging;
using ZhongHao.Vision.Models;
using static ZhongHao.Vision.Services.MeasurementGeometry;

namespace ZhongHao.Vision.Services;

internal sealed record CalibrationSeed(string CameraId,int Width,int Height,Guid Acquisition,Segment A,Segment B);
internal sealed record MeasurementFrame(CameraProfile Camera,int Width,int Height,Guid Acquisition);

/// <summary>Find the two user-indicated edges in the original pixel grid, independently of display zoom.</summary>
internal static class TwoLineCalibration
{
    internal sealed record Edge(Segment Hint,Segment Line,int Inliers,double Residual,Point[]? Points=null);
    // 绘图和实际拟合共享布置逻辑。
    internal static IEnumerable<Point> Centers(Segment hint)
    {
        for(int i=0;i<25;i++) yield return hint.A+(hint.B-hint.A)*(.06+.88*i/24);
    }
    internal static double SampleHalfWidth(Segment hint)=>Math.Clamp(hint.Length/40,1,4);
    internal sealed record Reading(double Pixels,double Minimum,double Maximum,double Angle,double Overlap);

    internal static Edge Fit(VisionObject image,Segment hint,int range,double threshold)
    {
        if (hint.Length<12) throw new MeasurementUnavailable("请沿边缘拖出至少 12 px 的线段。");
        if (range is <4 or >256 || threshold is <0.1 or >255 || !double.IsFinite(threshold))
            throw new MeasurementUnavailable("搜索半宽应为 4～256 px，边缘强度应为 0.1～255。");
        VisionOps.GetImageSize(image,out var w,out var h);
        using var width=w; using var height=h;
        bool Inside(Point p)=>p.X>=0 && p.Y>=0 && p.X<=w.I-1 && p.Y<=h.I-1;
        if (!Inside(hint.A) || !Inside(hint.B)) throw new MeasurementUnavailable("指引线超出当前图像边界，请按原图重新画线。");
        VisionOps.GetDomain(image,out var domain);
        using var roi=domain;
        VisionOps.CountChannels(image,out var nc);
        using var channels=nc;
        VisionObject g;
        if (channels.I>=3) VisionOps.Rgb1ToGray(image,out g);
        else VisionOps.AccessChannel(image,out g,1);
        using var gray=g;
        VisionOps.GetImageType(gray,out var type);
        using var nativeType=type;
        VisionObject plane;
        if (type.S=="byte") plane=gray.CopyObj(1,1);
        else VisionOps.ScaleImageMax(gray,out plane);
        using var owned=plane;
        var tangent=hint.Unit;
        var normal=tangent.Left;
        double phi=Math.Atan2(-normal.Y,normal.X);
        var points=new List<Point>();
        foreach(var p in Centers(hint))
        {
            VisionOps.GenMeasureRectangle2(p.Y,p.X,phi,range,SampleHalfWidth(hint),w,h,"bilinear",out var measure);
            try
            {
                VisionOps.MeasurePos(plane,measure,1,threshold,"all","all",out var rows,out var cols,out var amplitudes,out var distances);
                using var ys=rows; using var xs=cols; using var strengths=amplitudes; using var gaps=distances;
                if (rows.Length==0) continue;
                // Prefer the edge nearest the stroke when the band contains both sides of a thin stripe.
                var nearest=Enumerable.Range(0,rows.Length).Select(k=>new Point(cols[k].D,rows[k].D)).MinBy(q=>(q-p).Length);
                VisionOps.TestRegionPoint(roi,Math.Round(nearest.Y),Math.Round(nearest.X),out var inside);
                using (inside) if (inside.I!=0) points.Add(nearest);
            }
            finally { VisionOps.CloseMeasure(measure); measure.Dispose(); }
        }
        if (points.Count<10) throw new MeasurementUnavailable($"只找到 {points.Count} 个有效边缘点。请沿清晰边缘重画，或调整搜索半宽和边缘强度。");
        Segment FitLine(List<Point> pts)
        {
            using var ys=new VisionValues(pts.Select(p=>p.Y).ToArray());
            using var xs=new VisionValues(pts.Select(p=>p.X).ToArray());
            VisionOps.GenContourPolygonXld(out var contour,ys,xs);
            using var line=contour;
            VisionOps.FitLineContourXld(line,"tukey",-1,0,5,2,out var y1,out var x1,out var y2,out var x2,out var nr,out var nc2,out var dist);
            using (y1) using (x1) using (y2) using (x2) using (nr) using (nc2) using (dist)
                return new Segment(new(x1.D,y1.D),new(x2.D,y2.D));
        }
        var fitted=FitLine(points);
        double Error(Point p)=>Math.Abs((p-fitted.A).Cross(fitted.Unit));
        var accepted=points.Where(p=>Error(p)<=1.5).ToList();
        if (accepted.Count<10 || accepted.Count<points.Count*.65)
            throw new MeasurementUnavailable("有效点没有落在同一直边上，请缩小搜索半宽或换一段更直的边。");
        fitted=FitLine(accepted);
        if (fitted.Length<hint.Length*.4 || Math.Abs(fitted.Unit.Dot(tangent))<.94)
            throw new MeasurementUnavailable("拟合方向或长度与画线偏差过大，请沿同一条边重画。");
        return new(hint,fitted,accepted.Count,Math.Sqrt(accepted.Average(p=>Math.Pow(Error(p),2))),accepted.ToArray());
    }

    internal static Reading Measure(Segment a,Segment b)
    {
        double angle=Math.Atan2(Math.Abs(a.Unit.Cross(b.Unit)),Math.Abs(a.Unit.Dot(b.Unit)))*180/Math.PI;
        if (angle>2) throw new MeasurementUnavailable($"两线夹角 {angle:0.###}°，请选取同一平面上平行的两条基准边（不超过 2°）。");
        var g=Gaps(a,b);
        double min=(g.MinB-g.MinA).Length, max=(g.MaxB-g.MaxA).Length;
        if (min<.000001 || !double.IsFinite(g.Mean)) throw new MeasurementUnavailable("两条基准边相交或重合，请重新选择。");
        if (g.Overlap<3) throw new MeasurementUnavailable("两条边的共同投影不足 3 px，请将画线延长。");
        return new(g.Mean,min,max,angle,g.Overlap);
    }

    internal static PixelCalibration Create(CameraProfile camera,double pixels,double mm,int width,int height,
        string method,Segment? a=null,Segment? b=null)
    {
        double scale=mm/pixels;
        if (!double.IsFinite(pixels) || pixels<=0 || !double.IsFinite(mm) || mm<=0 || !double.IsFinite(scale*1000)
            || !double.IsFinite(scale*scale) || scale*scale<=0)
            throw new MeasurementUnavailable("像素距离与实际尺寸都应为有限正数，请核对输入。");
        double previous=camera.Calibration?.PreviousPixelSizeUm ?? camera.PixelSizeUm;
        return new(pixels,mm,width,height,a is { } first ? LineText(first.A,first.B) : "",
            b is { } second ? LineText(second.A,second.B) : "",method,camera.DeviceId,previous,DateTime.Now);
    }
}
