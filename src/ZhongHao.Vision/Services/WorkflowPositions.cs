using LocVision.Imaging;
using ZhongHao.Vision.Models;
using K = ZhongHao.Vision.Models.FlowNodeKind;

namespace ZhongHao.Vision.Services;

// Lives for a single invocation of one flow, cleared at loop boundaries and on new acquisitions.
// A branch owns a separate working image, feature set, selected regions and last overlay.
// Keep an immutable handle at match time. Preparing one workpiece must not alter the next one.
internal sealed class WorkflowPositions(ProjectFlow flow)
{
    private sealed class Source(string parent,string name,VisionObject image,PositionReading reading,ToolRunResult pose) : IDisposable
    {
        internal readonly string Parent=parent;
        internal readonly string Name=name;
        internal readonly VisionObject Image=image.CopyObj(1,1);
        internal readonly PositionReading Reading=reading;
        internal readonly ToolRunResult Pose=pose;
        internal ProjectVisionState? Branch;
        public void Dispose() { Branch?.Dispose(); Image.Dispose(); }
    }

    internal bool Enabled { get; }=flow.Nodes.Any(UsesNamedPosition) &&
        ProjectWorkflowRunner.ReachableNodes(flow).Any(UsesNamedPosition);
    internal static bool UsesNamedPosition(FlowNode n) => n.ToolSettings.ContainsKey(PositionBinding.Follow)
        || n.ToolSettings.ContainsKey(PositionBinding.Source) || n.ToolSettings.ContainsKey(PositionBinding.Template)
        || n.Kind==K.TemplateMatch && MatchSelection.Read(n).Multiple;
    private Guid _acquisition;
    private readonly Dictionary<string,Source> _sources=new(StringComparer.Ordinal);
    private ProjectVisionState? _fixed;
    private string _default="",_latest="";
    internal ProjectVisionState? LastMarks { get; set; }

    internal void Begin(FlowNode node)
    {
        if (!Enabled) return;
        if (node.Kind==K.Camera) Clear();
        if (!PositionBinding.IsSource(node.Kind)) return;
        // Invalidate before attempting a new measurement, including branches that fail.
        if (node.Kind==K.TemplateMatch) _latest=node.Id;
        if (PositionBinding.SetsDefault(node)) _default=node.Id;
        foreach(var key in _sources.Where(p=>p.Key==node.Id || p.Value.Parent==node.Id).Select(p=>p.Key).ToArray())
        {
            if (!_sources.Remove(key,out var old)) continue;
            if (LastMarks==old.Branch) LastMarks=null;
            old.Dispose();
        }
    }

    internal void UseAcquisition(ProjectVisionState root)
    {
        if (!Enabled || _acquisition==root.AcquisitionId) return;
        Clear();
        _acquisition=root.AcquisitionId;
    }

    internal PositionReading Match(FlowNode node,ProjectVisionState root,CameraProfile camera,
        ToolRunResult pose,int width,int height)
    {
        var cfg=camera.Template;
        var reading=new PositionReading(camera.Id,PositionBinding.Origin(node,camera),width,height,
            WorkPose.From(pose),WorkPose.From(cfg),pose.Score);
        if (Enabled)
        {
            if (cfg.TrainingWidth>0 && cfg.TrainingHeight>0 && (width!=cfg.TrainingWidth || height!=cfg.TrainingHeight))
                throw new MeasurementUnavailable($"模板训练图为 {cfg.TrainingWidth} × {cfg.TrainingHeight}，本次图像为 {width} × {height}，无法使用同一位置基准。");
            _latest=node.Id;
            _sources.Add(node.Id,new("",node.Name,root.Image!,reading,pose));
        }
        return reading;
    }

    internal ProjectVisionState? Correct(FlowNode node,ProjectVisionState root,MeasurementResults results)
    {
        if (PositionBinding.SetsDefault(node)) _default=node.Id;
        if(FeaturePosition.Uses(node))
        {
            var measured=FeaturePosition.Measure(node,root,results);
            results.Position=measured;
            if(measured.NeedsReference) return null;
            var pose=new ToolRunResult
            {
                ToolId=node.Id,ToolName=node.Name,ToolType="PositionFeature",IsOk=true,
                CenterRow=measured.Current.Y,CenterColumn=measured.Current.X,Angle=measured.Current.Angle,
                ValueText=measured.Change
            };
            return Add(node,root,new Source("",node.Name,root.RawImage!,measured,pose));
        }
        string id=PositionBinding.Selected(node);
        if (id.Length==0) id=_latest;
        var locator=Require(id,root);
        var reading=locator.Reading;
        if (PositionBinding.Stored<PositionReference>(node,PositionBinding.Reference) is { } saved)
        {
            if(saved.Origin!=reading.Origin || saved.CameraId!=reading.CameraId || saved.Width!=reading.Width
                || saved.Height!=reading.Height || !saved.Pose.Valid)
                throw new MeasurementUnavailable("模板、目标序号、相机或图像尺寸已变化，请重新设定基准。");
            reading=reading with { Reference=saved.Pose };
        }
        return Add(node,root,new Source(id,node.Name,locator.Image,reading,locator.Pose));
    }

    private ProjectVisionState Add(FlowNode node,ProjectVisionState root,Source output)
    {
        _sources.Add(node.Id,output);
        try { return View(root,node.Id,output); }
        catch { _sources.Remove(node.Id); output.Dispose(); throw; }
    }

    internal ProjectVisionState Select(FlowNode node,ProjectVisionState root)
    {
        if(!Enabled || !PositionBinding.CanFollow(node.Kind)) return root;
        string id=PositionBinding.Selected(node);
        if (id.Length==0)
        {
            if (node.Kind==K.SaveInspectionView)
                return LastMarks ?? throw new MeasurementUnavailable("本帧没有可保存的有效标记。");
            id=_default;
        }
        if (id.Length==0) return root;
        if (id==PositionBinding.Fixed) return _fixed ??= root.Fork(id,root.RawImage!,null,null);
        return View(root,id,Require(id,root));
    }

    private Source Require(string id,ProjectVisionState root)
    {
        if (_acquisition!=root.AcquisitionId || !_sources.TryGetValue(id,out var source) || source.Reading.CameraId!=root.CameraId)
        {
            var name=flow.Nodes.FirstOrDefault(n=>n.Id==id)?.Name ?? "模板匹配";
            throw new MeasurementUnavailable($"「{name}」在当前相机、本次采图中没有有效定位。请先成功执行此定位节点。");
        }
        return source;
    }

    private static ProjectVisionState View(ProjectVisionState root,string id,Source source) =>
        source.Branch ??= root.Fork(id,source.Image,source.Reading,source.Pose);

    internal ProjectVisionState? BySpace(ProjectVisionState root,Guid space)
    {
        if(_acquisition==root.AcquisitionId)
        {
            if(_fixed?.SpaceId==space) return _fixed;
            foreach(var source in _sources.Values)
                if(source.Branch?.SpaceId==space) return source.Branch;
        }
        return space==root.SpaceId ? root : null;
    }

    internal void Clear()
    {
        foreach(var source in _sources.Values) source.Dispose();
        _sources.Clear();
        _fixed?.Dispose();
        _fixed=null;
        _latest=_default="";
        LastMarks=null;
        _acquisition=Guid.Empty;
    }
}
