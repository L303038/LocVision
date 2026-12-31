using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Views;

public partial class ProjectWorkflowWindow
{
    private sealed record Tile(string Title, string Status, Brush Ink, string Source, string Detail, string Tip,
        string FlowId, string NodeId, Guid Frame, ImageSource? Preview, double PreviewHeight)
    {
        public bool HasFrame => Preview != null;
        public string Placeholder => HasFrame ? "" : Frame == Guid.Empty ? "等待有效图像" : "此帧已不在预览中";
    }

    private sealed class BoardItem(string batch, string id)
    {
        internal string Batch { get; } = batch;
        internal string Part { get; } = id;
        internal string Summary = "", Status = "";
        internal HashSet<string> Missing = new(StringComparer.OrdinalIgnoreCase);
        internal Dictionary<string, Dictionary<string, string>> Rows { get; } = new(StringComparer.Ordinal);
    }
    // Bounded metadata only. The image panel owns all pixels, matched by acquisition id.
    private readonly Dictionary<(string, string), BoardItem> _boardParts = [];
    private BoardItem? _boardCurrent;
    private bool _boardRefreshPending;
    private bool BoardOpen => StationBoard.Visibility == Visibility.Visible;

    private void UpdateBoardVisibility()
    {
        bool available = GraphDraft.Flows.Any(f => f.Nodes.Any(n => n.Kind == FlowNodeKind.PartRecord));
        StationBoardButton.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        if (!available && BoardOpen) ShowStations(false);
    }

    private void StationBoard_Click(object sender, RoutedEventArgs args) => ShowStations(!BoardOpen);

    private void ShowStations(bool open)
    {
        GraphScroll.Visibility = open ? Visibility.Hidden : Visibility.Visible;
        StationBoard.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        StationBoardButton.Content = open ? "返回流程图" : "工位总览";
        CanvasLayoutButtons.Visibility = UndoButton.Visibility = RedoButton.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        if (open)
        {
            CanvasHint.Text = "仅显示当前工件。点击「看标记」放大复核，点击「调参数」定位到检测节点。";
            RefreshBoard();
        }
        else
        {
            StationTiles.ItemsSource = null;
            ResetCanvasHint();
        }
    }

    private void ClearBoard()
    {
        _boardParts.Clear();
        _boardCurrent = null;
        if (BoardOpen) RefreshBoard();
    }

    private void RecordStation(FlowRunEvent update, FlowNode? node)
    {
        if (update.ElapsedMs == null || node == null || !PartTracking.Handles(node.Kind)) return;
        var data = update.StationFields != null
            ? new Dictionary<string, string>(update.StationFields, StringComparer.OrdinalIgnoreCase)
            : (update.Fields ?? []).ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
        string Read(string key) => data.GetValueOrDefault(key, "");
        string batch = Read("batchId"), id = Read("partId"), station = Read("station");
        if (batch == "" || id == "") return;
        if (node.Kind is FlowNodeKind.PartBegin or FlowNodeKind.PartMessage && update.Judgement != FlowJudgement.Ok) return;
        if (node.Kind == FlowNodeKind.PartComplete && Read("snapshot") == "") return;
        if (!_boardParts.TryGetValue((batch, id), out var current))
        {
            if (_boardParts.Count >= 64) _boardParts.Remove(_boardParts.Keys.First());
            _boardParts[(batch, id)] = current = new(batch, id);
        }
        _boardCurrent = current;
        if (node.Kind == FlowNodeKind.PartBegin || node.Kind == FlowNodeKind.PartMessage && Read("action") == "OPEN")
        {
            current.Rows.Clear();
            current.Missing.Clear();
        }
        if (node.Kind == FlowNodeKind.PartRecord && station != "") current.Rows[station] = data;
        if (node.Kind == FlowNodeKind.PartMessage && Read("action") is "SHOT" or "RETRY" && update.Judgement == FlowJudgement.Ok)
            current.Rows.Remove(station);
        if (node.Kind == FlowNodeKind.PartComplete)
            current.Missing = Read("missing").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        current.Status = node.Kind == FlowNodeKind.PartComplete && update.Judgement is { } status ? JudgementTitle(status) : "";
        current.Summary = Read("summary");
        if (BoardOpen) QueueBoard();
    }

    private void QueueBoard()
    {
        if (_boardRefreshPending) return;
        _boardRefreshPending = true;
        Dispatcher.InvokeAsync(() =>
        {
            _boardRefreshPending = false;
            if (BoardOpen) RefreshBoard();
        }, System.Windows.Threading.DispatcherPriority.Render);
    }

    private void StationBoard_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (BoardOpen) QueueBoard();
    }

    private void RefreshBoard()
    {
        Brush Ink(string label) => (Brush)FindResource(label switch
        {
            "OK" => "AccentBrush",
            "NG" => "DangerBrush",
            "未检" => "WarningBrush",
            _ => "MutedBrush"
        });
        var stations = GraphDraft.Flows.SelectMany(f => f.Nodes.Where(n => n.Kind == FlowNodeKind.PartRecord).Select(n => (Flow: f, Node: n))).ToArray();
        int cols = StationBoard.ActualWidth >= 800 ? 3 : StationBoard.ActualWidth >= 480 ? 2 : 1;
        StationTiles.Tag = cols;
        int rows = Math.Max(1, (stations.Length + cols - 1) / cols);
        double height = Math.Clamp((StationBoard.ActualHeight - 82) / rows - 132, 96, 245);
        var current = _boardCurrent;
        var items = new List<Tile>();
        foreach (var (flow, record) in stations)
        {
            string key = record.ToolSettings.GetValueOrDefault("station", "S1").Trim().ToUpperInvariant();
            var data = current?.Rows.GetValueOrDefault(key);
            string Field(string k, string fallback = "") => data?.GetValueOrDefault(k, fallback) ?? fallback;
            string camera = Field("cameraId", record.CameraId);
            var visual = flow.Nodes.Where(n => OperatorOptions.IsVisual(n.Kind) && (n.CameraId == camera || n.CameraId == record.CameraId));
            var inspect = visual.FirstOrDefault(n => PrecisionInspection.Handles(n.Kind)) ?? visual.LastOrDefault() ?? record;
            var title = _viewModel.Cameras.FirstOrDefault(c => c.Id == camera)?.Name ?? flow.Name;
            bool missing = current?.Missing.Contains(key) == true;
            string label = missing ? "未检" : Field("stationResult", "待检");
            string detail = missing ? "本件缺站，未收到该工位结果。" : Field("detail", inspect.Name);
            Guid.TryParse(Field("frameId"), out var frame);
            if (missing) frame = Guid.Empty;
            var preview = RunImagePanel.StationPreview(inspect.Id, frame);
            string caption = Field("source");
            string tip = title + " · " + label + "\n" + detail + "\n" + Field("evidence") + "\n" + Field("imagePath");
            items.Add(new(title, label, Ink(label), caption, detail, tip, flow.Id, inspect.Id, frame, preview, height));
        }
        StationTiles.ItemsSource = items;
        BoardPart.Text = current == null ? "工位总览  ·  等待运行" : $"{current.Batch}  /  {current.Part}    ·    已登记 {current.Rows.Count}/{stations.Length} 站";
        BoardVerdict.Text = current?.Status ?? "";
        BoardVerdict.Foreground = Ink(BoardVerdict.Text);
        BoardNote.Text = current == null ? "运行后可查看每站数值、候选及对应原图。" :
            (current.Summary.StartsWith(current.Part + " · ", StringComparison.Ordinal) ? current.Summary[(current.Part.Length + 3)..] : current.Summary)
            + "    ·    试跑及联调结果不用于放行";
    }

    private void StationFrame_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: Tile t }) return;
        if (!RunImagePanel.ShowStation(t.NodeId, t.Frame))
        {
            ShowFeedback("对应采图号已更新，请核对工件号或打开留存原图。");
            RefreshBoard();
        }
    }

    private void StationEdit_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: Tile t }) return;
        var flow = GraphDraft.Flows.FirstOrDefault(f => f.Id == t.FlowId);
        var node = flow?.Nodes.FirstOrDefault(n => n.Id == t.NodeId);
        if (flow == null || node == null) return;
        ShowStations(false);
        if (_currentFlow != flow) RefreshFlowSelector(flow);
        SetZoom(Math.Max(_zoom, .85));
        SelectNode(node);
        ShowOutputTable(false);
        InspectorScroll.ScrollToTop();
        RunImagePanel.ShowStation(t.NodeId, t.Frame);
        GraphScroll.UpdateLayout();
        RevealNode(node);
    }
}
