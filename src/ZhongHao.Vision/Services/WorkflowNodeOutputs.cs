using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

/// <summary>Machine-readable output names shared by the variable editor and vision execution.</summary>
internal static class WorkflowNodeOutputs
{
    private static readonly string[] Image = ["width", "height", "channels"];
    private static readonly string[] Measurement = ["value", "area", "count", "score", "row", "column", "angle", "toolId"];
    private static readonly string[] Dimensions = ["resultWidth", "resultHeight", "widthMm", "heightMm"];
    private static readonly string[] Regions = ["count", "areas", "lengths", "widths"];
    private static readonly string[] SelectedRegions = [..Regions,"indices","totalArea","maxArea","meanArea","row","column","pointXY"];
    private static readonly Dictionary<FlowNodeKind, string[]> Fields = new()
    {
        [FlowNodeKind.ReceiveData] = ["text", "rawText", "processed", "endpoint", "peerIp", "peerPort", "bytes"],
        [FlowNodeKind.SendData] = ["payload", "sentCount", "sentTo", "sentBytes", "sendEnding"],
        [FlowNodeKind.Read2DCode] = ["code", "value", "found", "width", "height"],
        [FlowNodeKind.Camera] = ["value", "area", "count", "score", "defects", "capturedDefects", "excludedCount", "requestedExposureUs", "code", "found",
            "resultWidth", "resultHeight"],
        [FlowNodeKind.InspectionTool] = [.. Measurement, .. Dimensions, "boxWidth", "boxHeight", "maxArea", "excludedCount",
            "edgePoints", "fitErrorPx", "edgeContrast", "radiusPx", "distancePx", "distanceMm", "meanGray", "deviation", "code", "found", "lineXY", "startXY", "endXY",
            "lengthPx","x1","y1","x2","y2","circleXY","diameterPx","pointXY"],
        [FlowNodeKind.ImageSource] = ["source", "width", "height", "requestedExposureUs", "frameId", "deviceFrame"],
        [FlowNodeKind.TemplateMatch] = [..Measurement,"pointXY","referenceX","referenceY","referenceAngle","offsetX","offsetY","rotation"],
        [FlowNodeKind.PositionCorrection] = [..Measurement,"pointXY","referenceX","referenceY","referenceAngle","offsetX","offsetY","rotation"],
        [FlowNodeKind.AiInspect] = Measurement,
        [FlowNodeKind.While] = ["loopIndex", "loopCount"],
        [FlowNodeKind.Repeat] = ["loopIndex", "loopCount"],
        [FlowNodeKind.SetVariable] = ["value"],
        [FlowNodeKind.ImageChannel] = Image,
        [FlowNodeKind.ImageCrop] = [.. Image, "roiTop", "roiLeft", "roiWidth", "roiHeight", "roiArea"],
        [FlowNodeKind.ImageFilter] = Image,
        [FlowNodeKind.ImageThreshold] = [.. Image, "area", "coverage"],
        [FlowNodeKind.ImageMorphology] = [.. Image, "area", "coverage"],
        [FlowNodeKind.ImageStatistics] = [.. Image, "area", "minGray", "maxGray", "mean", "deviation"],
        [FlowNodeKind.SaveImage] = [.. Image, "path", "bytes"],
        [FlowNodeKind.NumberCalculate] = ["value"],
        [FlowNodeKind.SortMapping] = ["status", "value"],
        [FlowNodeKind.LimitCheck] = ["value", "minimum", "maximum", "passed", "checkResult"],
        [FlowNodeKind.PointDistance] = ["distance", "deltaX", "deltaY", "pixelDistance", "value"],
        [FlowNodeKind.CircleOffset] = ["eccentricityPx", "distance", "deltaX", "deltaY", "pixelDistance", "value"],
        [FlowNodeKind.AffineCoordinates] = ["x", "y", "value"],
        [FlowNodeKind.RegexExtract] = ["value", "matched", "error"],
        [FlowNodeKind.JsonExtract] = ["value", "found", "type", "error"],
        [FlowNodeKind.ResultCombine] = ["result", "okCount", "ngCount", "undetectedCount", "count"],
        [FlowNodeKind.ProductionCounter] = ["count", "value"],
        [FlowNodeKind.DataQueue] = ["count", "value", "success"],
        [FlowNodeKind.Timestamp] = ["timestamp", "unixMs", "value"],
        [FlowNodeKind.CsvLog] = ["filePath", "row"],
        [FlowNodeKind.ExcelLog] = ["filePath", "row"],
        [FlowNodeKind.JsonCompose] = ["json", "text"],
        [FlowNodeKind.GridPosition] = ["index", "row", "column", "x", "y"],
        [FlowNodeKind.CycleTimer] = ["timer", "cycleMs"],
        [FlowNodeKind.PointSettings] = ["point", "exposureUs", "areaLimit", "expectedHoles", "inspectHoles"],
        [FlowNodeKind.PointRegion] = ["point", "area", "regionPath"],
        [FlowNodeKind.RegionInference] = Regions,
        [FlowNodeKind.ConnectedRegions] = SelectedRegions,
        [FlowNodeKind.RegionOverlap] = [..SelectedRegions,"point","regionPath"],
        [FlowNodeKind.RegionAreaFilter] = SelectedRegions,
        [FlowNodeKind.RegionCrop] = ["count","indices","boxes"],
        [FlowNodeKind.RegionClassify] = ["count","indices","labels"],
        [FlowNodeKind.RegionAreaCheck] = ["status","count","areas","rejected"],
        [FlowNodeKind.RegionCountCheck] = ["status","count"],
        [FlowNodeKind.RegionLabelCheck] = ["status","count","labels","rejected"],
        [FlowNodeKind.FeatureCheck] = ["status", .. Regions, "rejected"],
        [FlowNodeKind.PointResults] = ["count", "status", "ngPoints", "missing", "reply"],
        [FlowNodeKind.SaveInspectionView] = ["path"],
        [FlowNodeKind.AppendText] = ["filePath", "row"]
    };

    internal static IEnumerable<string> For(FlowNodeKind kind)
    {
        if (PrecisionInspection.Handles(kind))
            foreach (var key in PrecisionInspection.OutputFields(kind)) yield return key;
        if (PartTracking.Handles(kind))
            foreach (var key in PartTracking.Fields(kind)) yield return key;
        foreach (var key in Names(kind)) yield return key;
        if (!FlowNode.UsesCamera(kind)) yield break;
        yield return "cameraId";
        if (kind != FlowNodeKind.ImageSource) yield return "source";
        yield return "summary";
        yield return "valid";
    }

    private static string[] Names(FlowNodeKind kind) => MeasurementTools.Output.GetValueOrDefault(kind)
        ?? RegionMeasurements.Output.GetValueOrDefault(kind) ?? SplitFlowTools.Outputs(kind)
        ?? Fields.GetValueOrDefault(SplitFlowTools.Family(kind)) ?? [];

    internal static IReadOnlyList<KeyValuePair<string, string>> Preview(FlowNode node, FlowRunContext context, FlowStepResult step)
    {
        // The inspector keeps only the latest bounded display values per node.
        // Never copy the whole runtime dictionary (it can contain upstream fields).
        var result = new List<KeyValuePair<string, string>>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int remaining = 12_000;
        void Add(string name, string value)
        {
            if (result.Count >= 64 || remaining <= 0 || !seen.Add(name)) return;
            int take = Math.Min(2048, remaining);
            if (value.Length > take)
            {
                if (char.IsHighSurrogate(value[take - 1])) take--;
                value = value[..take] + "…（预览已截断）";
            }
            remaining -= value.Length;
            result.Add(new(name, value));
        }
        if (step.Judgement is { } judgement) Add("result", ProjectWorkflowRunner.JudgementLabel(judgement));
        if (FlowNode.UsesCamera(node.Kind)) Add("valid", context.Values.GetValueOrDefault("valid", "false"));
        if (node.Kind is FlowNodeKind.FormatText or FlowNodeKind.ReceiveData or FlowNodeKind.JsonCompose || step.ScriptFields is not null)
            Add("text", context.Text);
        var fields=For(node.Kind);
        if (node.Kind==FlowNodeKind.InspectionTool && context.Results?.ToolType is { } type)
        {
            var features=MeasurementPorts.Inspection(type);
            bool located=!string.IsNullOrWhiteSpace(context.Values.GetValueOrDefault("pointXY"));
            fields=fields.Where(name=>name is "value" or "toolId" or "cameraId" or "source" or "summary" or "valid"
                || name is "code" or "found" && CameraToolVariants.Family(type)=="DataCode"
                || features.Contains(name) && (located || !MeasurementPorts.NeedsLocation(name)));
        }
        if (context.Results?.Frame?.Camera.Calibration!=null)
            fields=CalibratedMeasurements.WithUnits(fields);
        if(PositionBinding.IsSource(node.Kind)) fields=fields.Where(name=>name is not ("area" or "areaMm2"));
        foreach (var name in fields)
            if (context.Values.TryGetValue(name, out string? value)) Add(name, value);
        foreach (string key in new[] { "branch", "elapsedMs" })
            if (context.Values.TryGetValue(key, out string? value)) Add(key, value);
        if (step.ScriptFields is { } keys)
            foreach (string key in keys)
                if (context.Values.TryGetValue(key, out string? value)) Add(key, value);
        void AddVariable(string variable)
        {
            var name = variable.Trim();
            if (name.Length != 0 && context.Variables.TryGetValue(name, out var value)) Add("变量 · " + name, value);
        }
        if (node.Kind == FlowNodeKind.SetVariable) AddVariable(node.VariableName);
        foreach (var binding in node.Outputs) AddVariable(binding.Variable);
        if (node.Kind == FlowNodeKind.ReceiveData)
        {
            foreach (var (name, value) in context.Values)
            {
                if (result.Count >= 64 || remaining <= 0) break;
                if (name != "node" && ProjectWorkflowBindings.IsName(name)) Add(name, value);
            }
        }
        return result;
    }

    // A missing feature or a failed acquisition must not abort the 未检 branch,
    // leave the previous frame's values in place, or read a same-named global.
    internal static void CompleteVision(FlowNodeKind kind, Dictionary<string, string> values, string source, bool valid)
    {
        if (PrecisionInspection.Handles(kind))
        {
            foreach (var key in PrecisionInspection.OutputFields(kind)) values.TryAdd(key, "");
            if (!valid && values["code"] == "") values["code"] = "INVALID";
        }
        values["valid"] = valid ? "true" : "false";
        values.TryAdd("source", source);
        if (PartTracking.Handles(kind))
            foreach (var key in PartTracking.Fields(kind)) values.TryAdd(key, "");
        foreach (string key in Names(kind))
            values.TryAdd(key, key switch
            {
                "lineXY" or "pointXY" or "startXY" or "endXY" or "circleXY" => "",
                "referenceX" or "referenceY" or "referenceAngle" or "offsetX" or "offsetY" or "rotation" => "",
                "resultWidth" or "resultHeight" when kind==FlowNodeKind.Camera => "",
                _ when RegionMeasurements.Handles(kind) => "",
                "found" => "false",
                "status" => "未检",
                "value" or "code" or "path" or "toolId" or "point" or "areas" or "lengths"
                    or "widths" or "labels" or "rejected" or "indices" or "boxes" => "",
                _ => "0"
            });
    }
}
