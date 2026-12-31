using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using ZhongHao.Vision.Services.Cameras;
using ZhongHao.Vision.ViewModels;

namespace ZhongHao.Vision.Models;

public sealed class CameraWorkspace : ObservableObject
{
    private string _name = $"{App.ProductName} 工作空间";
    private string _selectedCameraId = string.Empty;
    public int Version { get; set; } = 2;
    public string Name { get => _name; set => Set(ref _name, value); }
    public string SelectedCameraId { get => _selectedCameraId; set => Set(ref _selectedCameraId, value); }
    public ObservableCollection<CameraProfile> Cameras { get; set; } = new();
    public ProjectWorkflow ProjectWorkflow { get; set; } = global::ZhongHao.Vision.Models.ProjectWorkflow.CreateDefault();
}

public sealed partial class CameraProfile : ObservableObject
{
    private string _id = Guid.NewGuid().ToString("N")[..8];
    private string _name = "相机 01";
    private bool _enabled = true;
    private string _sourceMode = "离线图片";
    private string _cameraBrand = CameraSdkService.Hikrobot;
    private string _deviceId = string.Empty;
    private string _triggerMode=CameraTrigger.Software;
    private string _triggerLine="Line0";
    private string _triggerEdge="上升沿";
    private double _exposureTime = 10000;
    private string _exposureVariable = "";
    private double _gain;
    private double _pixelSizeUm = 100;
    private string _imageFolder = string.Empty;
    private string _lastImagePath = string.Empty;
    private int _intervalMs = 500;
    private bool _loopFolder = true;
    private bool _runFixedTools;
    private bool _saveOkImages;
    private bool _saveNgImages = true;
    private string _archiveDirectory = "";
    private PreprocessConfig _preprocess = new();
    private TemplateConfig _template = new();
    private AiModelConfig _ai = new();

    public string Id { get => _id; set => Set(ref _id, value); }
    public string Name { get => _name; set => Set(ref _name, value); }
    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }
    public string SourceMode { get => _sourceMode; set => Set(ref _sourceMode, value); }
    public string TriggerMode { get=>_triggerMode; set=>Set(ref _triggerMode,value); }
    public string TriggerLine { get=>_triggerLine; set=>Set(ref _triggerLine,value); }
    public string TriggerEdge { get=>_triggerEdge; set=>Set(ref _triggerEdge,value); }
    public string CameraBrand { get => _cameraBrand; set => Set(ref _cameraBrand, value); }
    public string DeviceId { get => _deviceId; set { if (Set(ref _deviceId, value)) OnPropertyChanged(nameof(CalibrationSummary)); } }
    public double ExposureTime { get => _exposureTime; set => Set(ref _exposureTime, value); }
    public string ExposureVariable { get => _exposureVariable; set => Set(ref _exposureVariable, value ?? ""); }
    public double Gain { get => _gain; set => Set(ref _gain, value); }
    public double PixelSizeUm
    {
        get => _pixelSizeUm;
        set
        {
            if (!Set(ref _pixelSizeUm,value)) return;
            if (Calibration is { } saved && !saved.Matches(value)) Calibration=null;
            OnPropertyChanged(nameof(CalibrationSummary));
        }
    }
    public string ImageFolder { get => _imageFolder; set => Set(ref _imageFolder, value); }
    public string LastImagePath { get => _lastImagePath; set => Set(ref _lastImagePath, value); }
    public int IntervalMs { get => _intervalMs; set => Set(ref _intervalMs, Math.Max(30, value)); }
    public bool LoopFolder { get => _loopFolder; set => Set(ref _loopFolder, value); }
    public bool SaveOkImages { get => _saveOkImages; set => Set(ref _saveOkImages, value); }
    public bool SaveNgImages { get => _saveNgImages; set => Set(ref _saveNgImages, value); }
    public string ArchiveDirectory { get => _archiveDirectory; set => Set(ref _archiveDirectory, value ?? ""); }
    public PreprocessConfig Preprocess { get => _preprocess; set => Set(ref _preprocess, value); }
    public TemplateConfig Template { get => _template; set => Set(ref _template, value); }
    public AiModelConfig Ai { get => _ai; set => Set(ref _ai, value); }
    public ObservableCollection<VisionToolConfig> Tools { get; set; } = new();
    [System.Text.Json.Serialization.JsonIgnore]
    public string ModelDirectory => Path.Combine(App.DataRoot, "Cameras", Id, "Models");
    [System.Text.Json.Serialization.JsonIgnore]
    public string TemplateImagePath => Template.HasSourceImage
        ? Path.Combine(ModelDirectory, $"template_{Template.SourceImageId}.png")
        : string.Empty;
    [System.Text.Json.Serialization.JsonIgnore]
    public string ShapeModelPath => Path.Combine(ModelDirectory, Template.HasSourceImage
        ? $"template_{Template.SourceImageId}.ocvmodel" : "product_template.ocvmodel");
    public bool RunFixedTools
    {
        get=>_runFixedTools;
        set { if(Set(ref _runFixedTools,value)) NotifySummaryChanged(); }
    }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool RunVisionTools=>Template.Enabled || RunFixedTools;
    public string ToolSummary => RunVisionTools
        ? $"{Tools.Count(t => t.Enabled)} 工具 / {(Template.Enabled ? "模板" : "固定位置")}{(Ai.Enabled ? " / AI" : "")}"
        : "仅 AI";

    /// <summary>模板训练完成后主动通知左侧相机列表刷新摘要文字。</summary>
    public void NotifySummaryChanged()
    {
        OnPropertyChanged(nameof(ToolSummary));
        OnPropertyChanged(nameof(RunVisionTools));
    }
}

public sealed class PreprocessConfig : ObservableObject
{
    private string _channel = "Gray";
    private double _redWeight = 0.299;
    private double _greenWeight = 0.587;
    private double _blueWeight = 0.114;
    private bool _useMedian = true;
    private int _medianRadius = 1;
    private int _gaussSize = 3;
    private bool _useMean;
    private int _meanMask = 5;
    private bool _useEmphasize;
    private int _emphasizeMask = 7;
    private double _emphasizeFactor = 1;
    private double _contrast = 1;
    private double _brightness;

    public string Channel { get => _channel; set => Set(ref _channel, value); }
    public double RedWeight { get => _redWeight; set => Set(ref _redWeight, value); }
    public double GreenWeight { get => _greenWeight; set => Set(ref _greenWeight, value); }
    public double BlueWeight { get => _blueWeight; set => Set(ref _blueWeight, value); }
    public bool UseMedian { get => _useMedian; set => Set(ref _useMedian, value); }
    public int MedianRadius { get => _medianRadius; set => Set(ref _medianRadius, Math.Max(1, value)); }
    public int GaussSize { get => _gaussSize; set => Set(ref _gaussSize, value); }
    public bool UseMean { get => _useMean; set => Set(ref _useMean, value); }
    public int MeanMask { get => _meanMask; set => Set(ref _meanMask, Math.Max(3, value)); }
    public bool UseEmphasize { get => _useEmphasize; set => Set(ref _useEmphasize, value); }
    public int EmphasizeMask { get => _emphasizeMask; set => Set(ref _emphasizeMask, Math.Max(3, value)); }
    public double EmphasizeFactor { get => _emphasizeFactor; set => Set(ref _emphasizeFactor, value); }
    public double Contrast { get => _contrast; set => Set(ref _contrast, value); }
    public double Brightness { get => _brightness; set => Set(ref _brightness, value); }
}

public sealed class TemplateConfig : ObservableObject
{
    private bool _enabled;
    private bool _isTrained;
    private string _modelPath = string.Empty;
    private bool _isRegionDefined;
    private RoiSettings _roi = new() { Row1 = 80, Column1 = 360, Row2 = 770, Column2 = 840, Enabled = true };
    private double _minScore = 0.65;
    private double _angleStart = -20;
    private double _angleExtent = 40;
    private int _searchMargin;
    private bool _fallbackToFullAngle = true;
    private bool _refineOnMiss;
    private int _contourTolerance;
    private int _matchBudgetMs = 350;
    private bool _allowBorder;
    private int _numMatches = 1;
    private double _maxOverlap = 0.5;
    private int _numLevels;
    private int _contrast = 30;
    private int _weakEdgeThreshold;
    private int _minContourSize;
    private int _minContrast = 10;
    private string _polarity = "use_polarity";
    private string _subPixel = "least_squares";
    private double _referenceRow;
    private double _referenceColumn;
    private double _lastScore;

    public string SourceImageId { get; init; } = string.Empty;
    public int TrainingWidth { get; set; }
    public int TrainingHeight { get; set; }
    public string TrainingId { get; set; } = "";
    public string SourceImageName { get; init; } = string.Empty;
    public bool HasSourceImage => Guid.TryParseExact(SourceImageId, "N", out _);
    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }
    public bool IsTrained { get => _isTrained; set => Set(ref _isTrained, value); }
    public string ModelPath { get => _modelPath; set => Set(ref _modelPath, value); }
    /// <summary>用户是否已经框选过模板区域。未框选前禁止调整通道/预处理。</summary>
    public bool IsRegionDefined { get => _isRegionDefined; set => Set(ref _isRegionDefined, value); }
    public RoiSettings Roi { get => _roi; set => Set(ref _roi, value); }
    /// <summary>一个模板可由多个矩形区域组成；掩膜区域从训练域中排除。</summary>
    public ObservableCollection<TemplateRegion> Regions { get; set; } = new();
    public double MinScore { get => _minScore; set => Set(ref _minScore, Math.Clamp(value, 0, 1)); }
    /// <summary>本相机形状匹配搜索的起始角度（度），随相机配置独立保存。</summary>
    public double AngleStart { get => _angleStart; set => Set(ref _angleStart, Math.Clamp(value, -180, 180)); }
    /// <summary>本相机形状匹配搜索的角度范围（度），从起始角度开始计算。</summary>
    public double AngleExtent { get => _angleExtent; set => Set(ref _angleExtent, Math.Clamp(value, 0, 360)); }
    public int SearchMargin { get => _searchMargin; set => Set(ref _searchMargin, Math.Max(0, value)); }
    /// <summary>按本相机角度范围未命中时，是否自动放宽到 ±180° 重试。</summary>
    public bool FallbackToFullAngle { get => _fallbackToFullAngle; set => Set(ref _fallbackToFullAngle, value); }
    // These are search parameters. Changing them never requires overwriting the trained model.
    public int ContourTolerance { get => _contourTolerance; set => Set(ref _contourTolerance, Math.Clamp(value,0,32)); }
    public int MatchBudgetMs { get => _matchBudgetMs; set => Set(ref _matchBudgetMs, Math.Clamp(value,0,60000)); }
    public bool AllowBorder { get => _allowBorder; set => Set(ref _allowBorder,value); }
    /// <summary>在原范围内保留更多候选，回到原始分辨率后再按最低分数判定。</summary>
    public bool RefineOnMiss { get => _refineOnMiss; set => Set(ref _refineOnMiss, value); }
    public int NumMatches { get => _numMatches; set => Set(ref _numMatches, Math.Clamp(value, 1, 100)); }
    public double MaxOverlap { get => _maxOverlap; set => Set(ref _maxOverlap, Math.Clamp(value, 0, 1)); }
    public int NumLevels { get => _numLevels; set => Set(ref _numLevels, Math.Max(0, value)); }
    public int Contrast { get => _contrast; set => Set(ref _contrast, value); }
    public int WeakEdgeThreshold { get => _weakEdgeThreshold; set => Set(ref _weakEdgeThreshold, Math.Max(0, value)); }
    public int MinContourSize { get => _minContourSize; set => Set(ref _minContourSize, Math.Max(0, value)); }
    public int MinContrast { get => _minContrast; set => Set(ref _minContrast, value); }
    public string Polarity { get => _polarity; set => Set(ref _polarity, value); }
    public string SubPixel { get => _subPixel; set => Set(ref _subPixel, value); }
    public double ReferenceRow { get => _referenceRow; set => Set(ref _referenceRow, value); }
    public double ReferenceColumn { get => _referenceColumn; set => Set(ref _referenceColumn, value); }
    public double LastScore { get => _lastScore; set => Set(ref _lastScore, value); }
}

/// <summary>模板中的一个框选区域：普通区域参与训练，掩膜区域从训练域中排除。</summary>
public sealed class TemplateRegion : ObservableObject
{
    private string _id = Guid.NewGuid().ToString("N")[..8];
    private bool _enabled = true;
    private bool _isMask;
    private RoiSettings _roi = new();

    public string Id { get => _id; set => Set(ref _id, value); }
    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }
    public bool IsMask { get => _isMask; set => Set(ref _isMask, value); }
    public RoiSettings Roi { get => _roi; set => Set(ref _roi, value); }
    public string KindText => IsMask ? "掩膜（排除）" : "模板（包含）";
    public string SizeText => $"{Roi.Width:F0} × {Roi.Height:F0} px";
    public void RefreshText() { OnPropertyChanged(nameof(KindText)); OnPropertyChanged(nameof(SizeText)); }
}

public sealed class AiModelConfig : ObservableObject
{
    private bool _enabled;
    private string _backend = "外部JSON适配器";
    private string _modelPath = string.Empty;
    private string _adapterPath = string.Empty;
    private string _extraArguments = "--image \"{image}\" --model \"{model}\" --confidence {confidence} --output \"{output}\"";
    private double _confidence = 0.5;
    private double _ngThreshold = 0.5;
    private int _maxDetections = 20;
    private int _inputWidth = 640;
    private int _inputHeight = 640;
    private string _device = "cpu";
    private string _classNames = string.Empty;
    private int _timeoutMs = 15000;
    private bool _failureIsNg = true;

    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }
    public string Backend { get => _backend; set => Set(ref _backend, value); }
    public string ModelPath { get => _modelPath; set => Set(ref _modelPath, value); }
    public string AdapterPath { get => _adapterPath; set => Set(ref _adapterPath, value); }
    public string ExtraArguments { get => _extraArguments; set => Set(ref _extraArguments, value); }
    public double Confidence { get => _confidence; set => Set(ref _confidence, value); }
    public double NgThreshold { get => _ngThreshold; set => Set(ref _ngThreshold, value); }
    public int MaxDetections { get => _maxDetections; set => Set(ref _maxDetections, Math.Max(1, value)); }
    public int InputWidth { get => _inputWidth; set => Set(ref _inputWidth, value); }
    public int InputHeight { get => _inputHeight; set => Set(ref _inputHeight, value); }
    public string Device { get => _device; set => Set(ref _device, value); }
    public string ClassNames { get => _classNames; set => Set(ref _classNames, value); }
    public int TimeoutMs { get => _timeoutMs; set => Set(ref _timeoutMs, Math.Max(1000, value)); }
    public bool FailureIsNg { get => _failureIsNg; set => Set(ref _failureIsNg, value); }

    internal void CopyFrom(AiModelConfig source)
    {
        Enabled = source.Enabled;
        Backend = source.Backend;
        ModelPath = source.ModelPath;
        AdapterPath = source.AdapterPath;
        ExtraArguments = source.ExtraArguments;
        Confidence = source.Confidence;
        NgThreshold = source.NgThreshold;
        MaxDetections = source.MaxDetections;
        InputWidth = source.InputWidth;
        InputHeight = source.InputHeight;
        Device = source.Device;
        ClassNames = source.ClassNames;
        TimeoutMs = source.TimeoutMs;
        FailureIsNg = source.FailureIsNg;
    }
}

public sealed class RoiSettings : ObservableObject
{
    private bool _enabled = true;
    private double _row1 = 100;
    private double _column1 = 100;
    private double _row2 = 500;
    private double _column2 = 500;
    private double _angle;
    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }
    public double Row1 { get => _row1; set => Set(ref _row1, value); }
    public double Column1 { get => _column1; set => Set(ref _column1, value); }
    public double Row2 { get => _row2; set => Set(ref _row2, value); }
    public double Column2 { get => _column2; set => Set(ref _column2, value); }
    public double Angle { get => _angle; set => Set(ref _angle, value); }
    public double CenterRow => (Row1 + Row2) / 2;
    public double CenterColumn => (Column1 + Column2) / 2;
    public double Width => Math.Abs(Column2 - Column1);
    public double Height => Math.Abs(Row2 - Row1);
    public RoiSettings Clone() => new()
    {
        Enabled = Enabled, Row1 = Row1, Column1 = Column1,
        Row2 = Row2, Column2 = Column2, Angle = Angle
    };
}

public sealed class VisionToolConfig : ObservableObject
{
    private string _id = Guid.NewGuid().ToString("N")[..8];
    private string _type = "ThresholdDefect";
    private string _name = "阈值缺陷";
    private bool _enabled = true;
    private bool _useTemplateAlignment = true;
    private bool _showRoi = true;
    private RoiSettings _roi = new() { Row1 = 220, Column1 = 300, Row2 = 630, Column2 = 900 };
    private bool _hasReferencePose;
    private double _referencePoseRow;
    private double _referencePoseColumn;
    private double _referencePoseAngle;

    public string Id { get => _id; set => Set(ref _id, value); }
    public string Type { get => _type; set => Set(ref _type, value); }
    public string Name { get => _name; set => Set(ref _name, value); }
    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }
    public bool UseTemplateAlignment { get => _useTemplateAlignment; set => Set(ref _useTemplateAlignment, value); }
    internal VisionToolConfig InFixedImage(RoiSettings? roi=null)
    {
        // A workflow position already normalized this image, or explicitly requested the raw camera coordinates.
        var copy=(VisionToolConfig)MemberwiseClone();
        copy._useTemplateAlignment=false;
        if(roi!=null)
        {
            copy._roi=roi;
            copy._showRoi=true;
            copy._hasReferencePose=false;
        }
        return copy;
    }
    public bool ShowRoi { get => _showRoi; set => Set(ref _showRoi, value); }
    public RoiSettings Roi { get => _roi; set => Set(ref _roi, value); }
    /// <summary>是否已记录框选本工具 ROI 时模板的位姿。</summary>
    public bool HasReferencePose { get => _hasReferencePose; set => Set(ref _hasReferencePose, value); }
    public double ReferencePoseRow { get => _referencePoseRow; set => Set(ref _referencePoseRow, value); }
    public double ReferencePoseColumn { get => _referencePoseColumn; set => Set(ref _referencePoseColumn, value); }
    /// <summary>参考图像中模板的角度（弧度）。</summary>
    public double ReferencePoseAngle { get => _referencePoseAngle; set => Set(ref _referencePoseAngle, value); }
    public string ReferencePoseText => HasReferencePose
        ? $"参考位姿 ({ReferencePoseRow:F0},{ReferencePoseColumn:F0}) {ReferencePoseAngle * 180 / Math.PI:F0}°"
        : "参考位姿：未设置（使用训练模板中心 / 0°）";
    public void SetReferencePose(double row, double column, double angleRad)
    {
        ReferencePoseRow = row;
        ReferencePoseColumn = column;
        ReferencePoseAngle = angleRad;
        HasReferencePose = true;
        OnPropertyChanged(nameof(ReferencePoseText));
    }
    public void ClearReferencePose()
    {
        HasReferencePose = false;
        ReferencePoseRow = ReferencePoseColumn = ReferencePoseAngle = 0;
        OnPropertyChanged(nameof(ReferencePoseText));
    }
    public Dictionary<string, string> Parameters { get; set; } = new();

    internal string Family => CameraToolVariants.Family(Type);
    public string GetString(string key, string fallback = "") =>
        CameraToolVariants.Fixed(Type, key) ?? (Parameters.TryGetValue(key, out var value) ? value : fallback);
    public double GetDouble(string key, double fallback) => double.TryParse(GetString(key), NumberStyles.Any, CultureInfo.InvariantCulture, out var value) ? value :
        double.TryParse(GetString(key), NumberStyles.Any, CultureInfo.CurrentCulture, out value) ? value : fallback;
    public int GetInt(string key, int fallback) => int.TryParse(GetString(key), out var value) ? value : fallback;
    public bool GetBool(string key, bool fallback) => bool.TryParse(GetString(key), out var value) ? value : fallback;

    internal string GetThresholdMode() => GetString("DefectThresholdMode", "Range");
}

public sealed record ToolParameterDefinition(string Key, string Label, string DefaultValue, string Description);

public sealed class ToolCatalogItem
{
    public required string Type { get; init; }
    public required string Name { get; init; }
    public required string Icon { get; init; }
    public required string Description { get; init; }
    public IReadOnlyList<ToolParameterDefinition> Parameters { get; init; } = Array.Empty<ToolParameterDefinition>();
    internal IReadOnlyList<ToolParameterDefinition> DefectMethodParameters { get; init; } = Array.Empty<ToolParameterDefinition>();
}

public sealed class ToolParameterItem : ObservableObject
{
    public sealed record Choice(string Value, string Label);
    public IReadOnlyList<Choice> Choices { get; internal set; } = [];
    public bool HasChoices => Choices.Count > 0;
    private string _value;
    public ToolParameterItem(ToolParameterDefinition definition, string value)
    {
        Definition = definition;
        _value = value;
    }
    public ToolParameterDefinition Definition { get; }
    public string Value
    {
        get => _value;
        set { if (Set(ref _value, value)) OnPropertyChanged(nameof(BooleanValue)); }
    }
    public bool BooleanValue
    {
        get => bool.TryParse(Value, out var enabled) && enabled;
        set => Value = value ? "true" : "false";
    }
}

public static class VisionToolCatalog
{
    internal static bool UsesRoi(string type) => CameraToolVariants.Family(type) is not ("FindAngle" or "Distance");

    internal static bool ProvidesCenter(string type) =>
        CameraToolVariants.Family(type) is "FindLine" or "FindCircle" or "CircleCaliper" or "EdgePointCaliper" or "BlobArea" || IsDefectTool(type);

    private static readonly ToolParameterDefinition[] CaliperEdges =
    [
        new("Sigma","平滑 σ","1","平滑边缘，过大会抹去细节"),
        new("EdgeThreshold","边缘强度下限","15","越大越容易忽略弱边缘"),
        new("ScanDirection","搜索方向","正向","按箭头扫描，在绘图基准中选择方向"),
        new("Transition","边缘极性","all","沿箭头判断黑到白或白到黑"),
        new("Select","取哪条边","nearest","按箭头方向，从符合极性的边缘中选择")
    ];
    private static readonly ToolParameterDefinition R = new("MinGray", "阈值下限", "0", "保留灰度下限");
    private static readonly ToolParameterDefinition[] DefectFilters =
    {
        new("DefectChannel","检测通道","Camera","跟随相机通道，或为本工具单独选通道"),
        new("DefectRedWeight","红 R 权重","0.299",""),
        new("DefectGreenWeight","绿 G 权重","0.587",""),
        new("DefectBlueWeight","蓝 B 权重","0.114",""),
        new("MinBoxWidth","缺陷宽度下限","0","px，0 不限制"),
        new("MaxBoxWidth","缺陷宽度上限","0","px，0 不限制"),
        new("MinBoxHeight","缺陷高度下限","0","px，0 不限制"),
        new("MaxBoxHeight","缺陷高度上限","0","px，0 不限制"),
        new("ExcludeBorderPx","排除边缘宽度","0","px，0 保留触边缺陷"),
        new("UseTotalArea","启用累计面积判定","false",""),
        new("TotalAreaMode","累计面积判定方式","OutsideNg",""),
        new("MinTotalArea","累计面积下限","0","px²"),
        new("MaxTotalArea","累计面积上限","100000000","px²"),
        new("MorphologyShape","结构元形状","Circle","开运算去掉细小杂点，闭运算连接细缝。0 表示关闭。")
    };
    private static readonly ToolParameterDefinition[] LocalContrastParameters =
    [
        new("LocalBackgroundMode", "背景估计", "Mean", "双侧对比要求中心同时比两边亮或暗，减少台阶边误报。左右找竖纹，上下找横纹，横纵任一方向满足即可。"),
        new("LocalWindow", "背景窗口宽（px）", "25", "水平奇数。双侧对比时 9 表示左右各取相距 4 px 的点。图像边界不外推。"),
        new("LocalWindowHeight", "背景窗口高（px）", "0", "垂直奇数，0 跟随宽度。双侧对比时 9 表示上下各取相距 4 px 的点。"),
        new("LocalContrast", "最小局部灰度差", "15", "达到此灰度差才标记。"),
        new("DefectPolarity", "缺陷明暗", "Both", "以附近表面为基准判断亮暗。")
    ];
    private static readonly ToolParameterDefinition[] SubjectParameters =
    [
        new("SubjectMinGray", "主体灰度下限", "140", "先框住工件，再用灰度范围分割主体。"),
        new("SubjectMaxGray", "主体灰度上限", "255", "暗工件可降低灰度上下限。"),
        new("MinSubjectArea", "主体最小面积（px²）", "40", "去掉主体旁的小杂点。")
    ];
    private static readonly ToolParameterDefinition[] ScanParameters =
    [
        new("ScanThreshold", "主体灰度阈值", "128", "取主体和背景之间的灰度值。"),
        new("ScanPolarity", "主体明暗", "Light", "选择主体相对于背景的明暗。")
    ];

    public static IReadOnlyList<ToolCatalogItem> Items { get; } = CameraToolVariants.Expand(new[]
    {
        new ToolCatalogItem { Type="ThresholdDefect", Name="阈值缺陷", Icon="◆", Description="阈值分割 + 连通域 + 面积筛选，输出每处缺陷轮廓", Parameters=new ToolParameterDefinition[]{
            R,new("MaxGray","阈值上限","100","暗缺陷通常设较低上限"),
            new("DefectThresholdMode","分割方式","Range","固定灰度范围、自动找暗缺陷或自动找亮缺陷。"),new("MinArea","最小缺陷面积","50","px²"),new("MaxArea","最大缺陷面积","10000000","px²"),
            new("OpeningRadius","开运算半径","0","去噪"),new("ClosingRadius","闭运算半径","0","连接缺陷"),new("MaxAllowedDefects","允许缺陷数","0","超过即NG")}.Concat(DefectFilters).ToArray()},
        new ToolCatalogItem { Type="ReferenceDefect", Name="良品对比缺陷", Icon="◇", Description="与同版良品图对齐，标出多料、缺料等灰度变化", Parameters=new ToolParameterDefinition[]{
            new("ReferenceImagePath","良品参考图","","选取训练模板时使用的完整良品图"),
            new("ReferenceNormalizeLight","补偿曝光变化","false","补偿两张图整体的亮度和对比度偏差"),
            new("Threshold","最小灰度差","45","差异达到此灰度值时标记，范围 1～255"),
            new("EdgeTolerance","边缘容差","2","像素，允许正常线路边缘有少量偏移，范围 0～16"),
            new("MinArea","最小缺陷面积","25","px²"),new("MaxArea","最大缺陷面积","10000000","px²"),
            new("OpeningRadius","开运算半径","0","像素，去除孤立噪点"),new("ClosingRadius","闭运算半径","2","像素，连接邻近差异"),
            new("DetailRadius","边界细化半径","0","0～8 px。沿原图同方向的灰度差找回细边，0 表示关闭"),
            new("BoxMargin","缺陷框留边","0","0～64 px。用于定位框，缺陷面积仍按轮廓计算"),
            new("MaxAllowedDefects","允许缺陷数","0","超过即判 NG")}.Concat(DefectFilters).ToArray()},
        CreateDefect("LocalContrastDefect", "局部反差缺陷", "◈", "用邻域亮度作基准，找脏污、亮斑和暗斑。ROI 尽量避开正常边缘。", 12,
            LocalContrastParameters),
        CreateDefect("GoodSampleDefect", "多良品对比", "▦", "使用同工位的多张良品学习正常波动，适合焊线、引脚和重复纹理。", 25,
            [new("GoodDelta", "最小灰度差", "25", "超出良品范围多少灰度算缺陷，可填 1～255。"),
             new("DefectPolarity", "缺陷明暗", "Both", "按相对于学习范围的明暗筛选。"),
             new("GoodShift", "对位平移 ±px", "6", "相对图像中心搜索 0～24 像素，0 关闭。修改后需重新学习。"),
             new("GoodAngle", "对位旋转 ±°", "3", "微调角度 0～10°，0 关闭。修改后需重新学习。"),
             new("GoodNormalize", "整体亮度补偿", "true", "补偿小幅整体曝光变化。判定整体深浅时建议关闭。")]),
        CreateDefect("ScratchDefect", "细线划痕", "╱", "找细长的亮线或暗线，按长度、宽度和长宽比过滤杂点。", 8,
            [.. LocalContrastParameters,
             new("MinScratchLength", "最短划痕（px）", "18", "短于此长度的候选会被剔除。"),
             new("MaxScratchWidth", "最宽划痕（px）", "8", "按旋转矩形的短边判断，可检测斜向细线。"),
             new("MinScratchRatio", "最小长宽比", "3", "越大越偏向细长缺陷。")]),
        CreateDefect("TextureDefect", "纹理粗糙 / 缺失", "▧", "找异常粗糙区，或找磨平、漏印等形成的平滑区。", 25,
            [new("TextureWindow", "纹理窗口（px）", "15", "奇数。窗口宜覆盖几个正常纹理单元。"),
             new("TextureMode", "检查方向", "Rough", "以局部灰度标准差判断。"),
             new("MinTextureDeviation", "纹理下限", "5", "低于下限视为偏平滑。"),
             new("MaxTextureDeviation", "纹理上限", "28", "高于上限视为偏粗糙。")]),
        CreateDefect("HoleDefect", "内部孔洞", "⊙", "找被材料包围的孔洞。可按面积排除正常小孔。", 8, SubjectParameters),
        CreateDefect("ContourNotchDefect", "轮廓缺口", "◩", "找正常外轮廓呈凸形的工件凹缺。设计上有凹位时可用良品对比。", 12,
            [.. SubjectParameters, new("MinNotchDepth", "最小凹入深度（px）", "2", "只保留达到所设深度的凹缺。0 表示不限。")]),
        CreateDefect("StraightEdgeDefect", "直边崩口 / 毛刺", "┤", "用细长框跨过直边，长边与工件边缘平行。让青色箭头从背景指向工件。", 6,
            [.. ScanParameters,
             new("EdgeSide", "找边方向", "Top", "沿框的短边，从背景扫向工件。根据当前框和模板角度显示方向，箭头指向工件。"),
             new("EdgeTolerance", "边缘容差（px）", "2", "可填小数，如 1.4。边缘偏离拟合基准超过此值才算缺陷。"),
             new("EdgeMinRun", "最短异常长度（px）", "3", "过滤沿边缘孤立的异常点。")]),
        CreateDefect("StripDefect", "条带断点 / 宽度", "═", "沿直胶路、密封条或印刷带找断点、过窄与过宽。ROI 要包住两边。", 6,
            [.. ScanParameters,
             new("StripMinWidth", "条带宽度下限（px）", "4", "低于下限视为过窄或断开。"),
             new("StripMaxWidth", "条带宽度上限（px）", "30", "高于上限视为过宽。"),
             new("StripMinRun", "最短异常长度（px）", "3", "沿 ROI 长轴连续异常才标记。")]),
        CreateDefect("ColorRangeDefect", "颜色范围检测", "◉", "按彩色图的色相、饱和度和亮度查混色、污染或错色。", 15,
            [new("ColorRule", "标记为缺陷的像素", "Outside", "选择正常色范围或指定异常色范围。"),
             new("HueMin", "色相起点（°）", "0", "红色跨 0° 时可设置起点 345°、终点 15°。"),
             new("HueMax", "色相终点（°）", "360", "0～360。"),
             new("SaturationMin", "饱和度下限（%）", "0", "提高下限可从正常色中排除灰白像素。"),
             new("SaturationMax", "饱和度上限（%）", "100", "0～100。"),
             new("ValueMin", "亮度下限（%）", "0", "用亮度排除黑色或暗部。"),
             new("ValueMax", "亮度上限（%）", "100", "0～100。")]),
        new ToolCatalogItem { Type="BlobArea", Name="Blob 面积/有无", Icon="▣", Description="检测目标数量、面积范围与有无", Parameters=new ToolParameterDefinition[]{
            new("MinGray","阈值下限","100","亮目标分割"),new("MaxGray","阈值上限","255",""),new("MinArea","单目标最小面积","1000","px²"),new("MaxArea","单目标最大面积","100000000","px²"),new("ExpectedCount","期望目标数","1","数量不一致即NG"),new("MinTotalArea","总面积下限","0","0表示不启用"),new("MaxTotalArea","总面积上限","100000000","")}},
        new ToolCatalogItem { Type="FindLine", Name="卡尺找线", Icon="╱", Description="沿边缘画卡尺，选择方向、极性和边缘并拟合直线", Parameters=[
            ..CaliperEdges.Select(p=>p.Key switch { "EdgeThreshold"=>p with { DefaultValue="25" }, "Select"=>p with { DefaultValue="all" },_=>p }),
            new("Profiles","卡尺数量","15","3～128"),new("MinEdgePoints","最少有效点","5","至少 2，不足时未检"),
            new("SampleWidth","采样宽度","6","单把卡尺沿边缘的宽度，单位 px"),
            new("ExpectedAngle","期望角度","0","度"),new("AngleTolerance","角度公差","180","度")]},
        new ToolCatalogItem { Type="CircleCaliper", Name="圆卡尺", Icon="◎", Description="画圆，沿半径找边，拟合圆或一段圆弧并判定半径", Parameters=[
            ..CaliperEdges.Select(p=>p.Key=="ScanDirection" ? p with { DefaultValue="从内向外" } : p), new("SearchRange","搜索半宽","12","沿半径向内外各找多远，单位 px"),
            new("SampleWidth","采样宽度","6","沿切线平均的宽度，单位 px"),new("Sweep","圆弧角度","360","15～360°，顺时针"),
            new("Profiles","卡尺数量","32","3～128"),new("MinEdgePoints","最少有效点","8","至少 3"),
            new("MinRadius","最小半径","0","px"),new("MaxRadius","最大半径","100000","px")] },
        new ToolCatalogItem { Type="EdgePointCaliper", Name="卡尺找点", Icon="↦", Description="横跨边缘画扫描线，可用多把卡尺取一个代表点", Parameters=[
            ..CaliperEdges,new("Profiles","卡尺数量","1","1～128，输出最靠近中位位置的实际命中点"),
            new("MinEdgePoints","最少有效点","1","至少 1，不足时未检")] },
        new ToolCatalogItem { Type="FindCircle", Name="区域找圆", Icon="○", Description="区域分割、圆度筛选、最小外接圆与半径检测", Parameters=new ToolParameterDefinition[]{
            new("MinGray","阈值下限","100",""),new("MaxGray","阈值上限","255",""),new("MinArea","最小面积","100","px²"),new("MaxArea","最大面积","10000000","px²"),new("MinCircularity","最小圆度","0.45","0~1"),new("ExpectedCount","期望圆数量","1",""),new("MinRadius","最小半径","0","px"),new("MaxRadius","最大半径","100000","px")}},
        new ToolCatalogItem { Type="FindAngle", Name="两线夹角", Icon="∠", Description="引用前面两个找线工具，计算夹角并判定", Parameters=new ToolParameterDefinition[]{
            new("LineTool1","找线工具1 ID","",""),new("LineTool2","找线工具2 ID","",""),new("ExpectedAngle","期望夹角","90","度"),new("AngleTolerance","角度公差","5","度")}},
        new ToolCatalogItem { Type="FindCharacters", Name="字符识别 OCR", Icon="字", Description="内置离线中英文和数字识别，框选文字后可校验字符内容", Parameters=new ToolParameterDefinition[]{
            new("ExpectedText","期望字符","","留空时只识别字符内容"),
            new("OcrLayout","文字排版","Line",""),
            new("OcrPolarity","文字颜色","Auto",""),
            new("OcrProcessing","图像处理","Gray",""),
            new("OcrThreshold","固定阈值","128","灰度 0～255"),
            new("OcrUseCameraPreprocess","沿用相机通道与预处理","false","默认从原图灰度识别，保留细笔画"),
            new("OcrMinConfidence","最低置信度","0.75","0～1，越高越严格"),
            new("OcrIgnoreWhitespace","忽略空格和换行","true",""),
            new("OcrIgnoreCase","忽略英文字母大小写","false",""),
            new("ExpectedCount","期望字符数","0","0 表示不限，不计空格和换行")}},
        new ToolCatalogItem { Type="GrayValue", Name="灰度/亮度", Icon="☼", Description="ROI 平均灰度、均匀性与亮度窗口", Parameters=new ToolParameterDefinition[]{
            new("MinMean","最小平均灰度","30",""),new("MaxMean","最大平均灰度","240",""),new("MaxDeviation","最大灰度标准差","255","")}},
        new ToolCatalogItem { Type="DataCode", Name="条码/二维码", Icon="▦", Description="QR、Data Matrix 或一维码识别与码值校验", Parameters=new ToolParameterDefinition[]{
            new("CodeType","码制","QR Code","QR Code/Data Matrix ECC 200/BarCode"),new("ExpectedCode","期望码值","","留空仅判断识码成功")}},
        new ToolCatalogItem { Type="Distance", Name="特征间距", Icon="↔", Description="计算前面两个工具的轮廓中心距离", Parameters=new ToolParameterDefinition[]{
            new("FeatureTool1","特征工具1 ID","",""),new("FeatureTool2","特征工具2 ID","",""),new("MinDistance","最小距离","0","px"),new("MaxDistance","最大距离","100000","px"),new("DistanceMode","测量模式","PointPoint","PointPoint=中心距；PointLine=工具1中心到工具2直线垂距")}}
    });

    public static IReadOnlyList<ToolCatalogItem> Available { get; } = Items;

    private static ToolCatalogItem CreateDefect(string type, string name, string icon, string description,
        int minimumArea, ToolParameterDefinition[] methodParameters)
    {
        ToolParameterDefinition[] filters =
        [
            new("MinArea", "最小缺陷面积", minimumArea.ToString(CultureInfo.InvariantCulture), "px²"),
            new("MaxArea", "最大缺陷面积", "10000000", "px²"),
            new("OpeningRadius", "开运算半径", "0", "去除细小杂点"),
            new("ClosingRadius", "闭运算半径", "0", "连接邻近缺陷"),
            new("MaxAllowedDefects", "允许缺陷数", "0", "超过即判 NG")
        ];
        return new ToolCatalogItem
        {
            Type = type, Name = name, Icon = icon, Description = description,
            DefectMethodParameters = methodParameters,
            Parameters = type == "ColorRangeDefect"
                ? [.. methodParameters, .. filters, .. DefectFilters.Where(p => !p.Key.StartsWith("Defect", StringComparison.Ordinal))]
                : [.. methodParameters, .. filters, .. DefectFilters,
                   new("DefectUseCameraPreprocess", "使用相机预处理",
                       type is "ScratchDefect" or "TextureDefect" or "GoodSampleDefect" ? "false" : "true", "关闭可保留未经平滑的细划痕和纹理。")]
        };
    }

    private static readonly HashSet<string> DefectToolTypes = Items
        .Where(item => item.Type is "ThresholdDefect" or "ReferenceDefect" || item.DefectMethodParameters.Count > 0)
        .Select(item => item.Type).ToHashSet(StringComparer.Ordinal);

    public static ToolCatalogItem Get(string type) => Items.FirstOrDefault(i => i.Type == type) ?? throw new ArgumentException($"不支持的相机工具「{type}」。");
    public static bool IsDefectTool(string type) => DefectToolTypes.Contains(type);
    internal static bool UsesDefectChannel(string type) => type != "ColorRangeDefect" && IsDefectTool(type);

    public static VisionToolConfig Create(string type)
    {
        var catalog = Get(type);
        var tool = new VisionToolConfig
        {
            Type = catalog.Type,
            Name = catalog.Name,
            Parameters = catalog.Parameters.ToDictionary(p => p.Key, p => p.DefaultValue)
        };
        if (type == "GoodSampleDefect")
        {
            tool.UseTemplateAlignment = false;
            tool.Roi.Enabled = false;
        }
        return tool;
    }

    public static List<ToolParameterItem> CreateParameterItems(VisionToolConfig tool)
    {
        return Get(tool.Type).Parameters
        .Select(p => new ToolParameterItem(p, tool.GetString(p.Key, p.DefaultValue))).ToList();
    }
}
