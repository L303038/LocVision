using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Views;

public partial class DashboardView
{
    private sealed record Editor(TextBox Title, ComboBox Camera, ComboBox Node, ComboBox Metric, TextBlock Position)
    {
        internal MonitorBinding Read() => new(Title.Text.Trim(), (Camera.SelectedItem as MonitorCamera)?.Id ?? "",
            (Node.SelectedItem as MonitorSource)?.Id ?? "", Metric.SelectedValue as string ?? "");
    }
    private readonly List<Editor> _editors = [];
    private bool _editing;
    private static readonly MonitorCamera Empty = new("", "暂不绑定", "", [new("", "等待绑定相机")], []);

    private void BeginSettings()
    {
        DrawSettings(_options.Stations);
    }

    private void Count_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_editing || StationCount.SelectedItem is not int count) return;
        var entries = _editors.Select(x => x.Read()).Take(count).ToList();
        while (entries.Count < count)
        {
            var camera = _cameras.FirstOrDefault(c => entries.All(b => b.CameraId != c.Id));
            entries.Add(new(camera?.Name ?? $"工位 {entries.Count + 1:00}", camera?.Id ?? ""));
        }
        DrawSettings(entries);
    }

    private void DrawSettings(List<MonitorBinding> rows)
    {
        _editing = true;
        try
        {
            _editors.Clear();
            BindingRows.Children.Clear();
            StationCount.SelectedItem = rows.Count;
            for (int i = 0; i < rows.Count; i++)
            {
                int at = i;
                var entry = rows[i];
                var row = new Grid { Height = 56, Background = Ink(i % 2 == 0 ? "CardBrush" : "WindowBrush") };
                BindingRows.Children.Add(row);
                foreach (var w in new GridLength[] { new(85), new(.9, GridUnitType.Star), new(1, GridUnitType.Star), new(1.25, GridUnitType.Star), new(.92, GridUnitType.Star), new(86) })
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = w });
                void Place(FrameworkElement control, int col)
                {
                    control.Margin = new Thickness(9, 0, 9, 0);
                    control.VerticalAlignment = VerticalAlignment.Center;
                    Grid.SetColumn(control, col); row.Children.Add(control);
                }
                var position = new TextBlock { FontWeight = FontWeights.SemiBold };
                Place(position, 0);
                var name = new TextBox { Style = (Style)FindResource("IoField"), Text = entry.Name, MaxLength = 60 };
                var cameras = new ComboBox { ItemsSource = new[] { Empty }.Concat(_cameras), MinHeight = 32 };
                var sources = new ComboBox { MinHeight = 32 };
                var selected = _cameras.FirstOrDefault(c => c.Id == entry.CameraId) ?? Empty;
                var metric = new ComboBox { MinHeight = 32, DisplayMemberPath = "Value", SelectedValuePath = "Key" };
                void Pick(MonitorCamera camera, string node, string field = "")
                {
                    metric.ItemsSource = OperatorMetric.Options(_last.GetValueOrDefault(camera.Id)?.Station, field);
                    metric.SelectedValue = field;
                    metric.IsEnabled = camera != Empty;
                    sources.ItemsSource = camera.Sources;
                    sources.SelectedItem = camera.Sources.FirstOrDefault(x => x.Id == node) ?? camera.Sources[0];
                    sources.IsEnabled = camera.Sources.Length > 1;
                    cameras.ToolTip = camera == Empty ? "该位置保留空位，不产生检测数据。" : camera.Name;
                }
                cameras.SelectedItem = selected;
                Pick(selected, entry.NodeId, entry.Metric);
                cameras.SelectionChanged += (_, _) =>
                {
                    if (cameras.SelectedItem is not MonitorCamera value) return;
                    if (name.Text == selected.Name || name.Text == "" || name.Text == $"工位 {at + 1:00}")
                        name.Text = value == Empty ? $"工位 {at + 1:00}" : value.Name;
                    selected = value;
                    Pick(value, "");
                    ValidateStations();
                };
                name.TextChanged += (_, _) => ValidateStations();
                _editors.Add(new(name, cameras, sources, metric, position));
                Place(name, 1); Place(cameras, 2); Place(sources, 3); Place(metric, 4);
                var move = new StackPanel { Orientation = Orientation.Horizontal };
                foreach (int offset in new[] { -1, 1 })
                {
                    var button = new Button { Content = offset < 0 ? "\uE70E" : "\uE70D", ToolTip = offset < 0 ? "上移" : "下移",
                        FontFamily = new FontFamily("Segoe MDL2 Assets"), Style = (Style)FindResource("Bare"),
                        Width = 32, Height = 30, IsEnabled = i + offset >= 0 && i + offset < rows.Count };
                    button.Click += (_, _) =>
                    {
                        var entries = _editors.Select(x => x.Read()).ToList();
                        int other = at + offset;
                        (entries[other], entries[at]) = (entries[at], entries[other]);
                        DrawSettings(entries);
                        _editors[other].Title.BringIntoView();
                    };
                    move.Children.Add(button);
                }
                Place(move, 5);
            }
        }
        finally { _editing = false; }
        ValidateStations();
    }

    // Let the operator temporarily swap cameras, but mark both ends of a duplicate
    // while editing and prevent incomplete bindings from reaching the dashboard.
    private Control? ValidateStations()
    {
        if (_editing) return null;
        var used = new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
        Control? problem = null;
        string message = $"{_vm?.ActiveProductRecipeName}   ·   可用相机 {_cameras.Length} 台";
        void Mark(int i, string reason)
        {
            _editors[i].Position.Text = $"{i + 1:00} {reason}";
            _editors[i].Position.Foreground = Ink("DangerBrush");
        }
        for (int i = 0; i < _editors.Count; i++)
        {
            var editor = _editors[i];
            var row = editor.Read();
            editor.Position.Text = $"  {i + 1:00}";
            editor.Position.Foreground = Ink("AccentBrush");
            if (row.Name.Length == 0)
            {
                Mark(i, "缺名称");
                if (problem == null) message = $"第 {i + 1} 行请填写工位名称。";
                problem ??= editor.Title;
            }
            if (row.CameraId.Length == 0 || used.TryAdd(row.CameraId, i)) continue;
            int first = used[row.CameraId];
            Mark(first, "重复");
            Mark(i, "重复");
            if (problem == null) message = $"第 {first + 1}、{i + 1} 行相机重复，请更换其中一台或选择「暂不绑定」。";
            problem ??= editor.Camera;
        }
        SettingsTitle.SetResourceReference(ForegroundProperty, problem == null ? "MutedBrush" : "DangerBrush");
        SettingsTitle.Text = message;
        return problem;
    }

    private void Default_Click(object sender, RoutedEventArgs e)
    {
        var rows = OperatorOptions.Defaults(_cameras);
        if (rows.Count == 0) rows.Add(new("工位 01", ""));
        DrawSettings(rows);
    }
    private void CancelSettings_Click(object sender, RoutedEventArgs e) => ShowPage(Overview);
    private void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        if (!_idle) return;
        if (ValidateStations() is { } target)
        {
            target.Focus(); target.BringIntoView();
            return;
        }
        var entries = _editors.Select(x => x.Read()).ToList();
        var next = new OperatorOptions { ManualBatch = _options.ManualBatch, Stations = entries };
        try { OperatorOptions.Save(_optionsFile, next); }
        catch (Exception ex) { SettingsTitle.Text = $"工位未保存。{ex.Message}"; return; }
        foreach (var row in entries)
            if (!_options.Stations.Any(x => x.CameraId == row.CameraId && x.NodeId == row.NodeId))
                SelectSource(row);
        _useDefaults = false;
        _options = next;
        ShowPage(Overview);
        RefreshAll();
        Status($"已保存 {entries.Count} 个显示位置，已绑定 {entries.Count(x => x.CameraId.Length > 0)} 台相机。");
    }
}
