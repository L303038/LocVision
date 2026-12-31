using System.Windows;
using System.ComponentModel;
using System.IO;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Threading;
using LocVision.Imaging;
using Microsoft.Win32;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;
using ZhongHao.Vision.ViewModels;

namespace ZhongHao.Vision.Views;

public partial class ToolEditorWindow : Window
{
    private readonly WorkflowInspectionEngine _engine;
    private readonly CameraProfile _camera;
    private readonly VisionToolConfig _tool;
    private readonly VisionObject _image;
    private readonly List<ToolParameterItem> _parameterItems;
    private DefectParameterOption[]? _edgeSides;
    private ToolParameterItem? _edgeSide;
    private readonly ToolResultViewModel _result = new();
    private readonly bool _isDefectTool;
    private readonly bool _usesRoi;
    private readonly bool _usesDefectChannel;
    private readonly DispatcherTimer _channelPreviewTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private ImageSurface? _window;
    private InspectionFrame? _lastFrame;
    private bool _previewDirty;
    private bool _hideJudgement;
    internal RoiRubberBand? RoiBand { get; private set; }
    private bool _committingRoi;
    private double? _currentPoseRow, _currentPoseColumn, _currentPoseAngle;
    private (int Row, int Column)? _lastSampledPixel;

    /// <summary>在当前图像上运行模板定位，拿到模板的位置与角度供 ROI 跟随参考使用。</summary>
    private (double Row, double Column, double AngleRad, bool Found) DetectCurrentTemplatePose()
    {
        if (!_camera.Template.Enabled) return (0, 0, 0, false);
        try
        {
            InspectionFrame? frame = null;
            // 只运行模板定位，不执行本工具，避免递归调参
            frame = _engine.Inspect(_image, "ROI参考位姿", _camera, "__TEMPLATE_ONLY__");
            using (frame)
            {
                var template = frame.Result?.ToolResults.FirstOrDefault(t => t.ToolType == "ShapeMatch");
                if (template is null || !template.IsOk) return (0, 0, 0, false);
                return (template.CenterRow, template.CenterColumn, template.Angle * Math.PI / 180.0, true);
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("ROI 参考模板位姿检测失败", ex);
            return (0, 0, 0, false);
        }
    }

    private void RefreshPoseText()
    {
        if (_currentPoseRow is null)
        {
            CurrentPoseText.Text = _camera.Template.Enabled
                ? "当前图像模板：未找到（无法捕获参考位姿）"
                : "当前图像模板：模板未启用";
            CapturePoseButton.IsEnabled = false;
            return;
        }
        CurrentPoseText.Text = $"当前图像模板：({_currentPoseRow:F0},{_currentPoseColumn:F0}) {_currentPoseAngle * 180 / Math.PI:F0}°";
        CapturePoseButton.IsEnabled = true;
    }

    public ToolEditorWindow(VisionToolConfig tool, CameraProfile camera, VisionObject image, WorkflowInspectionEngine engine)
    {
        InitializeComponent();
        _tool = tool;
        _camera = camera;
        _engine = engine;
        ImageDisplayHelper.Attach(PreviewView, RedrawPreview);
        _isDefectTool = VisionToolCatalog.IsDefectTool(tool.Type);
        _usesRoi = VisionToolCatalog.UsesRoi(tool.Type);
        _usesDefectChannel = VisionToolCatalog.UsesDefectChannel(tool.Type);
        VisionOps.CopyObj(image, out _image, 1, -1);
        DataContext = tool;
        Title = $"{tool.Name} · {camera.Name} · 参数调试";
        _parameterItems = VisionToolCatalog.CreateParameterItems(tool);
        PrepareParameterChoices();
        bool ocr = tool.Type == "FindCharacters";
        OcrParameters.Visibility = ocr ? Visibility.Visible : Visibility.Collapsed;
        if (ocr)
        {
            OcrParameters.DataContext = _parameterItems.ToDictionary(i => i.Definition.Key);
            OcrResultPanel.DataContext = _result;
        }
        ResultPanel.Visibility = ocr ? Visibility.Collapsed : Visibility.Visible;
        if (_isDefectTool)
        {
            var settings = _parameterItems.ToDictionary(i => i.Definition.Key);
            bool reference = tool.Type == "ReferenceDefect";
            bool threshold = tool.Type == "ThresholdDefect";
            if (threshold) settings["DefectThresholdMode"].Value = tool.GetThresholdMode();
            // 隐藏的阈值、良品和通道分组仍有 XAML 绑定。
            foreach (var parameter in new[] { "ThresholdDefect", "ReferenceDefect" }.SelectMany(type => VisionToolCatalog.Get(type).Parameters))
                settings.TryAdd(parameter.Key, new ToolParameterItem(parameter, parameter.DefaultValue));
            DefectParameters.DataContext = settings;
            ShapeFilterSection.IsExpanded = new[] { "MinBoxWidth", "MaxBoxWidth", "MinBoxHeight", "MaxBoxHeight", "ExcludeBorderPx" }
                .Any(key => settings[key].Value != "0");
            GrayThresholdFields.Visibility = threshold ? Visibility.Visible : Visibility.Collapsed;
            ReferenceThresholdFields.Visibility = ReferenceBoxOptions.Visibility = reference ? Visibility.Visible : Visibility.Collapsed;
            DefectChannelPanel.Visibility = ChannelViewItem.Visibility = _usesDefectChannel ? Visibility.Visible : Visibility.Collapsed;
            DefectUsePreprocessBox.Visibility = settings.ContainsKey("DefectUseCameraPreprocess") ? Visibility.Visible : Visibility.Collapsed;
            if (!threshold && !reference) AddDefectMethodFields(VisionToolCatalog.Get(tool.Type), settings);
            if (tool.Type == "GoodSampleDefect") ConfigureSampleEditor();
            _channelPreviewTimer.Tick += ChannelPreviewTimer_Tick;
        }
        DefectParameters.Visibility = PreviewModeBox.Visibility = _isDefectTool ? Visibility.Visible : Visibility.Collapsed;
        PixelReadout.Visibility = _usesDefectChannel ? Visibility.Visible : Visibility.Collapsed;
        if (_isDefectTool)
        {
            if (_usesDefectChannel)
            {
                PreviewView.ImageMouseMove += PreviewView_ImageMouseMove;
                PreviewView.MouseLeave += (_, _) => ResetPixelReadout();
            }
            ResetPixelReadout();
        }
        PreviewTitle.Text = _usesRoi ? "拖框内移动，拖边角调整大小" : "根据上游工具的测量结果计算";
        if(CaliperPlan.For(tool.Type) is { } kind)
        {
            CaliperButton.Visibility=Visibility.Visible;
            CaliperButton.Content=(_tool.Roi.Enabled ? "调整" : "画")+CaliperPlan.Title(kind)+"…";
            PreviewTitle.Text="在图像上绘制和试测";
            RoiHelp.Text=kind switch
            {
                CaliperKind.Line=>"点上方直线卡尺按钮，在图上拖动、旋转或调整卡尺。",
                CaliperKind.Circle=>"点上方圆卡尺按钮，从圆心拖到圆周，或在圆周点三下。矩形框的短边为基准直径。",
                _=>"点上方找点卡尺按钮，横跨边缘拖动。矩形框的宽度为扫描长度。"
            };
        }
        if (!_usesRoi)
        {
            RoiButton.Visibility = RoiOptions.Visibility = AlignmentOptions.Visibility = Visibility.Collapsed;
            SetupSection.Header = "工具信息";
        }
        GenericParameterPanel.Visibility = _isDefectTool || ocr ? Visibility.Collapsed : Visibility.Visible;
        SetupSection.IsExpanded = !_isDefectTool && !ocr;
        PreviewModeBox.SelectedValue = DefaultPreviewMode;
        ParameterItemsControl.ItemsSource = _parameterItems;
        ResultPanel.DataContext = _result;
        if (_tool.Family is "StraightEdgeDefect" or "StripDefect")
            RoiHelp.Text = "此工具需要启用 ROI。请沿被测直边或条带画一个长框，留出背景。";
        _tool.Roi.PropertyChanged += OnRoiChanged;
        _tool.PropertyChanged += OnRoiAlignmentChanged;
        foreach (var item in _parameterItems) item.PropertyChanged += OnParameterChanged;
    }

    private string DefaultPreviewMode => _usesDefectChannel ? "Channel" : "Original";

    private void AddDefectMethodFields(ToolCatalogItem tool, IReadOnlyDictionary<string, ToolParameterItem> settings)
    {
        DefectMethodTitle.Text = "检测设置";
        DefectMethodFields.Visibility = Visibility.Visible;
        DefectMethodFields.Children.Add(new TextBlock
        {
            Text = tool.Description, Style = (Style)FindResource("MutedText"), TextWrapping = TextWrapping.Wrap
        });
        var grid = new UniformGrid { Columns = 2 };
        foreach (var parameter in tool.DefectMethodParameters)
        {
            var column = new StackPanel { Margin = new Thickness(0, 6, 6, 0) };
            var label = new Label { Content = parameter.Label, Padding = new Thickness(0, 0, 0, 3) };
            var binding = new Binding(nameof(ToolParameterItem.Value))
            {
                Source = settings[parameter.Key], Mode = BindingMode.TwoWay,
                UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
            };
            Control input;
            if (DefectOptions(parameter.Key) is { } options)
            {
                if (parameter.Key == "EdgeSide")
                {
                    _edgeSides = options;
                    _edgeSide = settings[parameter.Key];
                }
                var combo = new ComboBox { ItemsSource = options, SelectedValuePath = "Value", DisplayMemberPath = "Label" };
                combo.SetBinding(Selector.SelectedValueProperty, binding);
                input = combo;
            }
            else
            {
                var text = new TextBox();
                text.SetBinding(TextBox.TextProperty, binding);
                input = text;
            }
            input.ToolTip = parameter.Description;
            label.Target = input;
            column.Children.Add(label);
            column.Children.Add(input);
            grid.Children.Add(column);
        }
        DefectMethodFields.Children.Add(grid);
    }

    private sealed class DefectParameterOption(string value, string label) : ObservableObject
    {
        private string _label = label;
        public string Value { get; } = value;
        public string Label { get => _label; set => Set(ref _label, value); }
    }

    private void ShowScanDirection(RoiRubberBand band, double angleRad)
    {
        if (_edgeSides is null || _edgeSide is null) return;
        double angle = WorkflowInspectionEngine.ScanAngle(angleRad, _tool.Roi.Width, _tool.Roi.Height);
        int octant = ((int)Math.Round(angle * 4 / Math.PI, MidpointRounding.AwayFromZero) % 8 + 8) % 8;
        // 仅更新标签，不重建选项，以免双向绑定清空已保存的 Top / Bottom。
        _edgeSides[0].Label = ScanDirections[octant];
        _edgeSides[1].Label = ScanDirections[(octant + 4) % 8];
        band.ScanFromEnd = _edgeSide.Value switch { "Top" => false, "Bottom" => true, _ => null };
    }

    private static readonly string[] ScanDirections =
        ["↓ 从上向下", "↘ 左上向右下", "→ 从左向右", "↗ 左下向右上",
         "↑ 从下向上", "↖ 右下向左上", "← 从右向左", "↙ 右上向左下"];

    private static DefectParameterOption[]? DefectOptions(string key) => key switch
    {
        "LocalBackgroundMode" => [new("Mean", "局部均值"), new("Morphology", "形态背景"),
            new("PairX", "双侧对比 · 左右"), new("PairY", "双侧对比 · 上下"), new("PairXY", "双侧对比 · 横纵")],
        "GoodNormalize" => [new("true", "开启"), new("false", "关闭")],
        "DefectPolarity" => [new("Both", "亮暗都找"), new("Dark", "只找暗缺陷"), new("Light", "只找亮缺陷")],
        "ScanPolarity" => [new("Light", "亮主体"), new("Dark", "暗主体")],
        "EdgeSide" => [new("Top", "正向找边"), new("Bottom", "反向找边")],
        "ColorRule" => [new("Outside", "范围外为缺陷"), new("Inside", "范围内为缺陷")],
        _ => null
    };

    private void PreviewView_ImageReady(object sender, EventArgs e)
    {
        try
        {
            _window = PreviewView.Surface;
            RefreshInputFrame();
            var pose = DetectCurrentTemplatePose();
            if (pose.Found) { _currentPoseRow = pose.Row; _currentPoseColumn = pose.Column; _currentPoseAngle = pose.AngleRad; }
            RefreshPoseText();
            if (!_usesRoi) return;
            RoiBand?.Dispose();
            RoiBand = new RoiRubberBand(PreviewView, RedrawBase, showRegionNumbers: false);
            RoiBand.Completed += (r1, c1, r2, c2) =>
                CommitRoi(new RoiRect { Row1 = r1, Column1 = c1, Row2 = r2, Column2 = c2 });
            RoiBand.RectChanged += (_, roi) => CommitRoi(roi);
            RoiBand.StateChanged += UpdateRoiButton;
            SyncRoi();
            if(_tool.Roi.Enabled && CaliperPlan.For(_tool.Type)!=null)
            {
                // ImageReady 早于部分 ROI 绑定的首个 TextChanged。等初次绑定完成，避免一开窗就清除结果。
                var initial=_lastFrame;
                Dispatcher.InvokeAsync(()=>
                {
                    if(IsLoaded && IsVisible && IsEnabled && ReferenceEquals(initial,_lastFrame)) PreviewSavedCaliper();
                },DispatcherPriority.Loaded);
            }
        }
        catch (Exception ex) { AppLog.Error("工具预览窗口初始化失败", ex); }
    }

    private void PreviewSavedCaliper()
    {
        // 打开调参时复用已经找到的模板位姿，不再次查找模板，也不执行其他工具。
        if(_camera.Template.Enabled && _tool.UseTemplateAlignment && !_currentPoseRow.HasValue)
        {
            PreviewFeedback.SetResourceReference(TextBlock.ForegroundProperty,"DangerBrush");
            PreviewFeedback.Text="未检 · 本图模板未定位。";
            return;
        }
        try
        {
            var pose=_currentPoseRow is { } row ? new ToolRunResult
            {
                IsOk=true,CenterRow=row,CenterColumn=_currentPoseColumn!.Value,
                Angle=_currentPoseAngle!.Value*180/Math.PI
            } : null;
            var frame=_engine.InspectProjectTool(_image,"卡尺预览",_camera,_tool,pose,false,
                new Dictionary<string,ToolRunResult>());
            ShowFrame(frame);
            var value=frame.Result!.ToolResults.Single();
            _result.Update(value,_camera.PixelSizeUm);
            PreviewFeedback.SetResourceReference(TextBlock.ForegroundProperty,value.IsOk ? "AccentBrush" : "DangerBrush");
            PreviewFeedback.Text="本图预览 "+value.Status+" · "+(value.IsUndetected ? value.Detail : value.DisplayValue);
        }
        catch(Exception ex)
        {
            _result.Reset();
            PreviewFeedback.SetResourceReference(TextBlock.ForegroundProperty,"DangerBrush");
            PreviewFeedback.Text="未检 · "+ex.Message;
        }
    }

    private void RedrawBase()
    {
        if (_lastFrame is null) return;
        bool mask = Equals(PreviewModeBox.SelectedValue, "Mask") && MaskViewItem.IsEnabled && _lastFrame.HasToolMask;
        bool channel = Equals(PreviewModeBox.SelectedValue, "Channel");
        ImageDisplayHelper.Display(_window, _lastFrame, showBinary: mask, cleanOriginal: mask || _previewDirty,
            showToolInput: channel, hideJudgement: _hideJudgement);
    }

    private void RedrawPreview()
    {
        if (RoiBand is { } band) band.Refresh();
        else RedrawBase();
    }

    private void PreviewMode_Changed(object sender, SelectionChangedEventArgs e) => RedrawPreview();

    private void OnRoiChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_committingRoi) return;
        InvalidatePreview();
        SyncRoi();
    }

    private void Caliper_Click(object sender,RoutedEventArgs e)
    {
        if(CaliperPlan.For(_tool.Type) is not { } kind) return;
        try
        {
            (double Row,double Column,double AngleRad)? pose=_currentPoseRow is double row
                ? (row,_currentPoseColumn!.Value,_currentPoseAngle!.Value) : null;
            if(_tool.UseTemplateAlignment && _camera.Template.Enabled && pose==null)
            {
                PreviewFeedback.Text="本图未匹配模板。请换一张可定位的基准图，或关闭此工具的模板对齐。";
                return;
            }
            var draft=_tool.InFixedImage();
            draft.Parameters=new(_tool.Parameters);
            foreach(var item in _parameterItems) draft.Parameters[item.Definition.Key]=item.Value;
            var location=WorkflowInspectionEngine.GetRoiGeometry(_tool,_camera.Template,pose);
            var previous=CaliperPlan.FromTool(draft,location);
            if(!_tool.Roi.Enabled || !ToolParameterValidation.ValidGeometry(_tool.Roi))
                previous=previous with { Stroke=default,BasisAngle=0,HalfRange=kind==CaliperKind.Circle ? previous.HalfRange : 12,
                    HalfWidth=kind==CaliperKind.Point ? 3 : previous.HalfWidth };
            var dialog=new CaliperWindow(_camera,_image,_tool.Name,kind,previous,true){ Owner=this };
            if(dialog.ShowDialog()!=true || dialog.Result is not { } plan) return;
            AdoptCaliper(plan);
            Preview_Click(sender,e);
        }
        catch(Exception ex) { PreviewFeedback.Text="卡尺绘制失败。"+ex.Message; }
    }

    internal void AdoptCaliper(CaliperPlan plan)
    {
        var p=plan.Parameters();
        foreach(var pair in p) _tool.Parameters[pair.Key]=pair.Value;
        foreach(var item in _parameterItems)
            if(p.TryGetValue(item.Definition.Key,out var value)) item.Value=value;
        CaliperButton.Content="调整"+CaliperPlan.Title(plan.Kind)+"…";
        var roi=plan.ToRoi();
        CommitRoi(new RoiRect { Row1=roi.Row1,Column1=roi.Column1,Row2=roi.Row2,Column2=roi.Column2,AngleRad=roi.Angle*Math.PI/180 });
    }

    private void RoiTextChanged(object sender, TextChangedEventArgs e) => InvalidatePreview();

    private void InvalidatePreview()
    {
        if (_window is null || _committingRoi || _previewDirty || _lastFrame?.Result is null) return;
        _previewDirty = true;
        _result.Reset();
        MaskViewItem.IsEnabled = false;
        if (Equals(PreviewModeBox.SelectedValue, "Mask")) PreviewModeBox.SelectedValue = DefaultPreviewMode;
        PreviewFeedback.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        PreviewFeedback.Text = "设置已更改。请点击「应用参数并预览」重新检测。";
        RedrawPreview();
    }

    private void OnRoiAlignmentChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(VisionToolConfig.UseTemplateAlignment) or nameof(VisionToolConfig.ReferencePoseText)
            or nameof(VisionToolConfig.ShowRoi) or nameof(VisionToolConfig.Enabled))
        {
            InvalidatePreview();
            SyncRoi();
        }
    }

    private void SyncRoi()
    {
        if (_committingRoi || RoiBand is not { } band || !ToolParameterValidation.ValidGeometry(_tool.Roi)) return;
        (double Row, double Column, double AngleRad)? pose = _currentPoseRow is double row
            ? (row, _currentPoseColumn!.Value, _currentPoseAngle!.Value) : null;
        var roi = WorkflowInspectionEngine.GetRoiGeometry(_tool, _camera.Template, pose);
        ShowScanDirection(band, roi.AngleRad);
        if (!_tool.Roi.Enabled)
        {
            band.SetRegions([]);
            return;
        }

        double halfHeight = Math.Max(1, _tool.Roi.Height / 2), halfWidth = Math.Max(1, _tool.Roi.Width / 2);
        band.SetRegions([new RoiRect
        {
            Row1 = roi.CenterRow - halfHeight, Row2 = roi.CenterRow + halfHeight,
            Column1 = roi.CenterColumn - halfWidth, Column2 = roi.CenterColumn + halfWidth,
            AngleRad = roi.AngleRad
        }], 0);
    }

    private void CommitRoi(RoiRect roi)
    {
        _committingRoi = true;
        try
        {
            _tool.Roi.Row1 = roi.Row1;
            _tool.Roi.Row2 = roi.Row2;
            _tool.Roi.Column1 = roi.Column1;
            _tool.Roi.Column2 = roi.Column2;
            _tool.Roi.Angle = roi.AngleRad * 180 / Math.PI;
            _tool.Roi.Enabled = true;
            // 当前图像上的框成为新的参考，复检时检测区域与编辑位置一致。
            if (_currentPoseRow is double row)
                _tool.SetReferencePose(row, _currentPoseColumn!.Value, _currentPoseAngle!.Value);
        }
        finally { _committingRoi = false; }

        SyncRoi();
        _channelPreviewTimer.Stop();
        RefreshInputFrame();
        _result.Reset();
        PreviewFeedback.Text = $"ROI 已调整为 {roi.Column2 - roi.Column1:F0} × {roi.Row2 - roi.Row1:F0} px，可重新预览。";
    }

    private void PreviewView_ImageMouseMove(object sender, ImageViewport.ImageMouseEventArgs e)
    {
        if (_lastFrame is not { ToolInput: { } channel } frame || !double.IsFinite(e.Row) || !double.IsFinite(e.Column)) return;
        var pixel = (Row: (int)Math.Round(e.Row), Column: (int)Math.Round(e.Column));
        if (pixel.Row < 0 || pixel.Row >= frame.Height || pixel.Column < 0 || pixel.Column >= frame.Width)
        {
            ResetPixelReadout();
            return;
        }
        if (_lastSampledPixel == pixel) return;
        _lastSampledPixel = pixel;
        VisionOps.GetGrayval(channel, pixel.Row, pixel.Column, out VisionValues value);
        using (value)
            PixelReadout.Text = $"X {pixel.Column:N0}   Y {pixel.Row:N0}   检测通道灰度 {value.D:0.##}";
    }

    private void ResetPixelReadout()
    {
        _lastSampledPixel = null;
        PixelReadout.Text = "将鼠标移到图像上查看检测通道灰度";
    }

    private static bool IsChannelSetting(ToolParameterItem item) => item.Definition.Key
        is "DefectChannel" or "DefectRedWeight" or "DefectGreenWeight" or "DefectBlueWeight" or "DefectUseCameraPreprocess";

    private void OnParameterChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ToolParameterItem.Value) || _window is null || sender is not ToolParameterItem item) return;
        InvalidatePreview();
        if (item == _edgeSide) SyncRoi();
        if (!_isDefectTool || !IsChannelSetting(item)) return;
        _channelPreviewTimer.Stop();
        _channelPreviewTimer.Start();
    }

    private void ChannelPreviewTimer_Tick(object? sender, EventArgs e)
    {
        _channelPreviewTimer.Stop();
        try
        {
            PreviewModeBox.SelectedValue = "Channel";
            RefreshInputFrame();
            _result.Reset();
            PreviewFeedback.Text = "已显示处理后的通道图，可框选 ROI 或运行预览。";
        }
        catch (Exception ex)
        {
            _result.Reset();
            PreviewFeedback.Text = ex.Message;
        }
    }

    private void RefreshInputFrame()
    {
        if (!_usesDefectChannel)
        {
            // 编辑框由 RoiRubberBand 按当前位姿绘制，避免把其他工具的旧框也叠上来。
            ShowFrame(_engine.CreatePreview(_image, _camera, templateOnly: true, showConfiguredRegions: false));
            return;
        }
        var channelPreview = new VisionToolConfig
        {
            Type = _tool.Type,
            Parameters = _parameterItems.Where(IsChannelSetting).ToDictionary(p => p.Definition.Key, p => p.Value)
        };
        ShowFrame(_engine.CreateDefectToolPreview(_image, _camera, channelPreview));
    }

    private void Roi_Click(object sender, RoutedEventArgs e)
    {
        if (RoiBand is not { } band) return;
        if (band.IsArmed) band.Disarm();
        else
        {
            if (_isDefectTool) PreviewModeBox.SelectedValue = DefaultPreviewMode;
            band.Arm();
        }
    }

    private void UpdateRoiButton()
    {
        RoiButton.Content = RoiBand?.IsArmed == true ? "拖拽框选 · 取消" : "框选 ROI";
        RoiButton.Background = RoiBand?.IsArmed == true ? System.Windows.Media.Brushes.DarkCyan : System.Windows.Media.Brushes.Transparent;
    }

    private void BrowseReference_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ToolParameterItem item }) return;
        var dialog = new OpenFileDialog
        {
            Title = "选择与模板同一视角的良品参考图",
            Filter = "工业图像|*.bmp;*.png;*.jpg;*.jpeg;*.tif;*.tiff;*.jp2|所有文件|*.*"
        };
        if (dialog.ShowDialog(this) != true) return;
        var relative = Path.GetRelativePath(App.DataRoot, dialog.FileName);
        item.Value = Path.IsPathRooted(relative) || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? dialog.FileName : relative;
        PreviewFeedback.Text = $"已选择良品图 {Path.GetFileName(dialog.FileName)}，可预览本图缺陷。";
    }

    private async void Preview_Click(object sender, RoutedEventArgs e)
    {
        if (_learning is not null || !ValidateEditor()) return;
        _channelPreviewTimer.Stop();
        ApplyParameters();
        if (!VerifyLearnedSettings()) return;
        IsEnabled = false;
        PreviewButton.Content = "正在运行…";
        try
        {
            InspectionFrame? frame = null;
            await Task.Run(() =>
            {
                var copy = _image;
                frame = _engine.Inspect(copy, "工具参数预览", _camera, _tool.Id, showToolRoi: false);
            });
            if (frame is not null)
            {
                var toolResult = frame.Result?.ToolResults.FirstOrDefault(r => r.ToolId == _tool.Id);
                var alignment = frame.Result?.ToolResults.FirstOrDefault(r => r.ToolType == "ShapeMatch");
                bool incomplete = toolResult is null || toolResult.ExecutionFailed || toolResult.MissingPrerequisites;
                ShowFrame(frame, incomplete || alignment is { IsOk: false });
                if (toolResult is not null)
                {
                    _result.Update(toolResult, _camera.PixelSizeUm);
                    PreviewFeedback.Text = alignment is { IsOk: false }
                        ? "本图未匹配模板。正式检测将判为未检，请先核对定位。"
                        : toolResult.IsUndetected ? "未检 · "+toolResult.Detail
                        : incomplete ? $"预览未完成 · {toolResult.Detail}"
                        : toolResult is { ToolType: "FindLine", MeasuredEdgePoints: 0 }
                            ? toolResult.Detail : $"本图预览 {toolResult.Status} · {toolResult.DisplayValue}";
                    if (alignment is not { IsOk: false } && toolResult is { IsOk: false, ExecutionFailed: false } && CameraToolVariants.Family(toolResult.ToolType) == "DataCode")
                        PreviewFeedback.Text = $"本图预览 NG · {toolResult.Detail}" +
                            (toolResult.HasDecodedText ? $" · {toolResult.ValueText}" : "。请核对码制、ROI 和清晰度。");
                }
                else
                {
                    _result.Reset();
                    PreviewFeedback.Text = "未生成工具结果，请查看检测流程。";
                    _result.SetMessage(PreviewFeedback.Text);
                }
            }
        }
        catch (Exception ex)
        {
            InvalidatePreview();
            _result.Reset();
            PreviewFeedback.Text = "运行失败：" + ex.Message;
            _result.SetMessage(PreviewFeedback.Text);
            MessageBox.Show(ex.Message, "工具预览失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { IsEnabled = true; PreviewButton.Content = "应用参数并预览"; }
    }

    private void ShowFrame(InspectionFrame frame, bool hideJudgement = false)
    {
        _lastFrame?.Dispose();
        _lastFrame = frame;
        _previewDirty = false;
        _hideJudgement = hideJudgement;
        if (_usesDefectChannel) ResetPixelReadout();
        MaskViewItem.IsEnabled = frame.HasToolMask;
        if (!frame.HasToolMask && Equals(PreviewModeBox.SelectedValue, "Mask"))
            PreviewModeBox.SelectedValue = DefaultPreviewMode;
        RedrawPreview();
    }

    private void ApplyParameters()
    {
        foreach (var item in _parameterItems) _tool.Parameters[item.Definition.Key] = item.Value;
    }

    private void CapturePose_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPoseRow is null)
        {
            MessageBox.Show("当前图像未检测到模板，无法捕获参考位姿。请先启用模板并确认本图能匹配成功。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _tool.SetReferencePose(_currentPoseRow.Value, _currentPoseColumn!.Value, _currentPoseAngle!.Value);
        MessageBox.Show($"已记录参考位姿：({_currentPoseRow:F0},{_currentPoseColumn:F0}) {_currentPoseAngle * 180 / Math.PI:F0}°。\n运行时工具 ROI 将按当前框选范围跟随模板。", "已捕获", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void ClearPose_Click(object sender, RoutedEventArgs e)
    {
        _tool.ClearReferencePose();
        MessageBox.Show("已清除参考位姿，工具 ROI 将按训练模板中心 / 0° 对齐。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (_learning is not null || !IsEnabled || !ValidateEditor()) return;
        ApplyParameters();
        if (!VerifyLearnedSettings()) return;
        DialogResult = true;
    }

    private void CancelTool_Click(object sender, RoutedEventArgs e)
    {
        if (IsEnabled) DialogResult = false;
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_learning is not null) { _learning.Cancel(); e.Cancel = true; }
        if (!IsEnabled) e.Cancel = true;
    }
    protected override void OnClosed(EventArgs e)
    {
        if (DialogResult != true && _pendingSamples is not null) _engine.DiscardDraftSamples(_pendingSamples);
        _channelPreviewTimer.Stop();
        _tool.Roi.PropertyChanged -= OnRoiChanged;
        _tool.PropertyChanged -= OnRoiAlignmentChanged;
        foreach (var item in _parameterItems) item.PropertyChanged -= OnParameterChanged;
        if (_usesDefectChannel) PreviewView.ImageMouseMove -= PreviewView_ImageMouseMove;
        RoiBand?.Dispose();
        _lastFrame?.Dispose();
        _image.Dispose();
        base.OnClosed(e);
    }
}
