using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Views;

public partial class DashboardView
{
    private static string StationTitle(DashboardSession.Station station)
    {
        var camera = station.Get("cameraName").Trim();
        return camera == "" ? station.Name :
            camera.Equals(station.Name, StringComparison.OrdinalIgnoreCase) ||
            camera.StartsWith(station.Name + " ", StringComparison.OrdinalIgnoreCase)
                ? camera : $"{station.Name}   ·   {camera}";
    }

    private static string Describe(DashboardSession.Station s, bool detailed = true)
    {
        var text = new StringBuilder();
        text.AppendLine($"{StationTitle(s)}    {s.Result}");
        text.AppendLine(s.Get("detail"));
        if (s.Faults.Count > 0) text.AppendLine(string.Join("    ", s.Faults.Select(d => $"{d.Key} × {d.Value}")));
        foreach ((string field, string label) in new (string, string)[] {
            ("eventTime", "时间"), ("partId", "工件号"), ("slot", "格位"), ("code", "代码"),
            ("lengthMm", "自由长度 mm"), ("angleA", "A 端角度 °"), ("angleB", "B 端角度 °"),
            ("innerMm", "内径 mm"), ("outerMm", "外径 mm"), ("grindDeg", "磨面覆盖 °"),
            ("widthMinMm", "倒角最小 mm"), ("widthMedianMm", "倒角中位 mm"), ("widthMaxMm", "倒角最大 mm"),
            ("count", "候选数"), ("boxes", "候选框 xywh"), ("evidence", "依据"), ("deviceFrame", "设备帧号"), ("frameId", "采图号"),
            ("decodedText", "读码结果"), ("source", "来源"), ("imagePath", "留档路径"), ("traceFile", "追溯表") })
        {
            if (!detailed && field is "eventTime" or "partId" or "slot" or "evidence" or "deviceFrame" or "frameId"
                or "traceFile" or "imagePath" or "code" or "boxes") continue;
            if (s.Get(field) is { Length: > 0 } value) text.AppendLine($"{label}    {value}");
        }
        if (!detailed) return text.ToString().Trim();
        foreach (var (name, value) in s.Fields)
        {
            if (name.StartsWith("limit.", StringComparison.Ordinal)) text.AppendLine(value);
            if (name.StartsWith("变量 · ", StringComparison.Ordinal)) text.AppendLine($"{name}    {value}");
            if (name.StartsWith("trace.", StringComparison.Ordinal) && value != "") text.AppendLine($"{name[6..]}    {value}");
        }
        return text.ToString().Trim();
    }

    private TextBox InfoBox() => new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
        Background = Ink("CardBrush"), Foreground = Ink("TextBrush"), BorderThickness = new Thickness(0),
        VerticalContentAlignment = VerticalAlignment.Top, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(16),
        FontSize = 14, IsReadOnlyCaretVisible = true };

    private void Inspect(Tile tile)
    {
        var source = tile.Picture;
        if (!tile.Archive && DisplayShots.TryGetValue(tile.Camera, out var shot) && ReferenceEquals(source, shot.Image))
            source = ReadFullFrame?.Invoke(shot.Node, shot.Frame) ?? source;
        if ((tile.Archive || source == null) && tile.Station?.Get("imagePath") is { Length: > 0 })
        {
            ReviewImage(null, $"{tile.Number}   {tile.Title}   /   {_batch}", "", tile.Ink, null, "",
                "留档图不存在或无法读取，请核对右侧路径。", [tile.Station], 0, tile.Station.Get("partId"));
            return;
        }
        bool paired = source != null && tile.Station?.Get("imagePath") is { Length: > 0 };
        ReviewImage(null, $"{tile.Number}   {tile.Title}   /   {_batch}", $"{tile.Status}     {tile.PartLabel}   ·   打开时的画面",
            tile.Ink, source, tile.Station == null ? tile.Tip : Describe(tile.Station), tile.Placeholder,
            paired ? [tile.Station!] : null, 0, tile.Station?.Get("partId") ?? "");
    }

    private int ReviewImage(Window? owner, string title, string caption, Brush ink, ImageSource? source,
        string facts, string placeholder, DashboardSession.Station[]? gallery = null, int index = 0, string partId = "")
    {
        var body = new DockPanel { Margin = new Thickness(14) };
        var dialog = Dialog(title, body, 1260, 808);
        dialog.MinWidth = Math.Min(910, dialog.Width);
        if (owner != null) dialog.Owner = owner;
        var bar = new DockPanel { Margin = new Thickness(0,0,0,12) };
        DockPanel.SetDock(bar, Dock.Top);
        body.Children.Add(bar);
        var image = new ReviewFrame { Source = source, Stretch = Stretch.Uniform };
        var viewer = new ScrollViewer { Content = image, Background = Brushes.Black,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var info = InfoBox();
        info.Text = facts;
        info.Width = 335; info.Margin = new Thickness(12,0,0,0);
        DockPanel.SetDock(info, Dock.Right);
        body.Children.Add(info);
        var unavailable = Caption(placeholder, 18, "MutedBrush");
        var canvas = new DockPanel();
        var foot = new DockPanel { Margin = new Thickness(0,8,0,0) };
        DockPanel.SetDock(foot, Dock.Bottom);
        canvas.Children.Add(foot);
        var marks = new CheckBox { IsChecked = true, Foreground = Ink("TextBrush"),
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0,0,8,0),
            ToolTip = "按当前工位留档的坐标描边，不更改原始图片。最多显示流程提供的前 48 处。" };
        var stage = new Grid();
        stage.Children.Add(viewer);
        stage.Children.Add(unavailable);
        canvas.Children.Add(stage);
        body.Children.Add(canvas);
        double factor = 1;
        var zoomText = Caption("", 13, "MutedBrush");
        zoomText.Width = 55;
        zoomText.TextAlignment = TextAlignment.Center;
        Button? smaller = null, larger = null, fit = null;
        void Zoom(double next, Point? anchor = null)
        {
            double before = factor;
            factor = Math.Clamp(next, 1, 10);
            double width = viewer.ActualWidth, height = viewer.ActualHeight;
            var center = anchor ?? new Point(viewer.ViewportWidth / 2, viewer.ViewportHeight / 2);
            double left = (viewer.HorizontalOffset + center.X) * factor / before - center.X;
            double top = (viewer.VerticalOffset + center.Y) * factor / before - center.Y;
            zoomText.Text = image.Source == null ? "" : $"{factor:0.##}×";
            smaller!.IsEnabled = fit!.IsEnabled = image.Source != null && factor > 1;
            larger!.IsEnabled = image.Source != null && factor < 10;
            if (factor == 1)
            {
                image.Width = image.Height = double.NaN;
                viewer.HorizontalScrollBarVisibility = viewer.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
                viewer.ScrollToHome();
                return;
            }
            viewer.HorizontalScrollBarVisibility = viewer.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            image.Width = width * factor; image.Height = height * factor;
            viewer.ScrollToHorizontalOffset(Math.Max(0, left));
            viewer.ScrollToVerticalOffset(Math.Max(0, top));
        }
        viewer.PreviewMouseWheel += (_, e) =>
        {
            if (image.Source == null) return;
            Zoom(e.Delta > 0 ? factor * 1.25 : factor / 1.25, e.GetPosition(viewer));
            e.Handled = true;
        };
        Point? origin = null;
        double startX = 0, startY = 0;
        image.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2) { Zoom(factor == 1 ? 2 : 1, e.GetPosition(viewer)); e.Handled = true; return; }
            if (factor <= 1 || !image.CaptureMouse()) return;
            origin = e.GetPosition(viewer);
            startX = viewer.HorizontalOffset; startY = viewer.VerticalOffset;
            image.Cursor = System.Windows.Input.Cursors.SizeAll;
            e.Handled = true;
        };
        image.MouseMove += (_, e) =>
        {
            if (origin is not { } p || !image.IsMouseCaptured) return;
            var now = e.GetPosition(viewer);
            viewer.ScrollToHorizontalOffset(startX + p.X - now.X);
            viewer.ScrollToVerticalOffset(startY + p.Y - now.Y);
        };
        image.MouseLeftButtonUp += (_, _) => image.ReleaseMouseCapture();
        image.LostMouseCapture += (_, _) => { origin = null; image.Cursor = null; };
        var locate = ActionButton("定位候选", () =>
        {
            if (image.Count == 0 || image.Source == null) return;
            marks.IsChecked = true;
            image.ShowMarks(true);
            var r = image.LocateNext();
            double scale = Math.Min(viewer.ActualWidth / image.Source.Width, viewer.ActualHeight / image.Source.Height);
            double fitScale = Math.Min(viewer.ActualWidth / (image.Source.Width * r.Width * scale),
                                       viewer.ActualHeight / (image.Source.Height * r.Height * scale));
            Zoom(Math.Clamp(fitScale / 3, 1, 10));
            viewer.UpdateLayout();
            var target = image.TranslatePoint(new Point(image.ActualWidth * (r.X + r.Width / 2),
                image.ActualHeight * (r.Y + r.Height / 2)), viewer);
            viewer.ScrollToHorizontalOffset(viewer.HorizontalOffset + target.X - viewer.ActualWidth / 2);
            viewer.ScrollToVerticalOffset(viewer.VerticalOffset + target.Y - viewer.ActualHeight / 2);
            marks.Content = $"候选框 {image.FocusedIndex + 1}/{image.Count}";
        });
        locate.ToolTip = "按顺序放大并居中显示每一处候选框，当前框为青色";
        marks.Click += (_, _) =>
        {
            image.ShowMarks(marks.IsChecked == true);
            if (marks.IsChecked != true) marks.Content = $"候选框 {image.Count} 处";
        };
        var reviewStop = ReviewStopButton();
        DockPanel.SetDock(reviewStop, Dock.Right);
        foot.Children.Add(reviewStop);
        foot.Children.Add(marks);
        foot.Children.Add(locate);
        var guide = Caption("滚轮缩放，放大后拖动平移，双击放大或还原", 13, "MutedBrush");
        guide.HorizontalAlignment = HorizontalAlignment.Right;
        guide.VerticalAlignment = VerticalAlignment.Center;
        foot.Children.Add(guide);
        void Right(FrameworkElement control)
        {
            DockPanel.SetDock(control, Dock.Right);
            bar.Children.Add(control);
        }
        var exit = ActionButton("关闭", dialog.Close);
        exit.IsCancel = true;
        Right(exit);
        Right(fit = ActionButton("适应", () => Zoom(1)));
        Right(larger = ActionButton("放大 ＋", () => Zoom(factor * 1.5)));
        Right(zoomText);
        Right(smaller = ActionButton("缩小 －", () => Zoom(factor / 1.5)));
        var headline = Caption(caption, 16);
        headline.Foreground = ink;
        Button? previous = null, next = null;
        var page = Caption("", 14);
        page.Margin = new Thickness(12,6,4,6);
        // Pin the pair from the opening frame. A later acquisition must not change
        // either the source or the region coordinates under the operator's cursor.
        bool paired = source != null && gallery is { Length: 1 };
        bool showProcessed = paired;
        ImageSource? pinnedArchive = null;
        Size pinnedSize = default;
        Button? switchView = null;
        if (paired)
        {
            switchView = ActionButton("看留档图", () =>
            {
                showProcessed = !showProcessed;
                Select(0);
            });
            switchView.ToolTip = "对照打开时的处理图和同一采图号的留档图";
            Right(switchView);
        }
        if (gallery is { Length: > 1 })
        {
            previous = ActionButton("上一张", () => Select(index - 1));
            next = ActionButton("下一张", () => Select(index + 1));
            previous.ToolTip = "查看上一个工位的留档图（←）";
            next.ToolTip = "查看下一个工位的留档图（→）";
            Right(next); Right(page); Right(previous);
            dialog.PreviewKeyDown += (_, e) =>
            {
                if (e.Key is not (System.Windows.Input.Key.Left or System.Windows.Input.Key.Right) || info.IsKeyboardFocusWithin) return;
                Select(index + (e.Key == System.Windows.Input.Key.Left ? -1 : 1));
                e.Handled = true;
            };
        }
        void Select(int at)
        {
            if (switchView != null) switchView.Content = showProcessed ? "看留档图" : "看处理图";
            if (showProcessed)
            {
                image.Source = source;
                image.SetRegions("", default);
                headline.Text = caption;
                info.Text = facts;
                info.ScrollToHome();
            }
            else if (gallery != null)
            {
                if (at < 0 || at >= gallery.Length) return;
                index = at;
                var station = gallery[index];
                if (paired)
                {
                    image.Source = pinnedArchive ??= ReadArchive(station.Get("imagePath"), 4096, out pinnedSize);
                    unavailable.Text = "留档图不存在或无法读取，请核对右侧路径。";
                }
                else image.Source = ReadArchive(station.Get("imagePath"), 4096, out pinnedSize);
                image.SetRegions(station.Get("boxes"), pinnedSize);
                image.ShowMarks(marks.IsChecked == true);
                bool partial = int.TryParse(station.Get("count"), out int total) && total > image.Count;
                marks.Content = partial ? $"候选框 {image.Count} 处（共 {total}）" : $"候选框 {image.Count} 处";
                locate.Content = image.Count > 1 ? "逐处定位" : "定位候选";
                headline.Text = (paired ? "留档图   ·   " : "") + $"{StationTitle(station)}   {station.Result}   ·   {partId}";
                headline.Foreground = Ink(station.Result switch { "NG" => "DangerBrush", "OK" => "GoodInk", _ => "WarningBrush" });
                info.Text = Describe(station);
                info.ScrollToHome();
                page.Text = $"{index + 1} / {gallery.Length}";
                if (previous != null) previous.IsEnabled = index > 0;
                if (next != null) next.IsEnabled = index + 1 < gallery.Length;
            }
            marks.Visibility = locate.Visibility = Visible(image.Count > 0);
            guide.Visibility = Visible(image.Source != null);
            viewer.Visibility = Visible(image.Source != null);
            unavailable.Visibility = Visible(image.Source == null);
            Zoom(1);
        }
        headline.TextWrapping = TextWrapping.NoWrap;
        headline.TextTrimming = TextTrimming.CharacterEllipsis;
        bar.Children.Add(headline);
        Select(index);
        dialog.ShowDialog();
        return index;
    }

    // Modal inspection windows keep the same stop command within reach while
    // the underlying run continues. Never start a new run from a review window.
    private Button ReviewStopButton()
    {
        var button = ActionButton("", () =>
        {
            if (StopAction.Visibility == Visibility.Visible && !_disposed) Navigate?.Invoke(nameof(StopAction));
        });
        button.Foreground = button.BorderBrush = Ink("DangerBrush");
        button.SetBinding(ContentControl.ContentProperty, new System.Windows.Data.Binding("Text") { Source = StopLabel });
        button.SetBinding(VisibilityProperty, new System.Windows.Data.Binding("Visibility") { Source = StopAction });
        button.SetBinding(ToolTipProperty, new System.Windows.Data.Binding("ToolTip") { Source = StopAction });
        return button;
    }

    private void Details()
    {
        if (Db is not { } db || _batch == "") return;
        string batch = _batch;
        var body = new DockPanel { Margin = new Thickness(16) };
        var dialog = Dialog($"逐件明细   /   {batch}", body, 1310, 760);
        dialog.MinWidth = Math.Min(1010, dialog.Width);
        var bar = new DockPanel { Margin = new Thickness(0,0,0,14) };
        DockPanel.SetDock(bar, Dock.Top); body.Children.Add(bar);
        var info = InfoBox();
        var side = new DockPanel { Width = 396, Margin = new Thickness(12,0,0,0) };
        DockPanel.SetDock(side, Dock.Right);
        body.Children.Add(side);
        var detailStop = ReviewStopButton();
        DockPanel.SetDock(detailStop, Dock.Right);
        bar.Children.Add(detailStop);
        var picker = new DockPanel { Margin = new Thickness(0,0,0,9) };
        DockPanel.SetDock(picker, Dock.Top);
        side.Children.Add(picker);
        var options = new DockPanel { Margin = new Thickness(1,1,0,6) };
        DockPanel.SetDock(options, Dock.Top);
        side.Children.Add(options);
        var verbose = new CheckBox { Content = "完整参数", Foreground = Ink("TextBrush"),
            ToolTip = "显示采图号、原始测量依据、变量和留档路径", VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(verbose, Dock.Right);
        options.Children.Add(verbose);
        var selectedCaption = Caption("工件概览", 14, "AccentBrush");
        options.Children.Add(selectedCaption);
        side.Children.Add(info);
        const string anyNg = "含工位 NG";
        var state = new ComboBox { Width = 116, ItemsSource = new[] { "全部判定", "NG", "未检", "OK", "在途", anyNg },
            ToolTip = "NG 按整件判定筛选。含工位 NG 查询任何一站有 NG 的工件，包括整件未检和在途。", SelectedIndex = 0 };
        var archive = new ComboBox { MinWidth = 105, ToolTip = "选择该件有留档图的工位" };
        DashboardSession.Station[] saved = [];
        string currentId = "";
        DashboardSession.Part? selection = null;
        bool reviewing = false, changing = false;
        Action? catchUp = null;
        var open = ActionButton("查看留档图", () =>
        {
            if (archive.SelectedIndex < 0 || archive.SelectedIndex >= saved.Length) return;
            reviewing = true;
            try
            {
                archive.SelectedIndex = ReviewImage(dialog, $"留档复核   /   {batch}   /   {currentId}", "", Ink("TextBrush"),
                    null, "", "留档图不存在或无法读取，请核对右侧路径。", saved, archive.SelectedIndex, currentId);
            }
            finally { reviewing = false; catchUp?.Invoke(); }
        });
        DockPanel.SetDock(open, Dock.Right);
        picker.Children.Add(open);
        picker.Children.Add(archive);
        object? lastFilter = null;
        string? PreferredResult() => (state.SelectedItem as string) switch
        {
            anyNg or "NG" => "NG", "未检" => "未检", _ => null
        };
        void SelectArchives(DashboardSession.Part? part)
        {
            changing = true;
            selection = part;
            string? prior = archive.SelectedIndex >= 0 && archive.SelectedIndex < saved.Length
                ? saved[archive.SelectedIndex].Name : null;
            bool keep = part != null && currentId == part.Id && Equals(lastFilter, state.SelectedItem);
            lastFilter = state.SelectedItem;
            currentId = part?.Id ?? "";
            saved = part?.Stations.Values.Where(s => s.Get("imagePath").Length > 0).OrderBy(s => s.Name).ToArray() ?? [];
            var labels = saved.Select(s => $"{StationTitle(s)}   {s.Result}").ToList();
            int selected = Array.FindIndex(saved, s => s.Name == prior);
            // Prefer the requested result on entry. Do not switch stations again
            // while the operator is viewing a different image of the same part.
            if ((!keep || selected < 0) && PreferredResult() is { } desired)
            {
                selected = Array.FindIndex(saved, s => s.Result == desired);
                if (selected < 0 && saved.Length > 0)
                {
                    selected = labels.Count;
                    labels.Add($"{desired} 工位未留图，可选其他站");
                }
            }
            if (labels.Count == 0) labels.Add(part == null ? "未选择工件" : "该件无留档图");
            archive.ItemsSource = labels;
            archive.SelectedIndex = Math.Max(0, selected);
            archive.IsEnabled = saved.Length > 0;
            changing = false;
            ShowFacts();
        }
        void ShowFacts()
        {
            if (changing) return;
            var station = archive.SelectedIndex >= 0 && archive.SelectedIndex < saved.Length ? saved[archive.SelectedIndex] : null;
            open.IsEnabled = station != null;
            selectedCaption.Text = station == null ? "工件概览" : $"留档 {archive.SelectedIndex + 1}/{saved.Length}    ·    {station.Name} 优先显示";
            verbose.IsEnabled = selection != null;
            if (selection is not { } p) return;
            string heading = p.Summary.StartsWith(p.Id, StringComparison.Ordinal) ? p.Summary : $"{p.Id}\n{p.Summary}";
            var ordered = p.Stations.Values.OrderBy(x => x == station || station == null && x.Result == PreferredResult()
                    ? 0 : x.Result == "OK" ? 2 : 1)
                .ThenBy(x => x.Order).Select(s => Describe(s, verbose.IsChecked == true));
            info.Text = heading + "\n\n" + string.Join("\n\n", ordered);
            if (info.VerticalOffset > 0) info.ScrollToHome();
        }
        archive.SelectionChanged += (_, _) => ShowFacts();
        verbose.Click += (_, _) => ShowFacts();
        var grid = new DataGrid { CanUserSortColumns = false, SelectionUnit = DataGridSelectionUnit.FullRow,
            SelectionMode = DataGridSelectionMode.Single, RowHeight = 34, EnableRowVirtualization = true };
        VirtualizingPanel.SetVirtualizationMode(grid, VirtualizationMode.Recycling);
        VirtualizingPanel.SetCacheLength(grid, new VirtualizationCacheLength(0.15, 0.15));
        grid.MouseDoubleClick += (_, e) =>
        {
            if (open.IsEnabled && e.OriginalSource is DependencyObject target &&
                ItemsControl.ContainerFromElement(grid, target) is DataGridRow)
                open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        };
        body.Children.Add(grid);
        string[] titles = ["工件号", "判定", "格位", "已记录站数", "更新时间", "异常工位"];
        // Keep judgement and abnormal stations in the initial viewport on narrow screens.
        foreach (int i in new[] { 0, 1, 5, 3, 2, 4 })
            grid.Columns.Add(TextColumn(titles[i], i, i switch { 0 => 239, 3 => 92, 4 => 156, 5 => 144, _ => 60 },
                i == 0 ? "AccentBrush" : "TextBrush", i == 0, i switch { 0 => 3.15, 4 => 2.05, 5 => 1.8, _ => 1 }));
        var header = Caption("", 14);
        System.Windows.Automation.AutomationProperties.SetName(state, "按判定筛选");
        System.Windows.Automation.AutomationProperties.SetName(archive, "留档工位");
        var search = new TextBox { Width = 148, Style = (Style)FindResource("IoField"), MaxLength = 64,
            ToolTip = "按完整工件号或其中一部分查找", Margin = new Thickness(8,0,10,0) };
        System.Windows.Automation.AutomationProperties.SetName(search, "工件号搜索");
        var filters = new StackPanel { Orientation = Orientation.Horizontal };
        bar.Children.Insert(0, filters);
        filters.Children.Add(state);
        var defects = ActionButton("只看整件 NG", () => state.SelectedIndex = state.SelectedIndex == 1 ? 0 : 1);
        defects.ToolTip = "仅查看整件判定为 NG 的工件。切换筛选不会改变批次统计。";
        var stationDefects = ActionButton(anyNg, () =>
            state.SelectedItem = Equals(state.SelectedItem, anyNg) ? state.Items[0] : anyNg);
        stationDefects.ToolTip = state.ToolTip;
        foreach (var b in new[] { defects, stationDefects })
        {
            b.MinWidth = b == defects ? 94 : 88;
            b.Padding = new Thickness(8,4,8,4);
            filters.Children.Add(b);
        }
        filters.Children.Add(new TextBlock { Text = "工件号", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14,0,0,0) });
        filters.Children.Add(search);
        bool exact = false, restoringFilter = false;
        int? beforeTracking = null;
        void SetTrackingFilter(int index)
        {
            restoringFilter = true;
            try { state.SelectedIndex = index; }
            finally { restoringFilter = false; }
        }
        var one = new Button { Content = "只看此件", Style = (Style)FindResource("Action") };
        one.Margin = new Thickness(0,0,9,0);
        one.Padding = new Thickness(8,4,8,4);
        one.MinWidth = 74;
        filters.Children.Add(one);
        void FitToolbar()
        {
            bool wrap = bar.ActualWidth < (detailStop.IsVisible ? 1290 : 1180);
            DockPanel.SetDock(filters, wrap ? Dock.Top : Dock.Left);
            filters.Margin = new Thickness(0,0,0,wrap ? 8 : 0);
        }
        bar.SizeChanged += (_, _) => FitToolbar();
        detailStop.IsVisibleChanged += (_, _) => FitToolbar();
        void SearchMode()
        {
            bool filtered = search.Text.Length > 0;
            one.Content = filtered ? "清空搜索" : "只看此件";
            one.IsEnabled = filtered || selection != null;
            one.ToolTip = filtered ? "移除工件号条件，保留判定筛选" : "精确查找选中件，自动刷新时不跳到其他工件";
            search.ToolTip = filtered ? search.Text : "按完整工件号或其中一部分查找，按回车立即查询";
        }
        var follow = new CheckBox { Content = "自动刷新", IsChecked = true, VerticalAlignment = VerticalAlignment.Center,
            Foreground = Ink("TextBrush"), Margin = new Thickness(8,0,6,0), ToolTip = "只在第一页跟随更新。翻页或取消勾选可暂停。" };
        DockPanel.SetDock(follow, Dock.Right);
        bar.Children.Add(follow);
        var typing = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(230) };
        long rendered = -1;
        bool drawing = false;
        int page = 0;
        const int size = 100;
        ProductionStore.ReviewRow[] parts = [];
        string? shownRevision = null;
        var cache = new Dictionary<string, ProductionStore.ReviewRow>();
        var rows = new System.Collections.ObjectModel.ObservableCollection<string[]>();
        grid.ItemsSource = rows;
        var next = ActionButton("下一页", () => page++);
        var prev = ActionButton("上一页", () => page--);
        next.Click += (_, _) => Update();
        prev.Click += (_, _) => Update();
        var close = ActionButton("关闭", dialog.Close);
        close.IsCancel = true;
        foreach (var b in new[] { close, next, prev, ActionButton("刷新", () => Update(keep: true)) })
        {
            DockPanel.SetDock(b, Dock.Right); bar.Children.Add(b);
        }
        bar.Children.Add(header);
        void Update(bool live = false, bool keep = false, bool locate = false)
        {
            if (_batch != batch && _batch.Length != 0)
            {
                batch = _batch;
                dialog.Title = $"逐件明细   /   {batch}";
                page = 0;
                keep = live = false;
                cache.Clear();
                search.Clear();
                typing.Stop();
                SelectArchives(null);
            }
            var prior = (keep || live && (grid.SelectedIndex > 0 || grid.IsKeyboardFocusWithin ||
                    archive.IsKeyboardFocusWithin || info.IsKeyboardFocusWithin || verbose.IsKeyboardFocusWithin))
                && grid.SelectedIndex >= 0 && grid.SelectedIndex < parts.Length ? parts[grid.SelectedIndex].Id : null;
            var offset = info.VerticalOffset;
            bool stationFilter = Equals(state.SelectedItem, anyNg);
            string? status = (state.SelectedItem as string) switch { "全部判定" or anyNg => null, "在途" => "", var value => value };
            long total;
            var previous = parts;
            int previousPage = page;
            string? anchor = live || locate || keep ? prior : null;
            (parts, total, page) = db.Search(batch, status, search.Text.Trim(), page, size, cache, exact, anchor, stationNg: stationFilter);
            if (previousPage != page) live = false;
            rendered = _revision;
            long pages = Math.Max(1, (total + size - 1) / size);
            prev.IsEnabled = page > 0;
            next.IsEnabled = page + 1 < pages;
            header.Text = $"{total:N0} 件    ·    第 {page + 1} / {pages} 页";
            static string[] Values(ProductionStore.ReviewRow p)
            {
                string when = DateTimeOffset.TryParse(p.Time, out var at) ? at.ToLocalTime().ToString("MM-dd HH:mm:ss.fff") : p.Time;
                string status = string.Join("  ", new[]
                {
                    p.Ng.Length == 0 ? "" : "NG " + string.Join("、", p.Ng),
                    p.Untested.Length == 0 ? "" : "未检 " + string.Join("、", p.Untested)
                }.Where(v => v.Length > 0));
                return [p.Id, p.Verdict == "" ? "在途" : p.Verdict, p.Slot, p.Recorded.ToString(), when, status];
            }
            int index = prior == null ? 0 : Math.Max(0, Array.FindIndex(parts, p => p.Id == prior));
            drawing = true;
            try
            {
                // Keep untouched rows and their containers when one new result arrives.
                if (!live)
                {
                    // Publish a complete page in one change. Clearing and adding
                    // 100 bound rows one at a time stalls input during filtering.
                    rows = new(parts.Select(Values));
                    grid.ItemsSource = rows;
                }
                else
                {
                    var before = previous.ToList();
                    for (int i = 0; i < parts.Length; i++)
                    {
                        var part = parts[i];
                        if (i < before.Count && before[i] == part) continue;
                        int old = before.FindIndex(i, p => p.Id == part.Id);
                        if (old == i)
                        {
                            before[i] = part;
                            rows[i] = Values(part);
                        }
                        else
                        {
                            if (old >= 0) { before.RemoveAt(old); rows.RemoveAt(old); }
                            before.Insert(i, part);
                            rows.Insert(i, Values(part));
                        }
                    }
                    while (rows.Count > parts.Length) rows.RemoveAt(rows.Count - 1);
                }
                grid.SelectedIndex = parts.Length == 0 ? -1 : index;
            }
            finally { drawing = false; }
            follow.IsEnabled = page == 0;
            follow.Content = page == 0 ? "自动刷新" : "翻页暂停";
            follow.ToolTip = page == 0 ? "跟随最新结果，选中旧件时保持工件号。" : "已保留当前页。返回第一页可跟随最新结果。";
            if (parts.Length == 0)
            {
                SelectArchives(null);
                info.Text = search.Text.Length != 0 || status != null || stationFilter ? "没有符合筛选条件的工件。" : "当前批次暂无工件。";
            }
            else
            {
                if (!live || shownRevision != parts[index].Revision)
                {
                    ShowSelected();
                    if (offset > 0 && prior != null && parts[index].Id == prior) info.ScrollToVerticalOffset(offset);
                }
                if (!live && grid.IsLoaded)
                {
                    var selected = grid.Items[index];
                    // Let WPF finish the pending layout, and never scroll a new
                    // selection back to an item on the previous page.
                    grid.Dispatcher.InvokeAsync(() =>
                    {
                        if (grid.IsVisible && ReferenceEquals(grid.SelectedItem, selected))
                            grid.ScrollIntoView(selected);
                    }, DispatcherPriority.Loaded);
                }
            }
            SearchMode();
        }
        void ShowSelected()
        {
            int i = grid.SelectedIndex;
            if (i < 0 || i >= parts.Length) return;
            var row = parts[i];
            shownRevision = row.Revision;
            // A retake during a paused review must never combine the old list
            // verdict with a new image. Resolve only the exact selected version.
            var part = db.Review(batch, row);
            SelectArchives(part);
            if (part == null) info.Text = $"工件 {row.Id} 的记录已有更新，请点「刷新」后复核。";
            SearchMode();

        }
        grid.SelectionChanged += (_, _) => { if (!drawing) ShowSelected(); };
        one.Click += (_, _) =>
        {
            if (search.Text.Length > 0)
            {
                int restore = beforeTracking ?? state.SelectedIndex;
                search.Clear();
                typing.Stop();
                SetTrackingFilter(restore);
                page = 0;
                Update(keep: true, locate: true);
            }
            else if (selection != null)
            {
                search.Text = selection.Id;
                exact = true;
                // Keep following the part across judgement changes and restore
                // the previous list when the operator returns from single-part mode.
                beforeTracking = state.SelectedIndex;
                SetTrackingFilter(0);
                Filter();
            }
            search.Focus();
            search.SelectAll();
        };
        void Filter() { typing.Stop(); page = 0; Update(); }
        state.SelectionChanged += (_, _) =>
        {
            defects.Content = state.SelectedIndex == 1 ? "看全部" : "只看整件 NG";
            stationDefects.Content = Equals(state.SelectedItem, anyNg) ? "看全部" : anyNg;
            if (restoringFilter) return;
            beforeTracking = null;
            Filter();
        };
        search.TextChanged += (_, _) =>
        {
            exact = false;
            beforeTracking = null;
            SearchMode();
            typing.Stop();
            typing.Start();
        };
        search.KeyDown += (_, e) =>
        {
            if (e.Key != System.Windows.Input.Key.Enter) return;
            e.Handled = true;
            Filter();
        };
        dialog.ContentRendered += (_, _) => search.Focus();
        typing.Tick += (_, _) => Filter();
        void RefreshDetails()
        {
            if (rendered == _revision || _disposed || _session?.Storage != db) return;
            if (reviewing || archive.IsDropDownOpen || typing.IsEnabled || page != 0 || follow.IsChecked != true)
            {
                if (batch != _batch) dialog.Title = $"逐件明细   /   {batch}  ·  已切换到 {_batch}，点刷新跟随";
                return;
            }
            try { Update(live: true); }
            catch (Exception ex)
            {
                follow.IsChecked = false;
                header.Text = "刷新失败 · " + ex.Message;
            }
        }
        catchUp = RefreshDetails;
        follow.Checked += (_, _) => RefreshDetails();
        archive.DropDownClosed += (_, _) => RefreshDetails();
        Update();
        DetailRefresh += RefreshDetails;
        try { dialog.ShowDialog(); }
        finally { DetailRefresh -= RefreshDetails; typing.Stop(); }
    }
}
