using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

// For recipes without PartRecord, collect one independent unit for each root / pass.
// The output of a save node or a successful acquisition is not an inspection verdict.
internal sealed class OperatorTrial
{
    internal bool HasTracking;
    internal DateTimeOffset Started { get; private set; } = DateTimeOffset.Now;
    internal readonly Dictionary<string, Dictionary<string, string>> Views = new();
    private readonly Dictionary<string, string> _trace = new(StringComparer.OrdinalIgnoreCase);
    private string _current = "";
    private string _csv = "";
    private string _reason = "";
    private string _decision = "";
    private string _captureCamera = "", _captureId = "";
    private readonly Dictionary<string, string> _bindings = new(StringComparer.OrdinalIgnoreCase);

    // Transfer only explicitly published values from this capture, not the complete
    // variable namespace. A trigger change or a retry discards pending bindings.
    internal void Capture(FlowNode node, FlowRunEvent update)
    {
        if (node.Kind is FlowNodeKind.PartBegin or FlowNodeKind.PartMessage or FlowNodeKind.PartComplete
            or FlowNodeKind.ImageSource or FlowNodeKind.Camera)
        {
            _bindings.Clear();
            _captureCamera = _captureId = "";
        }
        if (node.Kind is FlowNodeKind.ImageSource or FlowNodeKind.Camera)
        {
            _captureCamera = update.StationFields?.GetValueOrDefault("cameraId") ?? node.CameraId;
            _captureId = update.StationFields?.GetValueOrDefault("frameId") ?? "";
        }
        if (_captureCamera == "") return;
        foreach (var (name, value) in update.Fields ?? [])
            if (name.StartsWith("变量 · ", StringComparison.Ordinal)) _bindings[name] = value;
    }

    internal void Attach(Dictionary<string, string> fields)
    {
        if (_captureCamera != "" && _captureCamera == fields.GetValueOrDefault("cameraId") &&
            (_captureId.Length == 0 || _captureId == fields.GetValueOrDefault("frameId")))
            foreach (var entry in _bindings) fields[entry.Key] = entry.Value;
        _bindings.Clear();
        _captureCamera = _captureId = "";
    }

    internal void Record(FlowNode node, FlowRunEvent update, MonitorCamera[] cameras, Dictionary<string, Guid> frames)
    {
        if (HasTracking) return;
        string camera = update.StationFields?.GetValueOrDefault("cameraId") ?? "";
        if (camera == "") camera = update.Fields?.FirstOrDefault(x => x.Key == "cameraId").Value ?? "";
        if (camera == "") camera = node.CameraId;
        if (update.Artifact is { Kind: FlowRunArtifactKind.Csv or FlowRunArtifactKind.Excel } csv)
        {
            _csv = csv.Path;
            foreach (var (key, value) in csv.Fields ?? []) _trace[key] = value;
        }
        if (update.Artifact is { Kind: FlowRunArtifactKind.Image } file &&
            Views.TryGetValue(camera == "" ? _current : camera, out var saved)) saved["imagePath"] = file.Path;
        if (OperatorOptions.IsVisual(node.Kind))
        {
            var cam = Array.Find(cameras, c => c.Id == camera);
            if (cam == null) return;
            _current = camera;
            var at = DateTimeOffset.Now;
            if (Views.Count == 0) Started = at.AddMilliseconds(-Math.Max(0, update.ElapsedMs ?? 0));
            if (!Views.TryGetValue(camera, out var view))
                Views[camera] = view = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["cameraId"] = camera, ["cameraName"] = cam.Name, ["station"] = cam.Station
                };
            view["eventTime"] = at.ToString("O");
            if (update.StationFields != null)
                foreach (var field in update.StationFields) Copy(field);
            else
                foreach (var field in update.Fields ?? []) Copy(field);
            if (frames.TryGetValue(camera, out var frame) && frame != Guid.Empty)
                view["frameId"] = frame.ToString("N");
            CopyBindings(view);
            if (update.AffectsResult && update.Judgement is FlowJudgement.Ok or FlowJudgement.Ng or FlowJudgement.Undetected)
            {
                var label = ProjectWorkflowRunner.JudgementLabel(update.Judgement.Value);
                SetVerdict(view, label, update.ReplacesResult, node.Name, update.Message);
            }
            void Copy(KeyValuePair<string,string> field)
            {
                if (field.Key is "cameraId" or "station" or "stationResult" or "cameraName") return;
                if (field.Key == "code" && !PrecisionInspection.Handles(node.Kind))
                {
                    if (field.Value.Length > 0) view["decodedText"] = field.Value;
                    return;
                }
                view[field.Key] = field.Value;
            }
            return;
        }

        if (Views.TryGetValue(_current, out var active)) CopyBindings(active);
        void CopyBindings(Dictionary<string, string> target)
        {
            foreach (var (name, value) in update.Fields ?? [])
                if (name.StartsWith("变量 · ", StringComparison.Ordinal)) target[name] = value;
        }
        if (node.Kind == FlowNodeKind.LimitCheck && Views.TryGetValue(_current, out var current))
        {
            string Field(string key) => update.Fields?.FirstOrDefault(x => x.Key == key).Value ?? "";
            string label = Field("checkResult");
            if (label is not ("OK" or "NG")) return;
            string explanation = $"{node.Name}   {Field("value")}   范围 {Field("minimum")} ～ {Field("maximum")}   {label}";
            current["limit." + node.Name] = explanation;
            if (label == "NG") _reason = node.Name;
            SetVerdict(current, label, false, node.Name, explanation);
        }
        if (node.Kind == FlowNodeKind.ResultCombine && update.Judgement != null)
        {
            _decision = update.Message;
            if (_reason == "" && update.Judgement == FlowJudgement.Ng) _reason = node.Name;
        }
    }

    private static void SetVerdict(Dictionary<string, string> view, string label, bool replace, string reason, string detail)
    {
        if (!replace && (view.GetValueOrDefault("stationResult"), label) is ("NG", _) or ("未检", "OK")) return;
        view["stationResult"] = label;
        view["detail"] = detail;
        if (label == "NG" && view.GetValueOrDefault("code") is null or "" or "OK" or "INVALID")
            view["code"] = string.IsNullOrEmpty(view.GetValueOrDefault("toolFaults")) ? reason : "CAMERA_Ng";
    }

    internal string Prepare(string batch, ref string label)
    {
        string id = "";
        foreach (var key in new[] { "运行编号", "runId", "工件号", "partId" })
            if (_trace.TryGetValue(key, out var value) && PartTracking.Identifier(value)) { id = value; break; }
        if (id == "") id = "P" + DateTime.Now.ToString("yyyyMMddHHmmssfff") + Guid.NewGuid().ToString("N")[..5];
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var view in Views.Values)
        {
            view["partId"] = id;
            view["batchId"] = batch;
            if (!names.Add(view["station"])) view["station"] = view["station"] + "_" + view["cameraId"];
            view.TryAdd("stationResult", "未检");
            if (Views.Count == 1 && label is "OK" or "NG" or "未检")
            {
                var detail = _decision != "" ? _decision : view.GetValueOrDefault("detail", "");
                if (view["stationResult"] != label && _decision == "") detail = "流程最终判定   " + label;
                SetVerdict(view, label, true, _reason.Length > 0 ? _reason : "流程判定", detail);
            }
            if (view["stationResult"] != "NG" && view.GetValueOrDefault("code") != "OK") view.Remove("code");
            if (_csv.Length > 0)
            {
                view["traceFile"] = _csv;
                foreach (var (key, value) in _trace) view["trace." + key] = value;
            }
        }
        if (label is not ("OK" or "NG" or "未检"))
        {
            var statuses = Views.Values.Select(v => v["stationResult"]).ToArray();
            label = statuses.Contains("NG") ? "NG" : statuses.Contains("未检") ? "未检" : "OK";
        }
        return id;
    }
}
