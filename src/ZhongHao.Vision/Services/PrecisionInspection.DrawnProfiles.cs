using System.Text.Json;
using LocVision.Imaging;
using ZhongHao.Vision.Models;
using K=ZhongHao.Vision.Models.FlowNodeKind;
using P=ZhongHao.Vision.Services.MeasurementGeometry.Point;
using Edge=ZhongHao.Vision.Services.MeasurementGeometry.Segment;

namespace ZhongHao.Vision.Services;

/// <summary>自动测量继续使用原配置。开始手绘后需两组均有效，不能退回自动找边。</summary>
internal static class ProfileCalipers
{
    internal static bool Supported(K kind)=>kind is K.ProfileLength or K.EndParallelism or K.ChamferAngle;
    internal static bool AutoOnly(string key)=>key is "polarity" or "threshold" or "minArea" or "scan"
        or "startPx" or "stopPx" or "end" or "corner" or "endProfiles" or "bevelProfiles" or "direction" or "transition" or "select";
    private static string Key(bool second)=>second ? "profileCaliperB" : "profileCaliperA";
    internal static bool Has(FlowNode node,bool second)=>node.ToolSettings.ContainsKey(Key(second));
    internal static bool Enabled(FlowNode node)=>Supported(node.Kind) && (Has(node,false) || Has(node,true));
    internal static void Reset(FlowNode node)
    {
        node.ToolSettings.Remove(Key(false));
        node.ToolSettings.Remove(Key(true));
    }
    internal static void Store(FlowNode node,bool second,CaliperPlan plan)
    {
        Dictionary<string,string> fields=[];
        plan.WriteFlow(fields);
        node.ToolSettings[Key(second)]=JsonSerializer.Serialize(fields);
    }
    internal static CaliperPlan? Get(FlowNode node,bool second)
    {
        if(!Has(node,second)) return null;
        try
        {
            var fields=JsonSerializer.Deserialize<Dictionary<string,string>>(node.ToolSettings[Key(second)]);
            return CaliperPlan.FromFlow(K.LineCaliper,k=>fields?.GetValueOrDefault(k) ?? "");
        }
        catch(Exception e) when(e is JsonException or MeasurementUnavailable)
        {
            throw new MeasurementUnavailable($"第 {(second?2:1)} 组卡尺设置无效，请重新绘制。");
        }
    }
}

internal sealed partial class PrecisionInspection
{
    private Result MeasureDrawnProfile()
    {
        bool chamfer=node.Kind==K.ChamferAngle;
        var a=ProfileCalipers.Get(node,false);
        var b=ProfileCalipers.Get(node,true);
        if(a==null || b==null) return Invalid(chamfer ? "请分别画端线和斜边卡尺。" : "请分别画端线 A 和 B 的卡尺。");
        EdgeCalipers.Reading Sample(CaliperPlan plan,string color)
        {
            var fit=EdgeCalipers.Measure(image,plan,token);
            var boxes=plan.Boxes().ToArray();
            using var rows=new VisionValues(boxes.Select(r=>r.Center.Y).ToArray());
            using var cols=new VisionValues(boxes.Select(r=>r.Center.X).ToArray());
            using var angles=new VisionValues(boxes.Select(r=>Math.Atan2(-r.Direction.Y,r.Direction.X)).ToArray());
            VisionOps.GenRectangle2ContourXld(out var guides,rows,cols,angles,plan.Search,plan.HalfWidth);
            Overlay(guides,color,1);
            if(fit.Hits.Length>0)
            {
                using var y=new VisionValues(fit.Hits.Select(hit=>hit.At.Y).ToArray());
                using var x=new VisionValues(fit.Hits.Select(hit=>hit.At.X).ToArray());
                VisionOps.GenCrossContourXld(out var crosses,y,x,6,Math.PI/4);
                Overlay(crosses,fit.Found ? "green" : "orange",2);
            }
            if(fit.Line is { } l) Segment(l.A.X,l.A.Y,l.B.X,l.B.Y,color);
            return fit;
        }
        var left=Sample(a,"cyan");
        var right=Sample(b,"yellow");
        Value("coverage",100.0*(left.Hits.Length+right.Hits.Length)/(a.Count+b.Count));
        if(!left.Found || left.Line is not { } first) return Invalid((chamfer ? "端线" : "端线 A")+" · "+left.Error);
        if(!right.Found || right.Line is not { } second) return Invalid((chamfer ? "斜边" : "端线 B")+" · "+right.Error);
        double Contrast(EdgeCalipers.Reading r,P normal)
        {
            double Delta(P p)
            {
                var m=p-normal*2;
                var n=p+normal*2;
                return Math.Abs(Pixel(m.X,m.Y)-Pixel(n.X,n.Y));
            }
            return Median(r.Hits.Select(h=>Delta(h.At)).Where(double.IsFinite));
        }
        double contrast=Math.Min(Contrast(left,first.Unit.Left),Contrast(right,second.Unit.Left));
        Value("edgeContrast",contrast);
        int min=Int("edgeMinimum");
        if(min>0 && (!double.IsFinite(contrast) || contrast<min)) return Invalid("所画边缘的灰度差不足。");

        // 对齐两组卡尺的切向。笔画起止点对调不影响长度和锐角。
        var u=first.Unit; var v=second.Unit;
        if(u.Dot(v)<0) v=v*(-1);
        double angle=Degrees(Math.Atan2(Math.Abs(u.Cross(v)),u.Dot(v)));
        var tangent=chamfer ? u : (u+v)*(1/(u+v).Length);
        var normal=tangent.Left;
        var center=(left.Center+right.Center)*.5;
        double half=Math.Max(first.Length,second.Length)/2;
        if(node.Kind==K.ProfileLength)
        {
            // 在两段共同覆盖区的中点，沿平均法向求交，不延长到实际采样范围之外。
            double Low(Edge l)=>Math.Min(l.A.Dot(tangent),l.B.Dot(tangent));
            double High(Edge l)=>Math.Max(l.A.Dot(tangent),l.B.Dot(tangent));
            P At(Edge l,double s)=>l.A+l.Unit*((s-l.A.Dot(tangent))/l.Unit.Dot(tangent));
            double lo=Math.Max(Low(first),Low(second)),hi=Math.Min(High(first),High(second));
            if(hi-lo<1) return Invalid("两组端线的采样区没有共同覆盖范围，请沿相对的两条边绘制。");
            double Gap(double s)=>(At(second,s)-At(first,s)).Dot(normal);
            if(Gap(lo)*Gap(hi)<=0) return Invalid("两条端线相交或重合，无法量长。");
            var p=At(first,(lo+hi)*.5); var q=At(second,(lo+hi)*.5);
            center=(p+q)*.5;
            half=(q-p).Length/2;
            if(half<1e-5) return Invalid("两组卡尺找到了同一条边。");
        }
        if(normal.X<0 || normal.X==0 && normal.Y<0) normal=normal*(-1);
        Value("column",center.X); Value("row",center.Y);
        Value("axisAngle",Degrees(Math.Atan2(normal.Y,normal.X)));
        output["pointXY"]=center.Coordinates;
        var start=center-normal*half; var finish=center+normal*half;
        output["axisLine"]=MeasurementGeometry.LineText(start,finish);
        output[chamfer ? "lineXY" : "lineA"]=MeasurementGeometry.LineText(first.A,first.B);
        output[chamfer ? "bevelLine" : "lineB"]=MeasurementGeometry.LineText(second.A,second.B);
        if(chamfer)
        {
            bool bad=limits && !Within(angle,"angleMin","angleMax");
            output["end"]="手绘"; output["side"]="手绘";
            Value("angle",angle); Value("angleNg",bad?1:0);
            return Decision(bad,"ANGLE",$"端线与斜边夹角 {angle:F3}°");
        }
        if(node.Kind==K.EndParallelism)
        {
            bool bad=limits && angle>Num("parallel",0,90);
            Value("parallelError",angle); Value("parallelNg",bad?1:0);
            return Decision(bad,"PARALLEL",$"端线角差 {angle:F3}°");
        }
        double length=2*half;
        bool ng=limits && !Within(length*pitch,"lengthMin","lengthMax");
        Value("lengthPx",length); Value("lengthMm",length*pitch); Value("lengthNg",ng?1:0);
        Segment(start.X,start.Y,finish.X,finish.Y,ng ? "red" : "green");
        return Decision(ng,"LENGTH","长度 "+Size(length));
    }
}
