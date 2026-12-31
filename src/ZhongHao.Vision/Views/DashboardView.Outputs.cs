using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Views;

public partial class DashboardView
{
    // One value per executing root + node. No frame handles, uncapped log or PLC state is kept here.
    private sealed record Output(string Flow, string Name, string Time, string Status, string Elapsed, FlowRunEvent Data, bool Summary)
    {
        internal string Describe()
        {
            var t = new StringBuilder();
            t.AppendLine(Flow + "   /   " + Name);
            t.AppendLine(Time + "    " + Status + (Elapsed == "" ? "" : "    " + Elapsed + " ms"));
            t.AppendLine().AppendLine(Data.Message);
            if (Data.Artifact is { } a)
            {
                t.AppendLine().AppendLine(a.Kind switch
                {
                    FlowRunArtifactKind.Image => "保存图像", FlowRunArtifactKind.Excel => "Excel 追溯",
                    FlowRunArtifactKind.Text => "文本记录", _ => "CSV 追溯"
                }).AppendLine(a.Path);
                foreach (var (k,v) in a.Fields ?? []) t.AppendLine($"{k}    {v}");
            }
            if (Data.Fields is { Count: > 0 })
            {
                t.AppendLine().AppendLine("节点输出");
                foreach (var (k, v) in Data.Fields.Where(p => p.Value.Length > 0)
                    .OrderBy(p => p.Key.StartsWith("变量 · ", StringComparison.Ordinal) ? 0 : p.Value.Length < 110 ? 1 : 2))
                {
                    string title = OperatorMetric.Caption(k);
                    t.AppendLine((k == title ? k : $"{title} ({k})") + "    " + v);
                }
            }
            if (!string.IsNullOrWhiteSpace(Data.OutputText) && Data.Fields?.Any(p => p.Value == Data.OutputText) != true)
                t.AppendLine().AppendLine(Data.OutputText);
            return t.ToString().TrimEnd();
        }
    }

    // A node normally keeps its row across frames. Replacing all collection items
    // would rebuild each DataGrid row and temporarily drop the operator's selection.
    private sealed class OutputRow : System.Collections.ObjectModel.ReadOnlyCollection<string>, System.ComponentModel.INotifyPropertyChanged
    {
        private static readonly string[] Fields = [nameof(Time), nameof(Flow), nameof(Name), nameof(Status), nameof(Elapsed)];
        private static readonly System.ComponentModel.PropertyChangedEventArgs[] Changes =
            Fields.Select(n => new System.ComponentModel.PropertyChangedEventArgs(n)).ToArray();
        public string Time => this[0];
        public string Flow => this[1];
        public string Name => this[2];
        public string Status => this[3];
        public string Elapsed => this[4];
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
        public OutputRow(Output value) : base(new[] { value.Time, value.Flow, value.Name, value.Status, value.Elapsed }) { }
        public static void Bind(DataGrid grid)
        {
            for (int i = 0; i < Fields.Length; i++)
                ((DataGridTextColumn)grid.Columns[i]).Binding = new System.Windows.Data.Binding(Fields[i]) { Mode = System.Windows.Data.BindingMode.OneWay };
        }
        public void Update(Output value)
        {
            Set(0, value.Time);
            Set(1, value.Flow);
            Set(2, value.Name);
            Set(3, value.Status);
            Set(4, value.Elapsed);
        }
        private void Set(int column, string text)
        {
            if (Items[column] == text) return;
            Items[column] = text;
            PropertyChanged?.Invoke(this, Changes[column]);
        }
    }

    private Window? _outputsWindow;
    private Dictionary<string, string> _flowNames = new();
    private readonly Dictionary<(string Root, string Flow, string Node), Output> _outputs = new();
    private long _outputRevision, _outputBatchRevision;
    // The next part resets the working map immediately. Expose one completed
    // round atomically so a refresh timer cannot skip the end-of-round nodes.
    private Dictionary<(string Root, string Flow, string Node), Output>? _lastRoundOutputs;
    private long _lastRoundRevision;
    private Action? _refreshOutputWindow;

    private void PublishOutputs()
    {
        _lastRoundOutputs = RepeatState.Text.Length > 0 ? new(_outputs) : null;
        _lastRoundRevision = _outputRevision;
        _refreshOutputWindow?.Invoke();
    }

    private void ReportOutput(string root, FlowNode node, FlowRunEvent update)
    {
        if (InIndependentTrial) return;
        string name = _flowNames.GetValueOrDefault(update.FlowId, update.FlowId);
        if (root != "" && root != update.FlowId) name = _flowNames.GetValueOrDefault(root, root) + " › " + name;
        string status = update.ConfigurationError ? "配置错误"
            : update.ElapsedMs == null ? node.Kind == FlowNodeKind.ReceiveData ? "等待接收" : "执行中"
            : update.Judgement is { } result ? ProjectWorkflowRunner.JudgementLabel(result)
            : update.Fields?.FirstOrDefault(x => x.Key == "checkResult").Value ?? "完成";
        _outputs[(root, update.FlowId, update.NodeId)] = new(name, node.Name, DateTime.Now.ToString("HH:mm:ss.fff"),
            status, update.ElapsedMs?.ToString("0.###") ?? "", update, node.Kind == FlowNodeKind.PartComplete);
        _outputRevision++;
    }

    private void ResetBatchOutputs()
    {
        _outputBatchRevision++;
        ResetOutputs();
    }

    internal void ResetOutputs(bool close = false, bool nextRound = false)
    {
        if (!nextRound) _lastRoundOutputs = null;
        _outputs.Clear();
        _outputRevision++;
        if (close) _outputsWindow?.Close();
    }

    private void ResetRootOutputs(string root)
    {
        if (RepeatState.Text.Length == 0) _lastRoundOutputs = null;
        foreach (var key in _outputs.Keys.Where(k => k.Root == root).ToArray()) _outputs.Remove(key);
        _outputRevision++;
    }

    private void StopPendingOutputs(string? root = null)
    {
        foreach (var (key, item) in _outputs.Where(p => p.Value.Data.ElapsedMs == null &&
            (root == null || p.Key.Root == root)).ToArray())
        {
            _outputs[key] = item with { Status = "已中断", Data = item.Data with { Message = "本次节点执行未完成。" } };
            _outputRevision++;
        }
    }

    private void ShowOutputs()
    {
        if (_outputsWindow != null)
        {
            if (_outputsWindow.WindowState == WindowState.Minimized) _outputsWindow.WindowState = WindowState.Normal;
            _outputsWindow.Activate();
            return;
        }
        var panel = new DockPanel { Margin = new Thickness(18) };
        var dialog = _outputsWindow = Dialog("流程输出   /   " + _vm?.ActiveProductRecipeName, panel, 1210, 704);
        var top = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
        DockPanel.SetDock(top, Dock.Top);
        panel.Children.Add(top);
        var filter = new TextBox { Style = (Style)FindResource("IoField"), MinWidth = 195, MaxWidth = 300, MaxLength = 120,
            ToolTip = "按流程、节点、字段、数值、判定或路径查找", Margin = new Thickness(10,0,10,0) };
        var title = Caption("搜索", 15);
        top.Children.Add(title);
        top.Children.Add(filter);
        var clear = ActionButton("清空搜索", () => { filter.Clear(); filter.Focus(); });
        clear.IsEnabled = false;
        top.Children.Add(clear);
        var count = Caption("", 13, "MutedBrush");
        count.Margin = new Thickness(10, 0, 0, 0);
        var info = InfoBox();
        var grid = new DataGrid { CanUserSortColumns = false, IsReadOnly = true, SelectionMode = DataGridSelectionMode.Single,
            SelectionUnit = DataGridSelectionUnit.FullRow, RowHeight = 34 };
        VirtualizingPanel.SetCacheLength(grid, new VirtualizationCacheLength(0.15, 0.15));
        grid.Columns.Add(TextColumn("更新时间", 0, 105, "MutedBrush", false, 1.15));
        grid.Columns.Add(TextColumn("流程", 1, 100, "TextBrush", true, 1.55));
        grid.Columns.Add(TextColumn("节点", 2, 135, "AccentBrush", true, 1.95));
        grid.Columns.Add(TextColumn("判定 / 状态", 3, 94));
        grid.Columns.Add(TextColumn("用时 ms", 4, 82));
        var columns = new Grid();
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new(1.55, GridUnitType.Star) });
        columns.ColumnDefinitions.Add(new ColumnDefinition());
        columns.Children.Add(grid);
        Grid.SetColumn(info, 1);
        info.Margin = new Thickness(12,0,0,0);
        columns.Children.Add(info);
        panel.Children.Add(columns);
        var close = ActionButton("关闭", dialog.Close);
        DockPanel.SetDock(close, Dock.Right);
        top.Children.Add(close);
        Dictionary<(string Root, string Flow, string Node), Output>? snapshot = null;
        long rendered = -1, batchRevision = _outputBatchRevision;
        var freeze = ActionButton("暂停刷新", () =>
        {
            snapshot = snapshot == null ? new(_lastRoundOutputs ?? _outputs) : null;
            rendered = -1;
        });
        DockPanel.SetDock(freeze, Dock.Right);
        top.Children.Add(freeze);
        top.Children.Add(count);
        KeyValuePair<(string Root, string Flow, string Node), Output>[] rows = [];
        OutputRow.Bind(grid);
        var visibleRows = new System.Collections.ObjectModel.ObservableCollection<OutputRow>();
        grid.ItemsSource = visibleRows;
        bool drawing = false;
        void Draw()
        {
            if (batchRevision != _outputBatchRevision)
            {
                batchRevision = _outputBatchRevision;
                snapshot = null;
                rendered = -1;
            }
            bool paused = snapshot != null;
            var revision = _lastRoundOutputs == null ? _outputRevision : _lastRoundRevision;
            if (rendered == revision && !paused) return;
            if (paused && rendered != -1) return;
            rendered = revision;
            var source = snapshot ?? _lastRoundOutputs ?? _outputs;
            string titleText = "流程输出   /   " + _vm?.ActiveProductRecipeName + "   /   " + (_live == "" ? "等待批次" : _live);
            var parts = source.Values.Select(v => v.Data.TrackedPartId)
                .Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().Take(2).ToArray();
            if (parts.Length == 1) titleText += "   /   工件 " + parts[0];
            if (paused) titleText += "   ·   已暂停刷新";
            if (dialog.Title != titleText) dialog.Title = titleText;
            string keyword = filter.Text.Trim();
            var before = grid.SelectedIndex >= 0 && grid.SelectedIndex < rows.Length ? rows[grid.SelectedIndex] : default;
            var previous = rows;
            // The cycle verdict is the first thing an operator looks for.
            // Keep it visible above the node stream, preserving relative order.
            rows = source.Where(p => keyword.Length == 0 || p.Value.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                || p.Value.Describe().Contains(keyword, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(p => p.Value.Summary).ToArray();
            int index = Array.FindIndex(rows, p => p.Key == before.Key);
            if (index < 0 && keyword == "")
            {
                index = Array.FindIndex(rows, p => p.Value.Summary && p.Value.Status is "NG" or "未检" or "已中断");
                if (index < 0) index = Array.FindLastIndex(rows, p => p.Value.Status is "NG" or "未检" or "已中断");
            }
            if (index < 0) index = rows.Length == 0 ? -1 : 0;
            drawing = true;
            try
            {
                for (int i = 0; i < rows.Length; i++)
                {
                    var value = rows[i].Value;
                    if (i < previous.Length && ReferenceEquals(value, previous[i].Value)) continue;
                    if (i < visibleRows.Count) visibleRows[i].Update(value);
                    else visibleRows.Add(new OutputRow(value));
                }
                while (visibleRows.Count > rows.Length) visibleRows.RemoveAt(visibleRows.Count - 1);
                grid.SelectedIndex = index;
            }
            finally { drawing = false; }
            if (grid.IsLoaded && index >= 0 &&
                (before.Value == null || before.Key != rows[index].Key || grid.ItemContainerGenerator.ContainerFromIndex(index) == null))
            {
                var selected = grid.Items[index];
                grid.Dispatcher.InvokeAsync(() =>
                {
                    if (grid.IsVisible && ReferenceEquals(grid.SelectedItem, selected))
                        grid.ScrollIntoView(selected);
                }, DispatcherPriority.Loaded);
            }
            if (index < 0) info.Text = keyword.Length == 0 ? "等待流程运行。完成后可在这里查看节点输出和变量。" : "没有匹配的节点。";
            else if (!ReferenceEquals(before.Value, rows[index].Value))
            {
                bool same = before.Key == rows[index].Key;
                double scroll = info.VerticalOffset;
                info.Text = rows[index].Value.Describe();
                if (scroll > 0) info.ScrollToVerticalOffset(same ? scroll : 0);
            }
            count.Text = $"{rows.Length} 个节点    ·    " + (paused ? "显示已暂停，不影响流程执行" :
                _lastRoundOutputs != null ? "最近完成的一轮" : "显示各节点最近一次输出");
            freeze.Content = paused ? "恢复刷新" : "暂停刷新";
        }
        grid.SelectionChanged += (_, _) =>
        {
            if (drawing || grid.SelectedIndex < 0 || grid.SelectedIndex >= rows.Length) return;
            info.Text = rows[grid.SelectedIndex].Value.Describe();
            info.ScrollToHome();
        };
        filter.TextChanged += (_, _) => { clear.IsEnabled = filter.Text.Length > 0; rendered = -1; Draw(); };
        freeze.Click += (_, _) => Draw();
        var refresh = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(260) };
        refresh.Tick += (_, _) => Draw();
        dialog.Closed += (_, _) => { refresh.Stop(); _outputsWindow = null; _refreshOutputWindow = null; };
        _refreshOutputWindow = Draw;
        dialog.Loaded += (_, _) =>
        {
            if (grid.SelectedIndex > 0 && grid.SelectedItem != null) grid.ScrollIntoView(grid.SelectedItem);
        };
        // Loaded can precede the virtualising grid's first layout. Retry once
        // after composition, without forcing a synchronous layout on every round.
        dialog.ContentRendered += OnFirstRender;
        void OnFirstRender(object? sender, EventArgs e)
        {
            dialog.ContentRendered -= OnFirstRender;
            if (!grid.IsVisible || grid.SelectedItem is not { } selected) return;
            if (grid.ItemContainerGenerator.ContainerFromItem(selected) is DataGridRow { IsVisible: true } row)
            {
                double top = row.TranslatePoint(new Point(), grid).Y;
                if (top >= 0 && top + row.ActualHeight <= grid.ActualHeight) return;
            }
            grid.ScrollIntoView(selected);
        }
        Draw();
        dialog.Show();
        refresh.Start();
    }
}
