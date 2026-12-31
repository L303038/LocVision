using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

/// <summary>One ledger per start of the active flows. A fresh context cannot inherit a previous shot.</summary>
internal static class PartTracking
{
    private const string Category = "工件追踪";
    private static readonly JsonSerializerOptions Wire = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All)
    };
    private static readonly string[] Measures = ["lengthMm","angleA","angleB","innerMm","outerMm","grindDeg","widthMinMm",
        "widthMedianMm","widthMaxMm","count","coverage","visible","calibratedLimits","boxes","edgeContrast",
        "faceCount","chamferCount","notches","darkSpots","particles","fibres","interruptions","indentations",
        "lengthNg","angleNg","innerNg","outerNg","toolFaults","angle","axisAngle","parallelError","eccentricityPx","gapDeg",
        "parallelNg","widthNg","grindNg","saturationNg","radiusPx","innerRadiusPx","outerRadiusPx","widthMinPx",
        "widthMedianPx","widthMaxPx","area","meanArea","totalArea","maxArea","radialPoints","saturatedPixels",
        "lengthPx","innerPx","outerPx","minChordPx","maxChordPx","saturation","frameMarginPx","endSpanDeg","rawCount"];
    internal static Dictionary<string, string> Values(Dictionary<string, string> values) =>
        Measures.Where(k => !string.IsNullOrWhiteSpace(values.GetValueOrDefault(k))).ToDictionary(k => k, k => values[k]);
    private const string DefaultStations = "S1,S2,S3,S4,S5,S6";
    private static readonly FlowToolParameter Required = new("stations", "必检工位", DefaultStations, "按逗号分隔，最多 32 站。核对每站绑定的相机，禁止同一帧重复计数。");
    private static readonly FlowToolParameter Lifetime = new("maxAgeMs", "有效在途时间（ms）", "60000", "从建档到分选的最长时间。接收指令本身不设超时。");
    internal static readonly FlowToolDefinition[] Definitions =
    [
        new(FlowNodeKind.PartBegin,"工件建档","为本轮建立唯一工件记录，后续被动流程共用。",Category,"ID",
            [new("batch","批次","离线"),new("part","工件号","","留空自动生成，不重复使用历史编号。"),Required,Lifetime],
            "partId、batchId、stationCount、summary"),
        new(FlowNodeKind.PartCapture,"采图确认","核对本次实时相机、工位和软件采图号，确认到帧后才回复 CaptureAck。",Category,"帧",
            [new("station","工位代号","S1")],"station、partId、batchId、trigger、frameId、reply、summary"),
        new(FlowNodeKind.PartRecord,"工位结果登记","登记本次测量、相机和帧号。没有采图、相机错配、重复登记时不放行。",Category,"✓",
            [new("station","工位代号","S1"),new("saved","存图路径","","可引用保存图像的输出变量。"),
             new("requireImage","NG 与未检有图时存档","可选",Options:["可选","必须"])],
            "station、partId、batchId、frameId、source、stationResult、code、detail、evidence、imagePath、reply"),
        new(FlowNodeKind.PartReadiness,"工位齐套检查","查询当前工件还有哪些站缺失、未检或等待结果。只读查询，不结束工件。",Category,"✓",
            [Required],"partId、batchId、seen、missing、invalid、pending、ready、summary"),
        new(FlowNodeKind.PartComplete,"工件结果汇总","核对所有必检站后结束本件。缺站或无效仍返回未检。分选码可由下游节点单独映射。",Category,"Σ",
            [Required],"partId、batchId、slot、seen、missing、invalid、ngStations、codes、snapshot、reply、summary"),
        new(FlowNodeKind.PartMessage,"工件事件解析","联调协议。按批次、件号、站号和序号关联多个在途工件。仅接受实时采集。",Category,"⇄",
            [new("message","收到的指令","{rx.text}","OPEN|批次|件号、SHOT|批次|件号|S1|序号、RETRY、BIND|批次|件号|格号、FINAL|批次|件号|格号、DROP|批次|件号、EMPTY|批次|格号。"),Required,Lifetime,
             new("queueMs","指令最大排队时间（ms）","2000","从收到完整指令起算，超过后拒绝旧指令。等待新消息时不计时。"),
             new("resultMs","触发至结果上限（ms）","5000","从收到 SHOT 或 RETRY 到登记工位结果，超限记未检。")],
            "action、batchId、partId、station、slot、trigger、reply、summary。异常指令走未检。")
    ];
    internal static bool Handles(FlowNodeKind k) => k is FlowNodeKind.PartBegin or FlowNodeKind.PartRecord or FlowNodeKind.PartComplete
        or FlowNodeKind.PartReadiness or FlowNodeKind.PartMessage or FlowNodeKind.PartCapture;
    internal static IEnumerable<string> Fields(FlowNodeKind k)
    {
        string[] common = ["eventTime", "batchId", "partId", "action", "station", "trigger", "slot", "reply", "seen", "stationCount", "summary"];
        return k switch
        {
            FlowNodeKind.PartReadiness => ["batchId","partId","seen","stationCount","missing","invalid","pending","ready","summary"],
            FlowNodeKind.PartComplete => [.. common, "missing", "invalid", "ngStations", "codes", "snapshot", "durationMs"],
            FlowNodeKind.PartCapture => [.. common, "frameId", "deviceFrame"],
            FlowNodeKind.PartRecord => [.. common, "frameId", "deviceFrame", "stationResult", "code", "detail", "evidence", "imagePath", .. Measures],
            _ => common
        };
    }

    internal sealed record Observation(string Camera, Guid Frame, bool Live, FlowJudgement Status,
        string Source, string Code, string Detail, string Measures, string DeviceFrame = "", Dictionary<string, string>? Metrics = null);
    internal sealed record Entry(Observation Data, string Image, string Sequence);
    internal sealed class Part(string batch, string id, string[] required, bool live, int lifetime, Guid? peer)
    {
        internal readonly string Batch = batch, Id = id;
        internal readonly string[] Required = required;
        internal readonly bool Live = live;
        internal readonly Guid? Peer = peer;
        internal readonly long Created = Stopwatch.GetTimestamp();
        internal readonly Dictionary<string, Entry> Entries = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, long> Started = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, long> Attempts = new(StringComparer.Ordinal);
        internal readonly HashSet<string> Pending = new(StringComparer.Ordinal);
        internal int ResultMs;
        internal string Slot = "", Fault = "";
        internal bool Expired => Stopwatch.GetElapsedTime(Created).TotalMilliseconds > lifetime;
    }
    internal sealed class Ledger
    {
        internal readonly Dictionary<(string, string), Part> Open = [];
        internal readonly HashSet<(string, string)> Recent = [];
        internal readonly Queue<(string, string)> Closed = new();
        private readonly HashSet<Guid> usedFrames = [];
        private readonly Queue<Guid> frameOrder = new();
        internal bool Reserve(Guid frame)
        {
            if (frame == Guid.Empty || !usedFrames.Add(frame)) return false;
            frameOrder.Enqueue(frame);
            if (frameOrder.Count > 65536) usedFrames.Remove(frameOrder.Dequeue());
            return true;
        }
        internal void Retire(Part part)
        {
            var key = (part.Batch, part.Id);
            Open.Remove(key);
            Recent.Add(key); Closed.Enqueue(key);
            if (Closed.Count > 8192) Recent.Remove(Closed.Dequeue());
        }
    }
    internal sealed class Session
    {
        internal Ledger Book = new();
        internal Part? Current;
        internal string Requested = "", Sequence = "", Action = "";
        internal Observation? Evidence, Capture;
        internal Guid Confirmed;
        internal void NewCapture() { Evidence = null; Capture = null; Confirmed = Guid.Empty; }
        internal void Observe(Observation next)
        {
            if (Evidence is not { } previous) { Evidence = next; return; }
            // A later OK from another inspection must never overwrite this frame's NG or invalid result.
            if (previous.Frame != next.Frame || previous.Camera != next.Camera || previous.Live != next.Live)
            {
                Evidence = previous with { Status = FlowJudgement.Undetected, Code = "FRAME_CONFLICT", Detail = "检测节点使用了不同的采集帧。" };
                return;
            }
            static string Shorten(string value, int max) => value.Length <= max ? value :
                value[..(char.IsHighSurrogate(value[max - 1]) ? max - 1 : max)] + "…";
            var status = previous.Status == FlowJudgement.Undetected || next.Status == FlowJudgement.Undetected
                ? FlowJudgement.Undetected : previous.Status == FlowJudgement.Ng || next.Status == FlowJudgement.Ng
                    ? FlowJudgement.Ng : FlowJudgement.Ok;
            var code = next.Status == FlowJudgement.Ok ? previous.Code : previous.Status == FlowJudgement.Ok
                ? next.Code : previous.Code + "+" + next.Code;
            var numeric = previous.Metrics;
            if (next.Metrics != null)
            {
                numeric = new(previous.Metrics ?? []);
                foreach (var pair in next.Metrics) numeric.TryAdd(pair.Key, pair.Value);
            }
            Evidence = previous with
            {
                Status = status,
                Code = Shorten(code, 160),
                Metrics = numeric,
                Detail = Shorten(previous.Detail + " · " + next.Detail, 400),
                Measures = Shorten(previous.Measures + " | " + next.Measures, 1200)
            };
        }
        internal bool LiveDispatch;
        internal void Reset(bool live)
        {
            Current = null; Requested = Sequence = Action = ""; NewCapture(); LiveDispatch = live;
        }
    }
    internal static bool Identifier(string s) => s.Length is >= 1 and <= 64 && s.All(c => char.IsLetterOrDigit(c) || c is '-' or '_');
    internal static string[] RequiredList(string text)
    {
        var items = text.Split([',', '，'], StringSplitOptions.TrimEntries).Select(v => v.ToUpperInvariant()).ToArray();
        if (items.Length is < 1 or > 32 || items.Any(v => !Identifier(v)) || items.Distinct().Count() != items.Length)
            throw new ArgumentException("工位代号必须唯一，支持字母、数字、下划线或连字符，最多 32 站。");
        return items;
    }
    internal static FlowStepResult Execute(FlowNode node, FlowRunContext ctx)
    {
        var s = ctx.Parts;
        lock (s.Book) return ExecuteLocked(node, ctx, s);
    }
    private static FlowStepResult ExecuteLocked(FlowNode node, FlowRunContext ctx, Session s)
    {
        var book = s.Book;
        string Read(string key) => ProjectFlowToolCatalog.Read(node, ctx, key).Trim();
        var d = ctx.Values;
        // Expand dynamic fields before clearing upstream values.
        string path = node.Kind == FlowNodeKind.PartRecord ? Read("saved") : "";
        bool stationStep = node.Kind is FlowNodeKind.PartRecord or FlowNodeKind.PartCapture;
        string station = stationStep ? Read("station").ToUpperInvariant() : "";
        bool requireSaved = node.Kind == FlowNodeKind.PartRecord && Read("requireImage") == "必须";
        string cmd = node.Kind == FlowNodeKind.PartMessage ? Read("message") : "";
        string part = node.Kind == FlowNodeKind.PartBegin ? Read("part") : s.Current?.Id ?? "";
        string batch = node.Kind == FlowNodeKind.PartBegin ? Read("batch") : s.Current?.Batch ?? "";
        string[] required = stationStep ? [] : RequiredList(Read("stations"));
        int lifetime = 0, queueMs = 0, resultMs = 0;
        if (node.Kind == FlowNodeKind.PartMessage)
        {
            if (!int.TryParse(Read("queueMs"), NumberStyles.None, CultureInfo.InvariantCulture, out queueMs) || queueMs is < 1 or > 600000 ||
                !int.TryParse(Read("resultMs"), NumberStyles.None, CultureInfo.InvariantCulture, out resultMs) || resultMs is < 1 or > 600000)
                throw new ArgumentException("排队与触发结果上限应为 1～600000 毫秒。");
        }
        if (node.Kind is FlowNodeKind.PartBegin or FlowNodeKind.PartMessage)
        {
            if (!int.TryParse(Read("maxAgeMs"), NumberStyles.None, CultureInfo.InvariantCulture, out lifetime) || lifetime is < 1 or > 86400000)
                throw new ArgumentException("有效在途时间应为 1～86400000 毫秒。");
        }
        d.Clear();
        foreach (string key in Fields(node.Kind)) d[key] = "";
        if (node.Kind == FlowNodeKind.PartReadiness)
        {
            var item = s.Current;
            bool active = item != null && book.Open.GetValueOrDefault((batch, part)) == item;
            string[] absent = active ? required.Except(item!.Entries.Keys).ToArray() : required;
            string[] unknown = active ? required.Where(k => item!.Entries.GetValueOrDefault(k)?.Data.Status == FlowJudgement.Undetected).ToArray() : [];
            var fault = !active ? "工件尚未建档或已结束" : !item!.Required.SequenceEqual(required) ? "必检工位不一致"
                : item.Expired ? "工件已过期" : item.Fault;
            bool ready = fault == "" && absent.Length == 0 && unknown.Length == 0 && item!.Pending.Count == 0;
            d["batchId"] = batch; d["partId"] = part;
            d["seen"] = (active ? item!.Entries.Count : 0).ToString(CultureInfo.InvariantCulture);
            d["stationCount"] = required.Length.ToString(CultureInfo.InvariantCulture);
            d["missing"] = string.Join(",", absent);
            d["invalid"] = string.Join(",", unknown);
            d["pending"] = active ? string.Join(",", item!.Pending) : "";
            d["ready"] = ready ? "true" : "false";
            d["summary"] = fault != "" ? fault : ready ? "所有必检站均有有效结果" :
                $"缺站 {absent.Length}，未检 {unknown.Length}，等待 {item!.Pending.Count}";
            return new(Branch: ready ? FlowPort.Ok : FlowPort.Undetected, AffectsResult: false, Detail: d["summary"]);
        }
        FlowStepResult Reply(FlowJudgement judgement, string detail, bool affects = true)
        {
            var active = s.Current;
            d["eventTime"] = DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture);
            d["batchId"] = batch; d["partId"] = part; d["slot"] = active?.Slot ?? "";
            d["action"] = s.Action; d["station"] = station; d["trigger"] = s.Sequence;
            d["seen"] = (active?.Entries.Count ?? 0).ToString(CultureInfo.InvariantCulture);
            d["stationCount"] = (active?.Required.Length ?? required.Length).ToString(CultureInfo.InvariantCulture);
            d["summary"] = detail;
            d["reply"] = JsonSerializer.Serialize(new
            {
                mode = "CHECK",
                release = false,
                action = s.Action,
                batch,
                part,
                station,
                seq = s.Sequence,
                slot = d["slot"],
                status = ProjectWorkflowRunner.JudgementLabel(judgement),
                code = d.GetValueOrDefault("code", ""),
                missing = d.GetValueOrDefault("missing", ""),
                invalid = d.GetValueOrDefault("invalid", ""),
                ng = d.GetValueOrDefault("ngStations", ""),
                valid = judgement != FlowJudgement.Undetected,
                seen = d["seen"],
                frameId = d.GetValueOrDefault("frameId", ""),
                deviceFrame = d.GetValueOrDefault("deviceFrame", ""),
                measurements = d.GetValueOrDefault("evidence", ""),
                codes = d.GetValueOrDefault("codes", ""),
                metrics = node.Kind == FlowNodeKind.PartRecord ? Values(d) : null,
                detail
            }, Wire);
            ctx.Text = d["reply"];
            return new(judgement, AffectsResult: affects, Detail: detail, ReplacesResult: node.Kind == FlowNodeKind.PartComplete);
        }
        FlowStepResult Fail(string msg, bool fault = false)
        {
            if (fault && s.Current is { } p && p.Fault == "") p.Fault = msg;
            if (stationStep)
            {
                d["valid"] = "false"; d["stationResult"] = "未检"; d["code"] = "TRACE_INVALID"; d["detail"] = msg;
                d.TryAdd("cameraId", node.CameraId); d.TryAdd("source", "");
            }
            return Reply(FlowJudgement.Undetected, msg);
        }
        FlowStepResult Begin(bool live)
        {
            if (!Identifier(batch) || !Identifier(part)) return Fail("请输入有效批次与件号。");
            foreach (var expired in book.Open.Values.Where(x => x.Expired).ToArray()) book.Retire(expired);
            if (book.Open.TryGetValue((batch, part), out var previous))
            {
                if (previous.Peer == ctx.ReceivedPeerId) previous.Fault = "重复建档";
                return Fail("重复工件号，请隔离核对。");
            }
            if (book.Recent.Contains((batch, part))) return Fail("工件已结束，拒绝旧指令。");
            if (book.Open.Count >= 512) return Fail("在途件超出 512 件，请核对分选反馈。");
            s.Current = new(batch, part, required, live, lifetime, ctx.ReceivedPeerId) { ResultMs = resultMs };
            book.Open.Add((batch, part), s.Current);
            return Reply(FlowJudgement.Ok, $"建档 {batch}/{part} · 需要 {required.Length} 站", false);
        }
        if (node.Kind == FlowNodeKind.PartBegin)
        {
            s.Reset(false); s.Action = "OPEN";
            if (part.Length == 0) part = DateTime.Now.ToString("yyyyMMddHHmmssfff") + "_" + Guid.NewGuid().ToString("N")[..8];
            return Begin(false);
        }
        if (node.Kind == FlowNodeKind.PartMessage)
        {
            s.Reset(true); part = batch = "";
            if (ctx.ReceivedPeerId is null || ctx.ReceivedPeerId == Guid.Empty) return Fail("请在接收数据后解析联调指令。");
            var fields = cmd.Split('|', StringSplitOptions.TrimEntries);
            if (fields.Length is < 3 or > 5 || fields.Any(v => !Identifier(v))) return Fail("指令格式无效。");
            s.Action = fields[0].ToUpperInvariant(); batch = fields[1]; part = fields[2];
            if (ctx.ReceivedAt > 0 && Stopwatch.GetElapsedTime(ctx.ReceivedAt).TotalMilliseconds > queueMs)
            {
                if (book.Open.TryGetValue((batch, part), out var late) && late.Peer == ctx.ReceivedPeerId) late.Fault = "指令排队超限";
                return Fail("指令已经过期，拒绝执行。");
            }
            if (s.Action == "OPEN" && fields.Length == 3) return Begin(true);
            if (s.Action == "EMPTY" && fields.Length == 3)
            {
                var slot = part; part = "";
                var lost = book.Open.Values.FirstOrDefault(p => p.Live && p.Slot == slot);
                if (lost == null || lost.Peer != ctx.ReceivedPeerId || lost.Batch != batch)
                    return Reply(FlowJudgement.Undetected, $"格位 {slot} 为空或未与本批工件绑定。");
                part = lost.Id; s.Current = lost;
                lost.Fault = "到位传感器报空，工件缺失"; s.Action = "FINAL";
                return Reply(FlowJudgement.Ok, "空位工件转隔离核对。", false);
            }
            if (!book.Open.TryGetValue((batch, part), out var found) || !found.Live || found.Peer != ctx.ReceivedPeerId)
                return Fail("未建档、来源不符或工件已经结束。");
            s.Current = found;
            if (found.Expired) { book.Retire(found); return Fail("工件超过在途时间，拒绝迟到指令。"); }
            if (!found.Required.SequenceEqual(required)) return Fail("工位表在运行时发生变化。", true);
            switch (s.Action)
            {
                case "SHOT" or "RETRY" when fields.Length == 5:
                    station = fields[3].ToUpperInvariant(); s.Sequence = fields[4];
                    if (!long.TryParse(s.Sequence, NumberStyles.None, CultureInfo.InvariantCulture, out long seq) || seq < 1 ||
                       !found.Required.Contains(station)) return Fail("工位或触发号无效。", true);
                    if (found.Pending.Contains(station) || found.Attempts.GetValueOrDefault(station) >= seq)
                        return Fail("重复或迟到的触发。", true);
                    bool prior = found.Entries.TryGetValue(station, out var last);
                    if (s.Action == "RETRY" ? !prior || last!.Data.Status != FlowJudgement.Undetected : prior)
                        return Fail("重复采集或不允许重试。", true);
                    found.Attempts[station] = seq; found.Pending.Add(station); s.Requested = station;
                    found.Started[station] = ctx.ReceivedAt > 0 ? ctx.ReceivedAt : Stopwatch.GetTimestamp();
                    return Reply(FlowJudgement.Ok, $"已登记触发 {part} · {station} · {seq}", false);
                case "BIND" when fields.Length == 4:
                    if (found.Slot != "" || found.Pending.Count != 0) return Fail("重复绑定或采集未完成。", true);
                    var conflict = book.Open.Values.FirstOrDefault(p => p.Slot == fields[3] && p.Live);
                    if (conflict != null) { conflict.Fault = "格位冲突"; return Fail("格位已被占用。", true); }
                    found.Slot = fields[3];
                    return Reply(FlowJudgement.Ok, $"工件 {part} 已绑定格位 {found.Slot}", false);
                case "DROP" when fields.Length == 3:
                    found.Fault = "掉件或人工剔除"; s.Action = "FINAL";
                    return Reply(FlowJudgement.Ok, "已标记掉件，准备登记未检。", false);
                case "FINAL" when fields.Length == 4:
                    if (found.Slot != fields[3]) return Fail("未确认格位或格号错配。", true);
                    return Reply(FlowJudgement.Ok, "格位吻合，准备核对工位。", false);
                default: return Fail("未知指令或字段数无效。", true);
            }
        }
        if (node.Kind == FlowNodeKind.PartCapture)
        {
            s.Action = "CaptureAck";
            var frame = s.Capture;
            string expected = ProjectWorkflowBindings.Input(ctx, "cameraId", node.CameraId);
            d["cameraId"] = expected; d["source"] = frame?.Source ?? "";
            if (s.Current is not { Live: true } active || active.Expired || s.Requested != station ||
               !active.Pending.Contains(station) || active.Fault != "" || frame == null || frame.Camera != expected)
                return Fail("未取得本次触发的相机帧。", true);
            if (Stopwatch.GetElapsedTime(active.Started[station]).TotalMilliseconds > active.ResultMs)
            {
                s.Evidence = frame with { Status = FlowJudgement.Undetected, Code = "LATE_CAPTURE", Detail = "采图超时" };
                return Fail("采图超过触发结果时限，拒绝确认。", true);
            }
            if (!frame.Live || frame.Frame == Guid.Empty || frame.Status != FlowJudgement.Ok)
                return Fail("采图未成功，请核对实时相机。");
            if (s.Confirmed != Guid.Empty || !book.Reserve(frame.Frame)) return Fail("禁止重复确认或使用旧帧。", true);
            s.Confirmed = frame.Frame;
            d["frameId"] = frame.Frame.ToString("N"); d["deviceFrame"] = frame.DeviceFrame; d["valid"] = "true";
            return Reply(FlowJudgement.Ok, $"{station} · 已采图 {part} / {s.Sequence}", false);
        }
        if (node.Kind == FlowNodeKind.PartRecord)
        {
            var capture = s.Capture;
            var obs = s.Evidence;
            var confirmed = s.Confirmed;
            s.NewCapture();
            s.Action = "Done";
            if (capture is { Frame: var empty } && empty == Guid.Empty && obs == null)
                obs = capture with { Status = FlowJudgement.Undetected, Code = "NO_FRAME" };
            string expected = ProjectWorkflowBindings.Input(ctx, "cameraId", node.CameraId);
            d["cameraId"] = expected; d["source"] = obs?.Source ?? ""; d["imagePath"] = path;
            if (!Identifier(station) || obs == null || capture == null || obs.Camera != expected || capture.Camera != expected ||
               obs.Frame != capture.Frame || obs.Live != capture.Live || obs.Frame == Guid.Empty && obs.Status != FlowJudgement.Undetected)
                return Fail("缺少当前帧或相机与工位不匹配。", true);
            obs = obs with { DeviceFrame = capture.DeviceFrame };
            d["deviceFrame"] = capture.DeviceFrame;
            if (requireSaved && obs.Status != FlowJudgement.Ok && obs.Frame != Guid.Empty &&
                (string.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path)))
                obs = obs with { Status = FlowJudgement.Undetected, Code = "ARCHIVE_FAILED_" + obs.Code, Detail = "存图失败 · " + obs.Detail };
            if (s.Current is { } p)
            {
                if (!book.Open.TryGetValue((batch, part), out var bound) || bound != p || p.Expired) return Fail("当前工件已过期。", true);
                if (!p.Required.Contains(station) || p.Entries.Any(x => x.Key != station && x.Value.Data.Camera == obs.Camera) ||
                    (!p.Live && obs.Frame != Guid.Empty && !book.Reserve(obs.Frame)))
                    return Fail("工位、相机或帧号重复。", true);
                if (p.Live)
                {
                    if (s.Requested != station || !p.Pending.Remove(station) || confirmed != obs.Frame ||
                        (obs.Frame != Guid.Empty && !obs.Live)) return Fail("触发工位、实时帧或采图确认不符。", true);
                    if (p.Fault != "") return Fail("工件已被隔离 · " + p.Fault);
                    double elapsed = Stopwatch.GetElapsedTime(p.Started[station]).TotalMilliseconds;
                    if (elapsed > p.ResultMs) obs = obs with { Status = FlowJudgement.Undetected, Code = "LATE_RESULT_" + obs.Code, Detail = "工位结果超时 · " + obs.Detail };
                    obs = obs with { Measures = obs.Measures + " | triggerMs=" + elapsed.ToString("F1", CultureInfo.InvariantCulture) };
                }
                else if (p.Entries.ContainsKey(station)) return Fail("重复登记同一工位。", true);
                p.Entries[station] = new(obs, path, s.Sequence);
            }
            else if (s.LiveDispatch) return Fail("实时工件未登记。");
            else { batch = "独立试跑"; part = obs.Frame.ToString("N"); }
            d["valid"] = obs.Status == FlowJudgement.Undetected ? "false" : "true"; d["frameId"] = obs.Frame == Guid.Empty ? "" : obs.Frame.ToString("N");
            d["stationResult"] = ProjectWorkflowRunner.JudgementLabel(obs.Status);
            d["code"] = obs.Code; d["detail"] = obs.Detail; d["evidence"] = obs.Measures;
            if (obs.Metrics != null) foreach (var pair in obs.Metrics) d[pair.Key] = pair.Value;
            return Reply(obs.Status, $"{station} · {d["stationResult"]} · {obs.Detail}");
        }
        if (s.Current is not { } current || !book.Open.TryGetValue((batch, part), out var original) || current != original)
            return Fail("未建档或本件已完成。");
        if (current.Live && (s.Action != "FINAL" || current.Slot.Length == 0 && current.Fault == "")) return Fail("未确认格位，不可汇总。", true);
        s.Action = "FINAL";
        if (!required.SequenceEqual(current.Required)) current.Fault = "必检工位不一致";
        if (current.Expired) current.Fault = "已超过在途时间";
        string missing = string.Join(",", current.Required.Except(current.Entries.Keys));
        string Select(FlowJudgement j) => string.Join(",", current.Required.Where(x => current.Entries.GetValueOrDefault(x)?.Data.Status == j));
        string invalid = Select(FlowJudgement.Undetected), ng = Select(FlowJudgement.Ng);
        d["missing"] = missing; d["invalid"] = invalid; d["ngStations"] = ng;
        d["codes"] = string.Join(",", current.Entries.Where(x => x.Value.Data.Status != FlowJudgement.Ok).Select(x => x.Key + "=" + x.Value.Data.Code));
        d["snapshot"] = JsonSerializer.Serialize(current.Entries, Wire);
        d["durationMs"] = Stopwatch.GetElapsedTime(current.Created).TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture);
        bool incomplete = current.Fault != "" || missing != "" || invalid != "" || current.Pending.Count > 0;
        var verdict = incomplete ? FlowJudgement.Undetected : ng.Length > 0 ? FlowJudgement.Ng : FlowJudgement.Ok;
        var parts = new List<string> { $"{part} · {current.Entries.Count}/{current.Required.Length} 站" };
        if (current.Fault != "") parts.Add(current.Fault);
        if (missing != "") parts.Add("缺站 " + missing);
        if (invalid != "") parts.Add("未检 " + invalid);
        if (ng != "") parts.Add("NG " + ng);
        if (current.Pending.Count > 0) parts.Add("仍有在途触发");
        book.Retire(current);
        var answer = Reply(verdict, string.Join(" · ", parts));
        s.Current = null; s.NewCapture();
        return answer;
    }
}
