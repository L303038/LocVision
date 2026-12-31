using System.Globalization;
using System.IO;
using System.Text.Json;

namespace ZhongHao.Vision.Services;

internal sealed class DashboardCounts
{
    public long Good, Bad, NoTest, Pending;
    public long Checked => Good + Bad;
    public long Total => Checked + NoTest + Pending;
    public double? Ratio(long n) => Checked == 0 ? null : (double)n / Checked;
    public Dictionary<string, long> ByPart = new(), Hits = new();
    public string Camera = "", Station = "";
    internal void Add(string verdict, int sign)
    {
        switch (verdict)
        {
            case "OK": Good += sign; break;
            case "NG": Bad += sign; break;
            case "": Pending += sign; break;
            default: NoTest += sign; break;
        }
    }
}

internal sealed class DashboardTotals
{
    public DashboardCounts All = new();
    public Dictionary<string, DashboardCounts> Cameras = new();
    internal void Add(DashboardSession.Part part, int sign)
    {
        All.Add(part.Verdict, sign);
        foreach (var group in part.Stations.Values.GroupBy(x => x.CameraKey))
        {
            if (!Cameras.TryGetValue(group.Key, out var c)) Cameras[group.Key] = c = new();
            var row = group.MaxBy(x => x.Order)!;
            c.Camera = row.Get("cameraName");
            c.Station = row.Name;
            var status = group.Any(x => x.Result is not ("OK" or "NG")) ? "未检"
                : group.Any(x => x.Result == "NG") ? "NG" : "OK";
            c.Add(status, sign);
            foreach (var def in group.SelectMany(st => st.Faults).GroupBy(x => x.Key))
            {
                Adjust(c.ByPart, def.Key, sign);
                Adjust(c.Hits, def.Key, sign * def.Sum(x => (long)x.Value));
            }
            if (c.Total == 0) Cameras.Remove(group.Key);
        }

        static void Adjust(Dictionary<string, long> counters, string key, long delta)
        {
            counters[key] = counters.GetValueOrDefault(key) + delta;
            if (counters[key] == 0) counters.Remove(key);
        }
    }
}

internal sealed class DashboardSession : IDisposable
{
    internal sealed record Station(string Name, Dictionary<string, string> Fields, long Order)
    {
        internal string Get(string k) => Fields.GetValueOrDefault(k, "");
        internal string CameraKey => Get("cameraId") is { Length: > 0 } id ? id : "#" + Name;
        internal string Result => Get("stationResult");
        public Dictionary<string, int> Faults { get; set; } = new();
        internal static Station Create(string name, Dictionary<string, string> fields, long order)
        {
            var row = new Station(name, new(fields, StringComparer.OrdinalIgnoreCase), order);
            if (row.Result != "NG") return row;
            void Count(string key, string title)
            {
                if (int.TryParse(row.Get(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n > 0)
                    row.Faults[title] = n;
            }
            foreach (var pair in DashboardFaults.Map) Count(pair.Key, pair.Value);
            if (row.Get("toolFaults") is { Length: > 0 } tools)
            {
                try
                {
                    foreach (var d in JsonSerializer.Deserialize<Dictionary<string, int>>(tools) ?? [])
                        if (d.Value > 0) row.Faults[d.Key] = d.Value;
                }
                catch (JsonException) { /* retain the original code and text */ }
            }
            foreach (var code in row.Get("code").Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (code == "OK" || code is "FACE_CANDIDATE" or "BORE_CANDIDATE" or "DIAMETER" or "CAMERA_Ng" && row.Faults.Count != 0) continue;
                row.Faults.TryAdd(DashboardFaults.Translate(code), 1);
            }
            if (row.Faults.Count == 0) row.Faults["其他不良"] = 1;
            return row;
        }
    }
    internal sealed class Part
    {
        public string Batch = "", Id = "", Verdict = "", Time = "", Summary = "", Slot = "", StartTime = "";
        public long Order;
        // Fixed plan at the time of acquisition. Older rows and concurrent PLC jobs have no sequential plan.
        public string[] SequentialStations = [];
        public Dictionary<string, string> Final = new();
        public Dictionary<string, Station> Stations = new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly Dictionary<(string Batch, string Id), Part> _parts = new();
    private readonly FileStream? _lease;
    private long _order = DateTime.UtcNow.Ticks;
    internal ProductionStore? Storage { get; }
    internal IReadOnlyCollection<Part> Parts => _parts.Values;
    internal string LastBatch { get; private set; } = "";
    internal DashboardSession() { }
    internal DashboardSession(string folder)
    {
        Directory.CreateDirectory(folder);
        _lease = new FileStream(Path.Combine(folder, "recording.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        try
        {
            Storage = new(Path.Combine(folder, "history.db"));
            LastBatch = Storage.Batches().FirstOrDefault() ?? "";
            Interrupt("上次程序退出时工件未完成");
        }
        catch { Dispose(); throw; }
    }

    internal void Clear() { _parts.Clear(); _order = DateTime.UtcNow.Ticks; }
    internal void ClearBatch(string batch)
    {
        Storage?.Remove(batch);
        foreach (var k in _parts.Keys.Where(k => k.Batch == batch).ToArray()) _parts.Remove(k);
    }

    internal int Interrupt(string message)
    {
        if (Storage == null) return 0;
        var incomplete = Storage.InFlight();
        foreach (var p in incomplete)
        {
            var final = new Dictionary<string, string>
            {
                ["batchId"] = p.Batch, ["partId"] = p.Id, ["summary"] = message,
                ["snapshot"] = "{}", ["codes"] = "INCOMPLETE"
            };
            if (p.SequentialStations.Length > 0)
            {
                var missing = p.SequentialStations.Except(p.Stations.Keys, StringComparer.OrdinalIgnoreCase).ToArray();
                final["missing"] = string.Join(",", missing);
                final["summary"] += $" · 已记录 {p.Stations.Count}/{p.SequentialStations.Length} 站" +
                    (missing.Length > 0 ? " · 未收到结果 " + string.Join("、", missing) : "");
            }
            foreach (var (key, status) in new[] { ("invalid", "未检"), ("ngStations", "NG") })
                final[key] = string.Join(",", p.Stations.Values.Where(s => s.Result == status).Select(s => s.Name));
            // Interrupted inspections never generate camera counts or artificial station rows.
            Apply("PartComplete", "Undetected", final);
        }
        return incomplete.Length;
    }

    internal Part? Apply(string kind, string? judgement, Dictionary<string, string> fields,
        IReadOnlyDictionary<string, MonitorCamera>? stationCameras = null, OperatorTrial? trial = null,
        string[]? sequentialStations = null)
    {
        string Read(string key) => fields.GetValueOrDefault(key, "");
        string batch = Read("batchId"), id = Read("partId"), station = Read("station").ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(batch) || string.IsNullOrWhiteSpace(id)) return null;
        if (kind is not ("PartBegin" or "PartRecord" or "PartComplete" or "PartMessage")) return null;
        if (kind == "PartBegin" && judgement != "Ok") return null;
        if (kind == "PartComplete" && string.IsNullOrEmpty(Read("snapshot"))) return null;
        if (kind == "PartRecord" && (station == "" || string.IsNullOrEmpty(Read("stationResult")))) return null;
        if (kind == "PartMessage" && (judgement != "Ok" || Read("action") is not ("OPEN" or "SHOT" or "RETRY" or "BIND"))) return null;
        var key = (batch, id);
        Part? applied = null;
        void Update()
        {
            var previous = Storage == null ? _parts.GetValueOrDefault(key) : Storage.Get(batch, id);
            var counts = Storage?.Summary(batch);
            if (previous != null) counts?.Add(previous, -1);
            var at = Read("eventTime") is { Length: > 0 } time ? time : DateTimeOffset.Now.ToString("O");
            var part = previous ?? new Part { Batch = batch, Id = id, StartTime = at };
            if (trial != null || kind == "PartBegin" || (kind == "PartMessage" && Read("action") == "OPEN"))
            {
                // A new acquisition under a reused identifier must not inherit old station readings.
                part.SequentialStations = kind == "PartBegin" && sequentialStations != null ? [..sequentialStations] : [];
                part.Stations.Clear(); part.StartTime = at; part.Verdict = part.Slot = "";
                part.Final.Clear();
            }
            _order = Math.Max(_order + 1, DateTime.UtcNow.Ticks);
            part.Order = _order;
            part.Time = at;
            part.Summary = Read("summary");
            if (trial != null)
            {
                // A completed independent pass is one atomic write. Concurrent exports
                // cannot observe half of a multi-camera pass or empty station rows.
                part.StartTime = trial.Started.ToString("O");
                foreach (var view in trial.Views.Values)
                {
                    string name = view["station"].ToUpperInvariant();
                    part.Stations[name] = Station.Create(name, view, part.Order);
                }
            }
            if (Read("slot") != "")
            {
                part.Slot = Read("slot");
                foreach (var seen in part.Stations.Values) seen.Fields["slot"] = part.Slot;
            }
            if (kind == "PartRecord")
            {
                var row = Station.Create(station, fields, part.Order);
                part.Stations[station] = row;
                if (batch == "独立试跑" && previous == null) part.Verdict = row.Result;
            }
            if (kind == "PartComplete")
            {
                part.Verdict = judgement switch { "Ok" => "OK", "Ng" => "NG", _ => "未检" };
                part.Final = new(fields);
                // Only a definitive missing-station list from the tracking engine can
                // generate a no-test row. Leave the original engine snapshot untouched.
                if (stationCameras != null)
                {
                    foreach (string missing in Read("missing").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (part.Stations.ContainsKey(missing) || !stationCameras.TryGetValue(missing, out var cam)) continue;
                        part.Stations[missing] = Station.Create(missing, new()
                        {
                            ["batchId"] = batch, ["partId"] = id, ["eventTime"] = at,
                            ["station"] = missing, ["cameraId"] = cam.Id, ["cameraName"] = cam.Name, ["slot"] = part.Slot,
                            ["stationResult"] = "未检", ["code"] = "MISSING", ["valid"] = "false",
                            ["detail"] = "流程汇总缺站，本件未收到该工位的检测结果。"
                        }, part.Order);
                    }
                }
            }
            if (kind == "PartMessage" && Read("action") is "SHOT" or "RETRY")
            {
                part.Stations.Remove(station);
                part.Verdict = "";
                part.Final.Clear();
            }
            if (Storage == null) _parts[key] = part;
            else { counts!.Add(part, 1); Storage.Set(part, counts); }
            applied = part;
        }
        if (Storage == null) Update(); else Storage.Atomic(Update);
        LastBatch = batch;
        return applied;
    }

    public void Dispose() { Storage?.Dispose(); _lease?.Dispose(); }
}

internal static class DashboardFaults
{
    internal static readonly Dictionary<string, string> Map = new()
    {
        ["parallelNg"] = "平行度超差", ["widthNg"] = "倒角超差", ["grindNg"] = "覆盖角超差", ["saturationNg"] = "过曝",
        ["lengthNg"] = "高度超差", ["innerNg"] = "内径超差", ["outerNg"] = "外径超差", ["angleNg"] = "角度超差",
        ["faceCount"] = "磨面亮纹", ["chamferCount"] = "倒角亮纹", ["notches"] = "端面缺口", ["darkSpots"] = "暗斑",
        ["particles"] = "内壁亮点", ["fibres"] = "丝状物", ["interruptions"] = "亮带中断", ["indentations"] = "内壁偏移"
    };
    internal static string Translate(string code) => code switch
    {
        "PARALLEL" => "平行度超差", "GRIND_ANGLE" => "覆盖角超差", "SATURATION" => "过曝",
        "LENGTH" => "高度超差", "ANGLE" => "角度超差", "DIAMETER" => "直径超差", "BEVEL_LIMIT" => "倒角超差",
        "FACE_CANDIDATE" => "端面异常", "BORE_CANDIDATE" => "内壁异常", "CAMERA_Ng" => "工具不良", _ => code
    };
}
