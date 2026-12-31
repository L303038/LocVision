using System.Globalization;
using ZhongHao.Vision.Models;
using K = ZhongHao.Vision.Models.FlowNodeKind;

namespace ZhongHao.Vision.Services;

// Preserve every pixel field and its original meaning. Metric fields can be picked independently
// by formulas, tolerances, exports and dashboards, without converting coordinates used to draw.
internal static class CalibratedMeasurements
{
    private sealed record Field(string Pixels,string Metric,string Label,bool Area=false,bool Series=false);
    private static readonly Field[] Map =
    [
        new("distancePx","distanceMm","距离"),new("pixelDistance","distanceMm","距离"),
        new("lengthPx","lengthMm","长度"),new("widthPx","widthMm","宽度"),new("heightPx","heightMm","高度"),
        new("resultWidth","widthMm","目标宽度"),new("resultHeight","heightMm","目标高度"),
        new("diameterPx","diameterMm","直径"),new("radiusPx","radiusMm","半径"),
        new("innerPx","innerMm","内径"),new("outerPx","outerMm","外径"),
        new("perimeterPx","perimeterMm","周长"),new("eccentricityPx","eccentricityMm","偏心距"),
        new("minChordPx","minChordMm","最小对向直径"),new("maxChordPx","maxChordMm","最大对向直径"),
        new("innerRadiusPx","innerRadiusMm","内半径"),new("outerRadiusPx","outerRadiusMm","外半径"),
        new("widthMinPx","widthMinMm","最小宽度"),new("widthMaxPx","widthMaxMm","最大宽度"),
        new("widthMedianPx","widthMedianMm","中位宽度"),new("overlapPx","overlapMm","重叠长度"),
        new("fitErrorPx","fitErrorMm","拟合误差"),
        new("deltaX","deltaXMm","横向差值"),new("deltaY","deltaYMm","纵向差值"),
        new("offsetX","offsetXMm","定位偏移 X"),new("offsetY","offsetYMm","定位偏移 Y"),
        new("boxWidth","boxWidthMm","缺陷框宽度"),new("boxHeight","boxHeightMm","缺陷框高度"),
        new("roiWidth","roiWidthMm","窗口宽度"),new("roiHeight","roiHeightMm","窗口高度"),
        new("area","areaMm2","面积",true),new("maxArea","maxAreaMm2","最大面积",true),
        new("meanArea","meanAreaMm2","平均面积",true),new("totalArea","totalAreaMm2","总面积",true),
        new("intersectionArea","intersectionAreaMm2","交集面积",true),new("unionArea","unionAreaMm2","并集面积",true),
        new("roiArea","roiAreaMm2","窗口面积",true),
        new("lengths","lengthsMm","长度列表",false,true),new("widths","widthsMm","宽度列表",false,true),
        new("areas","areasMm2","面积列表",true,true)
    ];
    private static readonly Dictionary<string,Field> MetricFields=Map.DistinctBy(m=>m.Metric).ToDictionary(m=>m.Metric);
    private static readonly Dictionary<string,Field> PixelFields=Map.ToDictionary(m=>m.Pixels);
    internal static bool IsMetric(string name)=>MetricFields.ContainsKey(name);
    internal static string? Title(string name)=>MetricFields.TryGetValue(name,out var field)
        ? field.Label+(field.Area ? " mm²" : " mm") : null;

    internal static IEnumerable<string> MetricNames(IEnumerable<string> names)
    {
        foreach (string name in names) if (PixelFields.TryGetValue(name,out var field)) yield return field.Metric;
    }
    internal static string? PixelSource(K kind,string metric)
    {
        if (!MetricFields.ContainsKey(metric)) return null;
        return WorkflowNodeOutputs.For(kind).FirstOrDefault(name=>PixelFields.TryGetValue(name,out var f) && f.Metric==metric);
    }

    internal static IEnumerable<string> WithUnits(IEnumerable<string> names)
    {
        var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach (string name in names)
        {
            if (PixelFields.TryGetValue(name,out var field) && seen.Add(field.Metric)) yield return field.Metric;
            if (seen.Add(name)) yield return name;
        }
    }

    internal static string Display(double n) => n!=0 && Math.Abs(n)<.0001 ? n.ToString("G6",CultureInfo.InvariantCulture)
        : n.ToString("0.######",CultureInfo.InvariantCulture);
    private static bool Read(string? text,out double n)=>double.TryParse(text,NumberStyles.Float,CultureInfo.InvariantCulture,out n) && double.IsFinite(n);

    internal static FlowStepResult Apply(FlowNode node,FlowRunContext context,FlowStepResult step,MeasurementFrame? frame)
    {
        var kind=node.Kind;
        if (!FlowNode.UsesCamera(kind) && !MeasurementTools.Handles(kind) && kind is not (K.CircleOffset or K.PointDistance)) return step;
        var values=context.Values;
        var calibration=frame?.Camera.Calibration;
        if (PositionBinding.IsSource(kind) && context.Results?.Position is { } reading && step.Judgement!=FlowJudgement.Undetected)
        {
            string captionText=kind==K.TemplateMatch ? $"{reading.Current} · {reading.Score:0.000}" : reading.Change;
            if (calibration!=null && frame!=null && calibration.Problem(frame.Camera,frame.Width,frame.Height).Length==0)
            {
                double dx=reading.Dx*calibration.MmPerPixel,dy=reading.Dy*calibration.MmPerPixel;
                values["offsetXMm"]=MeasurementGeometry.N(dx);
                values["offsetYMm"]=MeasurementGeometry.N(dy);
                if(kind==K.PositionCorrection) captionText=$"ΔX {dx:0.###}  ΔY {dy:0.###} mm  Δ角 {reading.Rotation:0.##}°";
            }
            return step with { DisplayOutput=captionText };
        }
        if (step.Judgement==FlowJudgement.Undetected || calibration==null || frame==null)
        {
            if (!FlowNode.UsesCamera(kind))
                foreach (string metric in MetricNames(WorkflowNodeOutputs.For(kind))) values.Remove(metric);
            return step;
        }
        if (FlowNode.UsesCamera(kind) && values.GetValueOrDefault("valid")=="false") return step;
        var keys=kind==K.InspectionTool && context.Results?.ToolType is { } type
            ? MeasurementPorts.Inspection(type) : WorkflowNodeOutputs.For(kind).Distinct().ToArray();
        string issue=calibration.Problem(frame.Camera,frame.Width,frame.Height);
        if (issue.Length>0)
        {
            foreach (string key in MetricNames(keys)) values[key]="";
            if (keys.Any(PixelFields.ContainsKey) || kind==K.ImageSource)
                return step with { Detail=step.Detail+" · "+issue, DisplayOutput="标定需复核 · "+issue };
            return step;
        }
        var reference=context.Results?.ReferenceScale ?? (X:1d,Y:1d);
        double scale=calibration.MmPerPixel;
        foreach (var key in keys)
        {
            if (!PixelFields.TryGetValue(key,out var field)) continue;
            if (PrecisionInspection.Handles(kind) && values.TryGetValue(field.Metric,out var existing) && Read(existing,out _))
                continue; // A per-tool pitch may intentionally override the camera's pitch.
            values[field.Metric]="";
            if (!values.TryGetValue(key,out string? raw) || raw.Length==0) continue;
            if (kind is K.InspectionTool)
            {
                if ((key is "lengthPx" or "radiusPx" or "resultWidth" or "resultHeight" or "diameterPx") &&
                    string.IsNullOrEmpty(values.GetValueOrDefault("pointXY"))) continue;
                if ((key is "boxWidth" or "boxHeight") && values.GetValueOrDefault("count")=="0") continue;
            }
            // AI detections and filters can have non-square reference coordinates.
            double factor=field.Area ? scale*scale : scale;
            factor/=key switch
            {
                "areas" or "totalArea" or "meanArea" or "maxArea" => reference.X*reference.Y,
                "widths" => reference.X, "lengths" => reference.Y,
                _=>1
            };
            if (field.Series)
            {
                var list=raw.Split(',',StringSplitOptions.RemoveEmptyEntries);
                if (list.Any(v=>!Read(v,out var n) || !double.IsFinite(n*factor))) continue;
                values[field.Metric]=string.Join(",",list.Select(v=>MeasurementGeometry.N(double.Parse(v,CultureInfo.InvariantCulture)*factor)));
            }
            else if (Read(raw,out double number) && double.IsFinite(number*factor))
                values[field.Metric]=MeasurementGeometry.N(number*factor);
        }
        string? Get(string name)=>keys.Contains(name) || keys.Any(k=>PixelFields.TryGetValue(k,out var f) && f.Metric==name)
            ? Read(values.GetValueOrDefault(name),out var number) ? Display(number) : null : null;
        string? caption=null;
        if (Get("distanceMm") is { } distance) caption=distance+" mm";
        else if (Get("innerMm") is { } inner && Get("outerMm") is { } outer) caption=$"内径 {inner} · 外径 {outer} mm";
        else if (Get("innerMm") is { } hole) caption=$"内径 {hole} mm";
        else if (Get("outerMm") is { } rim) caption=$"外径 {rim} mm";
        else if (Get("widthMedianMm") is { } median) caption=$"中位宽度 {median} mm";
        else if (Get("widthMm") is { } width && Get("heightMm") is { } height) caption=$"{width} × {height} mm";
        else if ((kind is K.GuidedLine or K.LineCaliper || kind==K.InspectionTool && context.Results?.ToolType=="FindLine")
            && Get("lengthMm") is { } span && Get("angle") is { } angle) caption=$"{angle}° · 拟合段 {span} mm";
        else if (Get("lengthMm") is { } length) caption=Get("widthMm") is { } breadth ? $"{length} × {breadth} mm" : length+" mm";
        else if (Get("perimeterMm") is { } perimeter) caption=$"周长 {perimeter} mm";
        else if (Get("diameterMm") is { } diameter) caption=$"直径 {diameter} mm";
        else if (Get("radiusMm") is { } radius && kind is K.LocateBore or K.LocateOuterCircle) caption=$"半径 {radius} mm";
        else if (Get("roiWidthMm") is { } rw && Get("roiHeightMm") is { } rh) caption=$"{rw} × {rh} mm";
        if ((Get("areaMm2") ?? Get("totalAreaMm2")) is { } area && !(kind==K.Camera && area=="0"))
            caption=(caption==null ? "" : caption+" · ")+area+" mm²";
        if (caption==null) return step;
        if (kind==K.InspectionTool && context.Results?.ToolType is "BlobPresence" or "BlobCount" && !string.IsNullOrWhiteSpace(step.DisplayOutput))
            caption=step.DisplayOutput+" · "+caption;
        var detail=caption+(string.IsNullOrWhiteSpace(step.Detail) ? "" : " · "+step.Detail);
        if (FlowNode.UsesCamera(kind)) values["summary"]=detail;
        if (kind==K.Camera && !string.IsNullOrWhiteSpace(step.DisplayOutput)) caption=step.DisplayOutput+" · "+caption;
        return step with { DisplayOutput=caption,Detail=detail };
    }
}
