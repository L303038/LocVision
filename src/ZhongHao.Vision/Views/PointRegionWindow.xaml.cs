using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Views;

public partial class PointRegionWindow : Window
{
    private sealed record Entry(string Name, string Status);
    private readonly PointRegionStore _store;
    private readonly BitmapSource? _current;
    private readonly string _currentSource;
    private readonly bool _positionBase;
    private readonly string _initialPoint;
    private readonly bool _scale;
    private readonly List<string> _names;
    private readonly HashSet<string> _saved;
    private PointRegionDocument? _baseline;
    private string _point = "", _source = "";
    private bool _changing = true, _imageChanged, _pinned, _loaded;
    private bool Dirty => _loaded && (_baseline != Surface.Document || _imageChanged ||
        _pinned != (RememberImage.IsChecked == true) || Surface.Pending);
    internal string SelectedPoint => _point;
    internal bool Saved { get; private set; }

    internal PointRegionWindow(PointRegionStore store, string initial, bool ignore, bool scale,
        BitmapSource? current, string currentSource, IEnumerable<string> pointNames,bool positionBase=false)
    {
        _store = store;
        _current = current;
        _currentSource = currentSource;
        _positionBase=positionBase;
        _initialPoint = initial;
        _scale = scale;
        _saved = new(store.Names(), StringComparer.OrdinalIgnoreCase);
        _names = (store.IsSingle ? _saved.AsEnumerable() : _saved.Concat(pointNames))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p.Length).ThenBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
        if (!store.IsSingle && initial.Length > 0 && !_names.Contains(initial, StringComparer.OrdinalIgnoreCase))
            _names.Insert(0, initial);
        if (_names.Count == 0) _names.Add("a1");
        InitializeComponent();
        NewButton.IsEnabled = !store.IsSingle;
        CurrentImageButton.IsEnabled = _current != null;
        if (_positionBase)
        {
            CurrentImageButton.Content="使用基准图";
            CurrentImageButton.ToolTip="切换到本定位使用的画图基准。保存点位时可将它作为底图。";
        }
        Surface.Changed += RenderControls;
        Surface.Hint += message => Note(message, true);
        Surface.Notice += message => Note(message);
        Surface.Coordinates += message => Coords.Text = message;
        (ignore ? IgnoreButton : DetectionButton).IsChecked = true;
        Surface.Choose(ignore, RegionPen.Select);
        _changing = false;
        LoadPoint(_names.FirstOrDefault(p => p.Equals(initial, StringComparison.OrdinalIgnoreCase)) ?? _names[0]);
        Filter();
    }

    private void Filter()
    {
        _changing = true;
        string filter = SearchBox.Text.Trim();
        var items = _names.Where(p => p.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .Select(p => new Entry(p, EntryStatus(p))).ToArray();
        CountText.Text = $"点位 · {items.Length}";
        PointList.ItemsSource = items;
        PointList.SelectedItem = items.FirstOrDefault(p => p.Name == _point);
        if (PointList.SelectedItem != null) PointList.ScrollIntoView(PointList.SelectedItem);
        _changing = false;
    }

    private void Search_Changed(object sender, TextChangedEventArgs e)
    {
        if (!_changing) Filter();
    }

    private void Point_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_changing || PointList.SelectedItem is not Entry entry || _point == entry.Name) return;
        if (!LeavePoint()) { Filter(); return; }
        LoadPoint(entry.Name);
        Filter();
    }

    private void New_Click(object sender, RoutedEventArgs e)
    {
        string? Validate(string name)
        {
            try
            {
                string key = PointRegionStore.Key(name);
                _ = _store.PathFor(key);
                return _names.Contains(key, StringComparer.OrdinalIgnoreCase) ? "此点位已存在，请从列表选择。" : null;
            }
            catch (Exception ex) { return ex.Message; }
        }
        var dialog = new InputDialog("新增点位区域", "请输入点位编号，纯数字 1 对应 a1。", SearchBox.Text.Trim(), Validate) { Owner = this };
        if (dialog.ShowDialog() != true || !LeavePoint()) return;
        string point = PointRegionStore.Key(dialog.Value);
        _names.Add(point);
        SearchBox.Text = "";
        LoadPoint(point);
        Filter();
    }

    private void LoadPoint(string point)
    {
        try
        {
            // Never silently show the last frame under a different position.
            BitmapSource? image = point.Equals(_initialPoint, StringComparison.OrdinalIgnoreCase) ? _current : null;
            var doc = _saved.Contains(point) ? _store.Read(point)
                : new PointRegionDocument(point, image?.PixelWidth ?? 1, image?.PixelHeight ?? 1, [], []);
            _source = image == null ? "尚无底图，请选择图片" : "临时底图 · " + _currentSource;
            _pinned = !string.IsNullOrEmpty(doc.ReferenceImage);
            string warning = "";
            if (_positionBase && image!=null)
            {
                _source = _currentSource;
                if(_pinned) _source+=" · 已保留原点位底图";
            }
            else if (_pinned)
            {
                try
                {
                    string path = ReferencePath(doc.ReferenceImage!);
                    image = OpenImage(path);
                    _source = "点位底图 · " + Path.GetFileName(path);
                }
                catch (Exception ex)
                {
                    image = null;
                    _source = "原底图不可用";
                    warning = "无法读取此点位的参考图。请重新选择底图。" + ex.Message;
                }
            }
            else if (_matches.TryGetValue(point, out var matches))
            {
                image = null;
                if (matches.Count > 1)
                {
                    _source = $"目录中有 {matches.Count} 张候选图";
                    warning = $"点位 {point} 有多张原图，请点「选择底图」指定一张。";
                }
                else
                {
                    try
                    {
                        image = OpenImage(matches[0]);
                        _source = "目录匹配 · " + Path.GetFileName(matches[0]);
                        if (!_saved.Contains(point)) doc = doc with { Width = image.PixelWidth, Height = image.PixelHeight };
                    }
                    catch (Exception ex)
                    {
                        _source = "目录底图不可用";
                        warning = "读取匹配的底图失败。" + ex.Message;
                    }
                }
            }
            _point = point;
            _baseline = doc;
            _referenceFile = doc.ReferenceImage;
            _loadedVersion = VersionOf(_store.PathFor(point));
            _imageChanged = false;
            RememberImage.IsChecked = _pinned;
            _loaded = true;
            Surface.Load(doc, image);
            Note(warning.Length > 0 ? warning : _positionBase && image==_current && image!=null ? "此图已对齐到位置基准。运行时按当次定位跟随。要替换原底图，请先点「使用基准图」。"
                : _pinned ? "已载入此点位保存的底图和区域。"
                : _matches.ContainsKey(point) ? "按文件名匹配。核对后勾选「保存点位底图」，再保存此点位即可留存副本。"
                : "此点位未绑定底图。绘制前请确认图片对应当前点位。", warning.Length > 0);
        }
        catch (Exception ex) { Note("无法打开该点位。" + ex.Message, true); }
    }

    private string ReferencePath(string file)
    {
        if (Path.GetFileName(file) != file || !file.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("底图文件名无效。");
        return WorkflowOutputPath.Resolve(Path.Combine(_store.Folder, "参考图"), "", file);
    }

    internal static BitmapSource OpenImage(string path)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        BitmapSource source = decoder.Frames[0];
        source.Freeze();
        return source;
    }

    private void OpenImage_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = $"选择 {_point} 的参考底图",
            Filter = "图像|*.png;*.bmp;*.jpg;*.jpeg;*.tif;*.tiff|所有文件|*.*",
            RestoreDirectory = true
        };
        if (_imageFolder != null) dialog.InitialDirectory = _imageFolder;
        if (dialog.ShowDialog(this) != true) return;
        try { UseImage(OpenImage(dialog.FileName), Path.GetFileName(dialog.FileName)); }
        catch (Exception ex) { Note("读取底图失败。" + ex.Message, true); }
    }

    internal void UseImage(BitmapSource image, string source)
    {
        _source = "新底图 · " + source;
        RememberImage.IsChecked = true;
        _imageChanged = true;
        Surface.SetImage(image);
        Note("保存后将保留此点位的参考底图副本。该图片不会用于实际检测。");
    }

    private void CurrentImage_Click(object sender, RoutedEventArgs e)
    {
        if (_current != null) UseImage(_current, _currentSource);
    }

    private void Remember_Click(object sender, RoutedEventArgs e) => RenderControls();

    private void Layer_Changed(object sender, RoutedEventArgs e)
    {
        if (_changing) return;
        bool ignore = sender == IgnoreButton;
        ShowEffective.IsChecked = false;
        (ignore ? ShowIgnore : ShowDetection).IsChecked = true;
        ApplyVisibility();
        Surface.Choose(ignore, Surface.Tool);
        ShowEraserLayer();
    }

    private void Tool_Changed(object sender, RoutedEventArgs e)
    {
        if (_changing || sender is not RadioButton { Tag: string value }) return;
        ShowEffective.IsChecked = false;
        (Surface.Ignore ? ShowIgnore : ShowDetection).IsChecked = true;
        ApplyVisibility();
        Surface.Choose(Surface.Ignore, Enum.Parse<RegionPen>(value));
        ShowEraserLayer();
        Surface.Focus();
    }

    private void ShowEraserLayer()
    {
        if (Surface.Tool == RegionPen.Eraser)
            Note(Surface.Ignore ? "仅擦除红色屏蔽区，检测区保持不变。" : "仅擦除绿色检测区，屏蔽区保持不变。");
    }

    private int _eraserRange;

    private void UpdateEraserSize(PointRegionDocument doc)
    {
        EraserOptions.Visibility = Surface.Tool == RegionPen.Eraser ? Visibility.Visible : Visibility.Collapsed;
        var scale = Math.Min(doc.Width, doc.Height);
        if (scale < 2 || scale == _eraserRange) return;
        // Approximately the same visual size on first use for both small and full-size images.
        int previous = _eraserRange;
        _eraserRange = scale;
        EraserSize.Maximum = Math.Clamp(Math.Round(scale * .25), 16, 2048);
        EraserSize.LargeChange = Math.Max(1, Math.Round(scale / 200d));
        if (previous == 0)
            EraserSize.Value = Math.Max(1, Math.Round(scale * .032));
        SetEraserDiameter();
    }

    private void EraserSize_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (Surface != null && EraserValue != null) SetEraserDiameter();
    }

    private void SetEraserDiameter()
    {
        Surface.EraserDiameter = (int)Math.Round(EraserSize.Value);
        EraserValue.Text = $"{Surface.EraserDiameter} px";
    }

    private void Surface_Wheel(object sender, MouseWheelEventArgs e)
    {
        if (Surface.Tool != RegionPen.Eraser || !Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) return;
        if (!Surface.Pending)
        {
            double step = Math.Max(1, Math.Round(EraserSize.Value * .12));
            EraserSize.Value = Math.Clamp(EraserSize.Value + Math.Sign(e.Delta) * step, EraserSize.Minimum, EraserSize.Maximum);
        }
        e.Handled = true;
    }

    private void ApplyVisibility()
    {
        ShowDetection.IsEnabled = ShowIgnore.IsEnabled = ShowEffective.IsChecked != true;
        Surface.DetectionVisible = ShowDetection.IsChecked == true;
        Surface.IgnoreVisible = ShowIgnore.IsChecked == true;
        Surface.EffectiveOnly = ShowEffective.IsChecked == true;
        Surface.InvalidateVisual();
    }

    private void Visibility_Changed(object sender, RoutedEventArgs e)
    {
        ApplyVisibility();
        RenderControls();
    }

    private void Shape_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_changing) return;
        Surface.Select(ShapeBox.SelectedIndex);
        RenderControls();
    }

    private void RenderControls()
    {
        if (!_loaded) return;
        _changing = true;
        var doc = Surface.Document;
        UpdateEraserSize(doc);
        var image = Surface.Image;
        bool mismatch = image != null && (doc.Width != image.PixelWidth || doc.Height != image.PixelHeight);
        PointTitle.Text = $"{_point}    ·    {doc.Width} × {doc.Height} px" + (Dirty ? "    ·    未保存" : "");
        SourceText.Text = _source + (mismatch ? $"    {image!.PixelWidth} × {image.PixelHeight} · " +
            (_scale ? "按图像缩放" : "底图尺寸不同，运行要求原始尺寸") : "");
        SourceText.SetResourceReference(TextBlock.ForegroundProperty, mismatch && !_scale ? "DangerBrush" : "MutedBrush");
        (Surface.Ignore ? IgnoreButton : DetectionButton).IsChecked = true;
        DetectionCount.Text = $"检测区  {doc.Detection.Length}";
        IgnoreCount.Text = $"屏蔽区  {doc.Ignore.Length}";
        string label = Surface.Ignore ? "屏蔽区" : "检测区";
        ShapeBox.ItemsSource = Surface.Shapes.Select((p, i) => $"{label} {i + 1} · {p.Outline.Length / 2} 点").ToArray();
        ShapeBox.SelectedIndex = Surface.Selected;
        ShapeBox.IsEnabled = ClearButton.IsEnabled = Surface.Shapes.Length != 0;
        RemoveButton.IsEnabled = Surface.Selected >= 0;
        UndoButton.IsEnabled = Surface.CanUndo;
        RedoButton.IsEnabled = Surface.CanRedo;
        RememberImage.IsEnabled = image != null;
        ExportButton.Content = $"另存{label}…";
        ImportButton.Content = $"载入{label}…";
        ExportButton.IsEnabled = Surface.Ignore || Surface.Shapes.Length != 0;
        EraserSize.IsEnabled = !Surface.Pending && !Surface.EffectiveOnly;
        HintText.Text = (Surface.EffectiveOnly ? "蓝色显示有效区。取消「只看有效区」后继续编辑。" : Surface.Tool switch
        {
            RegionPen.Select => "单击选择图形，拖动内部移动，拖动白点调整轮廓。",
            RegionPen.Eraser => $"单击或拖动擦除{label}。Ctrl+滚轮调直径，Esc 取消当前一笔，Ctrl+Z 撤销。",
            RegionPen.Polygon => "依次单击顶点，双击、右键或回车闭合。Esc 取消，Ctrl+Z 退回上一点。",
            _ => $"在图上按住左键拖动，松开后添加{label}。Esc 取消。"
        }) + "  滚轮缩放，按住中键平移。";
        FileText.Text = "点位文件  " + _store.PathFor(_point);
        _changing = false;
    }

    private void Undo_Click(object sender, RoutedEventArgs e) => UndoOrRedo(false);
    private void Redo_Click(object sender, RoutedEventArgs e) => UndoOrRedo(true);

    private void UndoOrRedo(bool redo)
    {
        var previous = Surface.Document;
        bool erasing = Surface.Pending && Surface.Tool == RegionPen.Eraser;
        Surface.Undo(redo);
        if (erasing) Note("已取消本次擦除。");
        else if (Surface.Document != previous)
            Note($"已{(redo ? "重做" : "撤销")}{(Surface.Ignore ? "屏蔽区" : "检测区")}的上一步操作。");
    }
    private void Fit_Click(object sender, RoutedEventArgs e) => Surface.Fit();
    private void Full_Click(object sender, RoutedEventArgs e)
    {
        if (Surface.Document.Width < 2 || Surface.Document.Height < 2) { Note("请先选择底图。", true); return; }
        DetectionButton.IsChecked = true;
        ShowDetection.IsChecked = true;
        ShowEffective.IsChecked = false;
        ApplyVisibility();
        Surface.FullImage();
        Note("检测区已设为全图，屏蔽区保留。可撤销。");
    }
    private void Remove_Click(object sender, RoutedEventArgs e) => Surface.DeleteSelected();
    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        Surface.ReplaceLayer(Surface.Ignore, []);
        Note("已清空当前图层，可撤销。");
    }

    private void Window_Key(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control) SavePoint();
        else if (SearchBox.IsKeyboardFocusWithin) return;
        else if (e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control) UndoOrRedo(false);
        else if (e.Key == Key.Y && Keyboard.Modifiers == ModifierKeys.Control) UndoOrRedo(true);
        else if (e.Key == Key.Escape)
        {
            if (Surface.Tool == RegionPen.Eraser && Surface.Pending) Note("已取消本次擦除。");
            Surface.Cancel();
            RenderControls();
        }
        else if (e.Key == Key.Delete && !Surface.Pending) Surface.DeleteSelected();
        else if (e.Key == Key.Enter && Surface.Tool == RegionPen.Polygon && Surface.Pending) Surface.FinishPolygon();
        else return;
        e.Handled = true;
    }

    private void Note(string text, bool error = false)
    {
        Feedback.Text = text;
        Feedback.SetResourceReference(TextBlock.ForegroundProperty, error ? "DangerBrush" : "MutedBrush");
    }
}
