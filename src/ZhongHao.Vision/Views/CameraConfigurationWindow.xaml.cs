using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using LocVision.Imaging;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;
using ZhongHao.Vision.ViewModels;

namespace ZhongHao.Vision.Views;

public partial class CameraConfigurationWindow : Window
{
    private readonly MainViewModel _viewModel;
    private ImageSurface? _originalWindow;
    private ImageSurface? _resultWindow;
    private CameraProfile? _channelCamera;
    private ChannelPreviewChoice[] _channelChoices = [];
    private bool _refreshingChannelChoices;
    private InspectionFrame? _channelFrame;
    private ChannelPreviewChoice? _channelChoice;
    private VisionObject? _channelImage;
    private Point _dragStart;
    private ToolCatalogItem? _dragPaletteItem;
    private VisionToolConfig? _dragTool;
    private CommunicationWindow? _communicationWindow;
    private bool _closingAfterOperation;
    private sealed record ExposureChoice(string Name, string Title);

    private void Calibrate_Click(object sender,RoutedEventArgs e)
    {
        if (!_viewModel.CanChangeProductRecipe || !NumberBinding.Check(this,message=>_viewModel.StatusText=message)) return;
        try
        {
            var camera=_viewModel.CurrentCamera;
            using var image=_viewModel.MeasurementImage(camera,out var source);
            new PixelCalibrationWindow(_viewModel,camera,image,source) { Owner=this }.ShowDialog();
        }
        catch (Exception ex) { MessageBox.Show(this,ex.Message,"无法打开两线标定",MessageBoxButton.OK,MessageBoxImage.Warning); }
    }

    private void ChooseArchive_Click(object sender, RoutedEventArgs e)
    {
        var camera = _viewModel.CurrentCamera;
        if (OutputFolderDialog.Choose(this, camera.ArchiveDirectory, Path.Combine(App.DataRoot, "Images")) is { } folder)
            camera.ArchiveDirectory = folder;
    }

    internal CameraConfigurationWindow(MainViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        Title = $"{App.ProductName} · 相机配置";
        ImageDisplayHelper.Attach(OriginalView, () => DisplayOriginal(_viewModel.CurrentFrame));
        ImageDisplayHelper.Attach(ResultView, () => DisplayRight(_viewModel.CurrentFrame));
        var choices = new List<ExposureChoice> { new("", "固定值 · 使用上方曝光") };
        choices.AddRange(viewModel.CreateProjectWorkflowDraft().GlobalVariables.Where(item => FlowVariableValues.CanBeExposure(item.Type))
            .Select(item => new ExposureChoice(item.Name, $"{item.Name} · {FlowVariableValues.Label(item.Type)}")));
        foreach (var profile in viewModel.Cameras)
            if (profile.ExposureVariable.Length > 0 && !choices.Any(item => item.Name == profile.ExposureVariable))
                choices.Add(new(profile.ExposureVariable, $"请重新绑定 · {profile.ExposureVariable}"));
        CameraExposureSelector.ItemsSource = choices;
        DataContext = _viewModel;
        _viewModel.CheckCameraNumbers = CheckCameraNumbers;
        _viewModel.FrameReady += DisplayFrame;
        _viewModel.FitRequested += FitViews;
        _viewModel.SnapshotSaveRequested += SaveSnapshot;
        _viewModel.TemplateEditorRequested += OpenTemplateEditor;
        _viewModel.ToolEditorRequested += OpenToolEditor;
        _viewModel.AiEditorRequested += OpenAiEditor;
        RefreshChannelChoices();
        Loaded += ConfigurationWindow_Loaded;
        PreviewKeyDown+=(_,e)=>
        {
            if(e.Key!=Key.F1 || Keyboard.Modifiers!=ModifierKeys.None) return;
            e.Handled=true;
            if(!e.IsRepeat) CameraHelp_Click(this,e);
        };
    }

    private void CameraHelp_Click(object sender,RoutedEventArgs e)
    {
        try
        {
            var path=Path.Combine(AppContext.BaseDirectory,"Help","workflow.html");
            if(!File.Exists(path)) throw new FileNotFoundException("请检查发布目录中的 Help/workflow.html。");
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute=true });
        }
        catch(Exception ex) { _viewModel.StatusText="打开操作指南失败。"+ex.Message; }
    }

    private void ConfigurationWindow_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= ConfigurationWindow_Loaded;
        BinaryButton.Content = _viewModel.IsBinaryView ? "原图叠加" : "二值图";
        FitViews();
    }

    private bool CheckCameraNumbers() =>
        NumberBinding.Check(this, message => _viewModel.StatusText = $"请修正标记的输入。{message}");

    private void CameraList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CameraList.SelectedItem is CameraProfile camera && camera.Id != _viewModel.CurrentCamera.Id)
            _viewModel.SelectCamera(camera);
    }

    private void ReturnToWorkflow_Click(object sender, RoutedEventArgs e) => Close();

    private void OriginalView_ImageReady(object sender, EventArgs e)
    {
        try
        {
            _originalWindow = (sender as ImageViewport ?? OriginalView).Surface;
            DisplayOriginal(_viewModel.CurrentFrame);
        }
        catch (Exception ex) { AppLog.Error("原图窗口初始化失败", ex); }
    }

    private void ResultView_ImageReady(object sender, EventArgs e)
    {
        try
        {
            _resultWindow = (sender as ImageViewport ?? ResultView).Surface;
            DisplayRight(_viewModel.CurrentFrame);
        }
        catch (Exception ex) { AppLog.Error("结果窗口初始化失败", ex); }
    }

    private void DisplayFrame(InspectionFrame? frame)
    {
        if (!ReferenceEquals(frame,_observedFrame))
        {
            _observedFrame=frame;
            var previous=_focusedTool;
            ClearToolFocus();
            _changedTools.Clear();
            if (previous!=null && frame?.CameraId==_viewModel.CurrentCamera.Id &&
                frame?.Result?.ToolResults.Any(t=>t.ToolId==previous.Id)==true)
            {
                _baseFrame=frame;
                _focusedTool=previous;
                _preferMask=PreferMask(previous);
            }
        }
        RefreshChannelChoices();
        DisplayOriginal(frame);
        DisplayRight(frame);
    }

    private void DisplayOriginal(InspectionFrame? frame)
    {
        if (frame is null)
            _originalWindow?.ClearWindow();
        else
            ImageDisplayHelper.Display(_originalWindow, frame, cleanOriginal: true);
    }

    private bool RefreshChannelChoices()
    {
        var camera = _viewModel.CurrentCamera;
        bool sameCamera = ReferenceEquals(_channelCamera, camera);
        var choices = ChannelPreviewChoice.ForCamera(camera).ToArray();
        if (sameCamera && _channelChoices.SequenceEqual(choices)) return false;
        string? selected = sameCamera ? ChannelPreviewBox.SelectedValue as string : null;
        _channelCamera = camera;
        _channelChoices = choices;
        _refreshingChannelChoices = true;
        try
        {
            ChannelPreviewBox.ItemsSource = choices;
            ChannelPreviewBox.SelectedValue = choices.Any(c => c.Id == selected) ? selected : ChannelPreviewChoice.ResultId;
        }
        finally { _refreshingChannelChoices = false; }
        return true;
    }

    private ChannelPreviewChoice? SelectedChannel => ChannelPreviewBox.SelectedItem is ChannelPreviewChoice choice
        && choice.Id != ChannelPreviewChoice.ResultId ? choice : null;

    private void ChannelPreviewBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_refreshingChannelChoices && _viewModel is not null) DisplayRight(_viewModel.CurrentFrame);
    }

    private void ChannelPreviewBox_DropDownOpened(object sender, EventArgs e)
    {
        if (RefreshChannelChoices()) DisplayRight(_viewModel.CurrentFrame);
    }

    private void DisplayRight(InspectionFrame? frame)
    {
        if (DrawFocused(frame)) return;
        ChannelPreviewHeading.ClearValue(TextBlock.ForegroundProperty);
        var choice = SelectedChannel;
        bool previewing = choice is not null;
        DetectionResultHeading.Visibility = previewing ? Visibility.Collapsed : Visibility.Visible;
        BinaryButton.Visibility = DetectionResultHeading.Visibility;
        BinaryButton.Content = _viewModel.IsBinaryView ? "原图叠加" : "二值图";
        BinaryButton.IsEnabled = frame?.Binary is not null;
        ChannelPreviewHeading.Visibility = previewing ? Visibility.Visible : Visibility.Collapsed;
        ChannelPreviewHeading.Text = previewing ? $"通道预览 · {choice!.Label}" : "";
        ChannelPreviewHeading.ToolTip = previewing ? choice!.Label : null;

        if (!ReferenceEquals(frame, _channelFrame) || choice != _channelChoice) ClearChannelImage();
        if (_resultWindow is null) return;
        if (frame?.Original is null)
        {
            _resultWindow.ClearWindow();
            return;
        }
        if (choice is null)
        {
            ImageDisplayHelper.Display(_resultWindow, frame, _viewModel.IsBinaryView);
            return;
        }

        try
        {
            if (_channelImage is null)
            {
                _channelImage = WorkflowInspectionEngine.CreateDisplayChannel(frame.Original, choice);
                _channelFrame = frame;
                _channelChoice = choice;
            }
            _resultWindow.ClearWindow();
            ImageDisplayHelper.Fit(_resultWindow, frame.Width, frame.Height);
            _channelImage.DispObj(_resultWindow);
        }
        catch (Exception ex)
        {
            ClearChannelImage();
            _resultWindow.ClearWindow();
            ChannelPreviewHeading.Text = "通道预览失败";
            ChannelPreviewHeading.ToolTip = ex.Message;
            AppLog.Error("相机配置通道预览失败", ex);
        }
    }

    private void ClearChannelImage()
    {
        _channelImage?.Dispose();
        _channelImage = null;
        _channelChoice = null;
        _channelFrame = null;
    }

    private void FitViews()
    {
        ImageDisplayHelper.ResetFit(_originalWindow);
        ImageDisplayHelper.ResetFit(_resultWindow);
        _viewModel.RefreshCurrentFrame();
    }

    private void OpenCommunication_Click(object sender, RoutedEventArgs e)
    {
        if (_communicationWindow is null)
        {
            _communicationWindow = new CommunicationWindow(_viewModel.Communication) { Owner = this };
            _communicationWindow.Closed += (_, _) => _communicationWindow = null;
            _communicationWindow.Show();
        }
        _communicationWindow.Activate();
    }

    private void ThemeButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var window = new ThemeSettingsWindow(App.Theme) { Owner = this };
            window.ShowDialog();
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "打开配色设置失败", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void BinaryButton_Click(object sender, RoutedEventArgs e)
    {
        if (_focusedTool!=null && SelectedChannel==null)
        {
            _preferMask=!_preferMask;
            DisplayRight(_viewModel.CurrentFrame);
            return;
        }
        _viewModel.IsBinaryView = !_viewModel.IsBinaryView;
        BinaryButton.Content = _viewModel.IsBinaryView ? "原图叠加" : "二值图";
        _viewModel.RefreshCurrentFrame();
    }

    private void CompareMatch_Click(object sender,RoutedEventArgs e)
    {
        if(!_viewModel.CanChangeProductRecipe || !CheckCameraNumbers()) return;
        var camera=_viewModel.CurrentCamera;
        if(!camera.Template.IsTrained || !File.Exists(camera.ShapeModelPath))
        {
            _viewModel.StatusText="请先打开模板窗口，导入并训练模板。";
            return;
        }
        try
        {
            using var image=_viewModel.MeasurementImage(camera,out var source);
            if(image==null) { _viewModel.StatusText="请先选择待检图片，或采集一张相机图像。";return; }
            var window=new MatchComparisonWindow(_viewModel.Engine,_viewModel.CreateCameraDraft(),image,source) { Owner=this };
            if(camera.SourceMode=="离线图片" && _viewModel.DisplayedFile is { } file)
                window.SetSamples(_viewModel.PendingImages.Select(i=>i.FilePath).ToArray(),file.Index);
            if(window.ShowDialog()!=true || window.ChosenTolerance is not int tolerance) return;
            camera.Template.ContourTolerance=tolerance;
            camera.Template.RefineOnMiss=window.Refine;
            camera.Template.FallbackToFullAngle=window.Fallback;
            camera.Template.AngleStart=window.AngleStart;
            camera.Template.AngleExtent=window.AngleExtent;
            _viewModel.StatusText=$"已采用容差 {tolerance} px、角度 {window.AngleStart:0.##}° 到 {window.AngleStart+window.AngleExtent:0.##}° 和重试设置，最低分数不变。请试跑并保存配置。";
        }
        catch(Exception ex) { _viewModel.StatusText="无法试匹配。"+ex.Message; }
    }

    private void OpenTemplateEditor(CameraProfile camera)
    {
        try
        {
            var draft = _viewModel.CreateCameraDraft();
            var editor = new TemplateEditorWindow(draft, _viewModel.Engine) { Owner = this };
            editor.TrainingSaved += () => _viewModel.CommitTemplateDraft(camera, draft);
            if (editor.ShowDialog() == true) _viewModel.CommitTemplateDraft(camera, draft);
            RefreshChannelChoices();
            _viewModel.RefreshCurrentFrame();
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "模板窗口打开失败", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void OpenToolEditor(VisionToolConfig tool)
    {
        if (!_viewModel.CanChangeProductRecipe) return;
        try
        {
            using var image = _viewModel.CreateEditorImage();
            var draft = _viewModel.CreateCameraDraft();
            var edited = draft.Tools.Single(item => item.Id == tool.Id);
            var editor = new ToolEditorWindow(edited, draft, image, _viewModel.Engine) { Owner = this };
            if (editor.ShowDialog() != true) return;
            _selecting=true;
            try { _viewModel.ApplyToolDraft(tool, edited); }
            finally { _selecting=false; }
            ClearToolFocus();
            ToolList.ScrollIntoView(edited);
            RefreshChannelChoices();
            _viewModel.RefreshCurrentFrame();
            _changedTools.Add(edited.Id);
            if(IsCaliper(edited)) FocusCameraTool(edited);
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "工具窗口打开失败", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void OpenAiEditor(CameraProfile camera)
    {
        try
        {
            var editor = new AiModelWindow(camera) { Owner = this };
            if (editor.ShowDialog() == true) _viewModel.QueueSave();
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "AI 设置窗口打开失败", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void ToolPalette_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_viewModel.CanChangeProductRecipe
            && FindParent<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext is ToolCatalogItem item)
            _viewModel.AddTool(item.Type);
    }

    private void ToolPalette_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(null);
        _dragPaletteItem = FindParent<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext as ToolCatalogItem;
        _dragTool = null;
    }

    private void ToolPalette_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_viewModel.CanChangeProductRecipe || e.LeftButton != MouseButtonState.Pressed || _dragPaletteItem is null) return;
        if ((e.GetPosition(null) - _dragStart).Length < 5) return;
        var data = new DataObject("toolType", _dragPaletteItem.Type);
        _dragPaletteItem = null;
        DragDrop.DoDragDrop(ToolPalette, data, DragDropEffects.Copy);
    }

    private void ToolList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(null);
        var origin = e.OriginalSource as DependencyObject;
        _dragTool = FindParent<ButtonBase>(origin) is not null || FindParent<ScrollBar>(origin) is not null
            ? null : FindParent<ListBoxItem>(origin)?.DataContext as VisionToolConfig;
        _dragPaletteItem = null;
        if(e.ClickCount==2 && _dragTool is { } item && IsCaliper(item) && _viewModel.CanChangeProductRecipe)
        {
            _dragTool=null;
            e.Handled=true;
            OpenToolEditor(item);
        }
    }

    private void ToolList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_viewModel.CanChangeProductRecipe || e.LeftButton != MouseButtonState.Pressed || _dragTool is null) return;
        if ((e.GetPosition(null) - _dragStart).Length < 5) return;
        var data = new DataObject("toolId", _dragTool.Id);
        _dragTool = null;
        DragDrop.DoDragDrop(ToolList, data, DragDropEffects.Move);
    }

    private void ToolList_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = !_viewModel.CanChangeProductRecipe ? DragDropEffects.None
            : e.Data.GetDataPresent("toolType") ? DragDropEffects.Copy
            : e.Data.GetDataPresent("toolId") ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void ToolList_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (!_viewModel.CanChangeProductRecipe) return;
        int index = GetDropIndex(e);
        if (e.Data.GetDataPresent("toolType") && e.Data.GetData("toolType") is string type)
            _viewModel.InsertTool(type, index);
        else if (e.Data.GetDataPresent("toolId") && e.Data.GetData("toolId") is string id)
        {
            var tool = _viewModel.CurrentCamera.Tools.FirstOrDefault(t => t.Id == id);
            if (tool is not null) _viewModel.MoveToolTo(tool, index);
        }
    }

    private int GetDropIndex(DragEventArgs e)
    {
        for (int i = 0; i < ToolList.Items.Count; i++)
        {
            if (ToolList.ItemContainerGenerator.ContainerFromIndex(i) is ListBoxItem container)
            {
                var point = e.GetPosition(container);
                if (point.Y < container.ActualHeight / 2) return i;
                if (point.Y <= container.ActualHeight) return i + 1;
            }
        }
        return ToolList.Items.Count;
    }

    private static T? FindParent<T>(DependencyObject? child) where T : DependencyObject
    {
        while (child is not null)
        {
            if (child is T parent) return parent;
            child = child switch
            {
                Visual or Visual3D => VisualTreeHelper.GetParent(child),
                FrameworkContentElement content => content.Parent ?? ContentOperations.GetParent(content),
                ContentElement content => ContentOperations.GetParent(content),
                _ => LogicalTreeHelper.GetParent(child)
            };
        }
        return null;
    }

    private void ResultsGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FindParent<DataGridRow>(e.OriginalSource as DependencyObject)?.Item is InspectionResult result)
            OpenResultReview(result);
    }

    private void ReviewResult_Click(object sender, RoutedEventArgs e)
    {
        if (ResultsGrid.SelectedItem is InspectionResult result) OpenResultReview(result);
    }

    private void OpenResultReview(InspectionResult result)
    {
        var records = _viewModel.ResultsView.Cast<InspectionResult>().ToArray();
        new ResultReviewWindow(records, result) { Owner = this }.ShowDialog();
    }

    internal void SaveSnapshot(string path)
    {
        if (_resultWindow is null) return;
        bool previewing = SelectedChannel is not null || _focusedTool is not null;
        var frame = _viewModel.CurrentFrame;
        try
        {
            if (previewing) ImageDisplayHelper.Display(_resultWindow, frame, _viewModel.IsBinaryView);
            _resultWindow.DumpWindow(Path.GetExtension(path).Equals(".jpg", StringComparison.OrdinalIgnoreCase) ? "jpeg" : "png", path);
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "结果图保存失败", MessageBoxButton.OK, MessageBoxImage.Warning); }
        finally { if (previewing) DisplayRight(frame); }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || _viewModel.CanChangeProductRecipe) return;

        e.Cancel = true;
        if (_closingAfterOperation) return;
        _closingAfterOperation = true;
        ReturnToWorkflowButton.Content = "正在等待当前操作结束…";
        ReturnToWorkflowButton.IsEnabled = false;
        _viewModel.PropertyChanged += AwaitOperationCompletion;
        if (_viewModel.StopCommand.CanExecute(null)) _viewModel.StopCommand.Execute(null);
    }

    private void AwaitOperationCompletion(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainViewModel.CanChangeProductRecipe) || !_viewModel.CanChangeProductRecipe) return;
        _viewModel.PropertyChanged -= AwaitOperationCompletion;
        Dispatcher.BeginInvoke(() =>
        {
            if (!IsLoaded) return;
            _closingAfterOperation = false;
            Close();
        });
    }

    protected override void OnClosed(EventArgs e)
    {
        Loaded -= ConfigurationWindow_Loaded;
        _viewModel.PropertyChanged -= AwaitOperationCompletion;
        _viewModel.FrameReady -= DisplayFrame;
        _viewModel.FitRequested -= FitViews;
        _viewModel.SnapshotSaveRequested -= SaveSnapshot;
        _viewModel.TemplateEditorRequested -= OpenTemplateEditor;
        if (_viewModel.CheckCameraNumbers == CheckCameraNumbers) _viewModel.CheckCameraNumbers = null;
        _viewModel.ToolEditorRequested -= OpenToolEditor;
        _viewModel.AiEditorRequested -= OpenAiEditor;
        ClearToolFocus();
        ClearChannelImage();
        base.OnClosed(e);
    }
}
