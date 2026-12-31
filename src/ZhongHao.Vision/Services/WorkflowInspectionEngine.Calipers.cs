using LocVision.Imaging;
using ZhongHao.Vision.Models;
using static ZhongHao.Vision.Services.MeasurementGeometry;

namespace ZhongHao.Vision.Services;

public sealed partial class WorkflowInspectionEngine
{
    internal static VisionObject PrepareCaliperImage(VisionObject image,CameraProfile camera)
    {
        List<VisionObject> temps=[];
        try { return PrepareImage(image,camera,temps).CopyObj(1,1); }
        finally { foreach(var obj in temps) obj.Dispose(); }
    }

    private static ToolRunResult ExecuteCaliper(VisionToolConfig tool,ToolContext context,bool showRoi)
    {
        ToolRunResult Missing(string text,int count=0)=>new() { ToolId=tool.Id,ToolName=tool.Name,ToolType=tool.Type,
            MeasuredEdgePoints=count,IsUndetected=true,Detail="取边失败 · "+text,ValueText="未检" };
        if(context.Camera.Template.Enabled && tool.UseTemplateAlignment && context.Match is not { Found:true })
            return Missing("本帧模板未定位。");
        if(!tool.Roi.Enabled) return Missing("请在图像上绘制卡尺并启用 ROI。");
        CaliperPlan plan;
        EdgeCalipers.Reading read;
        try
        {
            plan=CaliperPlan.FromTool(tool,GetRoiGeometry(tool,context));
            read=EdgeCalipers.Measure(context.Gray,plan);
        }
        catch(Exception ex) when(ex is MeasurementUnavailable or VisionException) { return Missing(ex.Message); }
        void Overlay(VisionObject shape,string color,int size)
        {
            using(shape) AddOverlay(context.Overlays,shape,color,size);
        }
        void SegmentMark(Segment line,string color,int size)
        {
            using var y=new VisionValues(new[]{line.A.Y,line.B.Y});
            using var x=new VisionValues(new[]{line.A.X,line.B.X});
            VisionOps.GenContourPolygonXld(out var obj,y,x);
            Overlay(obj,color,size);
        }
        void RingMark(Point at,double radius,string color,int size)
        {
            VisionOps.GenCircleContourXld(out var ring,at.Y,at.X,radius,0,Math.Tau,"positive",1);
            Overlay(ring,color,size);
        }
        if(showRoi)
        {
            var boxes=plan.Boxes().ToArray();
            using var y=new VisionValues(boxes.Select(b=>b.Center.Y).ToArray());
            using var x=new VisionValues(boxes.Select(b=>b.Center.X).ToArray());
            using var a=new VisionValues(boxes.Select(b=>Math.Atan2(-b.Direction.Y,b.Direction.X)).ToArray());
            VisionOps.GenRectangle2ContourXld(out var rects,y,x,a,plan.Search,plan.HalfWidth);
            Overlay(rects,"yellow",1);
        }
        if(read.Hits.Length>0)
        {
            using var y=new VisionValues(read.Hits.Select(hit=>hit.At.Y).ToArray());
            using var x=new VisionValues(read.Hits.Select(hit=>hit.At.X).ToArray());
            VisionOps.GenCrossContourXld(out var crosses,y,x,plan.Kind==CaliperKind.Point ? 18 : 6,Math.PI/4);
            Overlay(crosses,read.Found ? "green" : "orange",2);
        }
        if(!read.Found) return Missing(read.Error,read.Hits.Length);
        bool ok=true;
        double degrees=0,radius=0;
        string? fitted=null;
        string detail=read.Summary;
        if(read.Line is { } line)
        {
            degrees=((read.Degrees+90)%180+180)%180-90;
            double diff=Math.Abs(Math.IEEERemainder(degrees-tool.GetDouble("ExpectedAngle",0),180));
            ok=diff<=tool.GetDouble("AngleTolerance",180);
            if(!ok) detail+=$" · 角度差 {diff:0.###}° 超差";
            fitted=LineText(line.A,line.B);
            SegmentMark(line,ok ? "cyan" : "red",3);
        }
        else if(read.Ring is { } circle)
        {
            radius=circle.R;
            ok=radius>=tool.GetDouble("MinRadius",0) && radius<=tool.GetDouble("MaxRadius",100000);
            if(!ok) detail+=" · 半径超差";
            RingMark(circle.Center,radius,ok ? "cyan" : "red",3);
            VisionOps.GenCrossContourXld(out var center,circle.Center.Y,circle.Center.X,16,0);
            Overlay(center,"cyan",2);
        }
        else RingMark(read.Center,5,"cyan",2);
        return new ToolRunResult { ToolId=tool.Id,ToolName=tool.Name,ToolType=tool.Type,IsOk=ok,
            MeasuredEdgePoints=read.Hits.Length, FittedLine=fitted, CenterColumn=read.Center.X, CenterRow=read.Center.Y,
            ContourCount=read.Line.HasValue ? 0 : 1, Angle=degrees, RadiusPx=radius,Area=Math.PI*radius*radius,
            FitErrorPx=plan.Kind==CaliperKind.Point ? null : read.Rms,
            EdgeContrast=plan.Kind==CaliperKind.Point ? read.Hits[0].Strength : null,
            ValueText=read.Line.HasValue ? $"{degrees:0.##}° / {read.Hits.Length} 点" : read.Summary,
            Detail=detail+$" · {read.Hits.Length}/{plan.Samples} 个有效点" };
    }
}
