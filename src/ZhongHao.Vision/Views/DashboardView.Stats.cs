using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Views;

public partial class DashboardView
{
    private bool _byHits, _compact;
    private string[] _headings = [];
    private readonly System.Collections.ObjectModel.ObservableCollection<string[]> _cameraRows = new();
    private static string CountText(long n) => n.ToString("#,##0");

    private void RenderSummary()
    {
        var all = Totals.All;
        BatchName.Text = _batch == "" ? "等待流程批次" : _batch;
        BatchName.ToolTip = BatchName.Text;
        BatchTitle.Text = _trialReview ? "独立试跑" : _history ? (_batch == _live ? "批次回看" : "历史批次") : "当前批次";
        BatchNote.Text = (_history ? "只读  ·  生产批次 " + (_live.Length == 0 ? "待接收" : _live) : _external ? "由流程指定" :
            ManualBatch.Length > 0 ? "手动批次" : "跟随流程");
        BatchNote.ToolTip = BatchNote.Text;
        InFlightText.Text = all.Pending == 0 ? "" : $"在途 {CountText(all.Pending)} 件";
        InFlightText.Visibility = all.Pending == 0 ? Visibility.Collapsed : Visibility.Visible;
        TotalText.Text = CountText(all.Total);
        TotalText.FontSize = all.Total < 1000000 ? 32 : 23;
        GoodText.Text = CountText(all.Good);
        BadText.Text = CountText(all.Bad);
        PendingText.Text = CountText(all.NoTest);
        CheckedText.Text = CountText(all.Checked);
        CheckedText.FontSize = all.Checked < 100000 ? 24 : all.Checked < 10000000 ? 19 : 15;
        RateText.Text = all.Ratio(all.Good)?.ToString("0.00%") ?? "—";
        BadRateText.Text = all.Ratio(all.Bad)?.ToString("0.00%") ?? "—";
        RingBase.Stroke = all.Checked == 0 ? Ink("BorderBrush") : all.Bad == 0 ? Ink("GoodInk") : Ink("DangerBrush");
        RateArc.Data = null;
        if (all.Good > 0 && all.Bad > 0)
        {
            double r = (double)all.Good / all.Checked, a = r * Math.Tau;
            var arc = new ArcSegment(new Point(74 + 61 * Math.Sin(a), 74 - 61 * Math.Cos(a)),
                new Size(61, 61), 0, r > .5, SweepDirection.Clockwise, true);
            RateArc.Data = new PathGeometry([new PathFigure(new Point(74, 13), [arc], false)]);
        }
    }

    // Every row is an immutable string array. A new row replaces the old one
    // when counters change. Bind once per cell without the reflection-based
    // indexer path and share the resulting text with tooltips and triggers.
    private sealed class ColumnValue(int index) : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
            value is string[] row && (uint)index < row.Length ? row[index] : "";
        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
            Binding.DoNothing;
    }

    private DataGridTextColumn TextColumn(string title, int index, double width, string ink = "TextBrush",
        bool alignLeft = false, double weight = 1, bool dimEmpty = false)
    {
        var style = new Style(typeof(TextBlock));
        style.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, alignLeft ? TextAlignment.Left : TextAlignment.Center));
        style.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
        style.Setters.Add(new Setter(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center));
        style.Setters.Add(new Setter(TextBlock.ForegroundProperty, Ink(ink)));
        style.Setters.Add(new Setter(FrameworkElement.ToolTipProperty, new Binding(nameof(TextBlock.Text)) { RelativeSource = RelativeSource.Self }));
        if (alignLeft) style.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(9,0,0,0)));
        if (ink == "DangerBrush")
        {
            var zero = new Trigger { Property = TextBlock.TextProperty, Value = "0" };
            zero.Setters.Add(new Setter(TextBlock.ForegroundProperty, Ink("MutedBrush")));
            style.Triggers.Add(zero);
        }
        if (dimEmpty)
        {
            var trigger = new Trigger { Property = TextBlock.TextProperty, Value = "—" };
            trigger.Setters.Add(new Setter(TextBlock.ForegroundProperty, Ink("MutedBrush")));
            style.Triggers.Add(trigger);
        }
        if (title is "判定" or "判定 / 状态")
        {
            foreach (var (text, color) in new[] { ("OK","GoodInk"), ("NG","DangerBrush"), ("未检","WarningBrush"),
                ("等待接收","AccentBrush"), ("在途","AccentBrush"), ("已中断","WarningBrush") })
            {
                var trigger = new Trigger { Property = TextBlock.TextProperty, Value = text };
                trigger.Setters.Add(new Setter(TextBlock.ForegroundProperty, Ink(color)));
                trigger.Setters.Add(new Setter(TextBlock.FontWeightProperty, FontWeights.SemiBold));
                style.Triggers.Add(trigger);
            }
        }
        return new DataGridTextColumn
        {
            Header = title, Binding = new Binding { Mode = BindingMode.OneWay, Converter = new ColumnValue(index) }, ElementStyle = style,
            Width = new DataGridLength(weight, DataGridLengthUnitType.Star), MinWidth = width
        };
    }

    private void RenderTable()
    {
        UnitAction.Content = _byHits ? "缺陷按处  ⇄" : "缺陷按件  ⇄";
        UnitAction.ToolTip = _byHits ? "点击改为按有该缺陷的产品件数统计" : "点击按检出的缺陷位置数累计";
        UnitNote.Text = (_byHits ? "累计缺陷位置" : "同一件同类缺陷计一次") + "      —  不适用";
        string[] faults = OperatorOptions.Columns(_cameras, Totals);
        string[] names = ["相机 / 工位", "检测数", "良品数", "不良品数", "未检数", ..faults];
        if (!_headings.SequenceEqual(names))
        {
            _headings = names;
            StationTable.FrozenColumnCount = 0;
            StationTable.Columns.Clear();
            for (int i = 0; i < names.Length; i++)
            {
                string color = i switch { 0 => "AccentBrush", 1 => "TextBrush", 2 => "GoodInk",
                    4 => "WarningBrush", _ => "DangerBrush" };
                double width = _compact
                    ? (i == 0 ? 146 : Math.Clamp(13 + names[i].Length * 12, 50, 220))
                    : (i == 0 ? 170 : Math.Clamp(17 + names[i].Length * 13, 62, 224));
                StationTable.Columns.Add(TextColumn(names[i], i, width, color, i == 0, i == 0 ? 1.8 : 1, i > 4));
            }
            StationTable.FrozenColumnCount = _compact ? 1 : Math.Min(5, names.Length);
        }
        var rows = new List<string[]>();
        var ids = new HashSet<string>();
        void Add(string id, string name)
        {
            if (id.Length == 0 || !ids.Add(id)) return;
            int index = Array.FindIndex(_cameras, c => c.Id == id);
            var c = Totals.Cameras.GetValueOrDefault(id) ?? new();
            string title = index < 0 ? "历史   " + (name == "" ? c.Station : name) : $"CAM {index + 1:00}    {name}";
            var counters = _byHits ? c.Hits : c.ByPart;
            string Value(string fault) => counters.TryGetValue(fault, out long n)
                ? CountText(n) : index >= 0 && _cameras[index].Faults.Contains(fault) ? "0" : "—";
            rows.Add([title, CountText(c.Total), CountText(c.Good), CountText(c.Bad), CountText(c.NoTest),
                ..faults.Select(Value)]);
        }
        foreach (var binding in _options.Stations) Add(binding.CameraId, binding.Name);
        foreach (var pair in Totals.Cameras) Add(pair.Key, pair.Value.Camera);
        if (StationTable.ItemsSource == null) StationTable.ItemsSource = _cameraRows;
        int selected = StationTable.SelectedIndex;
        for (int i = 0; i < rows.Count; i++)
        {
            if (i >= _cameraRows.Count) _cameraRows.Add(rows[i]);
            else if (!_cameraRows[i].SequenceEqual(rows[i])) _cameraRows[i] = rows[i];
        }
        while (_cameraRows.Count > rows.Count) _cameraRows.RemoveAt(_cameraRows.Count - 1);
        if (selected >= 0 && selected < rows.Count && StationTable.SelectedIndex < 0) StationTable.SelectedIndex = selected;
    }
}
