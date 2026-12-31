using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using LocVision.Imaging;
using Microsoft.Win32;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Views;

public partial class TemplateEditorWindow : Window
{
    private readonly WorkflowInspectionEngine _engine;
    private readonly CameraProfile _camera;
    private readonly CameraWorkspaceService _workspaceService = new();
    private readonly DispatcherTimer _contourTimer = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private VisionObject? _image;
    private ImageSurface? _window;
    private ImageSurface? _contourWindow;
    private InspectionFrame? _lastFrame;
    private InspectionFrame? _lastContourFrame;
    private RoiRubberBand? _roiBand;
    internal RoiRubberBand? RoiBand => _roiBand;
    private int _contourRevision;
    private bool _contourBusy;
    private bool _closed;
    private string? _trainedSettings;
    private string? _draftImage;
    private bool _protectSavedTemplate;
    internal event Action? TrainingSaved;

    public TemplateEditorWindow(CameraProfile camera, WorkflowInspectionEngine engine)
    {
        InitializeComponent();
        _camera = camera;
        _engine = engine;
        ImageDisplayHelper.Attach(PreviewView, () =>
        {
            if (_roiBand is not null) _roiBand.Refresh();
            else RedrawBase();
        });
        ImageDisplayHelper.Attach(ContourView, DrawContourPreview);
        Title = $"{camera.Name} · 产品模板训练";
        DataContext = camera;
        _protectSavedTemplate = camera.Template.IsTrained;
        if (camera.Template.IsTrained) _trainedSettings = TrainingSettings();
        _camera.Preprocess.PropertyChanged += OnPreprocessChanged;
        _camera.Template.PropertyChanged += OnContourSettingsChanged;
        _contourTimer.Tick += ContourTimer_Tick;
        try { _image = _engine.LoadTemplateImage(camera); }
        catch (Exception ex) { AppLog.Error("读取已导入的模板图片失败", ex); }
        UpdateEditorState();
        if (_image is null && MatchSection.IsEnabled) MatchSection.IsExpanded = true;
    }

    private bool HasRegion => _camera.Template.Regions.Any(region => region.Enabled && !region.IsMask);

    private void UpdateEditorState()
    {
        bool hasImage = _image is not null;
        bool hasModel = _camera.Template.IsTrained && File.Exists(_camera.ShapeModelPath);
        EmptyPreview.Visibility = hasImage ? Visibility.Collapsed : Visibility.Visible;
        EmptyPreview.Text = hasModel ? "已有训练模型，模板原图不可用" : "请导入一张模板图片";
        RegionSection.IsEnabled = hasImage;
        MatchSection.IsEnabled = hasImage || hasModel;
        PolarityBox.IsEnabled = MinContrastBox.IsEnabled = NumLevelsBox.IsEnabled = hasImage;
        ContourSection.IsEnabled = hasImage && HasRegion;
        ContourOnlyBox.IsEnabled = hasImage;
        PreprocessSection.IsEnabled = hasImage && HasRegion;
        PreprocessPanel.IsEnabled = hasImage && HasRegion;
        TrainButton.IsEnabled = hasImage && HasRegion;
        PreviewButton.IsEnabled = hasImage && _camera.Template.Enabled && hasModel && !NeedsRetraining;
        UpdateRegionActions();
        SourceInfo.Text = hasImage ? _camera.Template.SourceImageName
            : _camera.Template.HasSourceImage ? "模板图片不可读取，请重新导入" : "尚未导入模板图片";
        TemplateFeedback.Text = !hasImage && hasModel ? "可调整现有模型的匹配参数。重新框选或训练需导入模板图片。"
            : !hasImage ? "请先导入一张模板图片。"
            : !HasRegion ? "请先框选至少一个模板区域。"
            : _camera.Template.IsTrained ? "已有训练模板。调整框选或轮廓筛选后，请重新训练。"
            : "已框选区域，可以训练模板。";
        FlagTrainingChanges();
    }

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择一张产品模板图片",
            Filter = "图像文件|*.bmp;*.png;*.jpg;*.jpeg;*.tif;*.tiff;*.jp2|所有文件|*.*",
            Multiselect = false,
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != true) return;
        try { await ImportTemplateImageAsync(dialog.FileName); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "导入模板图片失败", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    internal async Task ImportTemplateImageAsync(string path)
    {
        IsEnabled = false;
        try
        {
            var (image, template) = await Task.Run(() => _engine.ImportTemplateImage(path, _camera));
            DiscardDraftImage();
            if (TrainingSaved is not null)
                _draftImage = Path.Combine(_camera.ModelDirectory, $"template_{template.SourceImageId}.png");
            _camera.Preprocess.PropertyChanged -= OnPreprocessChanged;
            _camera.Template.PropertyChanged -= OnContourSettingsChanged;
            _image?.Dispose();
            _image = image;
            ImageDisplayHelper.ResetFit(_window);
            ImageDisplayHelper.ResetFit(_contourWindow);
            _camera.Preprocess = new PreprocessConfig();
            _camera.Template = template;
            _trainedSettings = null;
            _camera.Preprocess.PropertyChanged += OnPreprocessChanged;
            _camera.Template.PropertyChanged += OnContourSettingsChanged;
            foreach (var tool in _camera.Tools.Where(tool => tool.HasReferencePose))
                tool.ClearReferencePose();
            _camera.NotifySummaryChanged();
            RegionList.SelectedIndex = -1;
            PreprocessSection.IsExpanded = false;
            MatchSection.IsExpanded = false;
            ContourOnlyBox.IsChecked = false;
            UpdateEditorState();
            RefreshTemplateImage();
            _roiBand?.Disarm();
            SyncRegionsToBand();
        }
        finally { IsEnabled = true; }
    }

    private void DiscardDraftImage()
    {
        // This is only a newly generated file owned by this editor. Never delete an
        // image from a saved recipe, the user's input path, or another dialog.
        if (_draftImage is not { } path) return;
        _draftImage = null;
        try { File.Delete(path); }
        catch (Exception ex) { AppLog.Warning($"清理未采用的模板草稿失败。{ex.Message}"); }
    }

    private void OnPreprocessChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        FlagTrainingChanges();
        if (!HasRegion) return;
        RequestContourPreview();
    }

    private void OnContourSettingsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TemplateConfig.Contrast) or nameof(TemplateConfig.WeakEdgeThreshold)
            or nameof(TemplateConfig.MinContourSize) or nameof(TemplateConfig.MinContrast)
            or nameof(TemplateConfig.NumLevels) or nameof(TemplateConfig.Polarity))
        {
            FlagTrainingChanges();
            RequestContourPreview();
        }
    }

    private void PreviewView_ImageReady(object sender, EventArgs e)
    {
        try
        {
            _window = PreviewView.Surface;
            RefreshTemplateImage();
            _roiBand = new RoiRubberBand(PreviewView, RedrawBase);
            _roiBand.RectAdded += OnRectAdded;
            _roiBand.RectChanged += OnRectChanged;
            _roiBand.SelectionChanged += index =>
            {
                if (index >= 0 && index < RegionList.Items.Count) RegionList.SelectedIndex = index;
            };
            _roiBand.StateChanged += UpdateRoiButton;
            SyncRegionsToBand();
            UpdateEditorState();
        }
        catch (Exception ex) { AppLog.Error("模板预览窗口初始化失败", ex); }
    }

    private void ContourView_ImageReady(object sender, EventArgs e)
    {
        try
        {
            _contourWindow = ContourView.Surface;
            RequestContourPreview();
        }
        catch (Exception ex) { AppLog.Error("模板轮廓窗口初始化失败", ex); }
    }

    private void RedrawBase()
    {
        if (_lastFrame is not null) ImageDisplayHelper.Display(_window, _lastFrame);
    }

    private void Roi_Click(object sender, RoutedEventArgs e)
    {
        if (_image is null || _roiBand is null) return;
        if (_roiBand.IsArmed) _roiBand.Disarm();
        else _roiBand.Arm();
    }

    private void UpdateRoiButton()
    {
        RoiButton.Content = _roiBand?.IsArmed == true ? "拖拽框选 · 取消" : "框选模板区域";
        RoiButton.Background = _roiBand?.IsArmed == true ? System.Windows.Media.Brushes.DarkCyan : System.Windows.Media.Brushes.Transparent;
    }

    private void RegionList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _roiBand?.SetSelectedIndex(RegionList.SelectedIndex);
        UpdateRegionActions();
    }

    private void UpdateRegionActions()
    {
        if (ToggleMaskButton is null || DeleteRegionButton is null) return;
        var region = RegionList.SelectedItem as TemplateRegion;
        ToggleMaskButton.IsEnabled = DeleteRegionButton.IsEnabled = _image is not null && region is not null;
        ToggleMaskButton.Content = region?.IsMask == true ? "改为模板区" : "设为掩膜";
    }

    private void SyncRegionsToBand(int selected = -1)
    {
        if (_roiBand is null) return;
        var rects = _camera.Template.Regions.Select(r => new RoiRect
        {
            Row1 = r.Roi.Row1, Column1 = r.Roi.Column1, Row2 = r.Roi.Row2, Column2 = r.Roi.Column2,
            IsMask = r.IsMask, Enabled = r.Enabled
        }).ToList();
        int index = selected >= 0 ? selected : RegionList.SelectedIndex;
        _roiBand.SetRegions(rects, index);
    }

    internal void OnRectAdded(double r1, double c1, double r2, double c2)
    {
        if (_image is null) return;
        var region = new TemplateRegion
        {
            Roi = new RoiSettings { Row1 = r1, Column1 = c1, Row2 = r2, Column2 = c2, Enabled = true }
        };
        _camera.Template.Regions.Add(region);
        _camera.Template.IsRegionDefined = true;
        SyncMainRoi();
        RegionList.SelectedIndex = _camera.Template.Regions.Count - 1;
        SyncRegionsToBand(RegionList.SelectedIndex);
        UpdateEditorState();
        RefreshTemplateImage();
    }

    private void OnRectChanged(int index, RoiRect rect)
    {
        if (index < 0 || index >= _camera.Template.Regions.Count) return;
        var roi = _camera.Template.Regions[index].Roi;
        roi.Row1 = rect.Row1; roi.Column1 = rect.Column1; roi.Row2 = rect.Row2; roi.Column2 = rect.Column2;
        _camera.Template.Regions[index].RefreshText();
        SyncMainRoi();
        FlagTrainingChanges();
        SyncRegionsToBand(index);
        RefreshTemplateImage();
    }

    private void ToggleMask_Click(object sender, RoutedEventArgs e)
    {
        if (RegionList.SelectedItem is not TemplateRegion region) return;
        region.IsMask = !region.IsMask;
        region.RefreshText();
        SyncMainRoi();
        _camera.Template.IsRegionDefined = HasRegion;
        UpdateEditorState();
        SyncRegionsToBand(RegionList.SelectedIndex);
        RefreshTemplateImage();
    }

    private void DeleteRegion_Click(object sender, RoutedEventArgs e)
    {
        int index = RegionList.SelectedIndex;
        if (index < 0 || index >= _camera.Template.Regions.Count) return;
        _camera.Template.Regions.RemoveAt(index);
        _camera.Template.IsRegionDefined = HasRegion;
        SyncMainRoi();
        RegionList.SelectedIndex = Math.Min(index, _camera.Template.Regions.Count - 1);
        SyncRegionsToBand(RegionList.SelectedIndex);
        UpdateEditorState();
        RefreshTemplateImage();
    }

    private void SyncMainRoi()
    {
        var first = _camera.Template.Regions.FirstOrDefault(r => r.Enabled && !r.IsMask) ?? _camera.Template.Regions.FirstOrDefault();
        var roi = _camera.Template.Roi;
        if (first is null)
        {
            roi.Enabled = false;
            return;
        }
        roi.Row1 = first.Roi.Row1; roi.Column1 = first.Roi.Column1;
        roi.Row2 = first.Roi.Row2; roi.Column2 = first.Roi.Column2;
        roi.Enabled = true;
    }

    private void RequestContourPreview()
    {
        if (_contourWindow is null || _image is null) return;
        _contourRevision++;
        _contourTimer.Stop();
        _contourTimer.Start();
        ContourFeedback.Text = "正在更新轮廓…";
    }

    private async void ContourTimer_Tick(object? sender, EventArgs e)
    {
        _contourTimer.Stop();
        if (_contourBusy || _image is null) return;
        _contourBusy = true;
        int revision = _contourRevision;
        try
        {
            var snapshot = _workspaceService.Snapshot(_camera);
            VisionOps.CopyObj(_image, out VisionObject copy, 1, 1);
            using var image = copy;
            var (frame, edgePixels, hasRegion) = await Task.Run(() => _engine.CreateTemplateContourPreview(image, snapshot));
            if (_closed || revision != _contourRevision) { frame.Dispose(); return; }
            _lastContourFrame?.Dispose();
            _lastContourFrame = frame;
            DrawContourPreview();
            ContourFeedback.Text = !hasRegion ? "请框选有效模板区域，并检查掩膜是否遮住了整个区域。"
                : edgePixels == 0 ? "当前选区没有边缘。可用「添加建议区」查找框外轮廓，或降低强边阈值。"
                : $"保留 {edgePixels:N0} 个边缘像素 · 核对主要轮廓后训练并保存";
        }
        catch (Exception ex)
        {
            if (_closed || revision != _contourRevision) return;
            _lastContourFrame?.Dispose();
            _lastContourFrame = null;
            _contourWindow?.ClearWindow();
            ContourFeedback.Text = $"无法预览轮廓。{ex.Message}";
            AppLog.Error("模板轮廓预览失败", ex);
        }
        finally
        {
            _contourBusy = false;
            if (!_closed && revision != _contourRevision) _contourTimer.Start();
        }
    }

    private void ContourOnly_Changed(object sender, RoutedEventArgs e) => DrawContourPreview();

    private void DrawContourPreview()
    {
        if (_lastContourFrame is null) return;
        bool only = ContourOnlyBox.IsChecked == true;
        ImageDisplayHelper.Display(_contourWindow, _lastContourFrame, showBinary: only, cleanOriginal: only);
    }

    private async void EstimateEdges_Click(object sender, RoutedEventArgs e)
    {
        if (_image is not { } image || !HasRegion) return;
        IsEnabled = false;
        EstimateEdgesButton.Content = "正在估算…";
        try
        {
            var (weak, strong, minSize) = await Task.Run(() => _engine.EstimateTemplateEdgeSettings(image, _camera));
            _camera.Template.Contrast = strong;
            _camera.Template.WeakEdgeThreshold = weak;
            _camera.Template.MinContourSize = minSize;
            RequestContourPreview();
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "无法估算轮廓筛选值", MessageBoxButton.OK, MessageBoxImage.Warning); }
        finally { IsEnabled = true; EstimateEdgesButton.Content = "自动估算筛选值"; }
    }

    private async void Train_Click(object sender, RoutedEventArgs e)
    {
        if (!ValidSettings()) return;
        if (_image is not { } image || !HasRegion)
        {
            MessageBox.Show("请先框选模板区域，再训练模板。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        IsEnabled = false;
        TrainButton.Content = "正在训练…";
        try
        {
            await Task.Run(() => _engine.TrainTemplate(image, _camera));
            _trainedSettings = TrainingSettings();
            TrainingSaved?.Invoke();
            _draftImage = null;
            _protectSavedTemplate = true;
            _camera.NotifySummaryChanged();
            PreviewButton.IsEnabled = true;
            await MatchCurrentImageAsync();
            RequestContourPreview();
        }
        catch (VisionException ex) when (ex.GetErrorCode() == 8510)
        {
            TemplateFeedback.Text = "可用轮廓点太少，未保存。请尝试「添加建议区」或降低强边阈值、最小轮廓点数。";
            SuggestRegionButton.BringIntoView();
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "模板训练失败", MessageBoxButton.OK, MessageBoxImage.Warning); }
        finally { IsEnabled = true; TrainButton.Content = "训练并保存模板"; }
    }

    private async void Preview_Click(object sender, RoutedEventArgs e)
    {
        if (!ValidSettings()) return;
        IsEnabled = false;
        try { await MatchCurrentImageAsync(); }
        finally { IsEnabled = true; }
    }

    private async Task MatchCurrentImageAsync()
    {
        if (_image is not { } image || !_camera.Template.IsTrained) return;
        PreviewButton.Content = "正在匹配…";
        try
        {
            var frame = await Task.Run(() => _engine.Inspect(image, "模板匹配预览", _camera, "__TEMPLATE_ONLY__"));
            ShowFrame(frame);
            var match = frame.Result?.ToolResults.FirstOrDefault(t => t.ToolType == "ShapeMatch");
            TemplateFeedback.Text = match?.IsOk == true
                ? $"本图匹配成功，得分 {match.Score:F3}，角度 {match.Angle:F1}°。"
                : $"本图未匹配。{match?.Detail ?? "请检查模板是否已启用。"}";
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "模板预览失败", MessageBoxButton.OK, MessageBoxImage.Warning); }
        finally { PreviewButton.Content = "匹配本图"; }
    }

    private void RefreshTemplateImage()
    {
        if (_window is not null && _image is not null)
            ShowFrame(_engine.CreatePreview(_image, _camera, templateOnly: true));
        RequestContourPreview();
    }

    private void ShowFrame(InspectionFrame frame)
    {
        ImageDisplayHelper.Display(_window, frame);
        _lastFrame?.Dispose();
        _lastFrame = frame;
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (!ValidSettings()) return;
        if (_draftImage is not null && _protectSavedTemplate)
        {
            TemplateFeedback.Text = "新图片还未训练。请先训练并保存模板，或点取消保留已保存的模板。";
            return;
        }
        if (NeedsRetraining)
        {
            TemplateFeedback.Text = "训练区域或轮廓已改变。请先训练并保存模板，或点取消保留原模型。";
            return;
        }
        DialogResult = true;
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!IsEnabled) e.Cancel = true;
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        if (DialogResult != true) DiscardDraftImage();
        _contourTimer.Stop();
        _camera.Preprocess.PropertyChanged -= OnPreprocessChanged;
        _camera.Template.PropertyChanged -= OnContourSettingsChanged;
        _roiBand?.Dispose();
        _lastFrame?.Dispose();
        _lastContourFrame?.Dispose();
        _image?.Dispose();
        base.OnClosed(e);
    }
}
