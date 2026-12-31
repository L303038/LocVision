namespace ZhongHao.Vision.Models;

public enum FlowNodeKind
{
    Camera = 1,
    Delay,
    CallFlow,
    ImageSource = 5,
    TemplateMatch,
    PositionCorrection,
    InspectionTool,
    Condition = 10,
    FormatText,
    SendData,
    ReceiveData,
    PythonScript,
    AiInspect,
    SetVariable,
    Repeat,
    While,
    CSharpScript,
    CppScript,
    PowerShellScript,
    ImageChannel,
    ImageCrop,
    ImageFilter,
    ImageThreshold,
    ImageMorphology,
    ImageStatistics,
    SaveImage,
    NumberCalculate,
    LimitCheck,
    PointDistance,
    AffineCoordinates,
    RegexExtract,
    JsonExtract,
    ResultCombine,
    ProductionCounter,
    DataQueue,
    Timestamp,
    CsvLog,
    JsonCompose,
    GridPosition,
    CycleTimer,
    PointSettings,
    PointRegion,
    Read2DCode,
    RegionInference,
    FeatureCheck = 48,
    PointResults,
    SaveInspectionView,
    AppendText,
    PartBegin = 56,
    PartRecord,
    PartComplete,
    PartMessage,
    PartCapture,
    ExcelLog,
    ProfileAxis, ProfileLength, EndParallelism, ChamferAngle,
    LocateBore, LocateOuterCircle, InnerDiameter, OuterDiameter, CircleOffset,
    AnnularBand, FaceScratch, BevelScratch, RimNotch, BevelWidth, GrindingArc,
    BrightParticle, Fibre, RingDarkSpot, RidgeBreak, RidgeDisplacement, RingSaturation,
    GrayChannel, RedChannel, GreenChannel, BlueChannel,
    MeanFilter, MedianFilter, GaussianFilter,
    BinaryOpening, BinaryClosing, BinaryDilation, BinaryErosion, BinaryFill,
    GrayMinimum, GrayMaximum, GrayMean, GrayDeviation,
    SaveOriginal, SaveCurrent,
    AddNumbers, SubtractNumbers, MultiplyNumbers, DivideNumbers, Remainder, Minimum, Maximum,
    CounterAdd, CounterRead, CounterReset, QueuePush, QueuePop, QueueLength, QueueClear,
    TimerStart, TimerRead,
    DetectionRegion, IgnoreRegion, EffectiveRegion,
    ConnectedRegions, RegionOverlap, RegionAreaFilter, RegionCrop, RegionClassify,
    RegionAreaCheck, RegionCountCheck, RegionLabelCheck, SurfaceRuleCheck, HoleRuleCheck,
    PointReset, PointPending, PointRecord, PointSummary,
    PartReadiness, SortMapping,
    ReadQr, ReadMatrix, ReadBarcode,
    Formula, AbsoluteValue, SquareRoot, AverageValues, SumValues, MedianValues, ValueSpan, StandardDeviation,
    ArrayElement, ScaleLength, ScaleArea, AngleDifference,
    MakePoint, PointMidpoint, LineThroughPoints, CircleByCenter, CircleThroughPoints,
    PointLineDistance, PointSegmentDistance, PointCircleDistance, PointProjection,
    LineMeanGap, LineMinGap, LineMaxGap, SegmentMinDistance, SegmentMaxDistance,
    LineAngle, LineIntersection, PerpendicularError, LineCircleDistance,
    CircleEdgeDistance, CircleFarthestDistance, WallMean, WallMinimum, WallMaximum,
    LineCaliper, ExtractGrayRegion, SelectComponent, RegionUnion, RegionIntersection, RegionDifference,
    RegionXor, RegionOverlapRatio, RegionDistance, RegionCentroid, RegionBounds, RegionRotatedBox,
    RegionArea, RegionPerimeter, RegionCircularity, RegionRectangularity, RegionConvexHull,
    RegionHoles, RegionOuterCircle, RegionInnerCircle, RegionToImage, GuidedLine, CircleCaliper, EdgePointCaliper
}

public enum FlowPort
{
    Next,
    Ok,
    Ng,
    Undetected,
    True,
    False
}

public enum FlowTcpMatch { Any, Equal, Contains, StartsWith, Regex }
public enum FlowTcpSendEnding { Connection, None, Lf, CrLf, Cr }
public enum FlowInputSource { Literal, Variable }
public enum FlowVariableType { Text, Integer, Number, Boolean, Json }
public enum FlowVariableScope { Global = 1, Local = 2 }
public enum FlowReceiveProcessing { Raw, Trim, Field, Regex, Json }

public sealed class FlowInputBinding : ViewModels.ObservableObject
{
    private FlowInputSource _source;
    private string _value = "";
    public string Name { get; set; } = "";
    public FlowInputSource Source { get => _source; set => Set(ref _source, value); }
    public string Value { get => _value; set => Set(ref _value, value ?? ""); }
}

public sealed class FlowOutputBinding
{
    public string Source { get; set; } = "";
    public string Variable { get; set; } = "";
    public FlowVariableScope Scope { get; set; } = FlowVariableScope.Local;
}

public sealed class FlowGlobalVariable : ViewModels.ObservableObject
{
    private string _name = "";
    public string Name { get => _name; set => Set(ref _name, value ?? ""); }
    public FlowVariableType Type { get; set; }
    public string InitialValue { get; set; } = "";
}

public enum FlowComparison
{
    Equal,
    NotEqual,
    Greater,
    GreaterOrEqual,
    Less,
    LessOrEqual,
    Contains
}

public enum FlowJudgement
{
    Ok,
    Ng,
    Undetected,
    // Returned for an entire run with no inspection judgement. Never assigned to a camera or branch.
    Completed
}

public sealed class ProjectWorkflow
{
    public string MainFlowId { get; set; } = "";
    public List<ProjectFlow> Flows { get; set; } = [];
    public List<FlowReceiveEvent> ReceiveEvents { get; set; } = [];
    public List<FlowGlobalVariable> GlobalVariables { get; set; } = [];

    public bool IsActiveFlow(ProjectFlow flow) => flow.IsActive;

    public static ProjectWorkflow CreateDefault()
    {
        var main = ProjectFlow.Create("主流程");
        main.IsActive = true;
        return new ProjectWorkflow { MainFlowId = main.Id, Flows = [main] };
    }

    public ProjectWorkflow Clone(IReadOnlyDictionary<string, string>? cameraIds = null)
    {
        var cameraArguments = cameraIds is { Count: > 0 } ? FindCameraArguments() : null;
        var cameraVariables = cameraArguments?.Values.SelectMany(names => names).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var copy = new ProjectWorkflow
        {
            MainFlowId = MainFlowId,
            ReceiveEvents = (ReceiveEvents ?? []).OfType<FlowReceiveEvent>().Select(rule => rule.Clone()).ToList(),
            GlobalVariables = (GlobalVariables ?? []).OfType<FlowGlobalVariable>().Select(variable => new FlowGlobalVariable
            {
                Name = variable.Name?.Trim() ?? "",
                Type = variable.Type,
                InitialValue = cameraVariables?.Contains(variable.Name?.Trim() ?? "") == true
                    ? MapCameraId(variable.InitialValue) : variable.InitialValue ?? ""
            }).ToList(),
            Flows = (Flows ?? []).OfType<ProjectFlow>().Select(flow => new ProjectFlow
            {
                Id = flow.Id,
                Name = flow.Name,
                IsActive = flow.IsActive,
                EntryNodeId = flow.EntryNodeId,
                Nodes = (flow.Nodes ?? []).OfType<FlowNode>().Select(node => new FlowNode
                {
                    Id = node.Id,
                    Kind = node.Kind,
                    Name = node.Name,
                    CameraId = MapCameraId(node.CameraId),
                    TargetFlowId = node.TargetFlowId,
                    DelayMs = node.DelayMs,
                    ToolId = node.ToolId,
                    TextTemplate = node.Kind == FlowNodeKind.SetVariable && cameraVariables?.Contains(node.VariableName?.Trim() ?? "") == true
                        ? MapCameraId(node.TextTemplate) : node.TextTemplate,
                    CompareSource = node.CompareSource,
                    Comparison = node.Comparison,
                    CompareValue = node.CompareValue,
                    ScriptPath = node.ScriptPath,
                    PythonPath = node.PythonPath,
                    ScriptToolPath = node.ScriptToolPath,
                    TimeoutMs = node.TimeoutMs,
                    TcpEndpoint = node.TcpEndpoint,
                    TcpConnectToEndpoint = node.TcpConnectToEndpoint,
                    TcpMatch = node.TcpMatch,
                    TcpPattern = node.TcpPattern,
                    ReceiveProcessing = node.ReceiveProcessing,
                    ReceiveArgument = node.ReceiveArgument ?? "",
                    ReceiveField = node.ReceiveField ?? "",
                    TcpUseBuffered = node.TcpUseBuffered,
                    TcpSendEnding = node.TcpSendEnding,
                    LoopCount = node.LoopCount,
                    VariableName = node.VariableName ?? "",
                    VariableScope = node.VariableScope,
                    ToolSettings = new Dictionary<string, string>(node.ToolSettings ?? [], StringComparer.Ordinal),
                    Inputs = (node.Inputs ?? []).OfType<FlowInputBinding>().Select(binding => new FlowInputBinding
                    {
                        Name = binding.Name, Source = binding.Source,
                        Value = binding.Source == FlowInputSource.Literal && IsCameraArgument(node, binding.Name?.Trim() ?? "")
                            ? MapCameraId(binding.Value) : binding.Value
                    }).ToList(),
                    Outputs = (node.Outputs ?? []).OfType<FlowOutputBinding>().Select(binding => new FlowOutputBinding
                    {
                        Source = binding.Source, Variable = binding.Variable, Scope = binding.Scope
                    }).ToList(),
                    X = node.X,
                    Y = node.Y
                }).ToList(),
                Links = (flow.Links ?? []).OfType<FlowLink>().Select(link => new FlowLink
                {
                    FromNodeId = link.FromNodeId,
                    ToNodeId = link.ToNodeId,
                    Port = link.Port
                }).ToList()
            }).ToList()
        };
        foreach (var flow in copy.Flows) flow.EntryNodeId = flow.FindEntry()?.Id ?? "";
        return copy;

        string MapCameraId(string? value) =>
            value is not null && cameraIds?.TryGetValue(value, out string? mapped) == true ? mapped : value ?? "";

        bool IsCameraArgument(FlowNode node, string name) =>
            (FlowNode.UsesCamera(node.Kind) && string.Equals(name, "cameraId", StringComparison.OrdinalIgnoreCase))
            || (CallsFlow(node) && cameraArguments?.TryGetValue(node.TargetFlowId ?? "", out var names) == true && names.Contains(name));
    }

    private Dictionary<string, HashSet<string>> FindCameraArguments()
    {
        var nodes = (Flows ?? []).OfType<ProjectFlow>()
            .SelectMany(flow => (flow.Nodes ?? []).OfType<FlowNode>().Select(node => (FlowId: flow.Id ?? "", Node: node))).ToArray();
        var callers = nodes.Where(item => CallsFlow(item.Node)).ToLookup(item => item.Node.TargetFlowId ?? "", StringComparer.Ordinal);
        var namesByFlow = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var pending = new Queue<(string FlowId, string Name)>();

        foreach (var (flowId, node) in nodes.Where(item => FlowNode.UsesCamera(item.Node.Kind)))
            foreach (var binding in (node.Inputs ?? []).OfType<FlowInputBinding>()
                .Where(binding => string.Equals(binding.Name?.Trim(), "cameraId", StringComparison.OrdinalIgnoreCase)))
                Track(flowId, ReadVariableReference(binding));

        // Propagate camera references back through calls, including inputs inherited from an earlier caller.
        while (pending.TryDequeue(out var reference))
        {
            foreach (var (callerId, caller) in callers[reference.FlowId])
            {
                var binding = (caller.Inputs ?? []).OfType<FlowInputBinding>().FirstOrDefault(input =>
                    string.Equals(input.Name?.Trim(), reference.Name, StringComparison.OrdinalIgnoreCase));
                Track(callerId, binding is null ? reference.Name : ReadVariableReference(binding));
            }
        }
        return namesByFlow;

        void Track(string flowId, string? name)
        {
            if (string.IsNullOrEmpty(name)) return;
            if (!namesByFlow.TryGetValue(flowId, out var names))
                namesByFlow[flowId] = names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (names.Add(name)) pending.Enqueue((flowId, name));
        }
    }

    private static bool CallsFlow(FlowNode node) => node.Kind is FlowNodeKind.CallFlow or FlowNodeKind.Repeat or FlowNodeKind.While;

    private static string? ReadVariableReference(FlowInputBinding binding)
    {
        if (binding.Source == FlowInputSource.Variable) return binding.Value?.Trim();
        if (binding.Value is not { Length: > 2 } value || value[0] != '{' || value[^1] != '}') return null;
        string name = value[1..^1].Trim();
        return name.Contains('{') || name.Contains('}') ? null : name;
    }
}

public sealed class ProjectFlow
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public bool IsActive { get; set; }
    public string EntryNodeId { get; set; } = "";
    public List<FlowNode> Nodes { get; set; } = [];
    public List<FlowLink> Links { get; set; } = [];

    public static ProjectFlow Create(string name) => new() { Name = name };

    internal FlowNode? FindEntry()
    {
        var entry = Nodes.Find(node => node.Id == EntryNodeId);
        if (entry is not null) return entry;

        var incoming = Links
            .Select(link => link.ToNodeId).ToHashSet(StringComparer.Ordinal);
        return Nodes.Find(node => !incoming.Contains(node.Id)) ?? Nodes.FirstOrDefault();
    }
}

public sealed class FlowNode
{
    internal FlowNode Duplicate()
    {
        var copy = (FlowNode)MemberwiseClone();
        copy.Id = Guid.NewGuid().ToString("N");
        copy.ToolSettings = new(ToolSettings, StringComparer.Ordinal);
        copy.Inputs = Inputs.Select(i => new FlowInputBinding { Name = i.Name, Source = i.Source, Value = i.Value }).ToList();
        copy.Outputs = Outputs.Select(o => new FlowOutputBinding { Source = o.Source, Variable = o.Variable, Scope = o.Scope }).ToList();
        return copy;
    }

    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public FlowNodeKind Kind { get; set; } = FlowNodeKind.Camera;
    public string Name { get; set; } = "";
    public string CameraId { get; set; } = "";
    public string TargetFlowId { get; set; } = "";
    public int DelayMs { get; set; } = 250;
    public string ToolId { get; set; } = "";
    public string TextTemplate { get; set; } = "";
    public string CompareSource { get; set; } = "result";
    public FlowComparison Comparison { get; set; }
    public string CompareValue { get; set; } = "OK";
    public string ScriptPath { get; set; } = "";
    public string PythonPath { get; set; } = "";
    public string ScriptToolPath { get; set; } = "";
    public int TimeoutMs { get; set; } = 5000;
    public string TcpEndpoint { get; set; } = "";
    public bool TcpConnectToEndpoint { get; set; }
    public FlowTcpMatch TcpMatch { get; set; }
    public string TcpPattern { get; set; } = "";
    public FlowReceiveProcessing ReceiveProcessing { get; set; }
    public string ReceiveArgument { get; set; } = "";
    public string ReceiveField { get; set; } = "";
    public bool TcpUseBuffered { get; set; }
    public FlowTcpSendEnding TcpSendEnding { get; set; }
    public int LoopCount { get; set; } = 1;
    public string VariableName { get; set; } = "";
    public FlowVariableScope VariableScope { get; set; } = FlowVariableScope.Local;
    public Dictionary<string, string> ToolSettings { get; set; } = new(StringComparer.Ordinal);
    public List<FlowInputBinding> Inputs { get; set; } = [];
    public List<FlowOutputBinding> Outputs { get; set; } = [];
    public double X { get; set; }
    public double Y { get; set; }

    internal static bool UsesCamera(FlowNodeKind kind) => Services.PrecisionInspection.Handles(kind)
        || Services.RegionMeasurements.Handles(kind)
        || Services.ProjectWorkflowPointTools.IsVision(kind)
        || Services.SplitFlowTools.Family(kind) is FlowNodeKind.Camera or FlowNodeKind.ImageSource
        or FlowNodeKind.TemplateMatch or FlowNodeKind.PositionCorrection or FlowNodeKind.InspectionTool
        or FlowNodeKind.AiInspect or FlowNodeKind.ImageChannel or FlowNodeKind.ImageCrop
        or FlowNodeKind.ImageFilter or FlowNodeKind.ImageThreshold or FlowNodeKind.ImageMorphology
        or FlowNodeKind.ImageStatistics or FlowNodeKind.SaveImage
        or FlowNodeKind.PartRecord or FlowNodeKind.PartCapture;
}

public sealed class FlowLink
{
    public string FromNodeId { get; set; } = "";
    public string ToNodeId { get; set; } = "";
    public FlowPort Port { get; set; }
}
