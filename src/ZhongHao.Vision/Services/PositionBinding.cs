using System.Globalization;
using System.IO;
using System.Text.Json;
using ZhongHao.Vision.Models;
using K = ZhongHao.Vision.Models.FlowNodeKind;

namespace ZhongHao.Vision.Services;

// A pose uses the shape model origin (column X, row Y). Angles are in degrees.
internal readonly record struct WorkPose(double X, double Y, double Angle)
{
    internal bool Valid => double.IsFinite(X) && double.IsFinite(Y) && double.IsFinite(Angle);
    internal static WorkPose From(ToolRunResult result) => new(result.CenterColumn,result.CenterRow,result.Angle);
    internal static WorkPose From(TemplateConfig template) => new(template.ReferenceColumn,template.ReferenceRow,0);
    public override string ToString() => $"X {X:0.##}  Y {Y:0.##}  {Angle:0.##}°";
}

internal sealed record PositionReading(string CameraId, string Origin, int Width, int Height,
    WorkPose Current, WorkPose Reference, double Score,bool NeedsReference=false)
{
    internal bool IsFeature=>Origin.StartsWith("feature/",StringComparison.Ordinal);
    internal double Dx => Current.X-Reference.X;
    internal double Dy => Current.Y-Reference.Y;
    internal double Rotation => Math.IEEERemainder(Current.Angle-Reference.Angle,360);
    internal string Change => $"ΔX {Dx:+0.##;-0.##;0}  ΔY {Dy:+0.##;-0.##;0} px  Δ角 {Rotation:+0.##;-0.##;0}°";
    internal void Write(IDictionary<string,string> values)
    {
        static string N(double n) => n.ToString("G",CultureInfo.InvariantCulture);
        values["referenceX"]=N(Reference.X);
        values["referenceY"]=N(Reference.Y);
        values["referenceAngle"]=N(Reference.Angle);
        values["offsetX"]=N(Dx);
        values["offsetY"]=N(Dy);
        values["rotation"]=N(Rotation);
    }
}

internal sealed record PositionReference(string CameraId,string Origin,int Width,int Height,WorkPose Pose);
internal sealed record NodeTemplate(string CameraId,TemplateConfig Template,PreprocessConfig Preprocess);
internal sealed record MatchSelection(string Order,int Index,int Count)
{
    internal const string Score="分数从高到低", Horizontal="从左到右", Vertical="从上到下";
    internal static readonly string[] Orders=[Score,Horizontal,Vertical];
    internal bool Valid => Orders.Contains(Order) && Count is >=1 and <=100 && Index>=1 && Index<=Count;
    internal bool Multiple => Count>1;
    internal static MatchSelection Read(FlowNode n)
    {
        int Number(string key) => int.TryParse(n.ToolSettings.GetValueOrDefault(key,"1"),out int v) ? v : 0;
        return new(n.ToolSettings.GetValueOrDefault("poseOrder",Score),Number("poseIndex"),Number("poseCount"));
    }
}

// These keys are persisted with the node. References always use stable node ids, never names or palette indices.
internal static class PositionBinding
{
    internal const string Follow="followPose", Fixed="$raw", Source="poseSource", Default="poseDefault",
        Reference="poseReference", Template="poseTemplate", Box="poseBox";
    internal static bool IsSource(K kind) => kind is K.TemplateMatch or K.PositionCorrection;
    internal static bool ValidBox(RoiSettings box,bool pointBand=false) => box.Enabled && ToolParameterValidation.ValidGeometry(box)
        && box.Width>=3 && box.Height>=(pointBand ? 1 : 3) && Math.Abs(box.Angle)<=360;
    internal static bool CanFollow(K kind) => FlowNode.UsesCamera(kind) && !IsSource(kind)
        && kind is not (K.Camera or K.ImageSource or K.PartRecord or K.PartCapture);
    internal static string Selected(FlowNode n) =>
        n.ToolSettings.GetValueOrDefault(n.Kind==K.PositionCorrection ? Source : Follow,"");
    internal static bool SetsDefault(FlowNode n) =>
        n.Kind==K.PositionCorrection && n.ToolSettings.GetValueOrDefault(Default,"1")=="1";
    internal static bool SameCamera(FlowNode a,FlowNode b) => a.CameraId==b.CameraId
        || ProjectWorkflowRunner.HasInput(a,"cameraId") || ProjectWorkflowRunner.HasInput(b,"cameraId");
    internal static bool Allowed(FlowNode n,FlowNode other) => other.Id!=n.Id && SameCamera(n,other)
        && (n.Kind==K.PositionCorrection ? other.Kind==K.TemplateMatch : CanFollow(n.Kind) && IsSource(other.Kind));

    internal static HashSet<string> Upstream(ProjectFlow flow,FlowNode n)
    {
        var previous=flow.Links.ToLookup(link=>link.ToNodeId,link=>link.FromNodeId);
        var seen=new HashSet<string>(StringComparer.Ordinal) { n.Id };
        var queue=new Queue<string>();
        queue.Enqueue(n.Id);
        while(queue.TryDequeue(out var id))
            foreach (string prev in previous[id]) if(seen.Add(prev)) queue.Enqueue(prev);
        seen.Remove(n.Id);
        return seen;
    }

    internal static string Origin(FlowNode n,CameraProfile camera)
    {
        var match=MatchSelection.Read(n);
        return $"{n.Id}/{camera.Template.SourceImageId}/{camera.Template.TrainingId}/{match.Order}/{match.Index}/{match.Count}";
    }

    internal static T? Stored<T>(FlowNode n,string key) where T:class
    {
        if(!n.ToolSettings.TryGetValue(key,out var value)) return null;
        try { return JsonSerializer.Deserialize<T>(value) ?? throw new JsonException(); }
        catch(JsonException ex) { throw new InvalidDataException($"「{n.Name}」定位设置损坏，请重新设置模板或基准。",ex); }
    }

    internal static CameraProfile ForMatch(FlowNode n,CameraProfile camera)
    {
        var stored=Stored<NodeTemplate>(n,Template);
        if (stored==null) return camera;
        if (stored.CameraId!=camera.Id || stored.Template is not { HasSourceImage:true, IsTrained:true }
            || stored.Preprocess==null)
            throw new InvalidDataException($"「{n.Name}」独立模板与当前相机不符，请重新训练或改用相机模板。");
        return new CameraProfile { Id=camera.Id,Name=camera.Name,Template=stored.Template,
            Preprocess=stored.Preprocess,PixelSizeUm=camera.PixelSizeUm,Calibration=camera.Calibration,DeviceId=camera.DeviceId };
    }

    internal static string? Validate(ProjectFlow flow,FlowNode n)
    {
        if(n.Kind==K.TemplateMatch)
        {
            if (!MatchSelection.Read(n).Valid) return "请检查匹配顺序、目标数量（1～100）和目标序号。";
            if(n.ToolSettings.ContainsKey(Template) && ProjectWorkflowRunner.HasInput(n,"cameraId"))
                return "独立模板需要绑定固定相机，请取消 cameraId 变量输入。";
            return null;
        }
        if(!CanFollow(n.Kind) && n.Kind!=K.PositionCorrection) return null;
        string id=Selected(n);
        if(id.Length==0) return null;
        if(FeaturePosition.Uses(n)) return FeaturePosition.Validate(flow,n);
        if(id==Fixed && CanFollow(n.Kind)) return null;
        var other=flow.Nodes.FirstOrDefault(p=>p.Id==id);
        if(other==null || !Allowed(n,other))
            return "定位来源已删除、类型不同或相机不一致，请重新选择同一相机的上游定位。";
        if (!Upstream(flow,n).Contains(id)) return $"「{other.Name}」不在此节点上游，请先连接定位节点。";
        return null;
    }
}
