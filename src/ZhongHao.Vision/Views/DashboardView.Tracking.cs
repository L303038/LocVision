using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Views;

public partial class DashboardView
{
    private sealed record Shot(Guid Frame, string Node, string Caption, ImageSource Image);
    private sealed record Reading(string Part, DashboardSession.Station Station);
    internal Func<string, Guid, ImageSource?>? ReadFullFrame { get; set; }
    internal Func<string, Guid, ImageSource?>? ReadPreview { get; set; }
    internal string? ShownNode(string camera) => _shots.GetValueOrDefault(camera)?.Node;

    private void SelectSource(MonitorBinding row)
    {
        string camera = row.CameraId;
        _shots.Remove(camera);
        if (!_last.TryGetValue(camera, out var seen) || !Guid.TryParse(seen.Station.Get("frameId"), out var frame)) return;
        var sources = _cameras.FirstOrDefault(c => c.Id == camera)?.Sources;
        if (sources == null) return;
        foreach (var source in sources.Reverse().Where(s => s.Id != "" && (row.NodeId == "" || s.Id == row.NodeId)))
        {
            if (ReadPreview?.Invoke(source.Id, frame) is not { } image) continue;
            _shots[camera] = new(frame, source.Id, source.Name, image);
            return;
        }
    }
    private readonly Dictionary<string, OperatorTrial> _plain = new();
    // Live readings belong only to the current run session. Browsing disk history
    // must neither populate an idle screen nor hide live updates on return.
    private DashboardSession.Part? _livePiece, _archivePiece;
    private readonly Dictionary<string, Reading> _last = new();
    private readonly Dictionary<string, Reading> _archived = new();
    private readonly Dictionary<string, Shot> _shots = new();
    private readonly Dictionary<string, (string Path, ImageSource? Image)> _files = new();
    private readonly Dictionary<string, Guid> _processing = new();
    private readonly System.Collections.ObjectModel.ObservableCollection<Tile> _tiles = new();
    internal int ImageCount => _tiles.Count(t => t.Picture != null && t.Station != null && !t.Archive);
    private bool _narrowTiles;
    internal sealed record Tile(string Camera, string Number, string Title, string Status, string Symbol,
        Brush Outline, Brush Ink, Brush Tint, Brush Surface, ImageSource? Picture, string Placeholder, string Alert,
        Brush AlertFill, string PartLabel, string Tip, DashboardSession.Station? Station, bool Archive, string Metric, bool Narrow)
    {
        public override string ToString() => $"{Number}  {Title}  {Status}  {Metric}  {Alert}";
        public Visibility ShowMetric => Visible(!Narrow && Metric.Length > 0);
        public Visibility SecondLine => Visible(Narrow && Metric.Length > 0);
        public bool HasInfo => Picture != null || Station != null;
        public Visibility ShowInfo => Visible(HasInfo);
        public Visibility ShowLabel => Visible(HasInfo || Status is "已中断" or "待执行");
        public Cursor TileCursor => HasInfo ? Cursors.Hand : Cursors.Arrow;
        public Visibility Empty => Visible(Picture == null);
        public Visibility AlertVisible => Visible(Alert != "");
    }

    private void ResetFrames()
    {
        ForgetTrial();
        _livePiece = _archivePiece = null;
        _processing.Clear();
        _shots.Clear();
        _files.Clear();
        _last.Clear();
        _archived.Clear();
        _tiles.Clear();
    }

    private void LoadArchives()
    {
        _archivePiece = null;
        _archived.Clear();
        _files.Clear();
        if (!_history || _batch.Length == 0 || Db == null) return;
        try
        {
            foreach (var p in Db.List(_batch, _allowGroup ? 1 : 128))
            {
                foreach (var s in p.Stations.Values)
                    _archived.TryAdd(s.CameraKey, new(p.Id, s));
                if (_allowGroup || p.SequentialStations.Length != 0)
                {
                    _archivePiece = p;
                    break;
                }
            }
        }
        catch (Exception ex) { StorageError(ex); }
    }

    internal void Frame(ProjectImageUpdate frame, ProjectImagePanel images)
    {
        var key = (frame.FlowId.Split('/')[^1], frame.NodeId);
        if (!_nodes.TryGetValue(key, out var node) || !OperatorOptions.IsVisual(node.Kind)) return;
        string camera = frame.CameraId.Length > 0 ? frame.CameraId : node.CameraId;
        if (camera == "" || !_options.Stations.Any(b => b.CameraId == camera)) return;
        _processing[camera] = frame.AcquisitionId;
        Dirty(false);
        var binding = _options.Stations.First(b => b.CameraId == camera);
        if (binding.NodeId != "" && binding.NodeId != node.Id) return;
        var image = images.StationPreview(frame.NodeId, frame.AcquisitionId);
        if (image != null)
            (InIndependentTrial ? _trialShots : _shots)[camera] = new(frame.AcquisitionId, frame.NodeId, frame.NodeName, image);
    }

    internal void Start(string root, WorkflowImageGroup? group = null)
    {
        _plain[root] = new();
        if (group is { TargetBatch: null })
        {
            BeginTrial(group);
            return;
        }
        if (_trialReview) SelectBatch(_live, false);
        ResetRootOutputs(root);
    }

    internal void Record(FlowRunEvent update, FlowNode? node, string root)
    {
        if (node == null) return;
        bool record = update.ElapsedMs != null && _session != null && _error.Length == 0;
        if (!record || !PartTracking.Handles(node.Kind)) ReportOutput(root, node, update);
        if (update.ConfigurationError)
        {
            // An untracked run has only a provisional capture, not a product.
            // Explicitly opened production pieces still close through Interrupt().
            if (_plain.Remove(root, out var aborted) && !aborted.HasTracking)
                foreach (string id in aborted.Views.Keys)
                {
                    _processing.Remove(id);
                    _shots.Remove(id);
                    _last.Remove(id);
                }
            Dirty(false);
            return;
        }
        if (!record) return;
        _plain.TryGetValue(root, out var trial);
        trial?.Capture(node, update);
        if (!PartTracking.Handles(node.Kind))
        {
            if (trial is { HasTracking: false })
            {
                trial.Record(node, update, _cameras, _processing);
                if (update.CompletedCycle is { } cycle)
                {
                    Complete(root, ProjectWorkflowRunner.JudgementLabel(cycle));
                    _plain[root] = new();
                }
            }
            return;
        }
        if (trial != null) trial.HasTracking = true;
        var data = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (update.StationFields != null)
            foreach (var pair in update.StationFields) data[pair.Key] = pair.Value;
        else if (update.Fields != null)
            foreach (var pair in update.Fields) data[pair.Key] = pair.Value;
        if (node.Kind == FlowNodeKind.PartRecord)
        {
            if (string.IsNullOrEmpty(data.GetValueOrDefault("cameraId"))) data["cameraId"] = node.CameraId;
            var cam = _cameras.FirstOrDefault(c => c.Id == data["cameraId"]);
            data["cameraName"] = cam?.Name ?? data.GetValueOrDefault("camera", "");
            trial?.Attach(data);
        }
        Apply(node.Kind.ToString(), update.Judgement.ToString(), data);
        ReportOutput(root, node, update);
    }

    private void Apply(string kind, string? verdict, Dictionary<string, string> fields, OperatorTrial? trial = null)
    {
        try
        {
            if (InIndependentTrial && fields.GetValueOrDefault("batchId") is { Length: > 0 } inputBatch && inputBatch != _batch)
                throw new InvalidOperationException("试跑批次与流程输出不一致，请核对建档节点。");
            if (_session?.Apply(kind, verdict, fields, _stationCameras, trial, _groupStations) is not { } part) return;
            if (trial != null)
                foreach (var camera in trial.Views.Keys) _processing.Remove(camera);
            _revision++;
            if (kind == "PartRecord" && fields.TryGetValue("cameraId", out var idReceived)) _processing.Remove(idReceived);
            if (kind == "PartComplete")
                foreach (var missing in part.Stations.Values.Where(s => s.Get("code") == "MISSING"))
                    _processing.Remove(missing.CameraKey);
            if (InIndependentTrial)
            {
                UpdateReadings(_archived, false);
                Dirty();
                return;
            }
            bool changedBatch = _live != part.Batch;
            if (changedBatch)
            {
                _live = part.Batch;
                _livePiece = null;
                _last.Clear();
                if (!_history) _files.Clear();
                // The PLC or a bound workflow variable can change batches mid-run.
                // Discard the old measurements before the incoming event is displayed.
                ResetBatchOutputs();
                LiveBatchReset?.Invoke();
            }
            if (!_history && _batch != _live)
            {
                _batch = _live;
                RenderButtons();
            }

            UpdateReadings(_last, true);
            if (_history && part.Batch == _batch) UpdateReadings(_archived, false);
            if (!_history || changedBatch || part.Batch == _batch) Dirty();

            void UpdateReadings(Dictionary<string, Reading> target, bool live)
            {
                // A sequential group must show the same workpiece on every tile, even while
                // waiting or when a stop skips the remaining cameras. Concurrent PLC stations
                // still show their own latest frames and can belong to different workpieces.
                if (part.SequentialStations.Length > 0)
                {
                    if (kind == "PartBegin")
                    {
                        target.Clear();
                        if (live) _shots.Clear();
                        else if (InIndependentTrial) _trialShots.Clear();
                        if (live || InIndependentTrial) _processing.Clear();
                    }
                    if (live) _livePiece = part;
                    else _archivePiece = part;
                }
                if (kind == "PartBegin" || kind == "PartMessage" && fields.GetValueOrDefault("action") is "OPEN" or "SHOT" or "RETRY")
                {
                    foreach (var (id, reading) in target.ToArray())
                    {
                        if (reading.Part != part.Id || part.Stations.ContainsKey(reading.Station.Name)) continue;
                        target.Remove(id);
                        if (live) { _shots.Remove(id); _processing.Remove(id); }
                    }
                }
                if (kind == "PartRecord" && part.Stations.TryGetValue(fields["station"].ToUpperInvariant(), out var station))
                    target[station.CameraKey] = new(part.Id, station);
                if (kind == "PartMessage" && fields.GetValueOrDefault("action") == "BIND")
                    foreach (var seen in part.Stations.Values)
                        if (target.GetValueOrDefault(seen.CameraKey)?.Part == part.Id)
                            target[seen.CameraKey] = new(part.Id, seen);
                if (kind == "PartComplete")
                {
                    // Preserve a coherent final inspection without hiding a newer acquisition.
                    foreach (var result in part.Stations.Values.OrderBy(s => s.Order))
                        target[result.CameraKey] = new(part.Id, result);
                }
            }
        }
        catch (Exception ex) { StorageError(ex); }
    }

    internal void Complete(string root, string label)
    {
        StopPendingOutputs(root);
        if (!_plain.Remove(root, out var trial) || trial.HasTracking || trial.Views.Count == 0 || _session == null) return;
        string batch = ManualBatch.Length > 0 ? ManualBatch : _automatic;
        if (batch.Length == 0) batch = "独立试跑";
        string id = trial.Prepare(batch, ref label);
        var keys = new Dictionary<string, string> { ["batchId"] = batch, ["partId"] = id };
        var now = DateTimeOffset.Now;
        keys["eventTime"] = now.ToString("O");
        keys["durationMs"] = Math.Max(0,(now - trial.Started).TotalMilliseconds).ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
        keys["snapshot"] = "{}";
        keys["summary"] = "独立流程 · " + label;
        Apply("PartComplete", label == "OK" ? "Ok" : label == "NG" ? "Ng" : "Undetected", keys, trial);
    }

    internal void Finish()
    {
        StopPendingOutputs();
        foreach (var key in _plain.Keys.ToArray()) Complete(key, "未检");
        try
        {
            if (_session?.Interrupt("流程停止，工件未完成") is > 0)
            {
                _revision++;
                if (_livePiece is { Verdict: "" } live) _livePiece = Db?.Get(live.Batch, live.Id);
                if (_archivePiece is { Verdict: "" } archived) _archivePiece = Db?.Get(archived.Batch, archived.Id);
                var head = _history ? _archivePiece : _livePiece;
                if (head?.Final.GetValueOrDefault("codes") == "INCOMPLETE" && !InIndependentTrial)
                    Status($"工件 {head.Id}  ·  未检  ·  {head.Summary}");
            }
        }
        catch (Exception ex) { StorageError(ex); }
        _processing.Clear();
        if (InIndependentTrial)
        {
            InIndependentTrial = false;
            if (_archived.Count == 0) SelectBatch(_live, false);
            else { RenderButtons(); Status(TrialNotice); }
        }
        Dirty();
        if (IsVisible) Flush();
        PublishOutputs();
    }

    private ImageSource? CachedImage(string camera, string path)
    {
        if (_files.TryGetValue(camera, out var cached) && cached.Path == path) return cached.Image;
        var preview = ReadArchive(path, 860);
        _files[camera] = (path, preview);
        return preview;
    }

    private static BitmapImage? ReadArchive(string path, int maxDimension) => ReadArchive(path, maxDimension, out _);

    internal static BitmapImage? ReadArchive(string path, int maxDimension, out Size original)
    {
        original = default;
        BitmapImage? source = null;
        try
        {
            if (Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\") && File.Exists(path))
            {
                using var input = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var size = BitmapFrame.Create(input, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                int width = size.PixelWidth, height = size.PixelHeight;
                original = new Size(width, height);
                input.Position = 0;
                var b = new BitmapImage();
                b.BeginInit();
                b.CacheOption = BitmapCacheOption.OnLoad;
                if (Math.Max(width, height) > maxDimension)
                {
                    if (width > height) b.DecodePixelWidth = maxDimension;
                    else b.DecodePixelHeight = maxDimension;
                }
                b.StreamSource = input;
                b.EndInit(); b.Freeze();
                source = b;
            }
        }
        catch (Exception e) { AppLog.Warning($"工位缩略图未能载入。{e.Message}"); }
        return source;
    }

    private static string NoTestReason(DashboardSession.Station station)
    {
        if (station.Get("code") == "MISSING") return "缺站，未收到图像";
        // Use the workflow's own explanation. Measurements may precede or follow it.
        string detail = station.Get("detail").ReplaceLineEndings(" ").Trim();
        if (detail.Length == 0) return "未检";
        string line = detail.Split('。', 2)[0].Trim();
        int last = line.LastIndexOf('·');
        if (last > 0 && line[(last + 1)..].Contains("复拍")) line = line[(last + 1)..].Trim();
        return string.IsNullOrWhiteSpace(line) ? "未检" : line;
    }

    private void RenderTiles()
    {
        if (Tiles.ItemsSource == null) Tiles.ItemsSource = _tiles;
        for (int i = 0; i < _options.Stations.Count; i++)
        {
            var binding = _options.Stations[i];
            string id = binding.CameraId;
            int ix = Array.FindIndex(_cameras, c => c.Id == id);
            var reading = (_history ? _archived : _last).GetValueOrDefault(id);
            bool working = (!_history || InIndependentTrial) && _processing.ContainsKey(id);
            var station = working ? null : reading?.Station;
            var group = _history ? _archivePiece : _livePiece;
            bool blank = ix >= 0 && !working && station == null && group != null &&
                _stationCameras.Values.Any(c => c.Id == id);
            bool interrupted = blank && group!.Final.GetValueOrDefault("codes") == "INCOMPLETE";
            bool waiting = blank && group!.Verdict.Length == 0;
            string state = interrupted ? "已中断" : waiting ? "待执行" : working ? "处理中" : station?.Result ?? (ix < 0 ? "未绑定" : "待检");
            string label = working ? group?.Id ?? "流程实时图" : reading?.Part ?? group?.Id ?? "等待采集";
            Guid.TryParse(station?.Get("frameId"), out var recorded);
            Guid frame = working ? _processing[id] : recorded;
            bool archive = false;
            ImageSource? picture = null;
            string caption = "";
            if ((!_history || _trialReview) && DisplayShots.TryGetValue(id, out var shot) && frame != Guid.Empty && shot.Frame == frame &&
                (binding.NodeId.Length == 0 || binding.NodeId == shot.Node))
            {
                picture = shot.Image;
                caption = shot.Caption;
            }
            else if (!working && station != null && station.Get("imagePath") is { Length: > 0 } saved)
            {
                picture = CachedImage(id, saved);
                if (picture != null) { label += "  ·  留档图"; archive = true; caption = saved; }
            }
            string fault = state == "NG" ? string.Join("  ·  ", station!.Faults.Select(p => p.Key + (p.Value > 1 ? " ×" + p.Value : "")))
                : state == "未检" ? NoTestReason(station!) : "";
            var (ink, symbol) = state switch
            {
                "OK" => ("GoodInk", "\uE73E"),
                "NG" => ("DangerBrush", "\uE711"),
                "未检" or "已中断" => ("WarningBrush", "\uE738"),
                "处理中" => ("AccentBrush", "\uE895"),
                _ => ("MutedBrush", "\uE823")
            };
            string hint = ix < 0 ? "在工位设置中选择相机" : working ? "等待处理图" :
                interrupted ? "流程中断，本件无检测结果" : waiting ? "等待本件采集" :
                station?.Get("code") == "MISSING" ? "本件缺站，未收到图像" : station == null ? (_history ? "此批次无记录" : "等待流程图像") :
                station.Get("imagePath").Length > 0 ? "留档图无法读取，请核对路径" :
                _history ? "此工位未保存图像" : "该帧无可用图像";
            string number = ix < 0 ? $"位 {i + 1:00}" : $"CAM {ix + 1:00}";
            string metric = OperatorMetric.Text(station, binding.Metric);
            string tip = $"{number}   {binding.Name}   {state}   {metric}\n{label}\n{station?.Get("detail")}\n{caption}".Trim();
            var tile = new Tile(id, number, binding.Name, state, symbol, Ink(state switch { "NG" => "DangerBrush",
                    "未检" or "已中断" => "WarningBrush", _ => "BorderBrush" }), Ink(ink), StatusTint(ink), picture == null ? Ink("PanelBrush") : Brushes.Black, picture, hint, fault,
                Ink(state == "NG" ? "DangerBrush" : "WarningBrush"), label, tip, station, archive, metric, _narrowTiles);
            if (i >= _tiles.Count) _tiles.Add(tile);
            else if (tile != _tiles[i]) _tiles[i] = tile;
        }
        while (_tiles.Count > _options.Stations.Count) _tiles.RemoveAt(_tiles.Count - 1);
    }

    private Brush StatusTint(string name)
    {
        Color c = ((SolidColorBrush)Ink(name)).Color;
        return Tone($"#20{c.R:X2}{c.G:X2}{c.B:X2}");
    }

    private readonly Dictionary<string, Brush> _colors = new();
    private Brush Tone(string rgb)
    {
        if (!_colors.TryGetValue(rgb, out var brush))
        {
            brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(rgb));
            brush.Freeze();
            _colors[rgb] = brush;
        }
        return brush;
    }

    private void Tile_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled || sender is not FrameworkElement { DataContext: Tile tile } || !tile.HasInfo) return;
        e.Handled = true;
        Inspect(tile);
    }
    private void Maximize_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { DataContext: Tile tile } && tile.HasInfo) Inspect(tile);
    }
}
