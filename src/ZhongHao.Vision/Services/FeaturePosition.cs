using LocVision.Imaging;
using ZhongHao.Vision.Models;
using static ZhongHao.Vision.Services.MeasurementGeometry;
using B=ZhongHao.Vision.Services.PositionBinding;

namespace ZhongHao.Vision.Services;

// Feature sources are measured in the current camera's acquisition coordinates.
// Point A is the origin of the directed two-point frame. A line alone is unoriented.
internal static class FeaturePosition
{
    internal const string Single="$point", Pair="$twoPoints", Line="$line", PointLine="$pointLine";
    internal const string A="posePointA", BPoint="posePointB", Edge="poseLine";
    internal static readonly (string Key,string Title)[] Modes=[
        (Single,"单点 · 仅平移"),(Pair,"两点 · 平移和旋转"),
        (Line,"直线 · 中点和方向"),(PointLine,"点和直线 · 原点与方向")
    ];
    internal static bool IsFeature(string id)=>id is Single or Pair or Line or PointLine;
    internal static bool Uses(FlowNode n)=>n.Kind==FlowNodeKind.PositionCorrection && IsFeature(B.Selected(n));
    internal static IEnumerable<(string Key,string Title,MeasurementInput Kind)> Inputs(string mode)
    {
        if(mode is Single or Pair or PointLine) yield return (A,mode==Pair ? "原点 A" : "定位点",MeasurementInput.Point);
        if(mode==Pair) yield return (BPoint,"方向点 B",MeasurementInput.Point);
        if(mode is Line or PointLine) yield return (Edge,"方向线",MeasurementInput.Line);
    }
    internal static string Origin(FlowNode n) => "feature/"+B.Selected(n)+"/"+
        string.Join("/",Inputs(B.Selected(n)).Select(p=>n.ToolSettings.GetValueOrDefault(p.Key,"")));

    internal static string? Validate(ProjectFlow flow,FlowNode n)
    {
        var upstream=B.Upstream(flow,n);
        foreach(var item in Inputs(B.Selected(n)))
        {
            if(!MeasurementLink.TryParse(n.ToolSettings.GetValueOrDefault(item.Key),out var link)
                || MeasurementLink.KindOf(link.Field)!=item.Kind)
                return "请选择上游工具的"+item.Title+"。";
            var source=flow.Nodes.FirstOrDefault(p=>p.Id==link.NodeId);
            if(source==null || !upstream.Contains(link.NodeId)) return $"「{item.Title}」需要已连接的上游结果。";
            if(FlowNode.UsesCamera(source.Kind) && !B.SameCamera(n,source))
                return $"「{item.Title}」和位置修正的相机不同。";
        }
        if (B.Selected(n)==Pair && n.ToolSettings[A]==n.ToolSettings[BPoint]) return "原点和方向点不能引用同一个结果。";
        return null;
    }

    internal static PositionReading Measure(FlowNode n,ProjectVisionState root,MeasurementResults results)
    {
        string Read(string key)
        {
            if(!MeasurementLink.TryParse(n.ToolSettings.GetValueOrDefault(key),out var link))
                throw new MeasurementUnavailable("请先选择定位所需的测量结果。");
            return results.Acquired(link,root.AcquisitionId);
        }
        string mode=B.Selected(n);
        Point origin;
        double angle=0;
        if(mode is Line or PointLine)
        {
            var line=ReadLine(Read(Edge),"方向线");
            origin=mode==Line ? (line.A+line.B)*.5 : ReadPoint(Read(A),"定位点");
            angle=Direction(line.A,line.B);
        }
        else
        {
            origin=ReadPoint(Read(A),"原点");
            if (mode==Pair) angle=Direction(origin,ReadPoint(Read(BPoint),"方向点"));
        }
        VisionOps.GetImageSize(root.Image!,out var w,out var h);
        using var width=w; using var height=h;
        if (origin.X<0 || origin.X>=w.I || origin.Y<0 || origin.Y>=h.I)
            throw new MeasurementUnavailable("定位原点超出当前图像。");
        string stamp=Origin(n);
        var saved=B.Stored<PositionReference>(n,B.Reference);
        if (saved!=null && (saved.CameraId!=root.CameraId || saved.Origin!=stamp || saved.Width!=w.I ||
            saved.Height!=h.I || !saved.Pose.Valid)) saved=null;
        if (mode is Line or PointLine)
        {
            // An edge cannot distinguish a 180° turn. Take the nearest equivalent direction.
            double a0=saved?.Pose.Angle ?? 0;
            angle=a0+Math.IEEERemainder(angle-a0,180);
        }
        var current=new WorkPose(origin.X,origin.Y,angle);
        return new(root.CameraId,stamp,w.I,h.I,current,saved?.Pose ?? current,0,NeedsReference:saved==null);

        static double Direction(Point p,Point q)
        {
            var v=q-p;
            if (v.Length<1) throw new MeasurementUnavailable("方向点重合或间距不足 1 像素，无法确定角度。");
            return Math.Atan2(-v.Y,v.X)*180/Math.PI;
        }
    }
}
