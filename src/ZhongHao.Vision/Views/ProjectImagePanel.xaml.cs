using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using LocVision.Imaging;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;
using ZhongHao.Vision.ViewModels;

namespace ZhongHao.Vision.Views;

internal enum ProjectImageViewMode { Raw, Processed, Overlay, Region, NodeOverlay }

public partial class ProjectImagePanel : UserControl, IDisposable
{
    // 每个本轮节点只保留自己的最近一次输出。OpenCV CopyObj 共享像素，新结果到达时释放旧引用。
    private static readonly ModeChoice[] DisplayModes =
    [
        new(ProjectImageViewMode.Raw, "原图"), new(ProjectImageViewMode.Processed, "处理图"),
        new(ProjectImageViewMode.Overlay, "叠加图"), new(ProjectImageViewMode.Region, "提取区域"),
        new(ProjectImageViewMode.NodeOverlay, "节点标记")
    ];
    private readonly NodeChoice _follow = new(null, "跟随运行");
    private readonly ObservableCollection<NodeChoice> _choices;
    private readonly ObservableCollection<NodeChoice> _layerRows = [];
    private readonly Dictionary<NodeKey, NodeChoice> _stages = new();
    // Only checkbox preferences persist across runs. Frames are still matched by acquisition.
    private readonly Dictionary<(string RecipeId, NodeKey Node), (bool Processed, bool Region,bool Marks)> _layerSelections = new();
    private string _recipeId = "";
    private NodeChoice? _latest;
    private ImageSurface? _window;
    private (int Width, int Height)? _shownSize;
    private long _sequence;
    private int _nextColorIndex;
    private bool _fitRequested = true;
    private bool _redrawQueued;
    private bool _disposed;

    internal event EventHandler? PickRunRequested;
    internal int SnapshotCount => _stages.Count;
    internal string? DisplayedNodeId { get; private set; }
    internal string? DisplayedSource { get; private set; }
    internal int DisplayedOverlayCount { get; private set; }
    internal bool IsImageVisible { get; private set; }

    public ProjectImagePanel()
    {
        _choices = [_follow];
        InitializeComponent();
        ImageDisplayHelper.Attach(PreviewView, () => { _fitRequested = true; QueueRedraw(); });
        NodeSelector.ItemsSource = _choices;
        NodeSelector.SelectedItem = _follow;
        ModeSelector.ItemsSource = DisplayModes;
        ModeSelector.SelectedValue = ProjectImageViewMode.Overlay;
        LayerList.ItemsSource = _layerRows;
    }

    internal void AcceptFrame(ProjectImageUpdate update)
    {
        if (_disposed) return;
        StageImages images;
        try { images = new StageImages(update); }
        catch (Exception ex) when (ex is VisionException or InvalidOperationException)
        {
            AppLog.Warning($"运行图像读取失败：{ex.Message}");
            return;
        }
        var key = new NodeKey(update.FlowId, update.NodeId);
        // 不同取图节点可共用同一相机。查看第一张图的输出时，第二张图不能抢走焦点。
        if (_trial!=null && (_trial.Images==null || _trial.Images.CameraId==images.CameraId)) LeaveFocus();
        else if (_focusedStage?.Images is { } current && current.AcquisitionId!=images.AcquisitionId &&
            _focusedStage.Key!=key && (current.AcquisitionSource==key ||
            current.AcquisitionSource==null && _focusedStage.Key?.FlowId==key.FlowId && current.CameraId==images.CameraId))
            LeaveFocus();
        if (!_stages.TryGetValue(key, out var choice))
        {
            string label = string.IsNullOrEmpty(update.FlowName) ? update.NodeName : $"{update.FlowName} · {update.NodeName}";
            var selection = _layerSelections.GetValueOrDefault((_recipeId, key));
            choice = new NodeChoice(key, label, _nextColorIndex++, selection.Processed, selection.Region,selection.Marks);
            choice.PropertyChanged += Layer_Changed;
            _stages.Add(key, choice);
            _choices.Add(choice);
        }
        var priorAcquisition = choice.Images?.AcquisitionId;
        if(update.Kind is FlowNodeKind.ImageSource or FlowNodeKind.Camera && priorAcquisition!=null &&
            priorAcquisition!=images.AcquisitionId && choice.Images?.AcquisitionSource==key)
        {
            // 同一采集节点开始下一件时，不准沿用上件某个未经过的分支。不同采集节点的图各自保留。
            foreach(var older in _stages.Values.Where(c=>c.Images?.AcquisitionId==priorAcquisition))
                older.Images!.Expired=true;
        }
        images.AcquisitionSource=_stages.Values.FirstOrDefault(s=>s.Images?.AcquisitionId==images.AcquisitionId)?.Images?.AcquisitionSource
            ?? (update.Kind is FlowNodeKind.ImageSource or FlowNodeKind.Camera ? key : null);
        choice.ReplaceImages(images);
        choice.LastUpdated = ++_sequence;
        _latest = choice;
        Guid? anchor = CurrentAnchor()?.Images?.AcquisitionId;
        if (ReferenceEquals(NodeSelector.SelectedItem, _follow) || ReferenceEquals(NodeSelector.SelectedItem, choice)
            || (ModeSelector.SelectedValue is ProjectImageViewMode.Overlay
                && (anchor == images.AcquisitionId || anchor == priorAcquisition))) QueueRedraw();
    }

    internal void ClearFrames()
    {
        if (_disposed) return;
        LeaveFocus();
        _latest = null;
        _fitRequested = true;
        _nextColorIndex = 0;
        foreach (var choice in _stages.Values) ReleaseStage(choice);
        _stages.Clear();
        _layerRows.Clear();
        LayerPopup.IsOpen = false;
        NodeSelector.SelectedItem = _follow;
        while (_choices.Count > 1) _choices.RemoveAt(_choices.Count - 1);
        DrawSelected();
    }

    internal void ClearRootFrames(string rootId)
    {
        if (_disposed) return;
        var removed = _stages.Where(pair => pair.Key.FlowId == rootId
            || pair.Key.FlowId.StartsWith(rootId + "/", StringComparison.Ordinal)).ToArray();
        if (removed.Length == 0) return;
        if(removed.Any(p=>p.Value==_focusedStage)) LeaveFocus();
        foreach (var (key, item) in removed)
        {
            if (NodeSelector.SelectedItem == item) NodeSelector.SelectedItem = _follow;
            _stages.Remove(key);
            _choices.Remove(item);
            ReleaseStage(item);
        }
        _latest = _stages.Values.MaxBy(item => item.LastUpdated);
        DrawSelected();
    }

    internal void SetRecipe(string recipeId)
    {
        if (_recipeId == recipeId) return;
        ClearFrames();
        _recipeId = recipeId;
    }

    private void ReleaseStage(NodeChoice choice)
    {
        choice.PropertyChanged -= Layer_Changed;
        choice.Images?.Dispose();
    }

    private void QueueRedraw()
    {
        if (_redrawQueued || _disposed) return;
        _redrawQueued = true;
        Dispatcher.InvokeAsync(() =>
        {
            _redrawQueued = false;
            DrawSelected();
        }, DispatcherPriority.Render);
    }

    private void PreviewView_Initialized(object sender, EventArgs args)
    {
        if (_disposed) return;
        try
        {
            _window = PreviewView.Surface;
            QueueRedraw();
        }
        catch (Exception ex) when (ex is VisionException or InvalidOperationException)
        {
            ShowEmpty("图像控件暂时无法初始化。");
            AppLog.Warning($"运行图像初始化失败：{ex.Message}");
        }
    }

    private void SelectedNode_Changed(object sender, SelectionChangedEventArgs args)
    {
        if(!_changingFocus && _focusedStage!=null && NodeSelector.SelectedItem!=_focusedStage)
        {
            LeaveFocus(false);
            UserChangedView?.Invoke();
        }
        _fitRequested = true;
        QueueRedraw();
    }

    private void SelectedMode_Changed(object sender, SelectionChangedEventArgs args)
    {
        _fitRequested = true;
        QueueRedraw();
    }

    private NodeChoice? CurrentAnchor() => NodeSelector.SelectedItem is NodeChoice { Key: not null } selected ? selected : _latest;

    internal bool SetLayerEnabled(string nodeId, bool isRegion, bool enabled)
    {
        var anchor = CurrentAnchor()?.Images;
        var choice = _choices.FirstOrDefault(item => item.Key?.NodeId == nodeId && SameAcquisition(item, anchor));
        if (choice is null || (isRegion ? !choice.CanShowRegion : !choice.CanShowProcessed)) return false;
        if (isRegion) choice.ShowRegion = enabled;
        else choice.ShowProcessed = enabled;
        return true;
    }

    private void Layer_Changed(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (sender is not NodeChoice { Key: { } key } choice
            || args.PropertyName is not (nameof(NodeChoice.ShowProcessed) or nameof(NodeChoice.ShowRegion) or nameof(NodeChoice.ShowMarks))) return;

        if (choice.ShowProcessed || choice.ShowRegion || choice.ShowMarks)
            _layerSelections[(_recipeId, key)] = (choice.ShowProcessed, choice.ShowRegion,choice.ShowMarks);
        else
            _layerSelections.Remove((_recipeId, key));
        QueueRedraw();
    }

    private static bool SameAcquisition(NodeChoice item, StageImages? anchor) =>
        anchor?.Raw is not null && item.Images?.AcquisitionId == anchor.AcquisitionId;

    private void RefreshLayerRows(StageImages? anchor, bool show)
    {
        LayersButton.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show)
        {
            LayerPopup.IsOpen = false;
            _layerRows.Clear();
            return;
        }

        var matching = _choices.Where(item => SameAcquisition(item, anchor)).ToArray();
        for (int index = _layerRows.Count - 1; index >= 0; index--)
            if (!matching.Contains(_layerRows[index])) _layerRows.RemoveAt(index);
        for (int index = 0; index < matching.Length; index++)
            if (!_layerRows.Contains(matching[index])) _layerRows.Insert(index, matching[index]);
        int selected = _layerRows.Sum(item => (item.ShowProcessed && item.CanShowProcessed ? 1 : 0)
            + (item.ShowRegion && item.CanShowRegion ? 1 : 0) + (item.ShowMarks && item.CanShowMarks ? 1 : 0));
        LayersButton.Content = selected == 0 ? "图层" : $"图层 ({selected})";
        LayersButton.IsEnabled = matching.Length > 0;
        ClearLayersButton.IsEnabled = _layerRows.Any(item => item.ShowProcessed || item.ShowRegion || item.ShowMarks);
        FollowMarksButton.Visibility=_layerRows.Any(item=>item.Images?.Follows==true && item.CanShowMarks)
            ? Visibility.Visible : Visibility.Collapsed;
        LayerSourceText.Text = anchor is null ? "" : $"底图 · {anchor.Source}";
        if (!LayersButton.IsEnabled) LayerPopup.IsOpen = false;
    }

    private void Layers_Click(object sender, RoutedEventArgs args)
    {
        RefreshLayerRows(CurrentAnchor()?.Images, show: true);
        LayerPopup.IsOpen = LayersButton.IsEnabled && !LayerPopup.IsOpen;
    }

    private void ClearLayers_Click(object sender, RoutedEventArgs args)
    {
        foreach (var item in _layerRows)
        {
            item.ShowProcessed = false;
            item.ShowRegion = false;
            item.ShowMarks = false;
        }
    }

    private void FollowMarks_Click(object sender,RoutedEventArgs args)
    {
        foreach (var item in _layerRows)
            if(item.Images?.Follows==true && item.CanShowMarks) item.ShowMarks=true;
    }

    private IReadOnlyList<ProjectImageLayer> CollectLayers()
    {
        var layers = new List<ProjectImageLayer>();
        foreach (var item in _layerRows)
        {
            var images = item.Images;
            if (item.ShowProcessed && item.CanShowProcessed && images?.Processed is { } processed)
                layers.Add(new ProjectImageLayer(processed, false, images.ToRawTransform, item.ColorIndex));
            if (item.ShowRegion && item.CanShowRegion && images?.Region is { } region)
                layers.Add(new ProjectImageLayer(region, true, images.ToRawTransform, item.ColorIndex));
        }
        return layers;
    }

    private void PickRun_Click(object sender, RoutedEventArgs args) => PickRunRequested?.Invoke(this, EventArgs.Empty);

    private void Fit_Click(object sender, RoutedEventArgs args)
    {
        _fitRequested = true;
        QueueRedraw();
    }

    private void ToggleMarks_Click(object sender, RoutedEventArgs e) =>
        ModeSelector.SelectedValue = ModeSelector.SelectedValue is ProjectImageViewMode.NodeOverlay
            ? ProjectImageViewMode.Overlay : ProjectImageViewMode.NodeOverlay;

    internal VisionObject? CopySelectedPlane()=>ModeSelector.SelectedValue is ProjectImageViewMode mode
        ? ImageFor(CurrentAnchor()?.Images,mode)?.CopyObj(1,1) : null;

    private static VisionObject? ImageFor(StageImages? images,ProjectImageViewMode mode)=>
        images?.Expired==true ? null : mode switch
        {
            ProjectImageViewMode.Raw => images?.Raw,
            ProjectImageViewMode.Processed => images?.Processed,
            ProjectImageViewMode.Overlay => images?.Raw,
            ProjectImageViewMode.Region => images?.Region,
            ProjectImageViewMode.NodeOverlay => images?.OverlayBase ?? images?.Processed,
            _ => null
        };

    private void DrawSelected()
    {
        if (_disposed || ModeSelector is null || EmptyMessage is null) return;
        var choice = CurrentAnchor();
        var images = choice?.Images;
        var mode = ModeSelector.SelectedValue is ProjectImageViewMode selected ? selected : ProjectImageViewMode.Overlay;
        ShowMeasurementState(choice,mode);
        DisplayedNodeId = choice?.Key?.NodeId;
        DisplayedSource = images?.Source;
        DisplayedOverlayCount = 0;
        IsImageVisible = false;
        ToggleMarksButton.Visibility = mode == ProjectImageViewMode.NodeOverlay ||
            mode == ProjectImageViewMode.Overlay && images is { Overlays.Count: > 0 } or { Region: not null } ? Visibility.Visible : Visibility.Collapsed;
        ToggleMarksButton.Content = mode == ProjectImageViewMode.NodeOverlay ? "回到叠加" : "查看标记";
        CompareSourceButton.Visibility=images is { Expired:false,Raw:not null,Missed:false } && choice==_focusedStage &&
            mode!=ProjectImageViewMode.Overlay && images.Kind!=FlowNodeKind.ImageSource
            ? Visibility.Visible : Visibility.Collapsed;
        CompareSourceButton.Content=mode==ProjectImageViewMode.Raw ? "看结果" : "看原图";
        SourceText.Text = images is null ? "" : $"{images.NodeName} · {images.Source}" +
            (images.Follows ? mode is ProjectImageViewMode.Processed or ProjectImageViewMode.Region ? " · 基准坐标" : " · 采集坐标" : "");
        RefreshLayerRows(images, mode == ProjectImageViewMode.Overlay);

        bool expired=images?.Expired==true;
        VisionObject? image=ImageFor(images,mode);
        VisionObject? composite = null;
        try
        {
            _window?.ClearWindow();
            if (image is null)
            {
                ShowEmpty(expired ? "新一轮采集后，此节点尚未输出图像。" : images is null ? (IsTrial ? choice!.TrialInfo : "运行流程后显示图像。") : mode switch
                {
                    ProjectImageViewMode.Raw or ProjectImageViewMode.Overlay => "此节点没有可显示的采集原图。",
                    ProjectImageViewMode.Region => "此节点未输出提取区域。",
                    _ => "此节点没有可显示的图像。"
                });
                _shownSize = null;
                return;
            }
            if (_window is null) return;
            if (mode == ProjectImageViewMode.Overlay)
            {
                var layers = CollectLayers();
                if (layers.Count > 0)
                {
                    try
                    {
                        composite = ProjectImageLayerComposer.Compose(image, layers);
                        image = composite;
                        DisplayedOverlayCount = layers.Count;
                    }
                    catch (Exception ex) when (ex is VisionException or InvalidOperationException or ArgumentException)
                    {
                        SourceText.Text += " · 图层暂时无法叠加";
                        AppLog.Warning($"运行图像叠加失败：{ex.Message}");
                    }
                }
            }
            VisionOps.GetImageSize(image, out VisionValues width, out VisionValues height);
            using (width)
            using (height)
            {
                var size = (width.I, height.I);
                if (_fitRequested || _shownSize != size)
                {
                    ImageDisplayHelper.Fit(_window, width.I, height.I, true);
                    _fitRequested = false;
                }
                _shownSize = size;
            }
            _window.SetDraw("margin");
            image.DispObj(_window);
            if (mode == ProjectImageViewMode.NodeOverlay && images is not null)
                DisplayedOverlayCount = DrawOverlays(_window, images);
            if(mode==ProjectImageViewMode.Overlay)
                foreach(var layer in _layerRows)
                    if(layer.ShowMarks && layer.CanShowMarks && layer.Images is { } current)
                        DisplayedOverlayCount+=DrawOverlays(_window,current);
            IsImageVisible = FitButton.IsEnabled = true;
            EmptyMessage.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex) when (ex is VisionException or InvalidOperationException)
        {
            ShowEmpty("此图像暂时无法预览。");
            AppLog.Warning($"运行图像显示失败：{ex.Message}");
        }
        finally { composite?.Dispose(); }
    }

    private static int DrawOverlays(ImageSurface window, StageImages images)
    {
        foreach (var overlay in images.Overlays)
        {
            window.SetColor(overlay.Color);
            window.SetDraw(overlay.DrawMode);
            window.SetLineWidth(overlay.LineWidth);
            overlay.Object.DispObj(window);
        }
        if (images.Overlays.Count > 0 || images.Region is null) return images.Overlays.Count;

        VisionOps.Threshold(images.Region, out VisionObject foreground, 1, 255);
        using (foreground)
        {
            VisionOps.AreaCenter(foreground, out VisionValues area, out VisionValues row, out VisionValues column);
            using (area)
            using (row)
            using (column)
                if (area.Length == 0 || area.D <= 0) return 0;
            window.SetColor("green");
            window.SetDraw("margin");
            window.SetLineWidth(2);
            foreground.DispObj(window);
            return 1;
        }
    }

    private void ShowEmpty(string message)
    {
        EmptyMessage.Text = message;
        EmptyMessage.Visibility = Visibility.Visible;
        FitButton.IsEnabled = false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        ClearFrames();
        _layerSelections.Clear();
        _disposed = true;
        _window = null;
        PreviewView.Dispose();
    }

    private readonly record struct NodeKey(string FlowId, string NodeId);

    private sealed record ModeChoice(ProjectImageViewMode Value, string Label);

    private sealed class NodeChoice(NodeKey? key, string label, int colorIndex = 0,
        bool showProcessed = false, bool showRegion = false,bool showMarks=false) : ObservableObject
    {
        private bool _showProcessed = showProcessed;
        private bool _showRegion = showRegion;
        private bool _showMarks = showMarks;
        internal NodeKey? Key { get; } = key;
        internal bool TrialMissed { get; set; }
        internal string TrialInfo { get; set; }="";
        internal bool IsNotice { get; set; }
        public string Label { get; } = label;
        public string LayerName => Images?.NodeName ?? Label;
        public string ProcessedLabel => $"{LayerName}处理图";
        public string RegionLabel => $"{LayerName}提取区域";
        public string MarkLabel => $"{LayerName}标记";
        public string ProcessedTip => CanShowProcessed ? ProcessedLabel
            : Images?.Processed is null ? "此节点没有处理图。" : "此处理图无法与采集原图对齐。";
        public string RegionTip => CanShowRegion ? RegionLabel
            : Images?.Region is null ? "此节点没有提取区域。" : "此提取区域无法与采集原图对齐。";
        public Brush RegionColor { get; } = GetRegionBrush(colorIndex);
        internal int ColorIndex { get; } = colorIndex;
        internal StageImages? Images { get; private set; }
        internal long LastUpdated { get; set; }
        public bool CanShowProcessed => Images?.CanOverlayProcessed == true;
        public bool CanShowRegion => Images?.CanOverlayRegion == true;
        public bool CanShowMarks => Images is { } stage && (stage.Follows || stage.ToRawTransform==null)
            && (stage.Overlays.Count>0 || stage.CanOverlayRegion);
        public bool ShowProcessed { get => _showProcessed; set => Set(ref _showProcessed, value); }
        public bool ShowRegion { get => _showRegion; set => Set(ref _showRegion, value); }
        public bool ShowMarks { get => _showMarks; set => Set(ref _showMarks,value); }

        internal void ReplaceImages(StageImages images)
        {
            Images?.Dispose();
            Images = images;
            OnPropertyChanged(nameof(LayerName));
            OnPropertyChanged(nameof(ProcessedLabel));
            OnPropertyChanged(nameof(RegionLabel));
            OnPropertyChanged(nameof(CanShowProcessed));
            OnPropertyChanged(nameof(CanShowRegion));
            OnPropertyChanged(nameof(CanShowMarks));
            OnPropertyChanged(nameof(MarkLabel));
            OnPropertyChanged(nameof(ProcessedTip));
            OnPropertyChanged(nameof(RegionTip));
        }

        private static Brush GetRegionBrush(int colorIndex)
        {
            var (red, green, blue) = ProjectImageLayerComposer.GetRegionColor(colorIndex);
            var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
            brush.Freeze();
            return brush;
        }
    }

    private sealed class StageImages : IDisposable
    {
        internal FlowNodeKind? Kind { get; }
        internal long StepId { get; }
        internal NodeKey? AcquisitionSource { get; set; }
        internal bool Expired { get; set; }
        internal string NodeName { get; }
        internal string Source { get; }
        internal bool HasToolRegion { get; }
        internal bool IsBlob { get; }
        internal bool Missed { get; }
        internal bool Rejected { get; }
        internal string ResultCaption { get; }
        internal string CameraId { get; }
        internal Guid AcquisitionId { get; }
        internal ImageSource? BoardPreview { get; set; }
        internal double[]? ToRawTransform { get; }
        internal string PositionId { get; }
        internal PositionReading? Position { get; }
        internal bool Follows => PositionId.Length>0 && ToRawTransform!=null && Raw!=null;
        internal VisionObject? Raw { get; }
        internal VisionObject? Processed { get; }
        internal VisionObject? Input { get; }
        internal VisionObject? OverlayBase { get; }
        internal VisionObject? Region { get; }
        internal bool CanOverlayProcessed { get; }
        internal bool CanOverlayRegion { get; }
        internal List<DisplayOverlay> Overlays { get; } = [];

        internal StageImages(ProjectImageUpdate update)
        {
            NodeName = update.NodeName;
            Source = update.Source;
            var measurement=update.Frame.Result;
            Kind=update.Kind; StepId=update.StepId;
            HasToolRegion=update.Frame.HasExtractedRegionMask && update.Kind is FlowNodeKind.InspectionTool;
            IsBlob=HasToolRegion && (
                measurement?.ToolResults.Any(t=>CameraToolVariants.Family(t.ToolType)=="BlobArea")==true);
            Missed=update.Outcome==FlowJudgement.Undetected || measurement?.IsUndetected==true;
            Rejected=!Missed && (update.Outcome==FlowJudgement.Ng || measurement is { IsOk:false });
            string text=string.IsNullOrWhiteSpace(update.Detail) ? measurement?.Summary ?? "" : update.Detail;
            if(Missed && text.StartsWith("未检 · ",StringComparison.Ordinal)) text=text[5..];
            ResultCaption=(Rejected ? "NG · " : Missed || text.Length==0 || measurement==null ? "" : "OK · ")+text;
            CameraId = string.IsNullOrEmpty(update.CameraId) ? update.Frame.CameraId : update.CameraId;
            AcquisitionId = update.AcquisitionId == Guid.Empty ? Guid.NewGuid() : update.AcquisitionId;
            ToRawTransform = update.ToRawTransform?.ToArray();
            PositionId=update.PositionId;
            Position=update.Position;
            try
            {
                Raw = Copy(update.RawImage);
                VisionObject? processed = update.Frame.ToolInput ?? update.Frame.Original;
                VisionObject? overlayImage = Follows ? Raw : update.OverlayImage ?? update.Frame.Original;
                Processed = Copy(processed);
                if(update.Frame.ToolInput!=null) Input=Copy(update.Frame.Original);
                if (!ReferenceEquals(overlayImage, processed)) OverlayBase = Copy(overlayImage);
                Region = Copy(update.ExtractedRegionImage);
                var rawSize = ReadSize(Raw);
                CanOverlayProcessed = CanAlign(Processed, rawSize);
                CanOverlayRegion = CanAlign(Region, rawSize);
                foreach (var overlay in update.Frame.Overlays)
                {
                    if (overlay.Object.IsInitialized())
                        Overlays.Add(PositionMarks.Project(overlay,Follows ? ToRawTransform : null,asOutline:true));
                }
                if (Follows && Region!=null && Overlays.Count==0)
                    Overlays.Add(PositionMarks.Outline(Region,ToRawTransform!,update.IsIgnore));
                if (Follows && PositionId==update.NodeId && Position!=null)
                    Overlays.AddRange(PositionMarks.Axes(Position));
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private static VisionObject? Copy(VisionObject? image) => image?.IsInitialized() == true ? image.CopyObj(1, -1) : null;

        private bool CanAlign(VisionObject? layer, (int Width, int Height)? rawSize)
        {
            var layerSize = ReadSize(layer);
            if (layerSize is null || rawSize is null) return false;
            return ToRawTransform is null ? layerSize == rawSize
                : ToRawTransform.Length == 6 && ToRawTransform.All(double.IsFinite);
        }

        private static (int Width, int Height)? ReadSize(VisionObject? image)
        {
            if (image is null) return null;
            try
            {
                VisionOps.GetImageSize(image, out VisionValues width, out VisionValues height);
                using (width)
                using (height)
                    return width.Length == 1 && height.Length == 1 ? (width.I, height.I) : null;
            }
            catch (Exception ex) when (ex is VisionException or InvalidOperationException) { return null; }
        }

        public void Dispose()
        {
            Raw?.Dispose();
            Input?.Dispose();
            Processed?.Dispose();
            OverlayBase?.Dispose();
            Region?.Dispose();
            foreach (var overlay in Overlays) overlay.Dispose();
        }
    }
}
