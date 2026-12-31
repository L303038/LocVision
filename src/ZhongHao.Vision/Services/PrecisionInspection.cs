using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using LocVision.Imaging;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

/// <summary>Per-frame tools. No native image or station state is shared between runs.</summary>
internal sealed partial class PrecisionInspection : IDisposable
{
    private static readonly FlowToolParameter Scale = new("pitch", "标定值（μm/px）", "0", "0 使用相机像素当量。标定后再设置毫米范围。");
    private static readonly FlowToolParameter Limits = new("limits", "尺寸判定", "只输出试算", "现场标定并确认上下限后才开启尺寸判定。有效区域不足始终返回未检。", ["只输出试算", "按上下限判定"]);
    private static readonly FlowToolParameter Samples = new("rays", "径向卡尺数", "72", "一圈等角度采样，支持 24～720。");
    private static readonly FlowToolParameter Coverage = new("coverage", "最低有效比例（%）", "60", "低于此值进未检，检查背光、端头遮挡和对焦。");
    private static readonly FlowToolParameter Allow = new("allow", "允许候选数量", "0", "超过后标记 NG 候选。须以实物复核阈值。");
    private static readonly FlowToolParameter[] ShadowChecks =
    [
        new("darkOn","暗斑筛选","开启","在相同半径比较两侧亮度，过滤正常的圆形纹理。",["开启","关闭"]),
        new("darkLevel","暗斑最亮灰度","19"), new("darkContrast","暗斑最小明暗差","22"),
        new("darkSize","暗斑最小面积（px²）","22"),new("reach","两侧参照距离（px）","20")
    ];
    private static readonly Dictionary<FlowNodeKind, string[]> IndependentFields = [];
    private static readonly Dictionary<FlowNodeKind, string> IndependentFaults = [];
    internal static string? Fault(FlowNodeKind kind) => IndependentFaults.GetValueOrDefault(kind);
    internal static readonly FlowToolDefinition[] Definitions =
    [
        ..IndividualTools()
    ];
    internal static bool Handles(FlowNodeKind k) => IndependentFields.ContainsKey(k);
    internal static bool ReferenceTool(FlowNodeKind k) => k is FlowNodeKind.LocateBore or FlowNodeKind.LocateOuterCircle
        or FlowNodeKind.InnerDiameter or FlowNodeKind.OuterDiameter or FlowNodeKind.AnnularBand;
    internal static string[] OutputFields(FlowNodeKind kind) => IndependentFields[kind];

    private readonly FlowNode node;
    private readonly FlowRunContext context;
    private readonly CameraProfile camera;
    private readonly WorkflowInspectionEngine engine;
    private readonly VisionObject image;
    private readonly CancellationToken token;
    private readonly int w, h;
    // Bound retained memory even on PCs with many worker threads. An oversized
    // frame can still run, but it is never retained by this pool. A lease belongs
    // to one inspection and never leaves it as an overlay or a result.
    private static readonly ArrayPool<byte> Scratch = ArrayPool<byte>.Create(8 * 1024 * 1024, 2);
    private sealed class Plane(int length) : IDisposable
    {
        public readonly byte[] Data = Scratch.Rent(length);
        public void Dispose() => Scratch.Return(Data);
    }
    private readonly Plane _plane;
    private readonly byte[] pixels;
    internal sealed record CircleReference(double X, double Y, double Radius, double? Inner = null, double? Outer = null);
    private CircleReference? reference;
    private VisionObject? selectionMask;
    private byte[]? domainPixels;
    private readonly List<DisplayOverlay> draws = [];
    private readonly List<DefectBox> boxes = [];
    private readonly Stopwatch timer = Stopwatch.StartNew();
    private readonly Dictionary<string, string> output = new(StringComparer.OrdinalIgnoreCase);
    private double pitch;
    private bool limits;
    private string Read(string s) => ProjectFlowToolCatalog.Read(node, context, s).Trim();
    private string Choice(string s, params string[] allowed)
    {
        var v = Read(s);
        return allowed.Contains(v) ? v : throw new ArgumentException($"无效选项 {s}。");
    }
    private double Num(string key, double low = 0, double high = 100000)
    {
        if (double.TryParse(Read(key), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d) && d >= low && d <= high) return d;
        string label = ProjectFlowToolCatalog.Find(node.Kind)!.Parameters.First(p => p.Key == key).Label;
        throw new ArgumentException($"{label}须在 {low}～{high} 之间。");
    }
    private int Int(string k, int min = 0, int max = 255)
    {
        var d = Num(k, min, max);
        return d == (int)d ? (int)d : throw new ArgumentException($"{k} 应为整数。");
    }
    private (double min, double max) Range(string a, string b, double lo = 0, double hi = 100000)
    {
        double min = Num(a, lo, hi), max = Num(b, lo, hi);
        if (min >= max) throw new ArgumentException($"{a} 下限应小于 {b} 上限。");
        return (min, max);
    }
    private bool Within(double v, string a, string b)
    {
        var range = Range(a, b);
        return v >= range.min && v <= range.max;
    }
    private void Value(string k, double value) => output[k] = double.IsFinite(value) ? value.ToString("0.####", CultureInfo.InvariantCulture) : "";
    private double Pixel(double x, double y)
    {
        if (x < 0 || y < 0 || x >= w - 1 || y >= h - 1 || !double.IsFinite(x + y)) return double.NaN;
        int u = (int)x, v = (int)y, p = v * w + u;
        if (domainPixels != null && (domainPixels[p] == 0 || domainPixels[p+1] == 0 ||
            domainPixels[p+w] == 0 || domainPixels[p+w+1] == 0)) return double.NaN;
        double a = x - u, b = y - v;
        return (pixels[p] * (1 - a) + pixels[p + 1] * a) * (1 - b) + (pixels[p + w] * (1 - a) + pixels[p + w + 1] * a) * b;
    }
    private PrecisionInspection(WorkflowInspectionEngine engine, FlowNode node, FlowRunContext context,
        CameraProfile camera, VisionObject image, CancellationToken token)
    {
        this.engine = engine; this.node = node; this.context = context; this.camera = camera; this.image = image; this.token = token;
        VisionOps.GetImagePointer1(image, out var ptr, out var kind, out var cols, out var rows);
        using (ptr) using (kind) using (cols) using (rows)
        {
            w = cols.I; h = rows.I;
            if (kind.S != "byte" || w < 64 || h < 64 || (long)w * h > 64000000) throw new ArgumentException("需要至少 64×64 且不超过 6400 万像素的 8 位图。");
            VisionOps.GetDomain(image, out var domain);
            using (domain)
            {
                VisionOps.AreaCenter(domain, out var area, out var y, out var x);
                using (area) using (y) using (x)
                if (area.D != w * h)
                {
                    VisionOps.RegionToBin(domain, out var active, 255, 0, w, h);
                    using var owned = active;
                    VisionOps.GetImagePointer1(active, out var mask, out var t, out var cols2, out var rows2);
                    using (mask) using (t) using (cols2) using (rows2)
                    {
                        domainPixels = new byte[w*h];
                        Marshal.Copy(mask.IP, domainPixels, 0, domainPixels.Length);
                    }
                }
            }
            LoadCalibration();
            _plane = new Plane(w * h);
            pixels = _plane.Data;
            try { Marshal.Copy(ptr.IP, pixels, 0, w * h); }
            catch { _plane.Dispose(); throw; }
        }
    }

    private void LoadCalibration()
    {
        double CameraPitch()
        {
            if (camera.Calibration?.Problem(camera,w,h) is { Length:>0 } issue)
                throw new MeasurementUnavailable(issue);
            return camera.PixelSizeUm;
        }
        var settings = ProjectFlowToolCatalog.Find(node.Kind)!.Parameters;
        if (settings.Any(p => p.Key == "limits"))
        {
            limits = Choice("limits", "只输出试算", "按上下限判定") == "按上下限判定";
            output["calibratedLimits"] = limits ? "true" : "false";
        }
        if (settings.Any(p => p.Key == "pitch"))
        {
            pitch = Num("pitch", 0, 10000);
            if (pitch == 0) pitch = CameraPitch();
            if (!double.IsFinite(pitch) || pitch <= 0 || (pitch > 10000 && camera.Calibration==null))
            {
                if (limits) throw new ArgumentException("毫米判定需要有效的像素当量。");
                pitch = double.NaN;
            }
            pitch /= 1000;
        }
    }
    private readonly record struct Result(FlowJudgement Status, string Code, string Text);
    private static Result Invalid(string why) => new(FlowJudgement.Undetected, "INVALID", why);
    private static Result Decision(bool ng, string code, string text) => new(ng ? FlowJudgement.Ng : FlowJudgement.Ok, ng ? code : "OK", text);
    internal static (InspectionFrame Frame, Dictionary<string, string> Values) Run(WorkflowInspectionEngine engine, FlowNode node,
        FlowRunContext context, CameraProfile camera, VisionObject input, string source, CancellationToken token,
        CircleReference? reference = null)
    {
        token.ThrowIfCancellationRequested();
        VisionOps.CountChannels(input, out var cc);
        using var channels = cc;
        VisionObject gray;
        bool manual=ProfileCalipers.Enabled(node);
        if (manual) gray=WorkflowInspectionEngine.PrepareCaliperImage(input,camera);
        else if (cc.I == 3) VisionOps.Rgb1ToGray(input, out gray);
        else if (cc.I == 1) VisionOps.CopyObj(input, out gray, 1, 1);
        else throw new ArgumentException("检测仅支持灰度或 RGB 图像。");
        using var owned = gray;
        using var run = new PrecisionInspection(engine, node, context, camera, gray, token);
        run.reference = reference;
        var result = node.Kind switch
        {
            _ when manual => run.MeasureDrawnProfile(),
            FlowNodeKind.ProfileAxis or FlowNodeKind.ProfileLength or FlowNodeKind.EndParallelism or FlowNodeKind.ChamferAngle => run.MeasureProfile(),
            _ when Handles(node.Kind) => run.MeasureCircle(),
            _ => throw new ArgumentException("未知测量工具。")
        };
        token.ThrowIfCancellationRequested();
        var fields = run.output;
        fields["source"] = source; fields["value"] = result.Text; fields["code"] = result.Code;
        if (OutputFields(node.Kind).Contains("count"))
            fields["count"] = run.boxes.Count.ToString(CultureInfo.InvariantCulture);
        fields["evidence"] = string.Join(" | ", fields.Where(p => p.Key is not ("source" or "value")).Select(p => p.Key + "=" + p.Value));
        if (OutputFields(node.Kind).Contains("boxes"))
            fields["boxes"] = string.Join(" | ", run.boxes.Take(48).Select(b => $"{b.Left},{b.Top},{b.Right - b.Left + 1},{b.Bottom - b.Top + 1}"));
        if (run.boxes.Count > 48) fields["boxes"] += " | ...";
        foreach (string key in OutputFields(node.Kind)) fields.TryAdd(key, "");
        bool ok = result.Status == FlowJudgement.Ok, invalid = result.Status == FlowJudgement.Undetected;
        var measurement = new ToolRunResult
        {
            ToolId = node.Id,
            ToolType = node.Kind.ToString(),
            ToolName = node.Name,
            ValueText = result.Text,
            IsOk = ok,
            IsUndetected = invalid,
            Detail = result.Text,
            DefectBoxes = run.boxes,
            ContourCount = run.boxes.Count
        };
        var record = new InspectionResult
        {
            CameraId = camera.Id,
            CameraName = camera.Name,
            SourceName = source,
            IsOk = ok,
            IsUndetected = invalid,
            Summary = result.Text,
            CycleMs = run.timer.Elapsed.TotalMilliseconds,
            ToolResults = [measurement],
            DefectCount = run.boxes.Count,
            ComponentCount = run.boxes.Count
        };
        VisionOps.CopyObj(input, out var raw, 1, 1);
        var frame = new InspectionFrame
        {
            CameraId = camera.Id,
            CameraName = camera.Name,
            Width = run.w,
            Height = run.h,
            Original = raw,
            Binary = run.selectionMask,
            HasExtractedRegionMask = run.selectionMask != null,
            Result = record,
            Overlays = run.draws.ToArray()
        };
        run.selectionMask = null;
        run.draws.Clear();
        return (frame, fields);
    }

    private void Overlay(VisionObject obj, string color, int width = 3) => draws.Add(new DisplayOverlay { Object = obj, Color = color, LineWidth = width });
    private void Circle(double x, double y, double r, string color)
    {
        VisionOps.GenCircleContourXld(out var c, y, x, r, 0, 2 * Math.PI, "positive", 1.5); Overlay(c, color);
    }
    private void Segment(double x, double y, double x2, double y2, string color, int width = 3)
    {
        using var ys = new VisionValues(new[] { y, y2 }); using var xs = new VisionValues(new[] { x, x2 });
        VisionOps.GenContourPolygonXld(out var obj, ys, xs); Overlay(obj, color, width);
    }
    private void Mark(DefectBox box, string color = "orange")
    {
        if (boxes.Count >= 1024) throw new InvalidOperationException("候选区域过多，请检查曝光与阈值。");
        boxes.Add(box);
        VisionOps.GenRectangle1(out var obj, box.Top, box.Left, box.Bottom, box.Right); Overlay(obj, color, 4);
    }
    private static double Median(IEnumerable<double> points)
    {
        var a = points.Order().ToArray(); if (a.Length == 0) return double.NaN;
        return (a[(a.Length - 1) / 2] + a[a.Length / 2]) * .5;
    }
    private static double Hypot(double x, double y) => Math.Sqrt(x * x + y * y);
    private static double Degrees(double a) => a * 180 / Math.PI;
    public void Dispose()
    {
        _plane.Dispose();
        selectionMask?.Dispose();
        foreach (var item in draws) item.Dispose();
    }
}
