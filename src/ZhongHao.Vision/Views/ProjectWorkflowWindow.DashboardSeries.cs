using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using ZhongHao.Vision.Services;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Views;

public partial class ProjectWorkflowWindow
{
    private readonly record struct TrendPoint(double Value, string Part, string Status, bool HasReading)
    {
        public bool Skipped => !HasReading || Status == "未检";
        public string Reading => !HasReading ? "未检（无读数）" : Skipped ? $"未检（参考 {Value:G7}）" : $"{Value:G7}";
    }

    private sealed class DashboardSeries(string label, int priority)
    {
        public string Label { get; } = label;
        public int Priority { get; } = priority;
        public List<TrendPoint> Values { get; } = new();
        public override string ToString() => Label;
    }
    private readonly Dictionary<(string Root, string Flow, string Node, string Camera, string Field), DashboardSeries> _dashboardSeries = new();
    private ComboBox? _dashboardSeriesChoice;
    private Canvas? _dashboardSeriesCanvas;
    private TextBlock? _dashboardSeriesInfo, _seriesCursorText;
    private Line? _seriesCursor;
    private TextBox? _seriesFilter;
    private TextBlock? _seriesTitle;
    private Button? _seriesBack, _seriesNext;
    private WrapPanel? _seriesShortcuts;
    private bool _dashboardSeriesUpdating, _dashboardSeriesQueued, _choicesDirty;

    private void RecordDashboardValues(FlowRunEvent update, string flowName, string nodeName, string root, FlowNodeKind? kind)
    {
        if (update.ElapsedMs is null || _dashboard?.InIndependentTrial == true) return;
        string camera = update.StationFields?.GetValueOrDefault("cameraId") ?? "";
        // Read the judgement on this event. The context can still contain the last station's result.
        var csvFields = update.Artifact is { Kind: FlowRunArtifactKind.Csv or FlowRunArtifactKind.Excel } trace ? trace.Fields : null;
        static string Find(IReadOnlyList<KeyValuePair<string, string>>? fields, string key) =>
            fields?.FirstOrDefault(f => f.Key == key).Value ?? "";
        string part = update.StationFields?.GetValueOrDefault("partId") ?? Find(update.Fields, "partId");
        if (part.Length == 0) part = Find(csvFields, "工件号");
        if (part.Length == 0) part = update.TrackedPartId;
        string verdict = update.Judgement is { } j ? ProjectWorkflowRunner.JudgementLabel(j) : Find(update.Fields, "result");
        if (string.Equals(Find(update.Fields, "valid"), "false", StringComparison.OrdinalIgnoreCase)) verdict = "未检";
        string csvVerdict = Find(csvFields, "结果");
        if (string.Equals(Find(csvFields, "有效"), "false", StringComparison.OrdinalIgnoreCase)) csvVerdict = "未检";
        bool changed = false;
        void Add(string key, string raw, bool csv = false)
        {
            if (key is "cameraId" or "batchId" or "partId" or "frameId" or "运行编号" or "批次号" or "工件号") return;
            var id = (root, update.FlowId, update.NodeId, camera, csv ? "trace." + key : key);
            string status = csv ? csvVerdict : verdict;
            bool measured = double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value);
            if (!measured)
            {
                // A rejected image can have no measurement at all. Keep a gap
                // for this workpiece, never promote the previous valid point.
                // Only create missing channels for tools that actually own them.
                if (status != "未检" || raw.Length != 0) return;
                bool primary = !csv && kind is { } tool && PrecisionInspection.Handles(tool)
                    && key is "lengthMm" or "innerMm" or "outerMm" or "angleA" or "angleB" or "grindDeg"
                        or "widthMinMm" or "widthMaxMm" or "widthMedianMm";
                if (!primary && !_dashboardSeries.ContainsKey(id)) return;
            }
            if (!_dashboardSeries.TryGetValue(id, out var series))
            {
                if (_dashboardSeries.Count >= 2048) return;
                string prefix = root != "" && root != update.FlowId ?
                    (GraphDraft.Flows.FirstOrDefault(f => f.Id == root)?.Name ?? root) + " › " : "";
                string station = camera == "" ? "" : (_viewModel.Cameras.FirstOrDefault(c => c.Id == camera)?.Name ?? camera) + " · ";
                string title = csv ? "追溯 · " + key : OperatorMetric.Caption(key);
                int priority = key switch
                {
                    "lengthMm" or "innerMm" or "outerMm" or "angleA" or "angleB" or "grindDeg" => 0,
                    "elapsedMs" or "trigger" or "deviceFrame" => 4,
                    _ when csv || key.StartsWith("变量 · ", StringComparison.Ordinal) => 1,
                    _ when title != key => 2,
                    _ => 3
                };
                _dashboardSeries.Add(id, series = new($"{title}    /    {station}{prefix}{flowName} · {nodeName}", priority));
                _choicesDirty = true;
            }
            if (key is "elapsedMs" or "deviceFrame" or "trigger" or "slot" or "触发号" or "格位" or "设备帧号") status = "";
            series.Values.Add(new(value, part, status is "OK" or "NG" or "未检" ? status : "", measured));
            if (series.Values.Count > 200) series.Values.RemoveAt(0);
            changed |= ReferenceEquals(_dashboardSeriesChoice?.SelectedItem, series);
        }
        foreach (var (key, value) in update.Fields ?? []) Add(key, value);
        if (csvFields != null)
            foreach (var (key, value) in csvFields) Add(key, value, true);

        if ((!changed && !_choicesDirty) || _dashboardWindow == null || _dashboardSeriesQueued) return;
        _dashboardSeriesQueued = true;
        Dispatcher.InvokeAsync(FlushSeries, DispatcherPriority.Background);
    }

    private void FlushSeries()
    {
        if (!_dashboardSeriesQueued) return;
        _dashboardSeriesQueued = false;
        if (_dashboardWindow != null && _dashboardSeriesChoice?.IsDropDownOpen != true) RefreshDashboardSeries();
    }

    private StackPanel CreateDashboardSeriesPanel()
    {
        var panel = new StackPanel();
        panel.Width = 658;
        panel.HorizontalAlignment = HorizontalAlignment.Left;
        panel.Children.Add(_seriesTitle = DashText("", 16));
        var bar = new DockPanel { Margin = new Thickness(4,8,4,4), Width = 635, HorizontalAlignment = HorizontalAlignment.Left };
        bar.Children.Add(DashText("搜索", 14));
        _seriesFilter = new TextBox { Width = 124, MaxLength = 80, Margin = new Thickness(4,0,8,0), ToolTip = "输入测量项、相机、变量或节点名称" };
        bar.Children.Add(_seriesFilter);
        bar.Children.Add(_dashboardSeriesChoice = new ComboBox { MinWidth = 295, MaxDropDownHeight = 380 });
        panel.Children.Add(bar);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4,4,4,5) };
        Button Add(string label, Action action)
        {
            var button = new Button { Content = label, Padding = new Thickness(11,4,11,4), Margin = new Thickness(0,0,8,0), MinHeight = 30 };
            button.Click += (_, _) => action();
            actions.Children.Add(button);
            return button;
        }
        _seriesBack = Add("上一项", () => _dashboardSeriesChoice.SelectedIndex--);
        _seriesNext = Add("下一项", () => _dashboardSeriesChoice.SelectedIndex++);
        var reset = Add("清空搜索", () => { _seriesFilter.Clear(); _seriesFilter.Focus(); });
        reset.IsEnabled = false;
        _seriesFilter.TextChanged += (_, _) => reset.IsEnabled = _seriesFilter.Text.Length > 0;
        _seriesShortcuts = new WrapPanel { MaxWidth = 446 };
        actions.Children.Add(_seriesShortcuts);
        panel.Children.Add(actions);
        _dashboardSeriesInfo = DashText("等待流程数值", 13);
        panel.Children.Add(_dashboardSeriesInfo);
        _dashboardSeriesCanvas = new Canvas { Width = 632, Height = 158, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(4) };
        _dashboardSeriesCanvas.SetResourceReference(Canvas.BackgroundProperty, "PanelBrush");
        panel.Children.Add(_dashboardSeriesCanvas);
        _seriesCursorText = DashText("", 13);
        _seriesCursorText.TextWrapping = TextWrapping.NoWrap;
        _seriesCursorText.TextTrimming = TextTrimming.CharacterEllipsis;
        panel.Children.Add(_seriesCursorText);
        _dashboardSeriesCanvas.MouseMove += (s, e) => ReadTrendPoint(e.GetPosition((Canvas)s).X);
        _dashboardSeriesCanvas.MouseLeave += (_, _) => ReadTrendPoint(null);
        _seriesFilter.TextChanged += (_, _) => { _choicesDirty = true; RefreshDashboardSeries(); };
        _dashboardSeriesChoice.SelectionChanged += (_, _) => { if (!_dashboardSeriesUpdating) RefreshDashboardSeries(); };
        _dashboardSeriesChoice.DropDownClosed += (_, _) => RefreshDashboardSeries();
        _choicesDirty = true;
        RefreshDashboardSeries();
        return panel;
    }

    private void UpdateSeriesShortcuts()
    {
        if (_seriesShortcuts == null || _seriesFilter == null) return;
        var labels = _dashboardSeries.Where(p => p.Value.Priority == 0).Select(p => p.Key.Field)
            .Distinct().OrderBy(k => k switch { "lengthMm" => 0, "innerMm" => 1, "outerMm" => 2, "grindDeg" => 3, _ => 4 })
            .Take(4).Select(OperatorMetric.Caption).ToArray();
        if (_seriesShortcuts.Children.OfType<Button>().Select(x => x.Content as string).SequenceEqual(labels)) return;
        _seriesShortcuts.Children.Clear();
        foreach (var label in labels)
        {
            var shortcut = new Button { Content = label, Margin = new Thickness(0,0,6,0),
                Padding = new Thickness(9,4,9,4), MinHeight = 30 };
            shortcut.Click += (_, _) => { if (_seriesFilter != null) _seriesFilter.Text = label; };
            _seriesShortcuts.Children.Add(shortcut);
        }
    }

    private void RefreshDashboardSeries()
    {
        if (_dashboardSeriesChoice == null || _dashboardSeriesCanvas == null || _dashboardSeriesInfo == null) return;
        if (_seriesTitle != null)
        {
            string scope = _dashboard?.LiveBatch is { Length: > 0 } live ? $"批次 {live}" : "等待批次";
            string title = $"流程数值趋势  ·  {scope}  ·  本次会话最近 200 点";
            if (_seriesTitle.Text != title) _seriesTitle.Text = title;
        }
        if (_choicesDirty)
        {
            _choicesDirty = false;
            UpdateSeriesShortcuts();
            var selected = _dashboardSeriesChoice.SelectedItem as DashboardSeries;
            string query = _seriesFilter?.Text.Trim() ?? "";
            var choices = _dashboardSeries.Values.Where(s => s.Label.Contains(query, StringComparison.OrdinalIgnoreCase))
                .OrderBy(s => s.Priority).ThenBy(s => s.Label).ToArray();
            _dashboardSeriesUpdating = true;
            _dashboardSeriesChoice.ItemsSource = choices;
            _dashboardSeriesChoice.SelectedItem = selected != null && choices.Contains(selected) ? selected : choices.FirstOrDefault();
            _dashboardSeriesUpdating = false;
        }
        int at = _dashboardSeriesChoice.SelectedIndex;
        if (_seriesBack != null) _seriesBack.IsEnabled = at > 0;
        if (_seriesNext != null) _seriesNext.IsEnabled = at >= 0 && at + 1 < _dashboardSeriesChoice.Items.Count;
        var canvas = _dashboardSeriesCanvas;
        canvas.Children.Clear();
        _seriesCursor = null;
        if (_seriesCursorText != null) { _seriesCursorText.Text = ""; _seriesCursorText.ToolTip = null; }
        if (_dashboardSeriesChoice.SelectedItem is not DashboardSeries current || current.Values.Count == 0)
        {
            _dashboardSeriesChoice.ToolTip = null;
            _dashboardSeriesInfo.Text = _dashboardSeries.Count == 0 ? "等待流程数值" : "未找到匹配的测量项";
            return;
        }
        _dashboardSeriesChoice.ToolTip = current.Label;
        var values = current.Values;
        var valid = values.Where(p => !p.Skipped).Select(p => p.Value).ToArray();
        int skipped = values.Count - valid.Length;
        double min = valid.Length == 0 ? 0 : valid.Min(), max = valid.Length == 0 ? 0 : valid.Max(), span = max - min;
        string limits = valid.Length == 0 ? "有效最小 —    有效最大 —" : $"有效最小 {min:G7}    有效最大 {max:G7}";
        // The pointer may rest on an older reading as new workpieces arrive.
        // Always identify the latest one separately from the cursor's point.
        var latest = values[^1];
        string part = latest.Part.Length > 0 ? $"\n最新工件 {latest.Part}" : "";
        string judgement = !latest.HasReading ? "    本件没有读数，不计入极值" :
            latest.Skipped ? "    未检读数仅供参考，不计入极值" :
            latest.Status.Length > 0 ? $"    节点判定 {latest.Status}" : "";
        _dashboardSeriesInfo.Text = $"点数 {values.Count}    最新 {latest.Reading}    {limits}" +
            (skipped > 0 ? $"    × 未检 {skipped} 点" : "") + part + judgement;
        if (!double.IsFinite(span)) { _dashboardSeriesInfo.Text += "（范围过大，无法绘图）"; return; }

        double floor = skipped > 0 ? 125 : 145;
        for (int i = 0; i <= 4; i++)
        {
            double y = 13 + i * (floor - 13) / 4;
            var guide = new Line { X1 = 12, X2 = 620, Y1 = y, Y2 = y, StrokeThickness = 1 };
            guide.SetResourceReference(Shape.StrokeProperty, "BorderBrush");
            canvas.Children.Add(guide);
        }

        // Keep the sampling positions, with a gap in the curve at every invalid measurement.
        var strokes = new StreamGeometry();
        var missing = new StreamGeometry();
        var dots = new GeometryGroup();
        using (var curve = strokes.Open())
        using (var marks = missing.Open())
        {
            for (int i = 0; i < values.Count; i++)
            {
                double x = SampleX(i, values.Count);
                if (values[i].Skipped)
                {
                    marks.BeginFigure(new Point(x - 3, 141), false, false);
                    marks.LineTo(new Point(x + 3, 149), true, false);
                    marks.BeginFigure(new Point(x - 3, 149), false, false);
                    marks.LineTo(new Point(x + 3, 141), true, false);
                    continue;
                }
                double y = span == 0 ? (floor + 13) / 2 : floor - (floor - 13) * ((values[i].Value - min) / span);
                var p = new Point(x, y);
                bool start = i == 0 || values[i-1].Skipped;
                bool end = i == values.Count - 1 || values[i+1].Skipped;
                if (start) curve.BeginFigure(p, false, false);
                else curve.LineTo(p, true, false);
                if (values.Count <= 45 || end || start)
                {
                    double radius = i == values.Count - 1 ? 4 : 2.7;
                    dots.Children.Add(new EllipseGeometry(p, radius, radius));
                }
            }
        }
        void Draw(Geometry geometry, string brush, bool fill = false)
        {
            geometry.Freeze();
            var path = new System.Windows.Shapes.Path { Data = geometry, StrokeThickness = 2, StrokeLineJoin = PenLineJoin.Round };
            path.SetResourceReference(fill ? Shape.FillProperty : Shape.StrokeProperty, brush);
            canvas.Children.Add(path);
        }
        Draw(strokes, "AccentBrush");
        Draw(dots, "AccentBrush", true);
        if (skipped > 0) Draw(missing, "WarningBrush");
        _seriesCursor = new Line { Y1 = 5, Y2 = 153, IsHitTestVisible = false, StrokeDashArray = new DoubleCollection { 3, 3 } };
        _seriesCursor.SetResourceReference(Shape.StrokeProperty, "MutedBrush");
        canvas.Children.Add(_seriesCursor);
        ReadTrendPoint(canvas.IsMouseOver ? System.Windows.Input.Mouse.GetPosition(canvas).X : null);
    }

    private static double SampleX(int i, int n) => n <= 1 ? 316 : 12 + 608.0 * i / (n - 1);

    private void ReadTrendPoint(double? x)
    {
        if (_dashboardSeriesChoice?.SelectedItem is not DashboardSeries series || _seriesCursorText == null ||
            _seriesCursor == null || series.Values.Count == 0) return;
        int last = series.Values.Count - 1;
        int at = x.HasValue ? Math.Clamp((int)Math.Round((x.Value - 12) * last / 608), 0, last) : last;
        _seriesCursor.X1 = _seriesCursor.X2 = SampleX(at, last + 1);
        _seriesCursor.Visibility = x.HasValue ? Visibility.Visible : Visibility.Hidden;
        var p = series.Values[at];
        string part = p.Part.Length == 0 ? "" : $"    工件 {p.Part}";
        string status = p.Status is "OK" or "NG" ? p.Status + " · " : "";
        string hint = p.Skipped ? "    不计入极值" : x.HasValue ? "" : "    移动鼠标查看各点";
        string text = (x.HasValue ? "光标位置    " : "最新点    ") +
            $"第 {at + 1} / {last + 1} 点    {status}{p.Reading}{part}{hint}";
        if (_seriesCursorText.Text == text) return;
        _seriesCursorText.Text = text;
        _seriesCursorText.ToolTip = text;
        _seriesCursorText.SetResourceReference(TextBlock.ForegroundProperty, p.Skipped ? "WarningBrush" : "MutedBrush");
    }

}
