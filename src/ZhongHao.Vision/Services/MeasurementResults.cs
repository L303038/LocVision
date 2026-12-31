using LocVision.Imaging;
using ZhongHao.Vision.Models;
using K = ZhongHao.Vision.Models.FlowNodeKind;

namespace ZhongHao.Vision.Services;

internal sealed class MeasurementUnavailable(string message) : InvalidOperationException(message);

internal readonly record struct MeasurementLink(string NodeId, string Field)
{
    // A stable id survives renaming, reordering, serialization and undo. The editor displays the name.
    private const string Prefix = "{测量.";
    public override string ToString() => Prefix + NodeId + "." + Field + "}";
    internal static bool TryParse(string? text, out MeasurementLink link)
    {
        link = default;
        if (text == null || !text.StartsWith(Prefix,StringComparison.Ordinal) || !text.EndsWith('}')) return false;
        int dot = text.LastIndexOf('.');
        if (dot <= Prefix.Length || dot >= text.Length-2 || text.AsSpan(Prefix.Length,text.Length-Prefix.Length-1).ContainsAny('{','}')) return false;
        link = new(text[Prefix.Length..dot],text[(dot+1)..^1]);
        return true;
    }

    internal bool SuppliesCoordinates(K receiver) =>
        KindOf(Field) is MeasurementInput.Point or MeasurementInput.Line or MeasurementInput.Circle or MeasurementInput.Region
        || receiver is K.MakePoint or K.CircleByCenter or K.CircleOffset or K.PointDistance
            && Field is "column" or "row" or "x1" or "x2" or "y1" or "y2" or "radiusPx";

    internal static MeasurementInput KindOf(string field) => field switch
    {
        "pointXY" or "pointA" or "pointB" or "startXY" or "endXY" => MeasurementInput.Point,
        "lineXY" or "axisLine" or "lineA" or "lineB" or "bevelLine" => MeasurementInput.Line,
        "circleXY" => MeasurementInput.Circle,
        "region" => MeasurementInput.Region,
        "lengths" or "widths" or "areas" or "lengthsMm" or "widthsMm" or "areasMm2" => MeasurementInput.Series,
        _ => MeasurementInput.Number
    };
}

// One scope per flow invocation, including each iteration of a passive flow. Only requested
// fields and regions are retained. No image handles enter recipes, global variables or logs.
internal sealed class MeasurementResults : IDisposable
{
    private readonly FlowRunContext _context;
    private readonly MeasurementResults? _previous;
    private readonly Dictionary<string,HashSet<string>> _requests = new(StringComparer.Ordinal);
    private readonly Dictionary<MeasurementLink,(string Value,Guid Space)> _values = [];
    private readonly Dictionary<string,VisionObject> _regions = new(StringComparer.Ordinal);
    private readonly Dictionary<string,string> _names = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid,MeasurementFrame> _frames = [];
    private Guid _space;
    private Guid _currentImage;
    private K _kind;
    internal MeasurementFrame? Frame { get; private set; }
    internal CalibrationSeed? Seed { get; set; }
    internal PositionReading? Position { get; set; }
    internal WorkflowPositions Positions { get; }
    internal string? ToolType { get; set; }
    internal (double X,double Y) ReferenceScale { get; set; }=(1,1);
    internal Guid Space => _space;
    internal bool InUse => _requests.Count > 0 || Positions.Enabled;
    internal MeasurementResults(FlowRunContext context, ProjectFlow flow)
    {
        _context = context;
        _previous = context.Results;
        Positions=new WorkflowPositions(flow);
        foreach (var node in flow.Nodes)
        {
            foreach (var setting in node.ToolSettings)
            {
                if (!MeasurementLink.TryParse(setting.Value,out var reference)
                    || ProjectWorkflowRunner.HasInput(node,setting.Key)) continue;
                if (!_requests.TryGetValue(reference.NodeId,out var fields))
                    _requests[reference.NodeId] = fields = new(StringComparer.Ordinal);
                fields.Add(reference.Field);
            }
        }
        if (InUse)
            foreach (var node in flow.Nodes)
                if (_requests.ContainsKey(node.Id)) _names[node.Id] = ProjectWorkflowRunner.NodeName(node);
        context.Results = this;
    }

    internal void Begin(FlowNode node)
    {
        _space = Guid.Empty;
        Frame=null;
        Seed=null;
        Position=null;
        Positions.Begin(node);
        ToolType=null;
        ReferenceScale=(1,1);
        _kind=node.Kind;
        if (_kind is K.ImageSource or K.Camera or K.PositionCorrection) _currentImage=Guid.Empty;
        if (!_requests.TryGetValue(node.Id,out var fields)) return;
        foreach (string field in fields) _values.Remove(new(node.Id,field));
        if (_regions.Remove(node.Id,out var old)) old.Dispose();
    }

    internal void UseSpace(Guid space)
    {
        if (space == Guid.Empty) return;
        if (_space != Guid.Empty && _space != space)
            throw new MeasurementUnavailable("几何或区域来自不同帧或不同坐标系。请在同一次采图、同一位置修正下提取。");
        _space = space;
        Frame=_frames.GetValueOrDefault(space);
    }

    internal void SetFrame(CameraProfile camera,int width,int height,Guid space,Guid acquisition)
    {
        UseSpace(space);
        Frame=new(camera,width,height,acquisition);
        if (space==Guid.Empty) return;
        _frames[space]=Frame;
        _currentImage=space;
    }

    internal void UseCurrentImage()
    {
        if (_space==Guid.Empty) UseSpace(_currentImage);
    }

    internal void Capture(FlowNode node, FlowStepResult step)
    {
        if (step.Judgement == FlowJudgement.Undetected || !_requests.TryGetValue(node.Id,out var fields)) return;
        if (FlowNode.UsesCamera(node.Kind) && _context.Values.GetValueOrDefault("valid")=="false") return;
        // The camera tool behind an existing node can change without changing the node id.
        // Never reuse a default value for a feature that its new tool cannot measure.
        var actual=node.Kind==K.InspectionTool && ToolType!=null
            ? CalibratedMeasurements.WithUnits(MeasurementPorts.Inspection(ToolType)).ToHashSet() : null;
        foreach (string field in fields)
        {
            if (field == "region" || actual!=null && !actual.Contains(field)) continue;
            // A failed search cannot supply a valid measurement.
            if (node.Kind is K.InspectionTool
                && MeasurementPorts.NeedsLocation(field)
                && string.IsNullOrWhiteSpace(_context.Values.GetValueOrDefault("pointXY"))) continue;
            if (!_context.Values.TryGetValue(field,out var value) || string.IsNullOrWhiteSpace(value)) continue;
            // A correction reports its current (measured) origin in the acquisition, not in its aligned output image.
            _values[new(node.Id,field)] = (value,node.Kind==K.PositionCorrection && Frame!=null ? Frame.Acquisition : _space);
        }
    }

    internal bool WantsRegion(FlowNode node) => _requests.TryGetValue(node.Id,out var keys) && keys.Contains("region")
        && MeasurementPorts.HasRegion(node.Kind,ToolType);
    internal void Keep(FlowNode node,VisionObject region)
    {
        if (!WantsRegion(node)) return;
        if (_regions.Remove(node.Id,out var old)) old.Dispose();
        _regions.Add(node.Id,region.CopyObj(1,-1));
        _values[new(node.Id,"region")] = (node.Id,_space);
    }

    internal void CaptureMask(FlowNode node, InspectionFrame frame)
    {
        if (!WantsRegion(node) || _regions.ContainsKey(node.Id)) return;
        if (node.Kind == K.ImageCrop && frame.Original != null)
        {
            VisionOps.GetDomain(frame.Original,out var roi);
            using (roi) Keep(node,roi);
            return;
        }
        var mask = SplitFlowTools.Family(node.Kind) is K.ImageThreshold or K.ImageMorphology
            ? frame.Original : frame.Binary;
        if (mask == null) return;
        VisionOps.Threshold(mask,out var region,1,"max");
        using (region) Keep(node,region);
    }

    internal VisionObject Region(string id) => _regions.TryGetValue(id,out var region) ? region
        : throw new MeasurementUnavailable("请选择本轮已执行的上游区域。");

    internal string Resolve(MeasurementLink link, string title)
    {
        if (!_names.TryGetValue(link.NodeId,out var name))
            throw new MeasurementUnavailable($"「{title}」引用的工具已移除或不在当前流程，请重新选择。");
        if (!_values.TryGetValue(link,out var result))
            throw new MeasurementUnavailable($"「{title}」缺少「{name}」的 {link.Field}。请检查执行顺序、分支和本轮测量结果。");
        if (link.SuppliesCoordinates(_kind)) UseSpace(result.Space);
        return result.Value;
    }

    internal string Acquired(MeasurementLink link,Guid acquisition)
    {
        if (!_values.TryGetValue(link,out var result))
            throw new MeasurementUnavailable($"「{_names.GetValueOrDefault(link.NodeId,"上游工具")}」在本轮未输出定位特征。");
        if (acquisition==Guid.Empty || result.Space!=acquisition)
            throw new MeasurementUnavailable("用于定位的点和线须来自本次采集原图。请将上游定位工具设为「不跟随」。");
        return result.Value;
    }

    internal void Clear()
    {
        Positions.Clear();
        Position=null;
        foreach (var region in _regions.Values) region.Dispose();
        _regions.Clear();
        _values.Clear();
        _frames.Clear();
        Frame=null;
        _currentImage=Guid.Empty;
        _space = Guid.Empty;
    }
    public void Dispose()
    {
        Clear();
        _context.Results = _previous;
    }
}
