using LocVision.Imaging;
using static ZhongHao.Vision.Services.MeasurementGeometry;

namespace ZhongHao.Vision.Services;

internal enum CaliperKind { Line, Circle, Point }

/// <summary>
/// 所有坐标都是原图像素。直线沿笔画排布，圆从圆心拖到圆周，单点沿笔画扫过边缘。
/// 预览与生产共用同一组扫描框，显示缩放不改变采样位置。
/// </summary>
internal sealed partial record CaliperPlan(CaliperKind Kind, Segment Stroke)
{
    internal double HalfRange { get; init; }=12;
    internal double HalfWidth { get; init; }=3;
    internal int Count { get; init; }=Kind==CaliperKind.Point ? 1 : 15;
    internal int Minimum { get; init; }=Kind==CaliperKind.Point ? 1 : 5;
    internal double Threshold { get; init; }=15;
    internal double Sigma { get; init; }=1;
    internal double Sweep { get; init; }=360;
    internal bool Reverse { get; init; }
    internal string Transition { get; init; }="不限";
    internal string Select { get; init; }="最近边";
    internal double Angle=>Math.Atan2(Stroke.B.Y-Stroke.A.Y,Stroke.B.X-Stroke.A.X);
    internal double Search=>Kind==CaliperKind.Point ? Stroke.Length/2 : HalfRange;
    internal int Samples=>Count;
    internal int Required=>Minimum;
    internal int MinCount=>Kind==CaliperKind.Point ? 1 : 3;
    internal int MinRequired=>Kind==CaliperKind.Point ? 1 : Kind==CaliperKind.Line ? 2 : 3;
    internal Point Pivot=>Kind==CaliperKind.Circle ? Stroke.A : (Stroke.A+Stroke.B)*.5;
    internal Point ScanUnit=>Axis switch
    {
        ScanAxis.Horizontal=>UnitAt(BasisAngle),
        ScanAxis.Vertical=>UnitAt(BasisAngle+Math.PI/2),
        _=>Kind==CaliperKind.Line ? Stroke.Unit.Left : Stroke.Unit
    };
    internal static Point UnitAt(double theta)=>new(Math.Cos(theta),Math.Sin(theta));
    internal readonly record struct Box(Point Center,Point Direction,double HalfLength,double HalfWidth);

    internal IEnumerable<Box> Boxes()
    {
        if(Stroke.Length<1e-6 || Samples is <1 or >128) yield break;
        for(int i=0;i<Samples;i++)
        {
            Point direction,center;
            if(Kind==CaliperKind.Circle)
            {
                double angle=Angle+Sweep*Math.PI/180*i/(Sweep==360 ? Count : Math.Max(1,Count-1));
                direction=UnitAt(angle);
                center=Stroke.A+direction*Stroke.Length;
            }
            else if(Kind==CaliperKind.Point)
            {
                direction=ScanUnit;
                // 多把找点卡尺在扫描线两侧对称排布，输出仍为一个实际采到的点。
                center=Pivot+direction.Left*((i-(Samples-1)*.5)*2*HalfWidth);
            }
            else
            {
                direction=ScanUnit;
                // 在端部保留半个卡尺宽，避免用到相邻的拐角。
                double inset=Math.Min(.16,Math.Max(.03,HalfWidth/Stroke.Length));
                double position=inset+(1-inset*2)*i/Math.Max(1,Count-1);
                center=Stroke.A+(Stroke.B-Stroke.A)*position;
            }
            yield return new Box(center,direction*(Reverse ? -1 : 1),Search,HalfWidth);
        }
    }

    internal void Validate(int width,int height)
    {
        bool Inside(Point p)=>p.X>=-1e-5 && p.Y>=-1e-5 && p.X<=width-1+1e-5 && p.Y<=height-1+1e-5;
        if(!Inside(Stroke.B) || (!Inside(Stroke.A) && Kind!=CaliperKind.Circle))
            throw new MeasurementUnavailable("请在当前图像范围内重新绘制卡尺。");
        if(!double.IsFinite(Stroke.Length) || Stroke.Length>2*Math.Max(width,height))
            throw new MeasurementUnavailable("卡尺尺寸超出图像。");
        if(Stroke.Length<(Kind==CaliperKind.Line ? 12 : 8))
            throw new MeasurementUnavailable(Kind==CaliperKind.Circle ? "请将半径拉长至至少 8 px。" :
                Kind==CaliperKind.Point ? "请跨过边缘拖出至少 8 px 的线段。" : "请沿边缘拖出至少 12 px 的线段。");
        if(!double.IsFinite(HalfWidth) || HalfWidth is <.5 or >128)
            throw new MeasurementUnavailable("采样宽度应为 1～256 px。");
        if(Kind!=CaliperKind.Point && (!double.IsFinite(HalfRange) || HalfRange is <4 or >1024))
            throw new MeasurementUnavailable("搜索半宽应为 4～1024 px。");
        if(Count<MinCount || Count>128 || Minimum<MinRequired || Minimum>Count)
            throw new MeasurementUnavailable($"请设置 {MinCount}～128 把卡尺，有效点下限应为 {MinRequired}～{Count}。");
        if(Kind==CaliperKind.Line && Math.Abs(Stroke.Unit.Cross(ScanUnit))<.01)
            throw new MeasurementUnavailable("扫描方向与指引线平行，无法跨过边缘。请选择垂直于边缘的方向或随线扫描。");
        if(Kind==CaliperKind.Circle && (HalfRange>=Stroke.Length || !double.IsFinite(Sweep) || Sweep is <15 or >360))
            throw new MeasurementUnavailable("搜索半宽应小于半径，圆弧角度应为 15～360°。");
        if(!double.IsFinite(Threshold) || Threshold is <.01 or >65535)
            throw new MeasurementUnavailable("边缘强度下限应为 0.01～65535。");
        if(!double.IsFinite(Sigma) || Sigma is <.4 or >100 || Sigma>Search*.5)
            throw new MeasurementUnavailable("平滑 σ 应为 0.4～100，且不能超过扫描长度的四分之一。");
        if(Select is not ("最近边" or "最强边" or "第一条" or "最后一条") || Transition is not ("不限" or "暗到亮" or "亮到暗"))
            throw new MeasurementUnavailable("请重新选择取边方式与极性。");
    }
}

internal static class EdgeCalipers
{
    internal readonly record struct Hit(int Index,Point At,double Strength);
    internal sealed record Reading(Hit[] Hits,Segment? Line=null,Circle? Ring=null,double Rms=0,string Error="")
    {
        internal bool Found=>Error.Length==0 && Hits.Length!=0;
        internal Point Center=>Ring?.Center ?? (Line is { } l ? (l.A+l.B)*.5 : Hits[0].At);
        internal double Degrees=>Line is { } l ? Math.Atan2(l.Unit.Y,l.Unit.X)*180/Math.PI : 0;
        internal string Summary=>!Found ? Error : Line is { } line
            ? $"直线 {(Math.Abs(Degrees)<.005 ? 0 : Degrees):0.##}°   段长 {line.Length:0.###} px   误差 {Rms:0.###} px"
            : Ring is { } ring ? $"半径 {ring.R:0.###} px   直径 {ring.R*2:0.###} px   误差 {Rms:0.###} px"
            : $"X {Center.X:0.###}   Y {Center.Y:0.###}   { (Hits[0].Strength>0 ? "暗到亮" : "亮到暗") } · 强度 {Math.Abs(Hits[0].Strength):0.##}";
    }

    internal static Reading Measure(VisionObject gray,CaliperPlan plan,CancellationToken token=default)
    {
        VisionOps.GetImageSize(gray,out var w,out var h);
        using var width=w; using var height=h;
        plan.Validate(width.I,height.I);
        VisionOps.GetDomain(gray,out var raw);
        using var domain=raw;
        string transition=plan.Transition switch { "暗到亮"=>"positive","亮到暗"=>"negative",_=>"all" };
        List<Hit> hits=[];
        int index=-1;
        foreach(var box in plan.Boxes())
        {
            token.ThrowIfCancellationRequested();
            index++;
            var p=box.Center;
            double phi=Math.Atan2(-box.Direction.Y,box.Direction.X);
            VisionOps.GenMeasureRectangle2(p.Y,p.X,phi,box.HalfLength,box.HalfWidth,w,h,"bilinear",out var measure);
            try
            {
                VisionOps.MeasurePos(gray,measure,plan.Sigma,plan.Threshold,transition,"all",out var ys,out var xs,out var amplitudes,out var gaps);
                using var rows=ys; using var cols=xs; using var strengths=amplitudes; using var distances=gaps;
                if(xs.Length==0) continue;
                // 卡尺的一维测量不限制到图像 domain，排除掩膜外或位置修正后的无效点。
                double best=double.PositiveInfinity;
                Hit? selected=null;
                for(int i=0;i<xs.Length;i++)
                {
                    Point at=new(xs[i].D,ys[i].D);
                    double signed=(at-p).Dot(box.Direction);
                    double key=plan.Select switch
                    {
                        "最强边"=>-Math.Abs(amplitudes[i].D),"第一条"=>signed,"最后一条"=>-signed,_=>Math.Abs(signed)
                    };
                    if(key>=best) continue;
                    VisionOps.TestRegionPoint(domain,Math.Round(at.Y),Math.Round(at.X),out var valid);
                    using(valid) if(valid.I==0) continue;
                    best=key;
                    selected=new Hit(index,at,amplitudes[i].D);
                }
                if(selected is { } hit) hits.Add(hit);
            }
            finally { VisionOps.CloseMeasure(measure); measure.Dispose(); }
        }
        Reading Fail(string why)=>new(hits.ToArray(),Error:why);
        if(hits.Count<plan.Required)
            return Fail($"有效点 {hits.Count}/{plan.Samples}，需要 {plan.Required} 个。请检查箭头方向、极性和强度。");
        if(plan.Kind==CaliperKind.Point)
        {
            // 用最接近中位位置的真实命中点，不在两条轮廓之间制造一个点。
            double Along(Hit h)=>(h.At-plan.Pivot).Dot(plan.ScanUnit);
            double middle=Median(hits.Select(Along));
            return new(hits.OrderBy(h=>Math.Abs(Along(h)-middle)).ThenBy(h=>Math.Abs(2*h.Index-plan.Count+1)).ToArray());
        }
        // 先用多点拟合估计偏差，再按中位绝对偏差剔除离群点，最终只统计参与拟合的点。
        for(int pass=0;pass<4;pass++)
        {
            Segment? line=null;
            Circle? ring=null;
            double Error(Hit hit)=>ring is { } circle ? Math.Abs((hit.At-circle.Center).Length-circle.R)
                : Math.Abs((hit.At-line!.Value.A).Cross(line.Value.Unit));
            if(plan.Kind==CaliperKind.Line) line=FitLine(hits,plan.Stroke.Unit);
            else
            {
                ring=FitCircle(hits);
                if(ring==null) return Fail("边缘点接近共线，请扩大圆弧范围或重新画圆。");
            }
            double[] errors=hits.Select(Error).ToArray();
            double median=Median(errors);
            double cutoff=Math.Max(1,median+3.5*1.4826*Median(errors.Select(x=>Math.Abs(x-median))));
            if(pass<3 && errors.Max()>cutoff)
            {
                hits=hits.Where((_,i)=>errors[i]<=cutoff).ToList();
                if(hits.Count<plan.Required) return Fail($"去除离群点后仅 {hits.Count} 个有效点，请调整卡尺。");
                continue;
            }
            if(line is { } segment && (segment.Length<1 || Math.Abs(segment.Unit.Dot(plan.Stroke.Unit))<.65))
                return Fail("边缘点方向与指引线不一致，请沿同一条直边画线。");
            if(ring is { } c && (c.R<=0 || !double.IsFinite(c.R) || Math.Abs(c.R-plan.Stroke.Length)>plan.HalfRange*1.5))
                return Fail("拟合圆超出卡尺范围，请重画圆或增大圆弧角度。");
            double rms=Math.Sqrt(errors.Average(x=>x*x));
            if(rms>Math.Max(1.5,Math.Min(8,plan.HalfRange*.25)))
                return Fail($"拟合误差 {rms:0.##} px 过大，请缩小搜索范围，避开相邻轮廓。");
            return new(hits.ToArray(),line,ring,rms);
        }
        return Fail("未找到稳定边缘。");
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted=values.Order().ToArray();
        return .5*(sorted[sorted.Length/2]+sorted[(sorted.Length-1)/2]);
    }
    private static Segment FitLine(List<Hit> hits,Point guide)
    {
        Point center=new(hits.Average(h=>h.At.X),hits.Average(h=>h.At.Y));
        var p=hits.Select(h=>h.At-center).ToArray();
        double phi=.5*Math.Atan2(2*p.Sum(t=>t.X*t.Y),p.Sum(t=>t.X*t.X-t.Y*t.Y));
        Point dir=CaliperPlan.UnitAt(phi);
        if(dir.Dot(guide)<0) dir=dir*(-1);
        return new(center+dir*p.Min(t=>t.Dot(dir)),center+dir*p.Max(t=>t.Dot(dir)));
    }
    private static Circle? FitCircle(List<Hit> hits)
    {
        Point mean=new(hits.Average(h=>h.At.X),hits.Average(h=>h.At.Y));
        var p=hits.Select(h=>h.At-mean).ToArray();
        double xx=p.Sum(v=>v.X*v.X),xy=p.Sum(v=>v.X*v.Y),yy=p.Sum(v=>v.Y*v.Y);
        double xz=p.Sum(v=>v.X*v.Dot(v)),yz=p.Sum(v=>v.Y*v.Dot(v));
        double det=xx*yy-xy*xy;
        if(det<=1e-10*Math.Max(1,(xx+yy)*(xx+yy))) return null;
        var center=mean+new Point((xz*yy-yz*xy)/(2*det),(yz*xx-xz*xy)/(2*det));
        return new Circle(center,hits.Average(h=>(h.At-center).Length));
    }
}
