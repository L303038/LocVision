using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Microsoft.Win32;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;
using ZhongHao.Vision.ViewModels;
using ShapePath = System.Windows.Shapes.Path;

namespace ZhongHao.Vision.Views;

public partial class ProjectWorkflowWindow : Window
{
    private const string PaletteFormat = "ZhongHao.ProjectWorkflow.Node";
    private const double NodeWidth = 224;
    private const double NodeHeight = 113;
    private const double PortHeight = 22;
    private const double OutputTop = 86;
    private const string CanvasHelp = "点击输出再点击输入。末端可接回任意节点循环，拖到连线上可插入工具。";
    private const string EmptyCanvasHelp = "从左侧拖入第一个节点，它将成为流程入口。";
    private static readonly FlowPort[] ResultPorts = [FlowPort.Next, FlowPort.Ok, FlowPort.Ng, FlowPort.Undetected];
    private static readonly FlowPort[] NextPort = [FlowPort.Next];
    private static readonly FlowPort[] ConditionPorts = [FlowPort.True, FlowPort.False];
    private static readonly PaletteItem[] ToolItems =
    [
        new(FlowNodeKind.ImageSource, "图像采集", "从绑定相机读取 SDK 或离线图像", "采集与视觉", "▣"),
        new(FlowNodeKind.Camera, "相机检测", "运行工位的完整检测配置", "采集与视觉", "⊙"),
        new(FlowNodeKind.TemplateMatch, "模板匹配", "用相机或独立模板查找目标位置和角度", "采集与视觉", "⌖"),
        new(FlowNodeKind.PositionCorrection, "位置修正", "选择定位来源，按基准平移和旋转，供后续工具跟随", "采集与视觉", "↔"),
        new(FlowNodeKind.InspectionTool, "工位检测工具", "单独调用工位配置中的缺陷、测量、字符等工具", "采集与视觉", "≡"),
        new(FlowNodeKind.AiInspect, "AI 识别", "执行绑定工位的 AI 模型", "采集与视觉", "AI"),
        new(FlowNodeKind.Condition, "IF 条件分支", "比较判定、变量或测量值，分两路执行", "流程控制", "◇"),
        new(FlowNodeKind.Repeat, "计次循环", "重复调用子流程指定次数", "流程控制", "×"),
        new(FlowNodeKind.While, "WHILE 条件循环", "每轮重新判断条件，成立时调用子流程", "流程控制", "↻"),
        new(FlowNodeKind.CallFlow, "调用流程", "绑定被动流程，等待执行完成后按结果继续", "流程控制", "⇥"),
        new(FlowNodeKind.Delay, "等待", "到达设定时间后继续", "流程控制", "◷"),
        new(FlowNodeKind.FormatText, "格式化文本", "将判定和测量值组成输出文本", "数据与通信", "Aa"),
        new(FlowNodeKind.SetVariable, "设置变量", "将值保存为后续节点可引用的流程变量", "数据与通信", "x"),
        new(FlowNodeKind.SendData, "发送数据", "用当前 TCP 连接发送文本或十六进制数据", "数据与通信", "↑"),
        new(FlowNodeKind.ReceiveData, "接收数据", "收到匹配的 TCP 消息后继续", "数据与通信", "↓"),
        new(FlowNodeKind.PythonScript, "Python 脚本", "运行本机 .py 文件", "脚本", "Py"),
        new(FlowNodeKind.CSharpScript, "C# 脚本", "编译运行本机 .cs 文件", "脚本", "C#"),
        new(FlowNodeKind.CppScript, "C++ 脚本", "编译运行本机 .cpp 文件", "脚本", "C++"),
        new(FlowNodeKind.PowerShellScript, "PowerShell 脚本", "运行本机 .ps1 文件", "脚本", "PS"),
        ..ProjectFlowToolCatalog.Definitions.Select(tool => new PaletteItem(tool.Kind, tool.Title, tool.Description, tool.Category, tool.Glyph))
    ];
    private static readonly ComparisonChoice[] Comparisons =
    [
        new(FlowComparison.Equal, "等于"),
        new(FlowComparison.NotEqual, "不等于"),
        new(FlowComparison.Greater, "大于"),
        new(FlowComparison.GreaterOrEqual, "大于或等于"),
        new(FlowComparison.Less, "小于"),
        new(FlowComparison.LessOrEqual, "小于或等于"),
        new(FlowComparison.Contains, "包含")
    ];
    private readonly MainViewModel _viewModel;
    private readonly bool _isPrimaryWindow;
    private PaletteItem[] _cameraItems = [];
    private PaletteItem[] _tools = [];
    private ListCollectionView? _toolView;
    private readonly Dictionary<string, NodeCard> _cards = [];
    private readonly Dictionary<(string Flow, string Node), FlowRunEvent> _events = [];
    private readonly Dictionary<(string Root, string Flow), string> _activeNodes = [];
    private readonly Dictionary<string, RunReview> _runReviews = new(StringComparer.Ordinal);
    private readonly List<FlowRunArtifact> _manualRunArtifacts = [];
    private ProjectFlow? _currentFlow;
    private FlowNode? _selection;
    private FlowLink? _selectedLink;
    private (FlowNode Node, FlowPort Port)? _pendingOutput;
    private (FlowNode Node, UIElement Header, Point Offset)? _moving;
    private (ListBox List, PaletteItem Item, Point Origin)? _palettePress;
    private CancellationTokenSource? _running;
    private CommunicationWindow? _communicationWindow;
    private bool _loading;
    private bool _dirty;
    private double _zoom = 1;

    internal ProjectWorkflowWindow(MainViewModel viewModel, bool isPrimaryWindow = false)
    {
        _viewModel = viewModel;
        _isPrimaryWindow = isPrimaryWindow;
        GraphDraft = ReadDraft();
        ResetHistory();
        InitializeComponent();
        DataContext = viewModel;
        RunImagePanel.SetRecipe(_viewModel.ActiveProductRecipe.Id);
        if (isPrimaryWindow)
        {
            ShowInTaskbar = true;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            WindowState = WindowState.Maximized;
        }
        else ProjectHeader.Visibility = Visibility.Collapsed;
        Title = WindowTitle;
        ComparisonSelector.ItemsSource = Comparisons;
        TcpMatchBox.ItemsSource = new TcpMatchChoice[]
        {
            new(FlowTcpMatch.Any, "任意消息"), new(FlowTcpMatch.Equal, "完全匹配"),
            new(FlowTcpMatch.Contains, "包含"), new(FlowTcpMatch.StartsWith, "前缀匹配"),
            new(FlowTcpMatch.Regex, "正则表达式")
        };
        TcpSendEndingBox.ItemsSource = new TcpEndingChoice[]
        {
            new(FlowTcpSendEnding.Connection, "使用通信设置"), new(FlowTcpSendEnding.None, "无"),
            new(FlowTcpSendEnding.Lf, "LF（\\n）"), new(FlowTcpSendEnding.CrLf, "CRLF（\\r\\n）"),
            new(FlowTcpSendEnding.Cr, "CR（\\r）")
        };
        RefreshCameraPalette();
        RefreshFlowSelector(GraphDraft.Flows.FirstOrDefault(flow => flow.Id == GraphDraft.MainFlowId) ?? GraphDraft.Flows.FirstOrDefault());
        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        _viewModel.Communication.StateChanged += CommunicationPeersChanged;
        _viewModel.ProjectImageUpdated += ReceiveProjectImage;
        SizeChanged += (_, _) => AdaptWorkspace();
        RunImagePanel.PickRunRequested += PickRunImage_Click;
        RunImagePanel.UserChangedView+=()=>_watchSelectedOutput=false;
        RunImagePanel.EnlargeButton.Click += (_, _) => SetLargeImage(!_largeImage);
        if (_isPrimaryWindow)
        {
            _viewModel.ReceiveTriggeredRunStarted += StartReceiveReview;
            _viewModel.ReceiveTriggeredRunFinished += FinishReceiveReview;
            _viewModel.ReceiveTriggeredRunEvent += ReceiveRunEvent;
        }
    }

    internal ProjectWorkflow GraphDraft { get; private set; }
    private string WindowTitle => $"{App.ProductName} · 项目流程 · {_viewModel.ActiveProductRecipeName}";
    private bool CanEdit => _running is null && _viewModel.CanChangeProductRecipe && !_viewModel.ReceiveEventsArmed;

    private ProjectWorkflow ReadDraft() => _viewModel.CreateProjectWorkflowDraft();

    private void AdaptWorkspace()
    {
        bool compact = ActualHeight < 690;
        CameraPalette.MaxHeight = compact ? 67 : 106;
        LogPanelRow.Height = new GridLength(compact ? 94 : 130);
    }

    private void RefreshCameraPalette()
    {
        var selectedCameraId = (CameraPalette.SelectedItem as PaletteItem)?.CameraId;
        var selectedCategory = ToolCategorySelector.SelectedItem as string;
        _cameraItems = _viewModel.Cameras.Select(camera =>
            new PaletteItem(FlowNodeKind.Camera, camera.Name, camera.ToolSummary, "", "⊙", camera.Id)).ToArray();
        _tools = [.. ToolItems, .. _viewModel.Cameras.SelectMany(camera => camera.Tools
            .Select(tool =>
            new PaletteItem(FlowNodeKind.InspectionTool, $"{tool.Name} · {camera.Name}", $"调用「{camera.Name}」的「{tool.Name}」",
                "工位已配置工具", "↳", camera.Id, tool.Id)))];
        string[] categories = ["全部工具", .. _tools.Select(item => item.Category).Distinct()];
        _toolView = new ListCollectionView(_tools);
        _toolView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(PaletteItem.Category)));
        _loading = true;
        ToolPalette.ItemsSource = _toolView;
        CameraPalette.ItemsSource = _cameraItems;
        CameraPalette.SelectedItem = _cameraItems.FirstOrDefault(item => item.CameraId == selectedCameraId);
        CameraSelector.ItemsSource = _cameraItems;
        ToolCategorySelector.ItemsSource = categories;
        ToolCategorySelector.SelectedItem = categories.Contains(selectedCategory) ? selectedCategory : categories[0];
        _loading = false;
        _palettePress = null;
        FilterTools();
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.ActiveProductRecipeName))
        {
            ClearMeasurements();
            RunImagePanel.SetRecipe(_viewModel.ActiveProductRecipe.Id);
        }
        if (e.PropertyName is nameof(MainViewModel.CanChangeProductRecipe) or nameof(MainViewModel.ReceiveEventsArmed)
            or nameof(MainViewModel.ReceiveEventStatus))
            UpdateButtons();
        if (e.PropertyName == nameof(MainViewModel.ReceiveEventStatus) && _isPrimaryWindow && _viewModel.ReceiveEventsArmed)
            ShowFeedback(_viewModel.ReceiveEventStatus);
    }

    private void OpenCameraConfiguration_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit) return;
        if (_dirty && !GraphDraft.GlobalVariables.Select(g => (g.Name, g.Type, g.InitialValue)).SequenceEqual(
                _viewModel.CreateProjectWorkflowDraft().GlobalVariables.Select(g => (g.Name, g.Type, g.InitialValue))) && !SaveDraft()) return;
        try
        {
            if (_currentFlow is { } flow && _viewModel.FindWorkflowInputCamera(GraphDraft, flow.Id) is { } camera)
                _viewModel.SelectCamera(camera);
            var editor = new CameraConfigurationWindow(_viewModel) { Owner = this };
            if (HomeHost.Visibility == Visibility.Visible)
                editor.ReturnToWorkflowButton.Content = "← 返回检测总览";
            editor.ShowDialog();
        }
        catch (Exception ex) { ReportNavigationError("打开相机配置失败", ex); }
        finally
        {
            RefreshCameraPalette();
            RefreshInspector();
            UpdateCards();
            SyncDashboard();
            UpdateButtons();
        }
    }

    private async void ImportFlowImages_Click(object sender, RoutedEventArgs e) => await ChooseInputCameraAsync(false);

    private async Task ImportFlowImagesAsync(CameraProfile camera)
    {
        if (!CanEdit || !_viewModel.Cameras.Contains(camera)) return;
        try
        {
            string before = _viewModel.StatusText;
            if (await _viewModel.ImportWorkflowImagesAsync(camera, this)
                || _viewModel.StatusText != before)
                ShowFeedback(_viewModel.StatusText);
        }
        catch (Exception ex) { ShowFeedback($"待检图导入失败。{ex.Message}"); }
    }

    private void OpenProductRecipes_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit) return;
        bool proceed = ConfirmDraftSave("打开产品配方前要保存当前流程的修改吗？选择「否」时，复制配方将使用已保存的流程。");
        if (!proceed || !CanEdit) return;
        string previousRecipeId = _viewModel.ActiveProductRecipe.Id;
        try
        {
            new ProductRecipeWindow(_viewModel) { Owner = this }.ShowDialog();
        }
        catch (Exception ex) { ReportNavigationError("打开产品配方失败", ex); }
        if (previousRecipeId == _viewModel.ActiveProductRecipe.Id) return;

        GraphDraft = ReadDraft();
        ClearBoard();
        ResetHistory();
        Title = WindowTitle;
        _events.Clear();
        _activeNodes.Clear();
        _runReviews.Clear();
        ClearRunLog();
        RefreshCameraPalette();
        RefreshFlowSelector(GraphDraft.Flows.FirstOrDefault(flow => flow.Id == GraphDraft.MainFlowId) ?? GraphDraft.Flows.FirstOrDefault());
        ResetTrend();
        SyncDashboard();
        ShowFeedback($"已切换到「{_viewModel.ActiveProductRecipeName}」。");
    }

    private void OpenCommunication_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_communicationWindow is null)
            {
                _communicationWindow = new CommunicationWindow(_viewModel.Communication) { Owner = this };
                _communicationWindow.Closed += (_, _) => _communicationWindow = null;
                _communicationWindow.Show();
            }
            _communicationWindow.Activate();
        }
        catch (Exception ex) { ReportNavigationError("打开 TCP 通信失败", ex); }
    }

    private void OpenGlobalVariables_Click(object sender, RoutedEventArgs e) => EditGlobalVariables(this);

    private void OpenWorkflowHelp_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = System.IO.Path.Combine(AppContext.BaseDirectory, "Help", "workflow.html");
            if (!System.IO.File.Exists(path)) throw new System.IO.FileNotFoundException($"未找到本地使用说明。{path}");
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) { ReportNavigationError("打开使用说明失败", ex); }
    }

    private IReadOnlyList<string>? EditGlobalVariables(Window owner)
    {
        if (!CanEdit) return null;
        var dialog = new FlowGlobalVariablesWindow(GraphDraft.GlobalVariables, _viewModel.CurrentWorkflowValues()) { Owner = owner };
        if (dialog.ShowDialog() != true) return null;
        GraphDraft.GlobalVariables = dialog.Variables;
        ReceivePreviewBox.Clear();
        Edited("编辑全局变量");
        RefreshInspector();
        ShowFeedback("全局变量已应用。请保存流程，进入相机配置时也会先保存当前草稿。");
        return ProjectWorkflowBindings.GetGlobalVariableNames(GraphDraft).ToArray();
    }

    private void OpenReceiveEvents_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit) return;
        if (new FlowReceiveEventsWindow(_viewModel, GraphDraft) { Owner = this }.ShowDialog() != true) return;
        Edited("编辑接收事件");
        SaveDraft();
    }

    private void ToggleReceiveEvents_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.ReceiveEventsArmed)
        {
            _viewModel.DisarmReceiveEvents();
            ShowFeedback(_viewModel.ReceiveEventStatus);
            return;
        }
        if (!CanEdit || _dirty && !SaveDraft()) return;
        try
        {
            bool usesScripts = _viewModel.ReceiveEventsUseScripts();
            if (usesScripts && MessageBox.Show(this, "接收事件将反复触发含本地脚本的流程。本次监听期间允许运行这些脚本吗？",
                "授权接收事件执行脚本", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
            _viewModel.ArmReceiveEvents(allowScripts: usesScripts);
            ShowFeedback(_viewModel.ReceiveEventStatus);
        }
        catch (Exception ex) { ShowFeedback(ex.Message); }
    }

    private void OpenThemeSettings_Click(object sender, RoutedEventArgs e)
    {
        try { new ThemeSettingsWindow(App.Theme) { Owner = this }.ShowDialog(); }
        catch (Exception ex) { ReportNavigationError("打开配色设置失败", ex); }
    }

    private void ReportNavigationError(string title, Exception ex)
    {
        AppLog.Error(title, ex);
        MessageBox.Show(this, ex.Message, title, MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private static PaletteItem? Definition(FlowNodeKind kind) => ToolItems.FirstOrDefault(item => item.Kind == kind);

    private static string KindTitle(FlowNodeKind kind) =>
        Definition(kind)?.Title ?? kind.ToString();

    private static string PortTitle(FlowPort port) => port switch
    {
        FlowPort.Next => "继续",
        FlowPort.Ok => "OK",
        FlowPort.Ng => "NG",
        FlowPort.Undetected => "未检",
        FlowPort.True => "成立",
        FlowPort.False => "不成立",
        _ => port.ToString()
    };

    private static string JudgementTitle(FlowJudgement judgement) => ProjectWorkflowRunner.JudgementLabel(judgement);

    private static IReadOnlyList<FlowPort> Ports(FlowNodeKind kind) => kind switch
    {
        _ when ProjectWorkflowRunner.HasBooleanBranches(kind) => ConditionPorts,
        _ when ProjectWorkflowRunner.IsJudgementNode(kind) => ResultPorts,
        _ => NextPort
    };

    private static bool NeedsCamera(FlowNodeKind kind) => ProjectWorkflowRunner.RequiresCamera(kind);

    private static bool SelectsTool(FlowNodeKind kind) => kind is FlowNodeKind.InspectionTool;

    private void ToolSearch_Changed(object sender, TextChangedEventArgs e) => FilterTools();

    private void ToolCategory_Changed(object sender, SelectionChangedEventArgs e) => FilterTools();

    private void FilterTools()
    {
        if (_toolView is null || _loading) return;
        string search = ToolSearchBox?.Text.Trim() ?? "";
        string? category = ToolCategorySelector?.SelectedIndex > 0 ? ToolCategorySelector.SelectedItem as string : null;
        _toolView.Filter = search.Length == 0 && category is null ? null : value =>
            value is PaletteItem item && (category is null || item.Category == category)
                && (item.Title.Contains(search, StringComparison.OrdinalIgnoreCase)
                || item.Detail.Contains(search, StringComparison.OrdinalIgnoreCase)
                || item.Category.Contains(search, StringComparison.OrdinalIgnoreCase));
        ToolSearchEmpty.Visibility = _toolView.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ResetToolFilter_Click(object sender, RoutedEventArgs e)
    {
        ToolSearchBox.Clear();
        ToolCategorySelector.SelectedIndex = 0;
        ToolSearchBox.Focus();
    }

    private void RefreshFlowSelector(ProjectFlow? flow)
    {
        _loading = true;
        var choices = GraphDraft.Flows.Select(item => new FlowChoice(item,
            $"{(GraphDraft.IsActiveFlow(item) ? "主动" : "被动")} · {item.Name}")).ToArray();
        FlowListLabel.Content = $"编辑流程　主动 {GraphDraft.Flows.Count(GraphDraft.IsActiveFlow)} / 共 {choices.Length}";
        FlowSelector.ItemsSource = choices;
        FlowSelector.SelectedItem = choices.FirstOrDefault(choice => choice.Flow == flow);
        _loading = false;
        SelectFlow(flow);
    }

    private void SelectFlow(ProjectFlow? flow)
    {
        _loading = true;
        FlowRoleSelector.SelectedIndex = flow is null ? -1 : GraphDraft.IsActiveFlow(flow) ? 0 : 1;
        _loading = false;
        if (_currentFlow != flow)
        {
            if (BoardOpen) ShowStations(false);
            _currentFlow = flow;
            _selection = null;
            DisplayNodeImage(null);
            _selectedLink = null;
            _pendingOutput = null;
            GraphScroll.ScrollToTop();
            GraphScroll.ScrollToLeftEnd();
            ResetCanvasHint();
        }
        RenderGraph();
        RefreshInspector();
        UpdateButtons();
        if (!_restoringHistory) RememberView();
    }

    private void ResetCanvasHint() =>
        CanvasHint.Text = _currentFlow is { Nodes.Count: > 0 } ? CanvasHelp : EmptyCanvasHelp;

    private void FlowSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading) SelectFlow((FlowSelector.SelectedItem as FlowChoice)?.Flow);
    }

    private void CreateFlow_Click(object sender, RoutedEventArgs e)
    {
        var name = AskFlowName("新建流程", null);
        if (name is null) return;
        var flow = ProjectFlow.Create(name);
        flow.IsActive = GraphDraft.Flows.Count == 0;
        GraphDraft.Flows.Add(flow);
        if (string.IsNullOrWhiteSpace(GraphDraft.MainFlowId)) GraphDraft.MainFlowId = flow.Id;
        Edited("新建流程");
        RefreshFlowSelector(flow);
        ShowFeedback(flow.IsActive == true ? "已新建主动流程。" : "新建流程默认为被动。需要随项目启动时，请在「流程类型」选择主动流程。");
    }

    private void RenameFlow_Click(object sender, RoutedEventArgs e)
    {
        if (_currentFlow is not { } flow) return;
        var name = AskFlowName("流程改名", flow);
        if (name is null || name == flow.Name) return;
        flow.Name = name;
        Edited("流程改名");
        RefreshFlowSelector(flow);
    }

    private string? AskFlowName(string title, ProjectFlow? existing)
    {
        var name = InputDialog.Show(this, title, "流程名称", existing?.Name ?? $"流程 {GraphDraft.Flows.Count + 1}");
        if (name is null) return null;
        if (string.IsNullOrWhiteSpace(name) || name.Length > 80
            || GraphDraft.Flows.Any(flow => flow != existing && string.Equals(flow.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            ShowFeedback("请填写 1 到 80 字的唯一流程名称。");
            return null;
        }
        return name;
    }

    private void FlowRole_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || !CanEdit || _currentFlow is not { } flow || FlowRoleSelector.SelectedIndex < 0) return;
        bool active = FlowRoleSelector.SelectedIndex == 0;
        if (active == GraphDraft.IsActiveFlow(flow)) return;
        var caller = GraphDraft.Flows.FirstOrDefault(other => other != flow &&
            other.Nodes.Any(node => ProjectWorkflowRunner.CallsSubflow(node.Kind) && node.TargetFlowId == flow.Id));
        if (active && caller is not null)
        {
            _loading = true;
            FlowRoleSelector.SelectedIndex = 1;
            _loading = false;
            ShowFeedback($"「{caller.Name}」仍调用「{flow.Name}」。请先更换调用目标，再设为主动流程。");
            return;
        }
        flow.IsActive = active;
        Edited("调整流程类型");
        RefreshFlowSelector(flow);
        ShowFeedback(active ? $"「{flow.Name}」已设为主动流程，运行时将一起启动。"
            : GraphDraft.Flows.Any(GraphDraft.IsActiveFlow) ? $"「{flow.Name}」已设为被动流程，可通过「调用流程」绑定。"
            : "当前没有主动流程。请在「流程类型」中至少设置一个主动流程，或使用「单独试跑」。");
    }

    private void RemoveFlow_Click(object sender, RoutedEventArgs e)
    {
        if (_currentFlow is not { } flow || GraphDraft.Flows.Count <= 1 || !CanEdit) return;
        if (GraphDraft.ReceiveEvents.Any(rule => rule.TargetFlowId == flow.Id))
        {
            ShowFeedback("该流程已绑定接收事件。请先修改事件的目标流程。");
            return;
        }
        var calling = GraphDraft.Flows.FirstOrDefault(other => other != flow &&
            other.Nodes.Any(node => ProjectWorkflowRunner.CallsSubflow(node.Kind) && node.TargetFlowId == flow.Id));
        if (calling is not null)
        {
            ShowFeedback($"「{calling.Name}」仍调用该流程。请先调整调用节点。");
            return;
        }
        if (MessageBox.Show(this, $"删除流程「{flow.Name}」？", "删除流程", MessageBoxButton.YesNo,
            MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        if (GraphDraft.MainFlowId == flow.Id || !GraphDraft.Flows.Any(f => f.Id == GraphDraft.MainFlowId))
        {
            GraphDraft.MainFlowId = (GraphDraft.Flows.FirstOrDefault(f => f != flow && GraphDraft.IsActiveFlow(f))
                ?? GraphDraft.Flows.First(f => f != flow)).Id;
        }
        GraphDraft.Flows.Remove(flow);
        _runReviews.Remove(flow.Id);
        Edited("删除流程");
        RefreshFlowSelector(GraphDraft.Flows.FirstOrDefault(item => item.Id == GraphDraft.MainFlowId));
    }

    private void Palette_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _palettePress = null;
        if (_running is not null || sender is not ListBox list || e.OriginalSource is not DependencyObject origin) return;
        if (ItemsControl.ContainerFromElement(list, origin) is ListBoxItem { Content: PaletteItem item })
            _palettePress = (list, item, e.GetPosition(list));
    }

    private void Palette_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _palettePress is not { } pressed || sender != pressed.List) return;
        var delta = e.GetPosition(pressed.List) - pressed.Origin;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _palettePress = null;
        DragDrop.DoDragDrop(pressed.List, new DataObject(PaletteFormat, PaletteKey(pressed.Item)), DragDropEffects.Copy);
    }

    private void Palette_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBox list && e.OriginalSource is DependencyObject origin &&
            ItemsControl.ContainerFromElement(list, origin) is ListBoxItem { Content: PaletteItem item })
        {
            AddFromPalette(item);
            e.Handled = true;
        }
    }

    private void Palette_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not ListBox { SelectedItem: PaletteItem item }) return;
        AddFromPalette(item);
        e.Handled = true;
    }

    private void AddFromPalette(PaletteItem item)
    {
        if (_currentFlow is null || _running is not null) return;
        const int gap = 24;
        int columns = Math.Max(1, (int)(GraphScroll.ViewportWidth / _zoom / (NodeWidth + gap)));
        var origin = new Point();
        for (int index = 0; index <= _currentFlow.Nodes.Count; index++)
        {
            origin = new Point(GraphScroll.HorizontalOffset / _zoom + 38 + index % columns * (NodeWidth + gap),
                GraphScroll.VerticalOffset / _zoom + 40 + index / columns * (NodeHeight + gap));
            if (!_currentFlow.Nodes.Any(node => Math.Abs(node.X - origin.X) < NodeWidth + 6
                && Math.Abs(node.Y - origin.Y) < NodeHeight + 6)) break;
        }
        AddNode(item.Kind, origin, item.CameraId, item.ToolId);
        GraphScroll.ScrollToHorizontalOffset(Math.Max(0, (origin.X - 38) * _zoom));
        GraphScroll.ScrollToVerticalOffset(Math.Max(0, (origin.Y - 40) * _zoom));
    }

    private void Canvas_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = _running is null && _currentFlow is not null && e.Data.GetDataPresent(PaletteFormat, false)
            ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Canvas_Drop(object sender, DragEventArgs e)
    {
        if (DropPalette(e.Data, e.GetPosition(NodeCanvas), e.GetPosition(EdgeCanvas))) e.Handled = true;
    }

    internal bool DropPalette(FrameworkElement source, Point point)
    {
        if (source.DataContext is not PaletteItem item) return false;
        return DropPalette(new DataObject(PaletteFormat, PaletteKey(item)), point, NodeCanvas.TranslatePoint(point, EdgeCanvas));
    }

    private bool DropPalette(IDataObject data, Point point, Point edgePoint)
    {
        if (_running is not null || _currentFlow is null || data.GetData(PaletteFormat, false) is not string key) return false;
        var item = _cameraItems.Concat(_tools).FirstOrDefault(item => PaletteKey(item) == key);
        if (item is null) return false;
        var link = (EdgeCanvas.InputHitTest(edgePoint) as ShapePath)?.Tag as FlowLink;
        bool insert = link is not null;
        point.Offset(insert ? -NodeWidth / 2 : -15, insert ? -NodeHeight / 2 : -16);
        var node = AddNode(item.Kind, point, item.CameraId, item.ToolId, deferHistory: insert);
        if (insert && link is not null)
        {
            var links = _currentFlow.Links;
            links.Remove(link);
            links.Add(new FlowLink { FromNodeId = link.FromNodeId, Port = link.Port, ToNodeId = node.Id });
            if (ProjectWorkflowRunner.HasBooleanBranches(node.Kind))
            {
                links.Add(new FlowLink { FromNodeId = node.Id, Port = FlowPort.True, ToNodeId = link.ToNodeId });
                links.Add(new FlowLink { FromNodeId = node.Id, Port = FlowPort.False, ToNodeId = link.ToNodeId });
            }
            else
                links.Add(new FlowLink { FromNodeId = node.Id, ToNodeId = link.ToNodeId });
            ArrangeFlow("插入节点并整理");
            CanvasHint.Text = $"已插入「{NodeTitle(node)}」。";
        }
        return true;
    }

    private static string PaletteKey(PaletteItem item) =>
        item.ToolId is not null ? $"tool:{item.CameraId}:{item.ToolId}"
            : item.CameraId is not null ? $"camera:{item.CameraId}" : $"type:{item.Kind}";

    internal FlowNode AddNode(FlowNodeKind kind, Point location, string? cameraId = null, string? toolId = null, bool deferHistory = false)
    {
        var flow = _currentFlow ?? throw new InvalidOperationException("请先新建流程。");
        if (!CanEdit) throw new InvalidOperationException("运行期间无法调整节点。");
        RememberView();
        var camera = _viewModel.Cameras.FirstOrDefault(item => item.Id == cameraId);
        var tool = camera?.Tools.FirstOrDefault(item => item.Id == toolId);
        var node = new FlowNode
        {
            Kind = kind,
            Name = tool?.Name ?? (kind == FlowNodeKind.Camera ? camera?.Name : null) ?? KindTitle(kind),
            CameraId = camera?.Id ?? (NeedsCamera(kind) ? _viewModel.CurrentCamera.Id : ""),
            ToolId = tool?.Id ?? "",
            DelayMs = 500,
            LoopCount = kind == FlowNodeKind.While ? 10 : 1,
            TimeoutMs = kind is FlowNodeKind.CSharpScript or FlowNodeKind.CppScript ? 30_000 : 5000,
            X = Coordinate(location.X),
            Y = Coordinate(location.Y)
        };
        if (kind==FlowNodeKind.PositionCorrection)
        {
            var previous=flow.Nodes.LastOrDefault(n=>PositionBinding.Allowed(node,n));
            node.ToolSettings[PositionBinding.Source]=previous?.Id ?? "";
        }
        flow.Nodes.Add(node);
        if (string.IsNullOrEmpty(flow.EntryNodeId)) flow.EntryNodeId = node.Id;
        _selection = node;
        DisplayNodeImage(null);
        _selectedLink = null;
        _pendingOutput = null;
        if (!deferHistory) Edited("添加节点");
        RenderGraph();
        RefreshInspector();
        ResetCanvasHint();
        UpdateButtons();
        return node;
    }

    private static double Coordinate(double value) => double.IsFinite(value) ? Math.Clamp(value, 12, 90_000) : 12;

    private void Arrange_Click(object sender, RoutedEventArgs e)
    {
        if (_running is not null || _currentFlow is null) return;
        ArrangeFlow();
        GraphScroll.ScrollToTop();
        GraphScroll.ScrollToLeftEnd();
        CanvasHint.Text = "已按连线方向整理。可以继续拖动节点。";
    }

    internal void ArrangeFlow(string action = "整理流程")
    {
        if (_currentFlow is not { Nodes.Count: > 0 } flow) return;
        var nodes = flow.Nodes.DistinctBy(node => node.Id).ToDictionary(node => node.Id, StringComparer.Ordinal);
        var outgoing = GetLayoutLinks(flow, nodes).ToLookup(link => link.FromNodeId, StringComparer.Ordinal);
        var incoming = outgoing.SelectMany(group => group).ToLookup(link => link.ToNodeId, StringComparer.Ordinal);
        var pending = nodes.Values.ToDictionary(node => node.Id, node => incoming[node.Id].Count(), StringComparer.Ordinal);
        var depth = nodes.Keys.ToDictionary(id => id, _ => 0, StringComparer.Ordinal);
        string? entryId = flow.FindEntry()?.Id;
        var ready = new Queue<FlowNode>(nodes.Values.Where(node => pending[node.Id] == 0)
            .OrderBy(node => node.Id != entryId).ThenBy(node => node.Y).ThenBy(node => node.X));
        var sorted = new List<FlowNode>(nodes.Count);
        while (ready.TryDequeue(out var node))
        {
            sorted.Add(node);
            foreach (var link in outgoing[node.Id])
            {
                depth[link.ToNodeId] = Math.Max(depth[link.ToNodeId], depth[node.Id] + 1);
                if (--pending[link.ToNodeId] == 0) ready.Enqueue(nodes[link.ToNodeId]);
            }
        }
        const double sideMargin = 30;
        const double laneGap = 65;
        const double rowGap = 40;
        var rows = sorted.GroupBy(node => depth[node.Id]).OrderBy(row => row.Key).ToArray();
        double width = Math.Max(GraphScroll.ViewportWidth, (NodeWidth + laneGap) * rows.Max(row => row.Count()) - laneGap + 2 * sideMargin);
        foreach (var row in rows)
        {
            double rowWidth = (NodeWidth + laneGap) * row.Count() - laneGap;
            double x = (width - rowWidth) / 2;
            foreach (var node in row)
            {
                node.X = x;
                node.Y = 25 + row.Key * (NodeHeight + rowGap);
                x += NodeWidth + laneGap;
            }
        }
        Edited(action);
        RenderGraph();
        RefreshInspector();
    }

    private static List<FlowLink> GetLayoutLinks(ProjectFlow flow, IReadOnlyDictionary<string, FlowNode> nodes)
    {
        var links = flow.Links.Where(link => nodes.ContainsKey(link.FromNodeId) && nodes.ContainsKey(link.ToNodeId))
            .OrderBy(link => link.Port).ToLookup(link => link.FromNodeId, StringComparer.Ordinal);
        var seenGroups = new Dictionary<string, string>(StringComparer.Ordinal);
        var visiting = new HashSet<string>(StringComparer.Ordinal);
        var forwardLinks = new List<FlowLink>();
        string? entryId = flow.FindEntry()?.Id;
        foreach (var root in nodes.Values.OrderBy(node => node.Id != entryId).ThenBy(node => node.Y).ThenBy(node => node.X))
        {
            if (!seenGroups.ContainsKey(root.Id)) Visit(root.Id, root.Id);
        }
        return forwardLinks;

        void Visit(string id, string group)
        {
            seenGroups[id] = group;
            visiting.Add(id);
            foreach (var link in links[id])
            {
                if (visiting.Contains(link.ToNodeId)) continue;
                if (seenGroups.TryGetValue(link.ToNodeId, out string? previousGroup) && previousGroup != group) continue;
                forwardLinks.Add(link);
                if (previousGroup is null) Visit(link.ToNodeId, group);
            }
            visiting.Remove(id);
        }
    }

    internal bool TryLink(FlowNode source, FlowPort port, FlowNode target, out string message)
    {
        if (!CanEdit || _currentFlow is not { } flow || !flow.Nodes.Contains(source) || !flow.Nodes.Contains(target))
        {
            message = "请在当前流程选择可编辑的节点。";
            return false;
        }
        if (!Ports(source.Kind).Contains(port))
        {
            message = "请选择有效的节点输出。";
            return false;
        }

        var existing = flow.Links.FirstOrDefault(link => link.FromNodeId == source.Id && link.Port == port);
        if (existing is null) flow.Links.Add(new FlowLink { FromNodeId = source.Id, ToNodeId = target.Id, Port = port });
        else existing.ToNodeId = target.Id;
        _pendingOutput = null;
        _selectedLink = null;
        Edited(existing is null ? "连接节点" : "更改连线");
        RenderEdges();
        RefreshInspector();
        UpdateCards();
        message = $"已连接 {NodeTitle(source)} 的「{PortTitle(port)}」到 {NodeTitle(target)}。";
        return true;
    }

    private void Output_Click(FlowNode node, FlowPort port)
    {
        if (!CanEdit) { SelectNode(node); return; }
        if (_pendingOutput is { } output && output.Node == node && output.Port == port)
        {
            _pendingOutput = null;
            CanvasHint.Text = "已取消连线。";
        }
        else
        {
            _pendingOutput = (node, port);
            CanvasHint.Text = $"已选择 {NodeTitle(node)} 的「{PortTitle(port)}」。点击目标输入，或按 Esc 取消。";
        }
        SelectNode(node);
    }

    private void Input_Click(FlowNode node)
    {
        if (!CanEdit) { SelectNode(node); return; }
        if (_pendingOutput is not { } output)
        {
            SelectNode(node);
            CanvasHint.Text = "已选中节点。连接时先点上一步的输出，再点此输入。";
            return;
        }
        TryLink(output.Node, output.Port, node, out string message);
        CanvasHint.Text = message;
    }

    private void Canvas_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource == GraphSurface || e.OriginalSource == NodeCanvas || e.OriginalSource == EdgeCanvas)
        {
            _pendingOutput = null;
            SelectNode(null);
            ResetCanvasHint();
        }
    }

    internal void RenderGraph()
    {
        UpdateBoardVisibility();
        NodeCanvas.Children.Clear();
        _cards.Clear();
        if (_currentFlow is not null)
        {
            foreach (var node in _currentFlow.Nodes)
            {
                var card = BuildNodeCard(node);
                PlaceNode(card.Box, node);
                NodeCanvas.Children.Add(card.Box);
                _cards.TryAdd(node.Id, card);
            }
        }
        UpdateSurfaceSize();
        UpdateCards();
        RenderEdges();
    }

    private NodeCard BuildNodeCard(FlowNode node)
    {
        var canvas = new Canvas { ClipToBounds = true };
        var box = new Border
        {
            Width = NodeWidth, Height = NodeHeight, CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1), Child = canvas
        };
        box.SetResourceReference(Border.BackgroundProperty, "CardBrush");
        var header = new Border
        {
            Cursor = Cursors.SizeAll, Width = NodeWidth - 2, Height = 45,
            Padding = new Thickness(9, 3, 9, 3)
        };
        header.SetResourceReference(Border.BackgroundProperty, "PanelBrush");
        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(37) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition());
        var icon = new TextBlock
        {
            Text = Definition(node.Kind)?.Glyph ?? "▶", FontSize = 14, FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        icon.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        var iconBox = new Border
        {
            Child = icon, Width = 29, Height = 29, CornerRadius = new CornerRadius(7),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center
        };
        iconBox.SetResourceReference(Border.BackgroundProperty, "HoverBrush");
        headerGrid.Children.Add(iconBox);
        var title = new TextBlock { FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        var headerStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var type = new TextBlock { Text = KindTitle(node.Kind), FontSize = 10 };
        type.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        headerStack.Children.Add(type);
        headerStack.Children.Add(title);
        Grid.SetColumn(headerStack, 1);
        headerGrid.Children.Add(headerStack);
        header.Child = headerGrid;
        header.MouseLeftButtonDown += (_, e) => NodeDragStart(node, header, e);
        header.MouseMove += (_, e) => NodeDragMove(e);
        header.MouseLeftButtonUp += (_, _) => EndNodeDrag();
        header.LostMouseCapture += (_, _) => EndNodeDrag();
        Put(canvas, header, 0, 24);

        var detail = new TextBlock { Width = 157, TextTrimming = TextTrimming.CharacterEllipsis };
        detail.SetResourceReference(StyleProperty, "MutedText");
        Put(canvas, detail, 9, 70);
        var status = new TextBlock
        {
            Width = 45, FontWeight = FontWeights.SemiBold, FontSize = 11, TextAlignment = TextAlignment.Right,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Put(canvas, status, 169, 70);
        var input = PortButton("输入");
        input.Width = 54;
        AutomationProperties.SetName(input, $"{NodeTitle(node)} 输入");
        AutomationProperties.SetAutomationId(input, $"FlowNodeInput_{node.Id}");
        input.Click += (_, _) => Input_Click(node);
        Put(canvas, input, NodeWidth / 2 - input.Width / 2 - 1, 0);
        var entry = new TextBlock
        {
            Text = "入口", FontSize = 11, FontWeight = FontWeights.SemiBold, ToolTip = "执行这个流程时从此节点开始。"
        };
        entry.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        Put(canvas, entry, 11, 3);

        var outputs = new Dictionary<FlowPort, Button>();
        var ports = Ports(node.Kind);
        foreach (var port in ports)
        {
            var button = PortButton(PortTitle(port));
            button.Width = OutputButtonWidth(ports.Count);
            button.SetResourceReference(Control.ForegroundProperty, PortBrush(port));
            AutomationProperties.SetName(button, $"{KindTitle(node.Kind)} {PortTitle(port)} 输出");
            button.Click += (_, _) => Output_Click(node, port);
            Put(canvas, button, OutputCenter(node.Kind, port) - button.Width / 2 - 1, OutputTop);
            outputs.Add(port, button);
        }
        box.MouseLeftButtonDown += (_, e) =>
        {
            GraphSurface.Focus();
            SelectNode(node);
            e.Handled = true;
        };
        return new NodeCard(box, title, detail, status, entry, outputs);
    }

    private Button PortButton(string title) => new() { Content = title, Style = (Style)FindResource("WorkflowPort") };

    private static void Put(Canvas canvas, UIElement child, double x, double y)
    {
        Canvas.SetLeft(child, x);
        Canvas.SetTop(child, y);
        canvas.Children.Add(child);
    }

    private static void PlaceNode(Border item, FlowNode node)
    {
        Canvas.SetLeft(item, Coordinate(node.X));
        Canvas.SetTop(item, Coordinate(node.Y));
    }

    private void NodeDragStart(FlowNode node, UIElement header, MouseButtonEventArgs e)
    {
        GraphSurface.Focus();
        SelectNode(node);
        if (!CanEdit) return;
        var cursor = e.GetPosition(NodeCanvas);
        _moving = (node, header, new Point(cursor.X - Coordinate(node.X), cursor.Y - Coordinate(node.Y)));
        header.CaptureMouse();
        e.Handled = true;
    }

    private void NodeDragMove(MouseEventArgs e)
    {
        if (_moving is not { } moving || e.LeftButton != MouseButtonState.Pressed) return;
        var cursor = e.GetPosition(NodeCanvas);
        double x = Coordinate(cursor.X - moving.Offset.X), y = Coordinate(cursor.Y - moving.Offset.Y);
        if (x == moving.Node.X && y == moving.Node.Y) return;
        moving.Node.X = x;
        moving.Node.Y = y;
        PlaceNode(_cards[moving.Node.Id].Box, moving.Node);
        UpdateSurfaceSize();
        RenderEdges();
        _dragChanged = true;
    }

    private void EndNodeDrag()
    {
        if (_moving is not { } moving) return;
        _moving = null;
        moving.Header.ReleaseMouseCapture();
        if (_dragChanged)
        {
            _dragChanged = false;
            Edited("移动节点");
        }
    }

    private void UpdateSurfaceSize()
    {
        if (GraphSurface is null || GraphScroll is null) return;
        var nodes = _currentFlow?.Nodes;
        GraphSurface.MinWidth = nodes is { Count: > 0 } ? RightmostCard(nodes) + 96 : 0;
        GraphSurface.MinHeight = nodes is { Count: > 0 } ? nodes.Max(node => Coordinate(node.Y)) + NodeHeight + 40 : 0;
    }

    private void GraphScroll_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateSurfaceSize();

    private void FitGraph_Click(object sender, RoutedEventArgs e) => FitGraph();

    internal void FitGraph()
    {
        if (_currentFlow is not { Nodes.Count: > 0 } flow) return;
        UpdateSurfaceSize();
        SetZoom(Math.Min(1, Math.Min((GraphScroll.ActualWidth - 4) / GraphSurface.MinWidth,
            (GraphScroll.ActualHeight - 4) / GraphSurface.MinHeight)));
        GraphScroll.ScrollToTop();
        GraphScroll.ScrollToLeftEnd();
    }

    private static double RightmostCard(IEnumerable<FlowNode> nodes) =>
        nodes.Select(node => Coordinate(node.X) + NodeWidth).DefaultIfEmpty(NodeWidth).Max();

    private void ZoomOut_Click(object sender, RoutedEventArgs e) => SetZoom(_zoom / 1.2);

    private void ZoomIn_Click(object sender, RoutedEventArgs e) => SetZoom(_zoom * 1.2);

    private void SetZoom(double value)
    {
        _zoom = Math.Clamp(value, 0.01, 1.65);
        GraphScale.ScaleX = GraphScale.ScaleY = _zoom;
        ZoomLabel.Text = $"{_zoom:P0}";
        UpdateSurfaceSize();
    }

    private static double OutputButtonWidth(int count) => count switch { 1 => 65, 2 => 68, _ => 47 };

    private static double OutputCenter(FlowNodeKind kind, FlowPort port)
    {
        var ports = Ports(kind);
        const double gap = 5;
        double width = OutputButtonWidth(ports.Count);
        double x = (NodeWidth - ports.Count * (width + gap) + gap + width) / 2;
        foreach (var output in ports)
        {
            if (output == port) return x;
            x += width + gap;
        }
        return NodeWidth / 2;
    }

    private static string PortBrush(FlowPort port) => port switch
    {
        FlowPort.Ng => "DangerBrush",
        FlowPort.Undetected => "WarningBrush",
        FlowPort.Ok or FlowPort.True => "AccentBrush",
        FlowPort.False => "BlueBrush",
        _ => "MutedBrush"
    };

    private void RenderEdges()
    {
        EdgeCanvas.Children.Clear();
        if (_currentFlow is not { } flow) return;
        double returnGutter = RightmostCard(flow.Nodes) + 24;
        int returnLane = 0;
        foreach (var link in flow.Links)
        {
            var from = flow.Nodes.FirstOrDefault(node => node.Id == link.FromNodeId);
            var to = flow.Nodes.FirstOrDefault(node => node.Id == link.ToNodeId);
            if (from is null || to is null || !Ports(from.Kind).Contains(link.Port)) continue;
            var start = new Point(Coordinate(from.X) + OutputCenter(from.Kind, link.Port),
                Coordinate(from.Y) + OutputTop + PortHeight + 2);
            var end = new Point(Coordinate(to.X) + NodeWidth / 2, Coordinate(to.Y) - 1);
            var figure = new PathFigure { StartPoint = start };
            if (end.Y > start.Y + 20)
            {
                double middle = (start.Y + end.Y) / 2;
                figure.Segments.Add(new BezierSegment(new Point(start.X, middle), new Point(end.X, middle), end, true));
            }
            else
            {
                double gutter = returnGutter + (returnLane++ % 6) * 10;
                figure.Segments.Add(new PolyLineSegment([new Point(start.X, start.Y + 12),
                    new Point(gutter, start.Y + 12), new Point(gutter, end.Y - 16), new Point(end.X, end.Y - 16), end], true));
            }
            var shape = new PathGeometry([figure]);
            string brush = link == _selectedLink ? "AccentBrush" : PortBrush(link.Port);
            var hit = new ShapePath { Data = shape, Stroke = Brushes.Transparent, StrokeThickness = 17, Cursor = Cursors.Hand, Tag = link };
            hit.ToolTip = LinkTitle(link);
            hit.MouseLeftButtonDown += (_, e) => { GraphSurface.Focus(); SelectLink(link); e.Handled = true; };
            EdgeCanvas.Children.Add(hit);
            var visible = new ShapePath { Data = shape, StrokeThickness = link == _selectedLink ? 3 : 2, IsHitTestVisible = false };
            visible.SetResourceReference(Shape.StrokeProperty, brush);
            EdgeCanvas.Children.Add(visible);
            var arrow = new Polygon
            {
                Points = new PointCollection([end, new Point(end.X - 4, end.Y - 8), new Point(end.X + 4, end.Y - 8)]),
                IsHitTestVisible = false
            };
            arrow.SetResourceReference(Shape.FillProperty, brush);
            EdgeCanvas.Children.Add(arrow);
        }
    }

    private static string NodeTitle(FlowNode node) => string.IsNullOrWhiteSpace(node.Name) ? KindTitle(node.Kind) : node.Name;

    private string LinkTitle(FlowLink link)
    {
        var from = _currentFlow?.Nodes.FirstOrDefault(node => node.Id == link.FromNodeId);
        var to = _currentFlow?.Nodes.FirstOrDefault(node => node.Id == link.ToNodeId);
        return $"{(from is null ? "缺失节点" : NodeTitle(from))} · {PortTitle(link.Port)} → {(to is null ? "缺失节点" : NodeTitle(to))}";
    }

    private void UpdateCards()
    {
        if (_currentFlow is not { } flow) return;
        string? entryId = flow.FindEntry()?.Id;
        foreach (var node in flow.Nodes)
        {
            if (!_cards.TryGetValue(node.Id, out var card)) continue;
            card.Entry.Visibility = node.Id == entryId ? Visibility.Visible : Visibility.Collapsed;
            card.Title.Text = NodeTitle(node);
            card.Title.ToolTip = card.Title.Text;
            card.Detail.Text = node.Kind switch
            {
                FlowNodeKind.InspectionTool => BoundToolName(node) ?? "请选择工位工具",
                _ when NeedsCamera(node.Kind) => _cameraItems.FirstOrDefault(item => item.CameraId == node.CameraId)?.Title ?? "请选择相机",
                FlowNodeKind.CallFlow => GraphDraft.Flows.FirstOrDefault(item => item.Id == node.TargetFlowId)?.Name ?? "请选择流程",
                FlowNodeKind.Repeat or FlowNodeKind.While => $"{GraphDraft.Flows.FirstOrDefault(item => item.Id == node.TargetFlowId)?.Name ?? "请选择循环体"} · {node.LoopCount} 次",
                FlowNodeKind.Delay => $"{node.DelayMs} ms",
                FlowNodeKind.Condition => $"{node.CompareSource} {Comparisons.FirstOrDefault(item => item.Value == node.Comparison)?.Title} {node.CompareValue}",
                FlowNodeKind.LimitCheck => $"下限 {LimitLabel(node, "minimum")} · 上限 {LimitLabel(node, "maximum")}",
                _ when ProjectWorkflowScriptTools.IsScript(node.Kind) => string.IsNullOrWhiteSpace(node.ScriptPath)
                    ? $"选择 {ProjectWorkflowScriptTools.GetExtension(node.Kind)} 文件" : System.IO.Path.GetFileName(node.ScriptPath),
                FlowNodeKind.SetVariable => $"{node.VariableName} = {node.TextTemplate}",
                FlowNodeKind.FormatText => node.TextTemplate,
                FlowNodeKind.SendData => string.IsNullOrWhiteSpace(node.TextTemplate) ? "发送当前文本" : node.TextTemplate,
                FlowNodeKind.ReceiveData => node.TcpMatch == FlowTcpMatch.Any ? "等待任意消息" : $"等待 · {node.TcpPattern}",
                _ when ProjectFlowToolCatalog.Find(node.Kind) is { } tool => tool.Description,
                _ => ""
            };
            var followLabel=PositionCard(flow,node);
            if (followLabel.Length>0) card.Detail.Text=followLabel+" · "+card.Detail.Text;
            _events.TryGetValue((flow.Id, node.Id), out var update);
            if (update?.OutputText is { } content)
                card.Detail.Text = content.Length > 0 ? ProjectWorkflowRunner.Preview(content)
                    : node.Kind == FlowNodeKind.ReceiveData ? "空文本"
                    : update.Judgement == FlowJudgement.Undetected ? "未检 · 查看运行记录"
                    : HasCodeOutput(node) ? "未读到码" : "无输出";
            bool transfer=node.Kind is FlowNodeKind.SendData or FlowNodeKind.ReceiveData;
            if(transfer && update is {Judgement:FlowJudgement.Undetected, OutputText:null})
                card.Detail.Text=ProjectWorkflowRunner.Preview(update.Message);
            else if(node.Kind==FlowNodeKind.SendData && update?.OutputText is { } sent)
                card.Detail.Text="已发送 · "+ProjectWorkflowRunner.Preview(sent);
            card.Detail.ToolTip = transfer && update!=null ? update.Message :
                string.IsNullOrEmpty(update?.OutputText) ? card.Detail.Text : update.OutputText;
            bool active = _activeNodes.Any(pair => pair.Key.Flow == flow.Id && pair.Value == node.Id);
            card.Status.Text = update switch
            {
                null => "",
                _ when active && _running is null && !_viewModel.IsBusy => "已中断",
                _ when active => node.Kind == FlowNodeKind.ReceiveData ? "等待中" : "运行中",
                { Judgement:FlowJudgement.Undetected } when transfer => update.OutputText!=null ? "绑定失败" : "失败",
                { Judgement: { } outcome } => JudgementTitle(outcome),
                { Branch: FlowPort.True } => "成立",
                { Branch: FlowPort.False } => "不成立",
                { ElapsedMs: { } elapsed } when elapsed >= 1000 => $"{elapsed / 1000:F1} s",
                { ElapsedMs: { } elapsed } => $"{elapsed:F0} ms",
                _ => "已执行"
            };
            card.Status.ToolTip = update?.Message;
            string statusBrush = update?.Judgement switch
            {
                FlowJudgement.Ng => "DangerBrush",
                FlowJudgement.Undetected => "WarningBrush",
                _ => "AccentBrush"
            };
            if (update?.Branch == FlowPort.False) statusBrush = "BlueBrush";
            card.Status.SetResourceReference(TextBlock.ForegroundProperty, statusBrush);
            card.Box.SetResourceReference(Border.BorderBrushProperty, node == _selection ? "AccentBrush" : update is not null ? statusBrush : "BorderBrush");
            Panel.SetZIndex(card.Box, node == _selection ? 1 : 0);
            foreach (var (port, button) in card.Outputs)
                button.SetResourceReference(Control.BackgroundProperty, _pendingOutput == (node, port) ? "SelectedBrush" : "CardBrush");
        }
    }

    private static string LimitLabel(FlowNode node, string key)
    {
        if (ProjectWorkflowRunner.HasInput(node, key)) return "输入绑定";
        var setting = ProjectFlowToolCatalog.Find(FlowNodeKind.LimitCheck)!.Parameters.First(item => item.Key == key);
        var text = ProjectFlowToolCatalog.Configured(node, setting);
        return MeasurementLink.TryParse(text,out _) ? "上游值" : text;
    }

    internal void SelectNode(FlowNode? node)
    {
        _selection = node;
        _selectedLink = null;
        if (!_restoringHistory) RememberView();
        UpdateEditingActions();
        RefreshInspector();
        UpdateCards();
        RenderEdges();
        DisplayNodeImage(node);
    }

    private void SelectLink(FlowLink? link)
    {
        _selectedLink = link;
        RefreshLinkList();
        RenderEdges();
    }

    private void RefreshInspector()
    {
        _loading = true;
        var node = _selection;
        var kind = node?.Kind;
        bool script = kind is { } selectedKind && ProjectWorkflowScriptTools.IsScript(selectedKind);
        bool loop = kind is FlowNodeKind.Repeat or FlowNodeKind.While;
        InspectorFields.Visibility = node is null ? Visibility.Collapsed : Visibility.Visible;
        SelectionHint.Visibility = node is null ? Visibility.Visible : Visibility.Collapsed;
        bool isEntry = node is not null && node.Id == _currentFlow?.FindEntry()?.Id;
        SetEntryButton.IsEnabled = CanEdit && node is not null && !isEntry;
        SetEntryButton.Content = isEntry ? "当前入口" : "设为入口";
        CameraFields.Visibility = node is not null && NeedsCamera(node.Kind) ? Visibility.Visible : Visibility.Collapsed;
        CallFields.Visibility = kind is { } current && ProjectWorkflowRunner.CallsSubflow(current) ? Visibility.Visible : Visibility.Collapsed;
        LoopFields.Visibility = loop ? Visibility.Visible : Visibility.Collapsed;
        DelayFields.Visibility = node?.Kind == FlowNodeKind.Delay ? Visibility.Visible : Visibility.Collapsed;
        ConditionFields.Visibility = kind is FlowNodeKind.Condition or FlowNodeKind.While ? Visibility.Visible : Visibility.Collapsed;
        TextFields.Visibility = kind is FlowNodeKind.FormatText or FlowNodeKind.SendData or FlowNodeKind.SetVariable ? Visibility.Visible : Visibility.Collapsed;
        ScriptFields.Visibility = script ? Visibility.Visible : Visibility.Collapsed;
        TcpFields.Visibility = kind is FlowNodeKind.SendData or FlowNodeKind.ReceiveData ? Visibility.Visible : Visibility.Collapsed;
        SendFields.Visibility = kind == FlowNodeKind.SendData ? Visibility.Visible : Visibility.Collapsed;
        ReceiveFields.Visibility = kind == FlowNodeKind.ReceiveData ? Visibility.Visible : Visibility.Collapsed;
        TimeoutFields.Visibility = script ? Visibility.Visible : Visibility.Collapsed;
        RefreshCatalogFields(node);
        RefreshPositionFields(node);
        if (node is not null)
        {
            NodeNameBox.Text = node.Name;
            DelayBox.Text = node.DelayMs.ToString(CultureInfo.InvariantCulture);
            CameraSelector.SelectedItem = _cameraItems.FirstOrDefault(item => item.CameraId == node.CameraId);
            var cameraBinding = node.Inputs.FirstOrDefault(input => string.Equals(input.Name?.Trim(), "cameraId", StringComparison.OrdinalIgnoreCase));
            CameraSelector.IsEnabled = cameraBinding is null;
            CameraHint.Text = cameraBinding is not null ? $"运行时使用输入变量 cameraId（{cameraBinding.Value}）。" : node.Kind switch
            {
                FlowNodeKind.ImageSource => "使用工位的 SDK 相机或离线图像。可绑定 exposureUs 输入，在实时取图前切换曝光（微秒）。",
                FlowNodeKind.Camera => "执行该工位的完整检测工具链。",
                FlowNodeKind.TemplateMatch => "在采集图上定位，输出 X、Y、角度和匹配分数。",
                FlowNodeKind.PositionCorrection => "选择模板匹配或几何特征，将工件对齐到基准位置。",
                _ => "使用上游为该工位采集或修正后的图像。"
            };
            SetToolChoices(node);
            var targets = GraphDraft.Flows.Where(flow => flow != _currentFlow && !GraphDraft.IsActiveFlow(flow))
                .Select(flow => new FlowChoice(flow, flow.Name)).ToArray();
            CallSelector.ItemsSource = targets;
            CallSelector.SelectedItem = targets.FirstOrDefault(item => item.Flow.Id == node.TargetFlowId);
            CallTargetLabel.Content = loop ? "循环体 · 被动流程" : "调用目标 · 被动流程";
            RefreshCallHint(node);
            LoopCountLabel.Content = kind == FlowNodeKind.While ? "最大循环次数" : "循环次数";
            LoopCountBox.Text = node.LoopCount.ToString(CultureInfo.InvariantCulture);
            CompareSourceBox.Text = node.CompareSource;
            ComparisonSelector.SelectedValue = node.Comparison;
            CompareValueBox.Text = node.CompareValue;
            TextTemplateBox.Text = node.TextTemplate;
            TextTemplateLabel.Content = kind switch
            {
                FlowNodeKind.SendData => "发送内容",
                FlowNodeKind.SetVariable => "赋值内容",
                _ => "输出模板"
            };
            TextTemplateHint.Text = (node.Kind == FlowNodeKind.SendData ? "留空时发送当前文本。 " : "")
                + "可用 {result}、{camera}、{text} 及上游产生的 {count}、{area}、{score} 等字段。";
            ScriptPathBox.Text = node.ScriptPath;
            ScriptToolBox.Text = kind == FlowNodeKind.PythonScript ? node.PythonPath : node.ScriptToolPath;
            ScriptFileLabel.Content = script ? $"脚本文件（{ProjectWorkflowScriptTools.GetExtension(node.Kind)}）" : "本地脚本";
            ScriptToolLabel.Content = kind switch
            {
                FlowNodeKind.CSharpScript => ".NET SDK（可选指定 dotnet.exe）",
                FlowNodeKind.CppScript => "C++ 编译器（可选指定 g++.exe）",
                _ => "解释器（可选）"
            };
            TcpSendEndingBox.SelectedValue = node.TcpSendEnding;
            TcpMatchBox.SelectedValue = node.TcpMatch;
            TcpPatternBox.Text = node.TcpPattern;
            TcpUseBufferedBox.IsChecked = node.TcpUseBuffered;
            UpdateTcpPatternHint(node);
            TimeoutBox.Text = node.TimeoutMs.ToString(CultureInfo.InvariantCulture);
            RefreshBindingCount(node);
        }
        else
        {
            ToolFields.Visibility = Visibility.Collapsed;
        }
        RefreshVariables(node);
        _loading = false;
        RefreshLinkList();
    }

    private Action? _nodeShortcut;
    private void NodeShortcut_Click(object sender, RoutedEventArgs e) => _nodeShortcut?.Invoke();
    private void SetNodeShortcut(string label, Action action)
    {
        _nodeShortcut = action;
        NodeShortcut.Content = label;
        NodeShortcut.Visibility = Visibility.Visible;
    }

    private void RefreshCatalogFields(FlowNode? node)
    {
        _nodeShortcut = null;
        NodeShortcut.Visibility = Visibility.Collapsed;
        CatalogParameterFields.Children.Clear();
        var definition = node is null ? null : ProjectFlowToolCatalog.Find(node.Kind);
        CatalogToolFields.Visibility = definition is null ? Visibility.Collapsed : Visibility.Visible;
        if (node is null || definition is null) return;

        CatalogToolDescription.Text = definition.Description;
        CatalogToolOutputs.Text = $"可绑定输出字段\n{definition.Outputs}";
        var units=CalibratedMeasurements.MetricNames(WorkflowNodeOutputs.For(node.Kind)).Distinct().ToArray();
        if (units.Length>0) CatalogToolOutputs.Text+="\n标定后可用 · "+string.Join("、",units);
        if (node.Kind==FlowNodeKind.LineMeanGap) AddCalibrationButton(node);
        AddCaliperDrawing(node,definition);
        AddGeometryInput(node,definition);
        foreach (var parameter in definition.Parameters)
        {
            if (parameter.Key == "exposureUs" && node.Kind == FlowNodeKind.ImageSource) continue;
            if (!ShowToolSetting(node, definition, parameter.Key)) continue;
            string value = ProjectFlowToolCatalog.Configured(node, parameter);
            Control editor;
            if (parameter.Options is { Length: > 0 } options)
            {
                var selector = new ComboBox { ItemsSource = options, SelectedItem = value, MaxDropDownHeight = 240 };
                if((CaliperPlan.For(node.Kind)!=null || ProfileCalipers.Supported(node.Kind) || node.Kind is FlowNodeKind.InnerDiameter or FlowNodeKind.OuterDiameter)
                    && parameter.Key is "transition" or "select" or "direction")
                    selector.ItemTemplate=(DataTemplate)FindResource("CaliperChoiceText");
                selector.SelectionChanged += (_, _) =>
                {
                    if (selector.SelectedItem is string option) SaveSetting(parameter.Key, option);
                };
                editor = selector;
            }
            else
            {
                var input = new TextBox { Text = value, MaxLength = 65_536 };
                if (parameter.Multiline)
                {
                    input.AcceptsReturn = true;
                    input.TextWrapping = TextWrapping.Wrap;
                    input.MinHeight = 70;
                    input.MaxHeight = 180;
                    input.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
                }
                input.TextChanged += (_, _) => SaveSetting(parameter.Key, input.Text);
                editor = input;
            }
            AutomationProperties.SetName(editor, parameter.Label);
            AutomationProperties.SetAutomationId(editor, $"FlowSetting_{parameter.Key}");
            bool bound = ProjectWorkflowRunner.HasInput(node, parameter.Key);
            editor.ToolTip = bound ? $"运行时使用已绑定的输入参数 {parameter.Key}。" : parameter.Hint;
            if (bound || editor is not TextBox numberBox || !AddMeasurementPicker(node,parameter,numberBox,value))
            {
                CatalogParameterFields.Children.Add(new Label { Content = parameter.Label, Target = editor, Padding = new Thickness(0, 7, 0, 3) });
                CatalogParameterFields.Children.Add(editor);
            }
            if (parameter.Key == "directory" && editor is TextBox directoryBox && !bound)
                AddOutputDirectoryPicker(node, directoryBox);
            if (parameter.Key == "regions" && editor is TextBox regionBox)
                AddPointRegionControls(node, regionBox, bound);
            if (editor is TextBox pathBox && !bound && (parameter.Key is "rules" or "model")
                && (ProjectWorkflowPointTools.IsVision(node.Kind) || SplitFlowTools.Family(node.Kind) is FlowNodeKind.PointSettings or FlowNodeKind.PointResults))
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
                var browse = new Button { Content = "选择文件…", Style = (Style)FindResource("SmallButton") };
                browse.Click += (_, _) =>
                {
                    if (!CanEdit) return;
                    var dialog = new OpenFileDialog
                    {
                        Title = "选择" + parameter.Label,
                        InitialDirectory = App.DataRoot,
                        Filter = parameter.Key == "model" ? "ONNX 模型|*.onnx" : "JSON 文件|*.json"
                    };
                    if (dialog.ShowDialog(this) != true) return;
                    var relative = System.IO.Path.GetRelativePath(App.DataRoot, dialog.FileName);
                    pathBox.Text = relative.StartsWith("..", StringComparison.Ordinal) ? dialog.FileName : relative;
                };
                row.Children.Add(browse);
                if (parameter.Key == "rules")
                {
                    var edit = new Button { Content = "编辑点位参数表…", Margin = new Thickness(6, 0, 0, 0),
                        Style = (Style)FindResource("SmallButton") };
                    AutomationProperties.SetAutomationId(edit, "EditPointRules");
                    edit.Click += (_, _) =>
                    {
                        if (!CanEdit) return;
                        if (_viewModel.ReceiveEventsArmed)
                        {
                            ShowFeedback("请先停止接收事件，再修改点位参数表。");
                            return;
                        }
                        try
                        {
                            var input = pathBox.Text.Trim();
                            if (input.Length == 0 || input.Contains('{') || input.Contains('}'))
                                throw new ArgumentException("请先填写实际的规则文件路径。");
                            string path = System.IO.Path.GetFullPath(input, App.DataRoot);
                            if (new PointRulesWindow(path) { Owner = this }.ShowDialog() == true)
                                ShowFeedback("点位参数表已保存，引用此文件的节点将在下次运行时使用新参数。");
                        }
                        catch (Exception ex) { ShowFeedback("无法编辑点位参数表。" + ex.Message); }
                    };
                    row.Children.Add(edit);
                }
                CatalogParameterFields.Children.Add(row);
            }
            if (!bound && MeasurementLink.TryParse(value,out _)) continue;
            string hint = bound ? $"已绑定输入 {parameter.Key}，运行时优先使用。" : parameter.Hint;
            if (hint.Length == 0) continue;
            var hintBlock = new TextBlock { Text = hint, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) };
            hintBlock.SetResourceReference(StyleProperty, "MutedText");
            CatalogParameterFields.Children.Add(hintBlock);
        }

        void SaveSetting(string key, string value)
        {
            if (_loading || !CanEdit || _selection != node) return;
            node.ToolSettings[key] = value;
            Edited();
            if (key is "centerMode" or "cropMode" or "limits") RefreshCatalogFields(node);
            if (node.Kind == FlowNodeKind.LimitCheck) UpdateCards();
            EditedMeasurement(node,defer:true);
        }
    }

    private static bool ShowToolSetting(FlowNode node, FlowToolDefinition definition, string key)
    {
        string? Choice(string name) => ProjectWorkflowRunner.HasInput(node, name) ? null :
            definition.Parameters.FirstOrDefault(p => p.Key == name) is { } parameter
                ? ProjectFlowToolCatalog.Configured(node, parameter) : null;
        if(ProfileCalipers.Enabled(node) && ProfileCalipers.AutoOnly(key)) return false;
        if (node.Kind is FlowNodeKind.PointDistance or FlowNodeKind.CircleOffset && key is "x1" or "x2" or "y1" or "y2")
        {
            string source=(node.Kind==FlowNodeKind.PointDistance ? "point" : "circle")+(key.EndsWith('1') ? "A" : "B");
            if (ProjectWorkflowRunner.HasInput(node,source) || MeasurementLink.TryParse(node.ToolSettings.GetValueOrDefault(source),out _))
                return false;
        }
        if (node.Kind == FlowNodeKind.RegionCrop && Choice("cropMode") is { } mode)
            return key switch { "padding" => mode == "目标外接框", "half" => mode == "固定半边长", "rules" => mode == "点位规则", _ => true };
        if (!PrecisionInspection.Handles(node.Kind)) return true;
        if (Choice("centerMode") is { } center)
        {
            if (key is "centerX" or "centerY" or "referenceRadius") return center == "指定圆心";
            if (key == "circleXY") return center == "选择圆结果";
            if (key is "bandStart" or "bandEnd") return center != "上游环带";
            if (key is "minDiameter" or "maxDiameter" or "circularity") return center == "自动定位";
            if (key is "polarity" or "threshold")
                return center == "自动定位" || node.Kind is FlowNodeKind.InnerDiameter or FlowNodeKind.OuterDiameter;
        }
        if (Choice("limits") == "只输出试算" && key is "lengthMin" or "lengthMax" or "parallel"
            or "angleMin" or "angleMax" or "innerMin" or "innerMax" or "outerMin" or "outerMax"
            or "widthMin" or "widthMax" or "grindMin" or "grindMax") return false;
        return true;
    }

    private void RefreshLinkList()
    {
        _loading = true;
        var links = _currentFlow?.Links.Select(link => new LinkChoice(link, LinkTitle(link))).ToArray() ?? [];
        LinkList.ItemsSource = links;
        LinkList.SelectedItem = links.FirstOrDefault(item => item.Link == _selectedLink);
        DeleteLinkButton.IsEnabled = CanEdit && _selectedLink is not null;
        _loading = false;
    }

    private void NodeName_Changed(object sender, TextChangedEventArgs e)
    {
        if (_loading || _selection is not { } node || _running is not null) return;
        node.Name = NodeNameBox.Text;
        Edited();
        UpdateCards();
        RefreshLinkList();
    }

    private void CameraBinding_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _selection is not { } node || !NeedsCamera(node.Kind) || _running is not null) return;
        if(_currentFlow!=null && _drawings.Remove((_currentFlow.Id,node.Id),out var previous)) previous.Input.Dispose();
        RunImagePanel.LeaveFocus();
        node.CameraId = (CameraSelector.SelectedItem as PaletteItem)?.CameraId ?? "";
        node.ToolSettings.Remove(PositionBinding.Box);
        node.ToolSettings.Remove(CaliperPlan.NodeKey);
        if (BoundToolName(node) is null) node.ToolId = "";
        _loading = true;
        SetToolChoices(node);
        RefreshPositionFields(node);
        RefreshVariables(node);
        _loading = false;
        Edited();
        UpdateCards();
        EditedMeasurement(node);
    }

    private void SetToolChoices(FlowNode node)
    {
        bool visible = SelectsTool(node.Kind);
        ToolFields.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible) return;
        var camera = _viewModel.Cameras.FirstOrDefault(item => item.Id == node.CameraId);
        var choices = (camera?.Tools
            .Select(tool => new ToolChoice(tool.Id, tool.Name)) ?? []).ToList();
        ToolSelector.ItemsSource = choices;
        ToolSelector.SelectedValue = node.ToolId;
        RefreshSearchBox(node);
    }

    private string? BoundToolName(FlowNode node) =>
        _viewModel.Cameras.FirstOrDefault(camera => camera.Id == node.CameraId)?
            .Tools.FirstOrDefault(tool => tool.Id == node.ToolId)?.Name;


    private void ToolBinding_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _selection is not { } node || !SelectsTool(node.Kind) || _running is not null) return;
        RunImagePanel.LeaveFocus();
        node.ToolId = ToolSelector.SelectedValue as string ?? "";
        node.ToolSettings.Remove(PositionBinding.Box);
        node.ToolSettings.Remove(CaliperPlan.NodeKey);
        RefreshSearchBox(node);
        _loading = true;
        RefreshVariables(node);
        _loading = false;
        Edited();
        UpdateCards();
        EditedMeasurement(node);
    }

    private static string NumberText(double value) => value.ToString("G", CultureInfo.InvariantCulture);

    private static double ReadNumber(string value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) && double.IsFinite(number) ? number : -1;

    private static int ReadInteger(string value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number) ? number : -1;

    private void Parameters_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || _selection is not { } node || _running is not null) return;
        switch (node.Kind)
        {
            case FlowNodeKind.Repeat:
                node.LoopCount = ReadInteger(LoopCountBox.Text);
                break;
            case FlowNodeKind.While or FlowNodeKind.Condition:
                node.CompareSource = CompareSourceBox.Text.Trim();
                if (ComparisonSelector.SelectedValue is FlowComparison comparison) node.Comparison = comparison;
                node.CompareValue = CompareValueBox.Text;
                if (node.Kind == FlowNodeKind.While) node.LoopCount = ReadInteger(LoopCountBox.Text);
                break;
            case FlowNodeKind.SetVariable:
            case FlowNodeKind.FormatText:
                if (!TextTemplateBox.IsReadOnly) node.TextTemplate = TextTemplateBox.Text;
                break;
            case FlowNodeKind.SendData:
                if (!TextTemplateBox.IsReadOnly) node.TextTemplate = TextTemplateBox.Text;
                if (!TcpEndpointBox.IsReadOnly) node.TcpEndpoint = TcpEndpointBox.Text.Trim();
                node.TcpConnectToEndpoint = TcpConnectBox.IsChecked == true;
                ShowEndpointHint(node);
                if (TcpSendEndingBox.SelectedValue is FlowTcpSendEnding ending) node.TcpSendEnding = ending;
                break;
            case FlowNodeKind.ReceiveData:
                if (!TcpEndpointBox.IsReadOnly) node.TcpEndpoint = TcpEndpointBox.Text.Trim();
                node.TcpConnectToEndpoint = TcpConnectBox.IsChecked == true;
                ShowEndpointHint(node);
                if (TcpMatchBox.SelectedValue is FlowTcpMatch match) node.TcpMatch = match;
                node.TcpPattern = TcpPatternBox.Text;
                node.TcpUseBuffered = TcpUseBufferedBox.IsChecked == true;
                UpdateTcpPatternHint(node);
                break;
            case var scriptKind when ProjectWorkflowScriptTools.IsScript(scriptKind):
                node.ScriptPath = ScriptPathBox.Text.Trim();
                if (scriptKind == FlowNodeKind.PythonScript) node.PythonPath = ScriptToolBox.Text.Trim();
                else node.ScriptToolPath = ScriptToolBox.Text.Trim();
                node.TimeoutMs = ReadInteger(TimeoutBox.Text);
                break;
        }
        Edited();
        UpdateCards();
    }

    private void UpdateTcpPatternHint(FlowNode node)
    {
        TcpPatternFields.Visibility = node.TcpMatch == FlowTcpMatch.Any ? Visibility.Collapsed : Visibility.Visible;
        TcpPatternHint.Text = node.TcpMatch == FlowTcpMatch.Regex
            ? "可用命名组提取字段，如 ^SN=(?<serial>[0-9]+)$。在输出变量中填写 serial。"
            : "填写要匹配的文本或 HEX 字节，可引用 {变量名}。";
    }

    private void EditVariableBindings_Click(object sender, RoutedEventArgs e) => EditVariableBindings(null);

    private void EditVariableBindings(string? selectedField)
    {
        if (!CanEdit || _selection is not { } node) return;
        var dialog = new FlowVariableBindingsWindow(node, GraphDraft, _currentFlow) { Owner = this };
        if (selectedField is not null) dialog.SelectOutputField(selectedField);
        if (dialog.ShowDialog() != true) return;
        node.Inputs = dialog.Inputs;
        node.Outputs = dialog.Outputs;
        if (node.Kind == FlowNodeKind.ReceiveData) ReceivePreviewBox.Clear();
        Edited("编辑输入输出变量");
        RefreshInspector();
    }

    private void BrowseScript_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit || _selection is not { } node || !ProjectWorkflowScriptTools.IsScript(node.Kind)) return;
        string extension = ProjectWorkflowScriptTools.GetExtension(node.Kind);
        string? folder = !string.IsNullOrWhiteSpace(node.ScriptPath) && System.IO.Path.IsPathFullyQualified(node.ScriptPath)
            ? System.IO.Path.GetDirectoryName(node.ScriptPath) : null;
        var dialog = new OpenFileDialog
        {
            Title = "选择脚本文件",
            Filter = $"脚本文件 (*{extension})|*{extension}",
            InitialDirectory = System.IO.Directory.Exists(folder) ? folder! : "",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) == true) ScriptPathBox.Text = dialog.FileName;
    }

    private void EditScript_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit || _selection is not { } node || !ProjectWorkflowScriptTools.IsScript(node.Kind)) return;
        try
        {
            var editor = new WorkflowScriptEditorWindow(node.Kind, node.ScriptPath, NodeTitle(node),
                ProjectWorkflowBindings.GetGlobalVariableNames(GraphDraft)) { Owner = this, ScriptToolPath = ScriptToolBox.Text };
            editor.EditGlobalVariables = EditGlobalVariables;
            if (editor.ShowDialog() == true && editor.SelectedScriptPath is { } path)
            {
                ScriptPathBox.Text = path;
                ShowFeedback($"当前节点已绑定「{System.IO.Path.GetFileName(path)}」。");
            }
        }
        catch (Exception ex) { ReportNavigationError("打开脚本编辑器失败", ex); }
    }

    private void BrowseScriptTool_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "解释器或编译器 (*.exe)|*.exe", CheckFileExists = true };
        if (dialog.ShowDialog(this) == true) ScriptToolBox.Text = dialog.FileName;
    }

    private void CallTarget_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _selection is not { } node || !ProjectWorkflowRunner.CallsSubflow(node.Kind) || _running is not null) return;
        node.TargetFlowId = (CallSelector.SelectedItem as FlowChoice)?.Flow.Id ?? "";
        RefreshCallHint(node);
        Edited();
        UpdateCards();
    }

    private void RefreshCallHint(FlowNode node)
    {
        OpenCalledFlowButton.IsEnabled = CallSelector.SelectedItem is FlowChoice;
        ClearCalledFlowButton.IsEnabled = !string.IsNullOrWhiteSpace(node.TargetFlowId);
        var target = GraphDraft.Flows.FirstOrDefault(f => f.Id == node.TargetFlowId);
        CallTargetHint.Text = target is not null && GraphDraft.IsActiveFlow(target)
            ? $"原绑定为「{target.Name}」（主动）。新绑定请选择被动流程。"
            : CallSelector.Items.Count == 0 ? "请新建一个被动流程，或将其他流程的类型改为被动流程。"
            : "执行到此节点才调用所选流程。可通过输入／输出变量传参和读取结果。";
    }

    private void ClearCalledFlow_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit || _selection is not { } node || !ProjectWorkflowRunner.CallsSubflow(node.Kind)) return;
        node.TargetFlowId = "";
        Edited();
        RefreshInspector();
        UpdateCards();
    }

    private void OpenCalledFlow_Click(object sender, RoutedEventArgs e)
    {
        if (CanEdit && CallSelector.SelectedItem is FlowChoice choice)
            RefreshFlowSelector(choice.Flow);
    }

    private void Delay_Changed(object sender, TextChangedEventArgs e)
    {
        if (_loading || _selection is not { Kind: FlowNodeKind.Delay } node || _running is not null) return;
        node.DelayMs = int.TryParse(DelayBox.Text, out int delay) ? delay : -1;
        Edited();
        UpdateCards();
    }

    private void LinkList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        _selectedLink = (LinkList.SelectedItem as LinkChoice)?.Link;
        DeleteLinkButton.IsEnabled = CanEdit && _selectedLink is not null;
        RenderEdges();
    }

    private void DeleteNode_Click(object sender, RoutedEventArgs e) => DeleteNode();

    private void SetEntry_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit || _currentFlow is not { } flow || _selection is not { } node) return;
        flow.EntryNodeId = node.Id;
        Edited("设置入口");
        RefreshInspector();
        UpdateCards();
        CanvasHint.Text = $"「{NodeTitle(node)}」已设为流程入口。";
    }

    private void DeleteNode()
    {
        if (!CanEdit || _currentFlow is not { } flow || _selection is not { } node) return;
        string? nextId = flow.Links.FirstOrDefault(link => link.FromNodeId == node.Id && link.Port == FlowPort.Next)?.ToNodeId;
        RememberView();
        flow.Nodes.Remove(node);
        flow.Links.RemoveAll(link => link.FromNodeId == node.Id || link.ToNodeId == node.Id);
        if (flow.EntryNodeId == node.Id)
            flow.EntryNodeId = flow.Nodes.Find(item => item.Id == nextId)?.Id ?? flow.FindEntry()?.Id ?? "";
        _selection = null;
        DisplayNodeImage(null);
        _selectedLink = null;
        _pendingOutput = null;
        Edited("删除节点");
        RenderGraph();
        RefreshInspector();
        ResetCanvasHint();
        UpdateButtons();
    }

    private void DeleteLink_Click(object sender, RoutedEventArgs e) => DeleteLink();

    private void DeleteLink()
    {
        if (!CanEdit || _currentFlow is not { } flow || _selectedLink is not { } link) return;
        flow.Links.Remove(link);
        _selectedLink = null;
        Edited("删除连线");
        RenderEdges();
        RefreshLinkList();
    }

    private void Save_Click(object sender, RoutedEventArgs e) => SaveDraft();

    private bool SaveDraft()
    {
        if (!CanEdit) return false;
        try
        {
            EndNodeDrag();
            _viewModel.SaveProjectWorkflow(GraphDraft);
            _history.Saved();
            _dirty = false;
            Title = WindowTitle;
            ShowFeedback("流程已保存。");
            return true;
        }
        catch (Exception ex)
        {
            ShowFeedback(ex.Message);
            return false;
        }
    }

    private void Validate_Click(object sender, RoutedEventArgs e)
    {
        if (_currentFlow is not { } flow) return;
        ClearRunLog();
        CheckFlow(flow, out _);
    }

    private bool CheckFlow(ProjectFlow flow, out int disconnectedCount)
    {
        disconnectedCount = 0;
        if (flow.FindEntry() is null)
        {
            ShowFeedback("当前流程没有入口节点，请先添加一个工具。");
            return false;
        }
        var positions = new Dictionary<int, (string Flow, string Node)>();
        var errors = _viewModel.ValidateProjectWorkflow(GraphDraft, flow.Id, (i, f, n) => positions[i] = (f, n));
        if (errors.Count != 0)
        {
            for (int i = 0; i < errors.Count; i++)
                AppendLog(errors[i], positions.TryGetValue(i, out var target) ? target : null);
            if (positions.Count > 0)
                RunLog.SelectedIndex = Math.Max(0, RunLog.Items.Count - errors.Count + positions.Keys.Min());
            ShowFeedback($"检查未通过 · {errors.Count} 处配置问题。{errors[0]}" + (positions.Count > 0
                ? "在项目流程中双击记录可定位。" : "请查看项目流程运行记录。"));
            return false;
        }

        foreach (var reachableFlow in ProjectWorkflowRunner.ReachableFlows(GraphDraft, flow.Id))
        {
            var connected = ProjectWorkflowRunner.ReachableNodes(reachableFlow).ToHashSet();
            var disconnected = reachableFlow.Nodes.Where(node => !connected.Contains(node)).ToArray();
            if (disconnected.Length == 0) continue;
            disconnectedCount += disconnected.Length;
            string names = string.Join("、", disconnected.Take(8).Select(NodeTitle));
            string remaining = disconnected.Length > 8 ? $"等 {disconnected.Length} 个节点" : "";
            AppendLog($"「{reachableFlow.Name}」的入口无法到达「{names}」{remaining}。运行时会跳过这些节点。", (reachableFlow.Id, disconnected[0].Id));
        }
        ShowFeedback(disconnectedCount == 0 ? "流程检查通过。"
            : $"流程可运行，{disconnectedCount} 个节点不在运行路径中。请查看运行记录。");
        return true;
    }

    private async void Run_Click(object sender, RoutedEventArgs e) => await RunAllActiveFlowsAsync();
    private async void DebugFlow_Click(object sender, RoutedEventArgs e) => await RunCurrentWorkflowAsync();

    private async void PickRunImage_Click(object? sender, EventArgs e) => await ChooseInputCameraAsync(true);

    private CameraProfile[] ImageInputChoices(ProjectFlow flow)
    {
        var acquisition = ProjectWorkflowRunner.ReachableFlows(GraphDraft, flow.Id)
            .SelectMany(ProjectWorkflowRunner.ReachableNodes)
            .Where(node => node.Kind is FlowNodeKind.Camera or FlowNodeKind.ImageSource).ToArray();
        return acquisition.Any(node => ProjectWorkflowRunner.HasInput(node, "cameraId")) ? _viewModel.Cameras.ToArray()
            : _viewModel.Cameras.Where(option => acquisition.Any(node => node.CameraId == option.Id)).ToArray();
    }

    private async Task ChooseInputCameraAsync(bool singleRun)
    {
        if (!CanEdit || _currentFlow is not { } flow) return;
        async Task Select(CameraProfile selected)
        {
            if (!CanEdit || _currentFlow != flow || !_viewModel.Cameras.Contains(selected)) return;
            if (singleRun) await ChooseImageAndRunAsync(flow, selected);
            else await ImportFlowImagesAsync(selected);
        }
        if (_viewModel.FindWorkflowInputCamera(GraphDraft, flow.Id) is { } camera)
        {
            await Select(camera);
            return;
        }
        var choices = ImageInputChoices(flow);
        if (choices.Length == 0)
        {
            ShowFeedback("请先为图像采集或相机检测节点绑定工位。");
            return;
        }
        var button = singleRun ? RunImagePanel.PickRunButton : ImportFlowImagesButton;
        if (button.ContextMenu is { IsOpen: true } previous) previous.IsOpen = false;
        var menu = new ContextMenu { PlacementTarget = button, Placement = PlacementMode.Bottom };
        button.ContextMenu = menu;
        // Popup closing animations can finish after the next click has opened a new menu.
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(button.ContextMenu, menu)) button.ContextMenu = null;
        };
        menu.Items.Add(new MenuItem { Header = singleRun ? "选择使用此图的工位，其他工位沿用原配置"
            : "选择导入工位，其他相机的待检图不变", IsEnabled = false });
        foreach (var option in choices)
        {
            var item = new MenuItem { Header = $"{option.Name} · {option.Id}", Tag = option.Id };
            item.Click += async (_, _) =>
            {
                if (!ReferenceEquals(button.ContextMenu, menu)) return;
                menu.IsOpen = false;
                await Select(option);
            };
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private async Task ChooseImageAndRunAsync(ProjectFlow flow, CameraProfile camera)
    {
        if (!CanEdit || _currentFlow != flow || !_viewModel.Cameras.Contains(camera)) return;
        var dialog = new OpenFileDialog
        {
            Title = $"为 {camera.Name} 选择本次待检图",
            Filter = "工业图像|*.bmp;*.png;*.jpg;*.jpeg;*.tif;*.tiff;*.jp2|所有文件|*.*",
            InitialDirectory = System.IO.Directory.Exists(camera.ImageFolder) ? camera.ImageFolder
                : System.IO.File.Exists(camera.LastImagePath) ? System.IO.Path.GetDirectoryName(camera.LastImagePath) ?? "" : "",
            CheckFileExists = true
        };
        string[]? files = dialog.ShowDialog(this) == true ? dialog.FileNames : null;
        if (files is null or { Length: 0 }) return;
        if (files is not [string path] || !System.IO.Path.IsPathFullyQualified(path) || !System.IO.File.Exists(path))
        {
            ShowFeedback("请选择一张可访问的待检图。");
            return;
        }
        await RunCurrentWorkflowAsync(new WorkflowRunImageInput(camera.Id, path));
    }

    private async void GroupRun_Click(object sender, RoutedEventArgs e)
    {
        if (CanEdit && _currentFlow is { } flow) await ChooseGroupAsync(flow, fromDashboard: false);
    }

    private async Task ChooseGroupAsync(ProjectFlow flow, bool fromDashboard)
    {
        var folder = _viewModel.Cameras.Select(c => c.LastImagePath).Where(System.IO.File.Exists)
            .Select(System.IO.Path.GetDirectoryName).FirstOrDefault();
        var groupFolder = folder != null && System.IO.Path.GetDirectoryName(folder) is { } parent
            ? System.IO.Path.Combine(parent, "整组示例") : "";
        var picker = new OpenFileDialog
        {
            InitialDirectory = System.IO.Directory.Exists(groupFolder) ? groupFolder : folder ?? "",
            Title = (fromDashboard ? "选组运行" : "独立试跑") + " · 选择同一件所有工位的图像，文件名如 A001_S1.bmp",
            Filter = "工业图像|*.bmp;*.png;*.jpg;*.jpeg;*.tif;*.tiff;*.jp2",
            Multiselect = true, CheckFileExists = true
        };
        var files = picker.ShowDialog(this) == true ? picker.FileNames : null;
        if (files is not { Length: > 0 } || !CanEdit || !GraphDraft.Flows.Contains(flow) || !fromDashboard && _currentFlow != flow) return;
        try
        {
            var group = WorkflowImageGroup.Read(GraphDraft, flow.Id, files);
            if (fromDashboard)
            {
                if (_dashboard?.ChooseGroup(group) is not { } choice || !CanEdit || !GraphDraft.Flows.Contains(flow)) return;
                group = choice;
                if (_currentFlow != flow) RefreshFlowSelector(flow);
            }
            else ShowStations(true);
            await RunCurrentWorkflowAsync(group: group);
        }
        catch (Exception ex)
        {
            ShowFeedback("整组未启动 · " + ex.Message);
            AppendLog("整组未启动 · " + ex.Message);
        }
    }

    internal async Task RunCurrentWorkflowAsync(WorkflowRunImageInput? selectedImage = null, WorkflowImageGroup? group = null)
    {
        if (_currentFlow is not { } flow || !CanEdit) return;
        ClearRunLog();
        if (!CheckFlow(flow, out int disconnectedCount)) return;
        bool allowScripts = _viewModel.ProjectWorkflowUsesScripts(GraphDraft, flow.Id);
        if (allowScripts && !ConfirmScripts(flow)) return;
        _pendingOutput = null;
        ResetRunIndicators();
        _runReviews.Remove(flow.Id);
        _manualRunArtifacts.Clear();
        using var cancellation = new CancellationTokenSource();
        _running = cancellation;
        UpdateButtons();
        // A direct run of this same entry must replace the corresponding active
        // flow's outputs, while keeping the manual review and artifact routing.
        void FromSingle(FlowRunEvent item) => DisplayRunEvent(item, "", flow.Id);
        _dashboard?.Start(flow.Id, group);
        ShowFeedback($"正在运行「{flow.Name}」…");
        try
        {
            var runGraph = DashboardGraph();
            var result = group != null
                ? await _viewModel.RunProjectWorkflowOnGroupAsync(runGraph, flow.Id, FromSingle, cancellation.Token, group)
                : selectedImage is null
                ? await _viewModel.RunProjectWorkflowAsync(runGraph, flow.Id, FromSingle, cancellation.Token, allowScripts)
                : await _viewModel.RunProjectWorkflowOnImageAsync(runGraph, flow.Id, FromSingle, cancellation.Token, selectedImage, allowScripts);
            _dashboard?.Complete(flow.Id, JudgementTitle(result));
            _runReviews[flow.Id] = new RunReview(JudgementTitle(result), _manualRunArtifacts.ToArray());
            string skipped = disconnectedCount == 0 ? "" : $" · 跳过 {disconnectedCount} 个未连接节点";
            ShowFeedback($"流程运行结束 · {JudgementTitle(result)}{skipped}");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            _runReviews[flow.Id] = new RunReview("已停止", _manualRunArtifacts.ToArray());
            ShowFeedback("流程已停止。");
        }
        catch (Exception ex)
        {
            _runReviews[flow.Id] = new RunReview($"失败 · {ex.Message}", _manualRunArtifacts.ToArray());
            ShowFeedback($"流程运行失败。{ex.Message}");
            AppendFailure(ex.Message, ex);
        }
        finally
        {
            _dashboard?.Finish();
            _running = null;
            UpdateButtons();
            UpdateCards();
        }
    }

    private void ViewWorkflowResult_Click(object sender, RoutedEventArgs e)
    {
        if (_currentFlow is not { } flow || !_runReviews.TryGetValue(flow.Id, out var review)) return;
        new WorkflowResultWindow($"{_viewModel.ActiveProductRecipeName} · {flow.Name}", review.Status, review.Artifacts) { Owner = this }.ShowDialog();
    }

    private bool ConfirmScripts(params ProjectFlow[] roots)
    {
        var scripts = roots.SelectMany(flow => ProjectWorkflowRunner.ReachableFlows(GraphDraft, flow.Id))
            .SelectMany(ProjectWorkflowRunner.ReachableNodes)
            .Where(node => ProjectWorkflowScriptTools.IsScript(node.Kind))
            .Select(node =>
            {
                string tool = node.Kind == FlowNodeKind.PythonScript ? node.PythonPath : node.ScriptToolPath;
                return string.IsNullOrWhiteSpace(tool) ? node.ScriptPath : $"{node.ScriptPath} · {tool}";
            })
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        string list = string.Join(Environment.NewLine, scripts.Take(10));
        string remaining = scripts.Length > 10 ? $"\n另有 {scripts.Length - 10} 个文件。" : "";
        return MessageBox.Show(this,
            $"本次允许 LocVison 使用当前账户运行以下脚本吗？请确认脚本和解释器来源。\n\n{list}{remaining}",
            "允许运行本地脚本", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
    }

    private void ReceiveRunEvent(FlowRunEvent update) => DisplayRunEvent(update, "");

    private void DisplayRunEvent(FlowRunEvent update, string rootId, string? dashboardRoot = null)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => DisplayRunEvent(update, rootId, dashboardRoot));
            return;
        }
        _events[(update.FlowId, update.NodeId)] = rootId.Length > 0 ? update with { RootId = rootId } : update;
        bool editing = WorkflowBody.Visibility == Visibility.Visible;
        if (editing && _selection?.Id == update.NodeId && _currentFlow?.Id == update.FlowId) RefreshNodeOutput();
        if (editing && _selection is { } selected && _currentFlow?.Id==update.FlowId &&
            (selected.Id==update.NodeId || PositionBinding.Selected(selected)==update.NodeId))
            RefreshPositionStatus(selected);
        if (rootId.Length == 0 && update.Artifact is { } artifact)
        {
            _manualRunArtifacts.Add(artifact);
            if (_manualRunArtifacts.Count > 100) _manualRunArtifacts.RemoveAt(0);
        }
        if (update.ElapsedMs is null) _activeNodes[(rootId, update.FlowId)] = update.NodeId;
        else _activeNodes.Remove((rootId, update.FlowId));
        var flow = GraphDraft.Flows.FirstOrDefault(item => item.Id == update.FlowId);
        var node = flow?.Nodes.FirstOrDefault(item => item.Id == update.NodeId);
        if(_watchSelectedOutput && node!=null && _selection==node && _currentFlow==flow && HasImageOutput(node)
            && (update.ConfigurationError || update is { ElapsedMs:not null, Judgement:FlowJudgement.Undetected }))
            DisplayNodeImage(node);
        RecordStation(update, node);
        _dashboard?.Record(update, node, dashboardRoot ?? rootId);
        RecordDashboardValues(update, flow?.Name ?? update.FlowId, node is null ? update.NodeId : NodeTitle(node), dashboardRoot ?? rootId, node?.Kind);
        string context = node is null ? flow?.Name ?? "" : $"{flow!.Name} / {NodeTitle(node)}";
        AppendLog($"{DateTime.Now:HH:mm:ss.fff}  {context}  {update.Message}", (update.FlowId, update.NodeId));
        // The operator view still receives every event. Redraw the full editor
        // once on return instead of walking every card on every hidden node update.
        if (editing) UpdateCards();
    }

    private void StartReceiveReview(string flowId)
    {
        _dashboard?.Start("");
        _manualRunArtifacts.Clear();
        _runReviews.Remove(flowId);
        ResetRunIndicators();
        UpdateButtons();
    }

    private void FinishReceiveReview(string flowId, string label, Exception? error)
    {
        _dashboard?.Complete("", error == null ? label : "未检");
        _runReviews[flowId] = new RunReview(label, _manualRunArtifacts.ToArray());
        if (error is not null) AppendFailure(label, error);
        else AppendLog($"接收事件 · {label}");
        UpdateCards();
        UpdateButtons();
    }

    private void ClearRootIndicators(string rootId)
    {
        foreach (var key in _events.Where(entry => entry.Value.RootId == rootId).Select(e => e.Key).ToArray())
            _events.Remove(key);
        foreach (var key in _activeNodes.Keys.Where(k => k.Root == rootId).ToArray()) _activeNodes.Remove(key);
        RefreshNodeOutput();
        if (_selection is { } selected) RefreshPositionStatus(selected);
        RunImagePanel.ClearRootFrames(rootId);
        UpdateCards();
    }

    private void ResetRunIndicators()
    {
        ClearBoard();
        _events.Clear();
        _activeNodes.Clear();
        RefreshNodeOutput();
        if (_selection is { } selected) RefreshPositionStatus(selected);
        ClearMeasurements();
        RunImagePanel.ClearFrames();
        UpdateCards();
    }

    private void ReceiveProjectImage(ProjectImageUpdate update)
    {
        if (!_isPrimaryWindow && _running is null) return;
        if (update.AcquisitionId == Guid.Empty) update = update with { AcquisitionId = Guid.NewGuid() };
        ClearMeasurements(string.IsNullOrEmpty(update.CameraId) ? update.Frame.CameraId : update.CameraId);
        _modifiedCalipers.Remove((update.FlowId.Split('/')[^1],update.NodeId));
        RunImagePanel.AcceptFrame(update);
        if(_watchSelectedOutput && _selection is { } active && active.Id==update.NodeId &&
            _currentFlow?.Id==update.FlowId.Split('/')[^1])
            RunImagePanel.FocusResult(update.FlowId,update.NodeId,update.CameraId,AdjustmentFor(active),update.StepId);
        _dashboard?.Frame(update, RunImagePanel);
    }

    private void Stop_Click(object sender, RoutedEventArgs e) => RequestStop();

    private void RequestStop()
    {
        if (_endAfterRound is { IsCancellationRequested: false } afterRound)
        {
            _dashboard?.RepeatProgress("收尾中");
            ShowFeedback("已请求本轮完成后停止，不再启动下一轮。");
            afterRound.Cancel();
            return;
        }
        _running?.Cancel();
        if (_running is not null) ShowFeedback("正在停止流程…");
    }

    private void UpdateButtons()
    {
        bool idle = CanEdit;
        RunImagePanel.AdjustCaliper.IsEnabled=idle;
        bool flow = _currentFlow is not null;
        CameraConfigurationButton.IsEnabled = ProductRecipeButton.IsEnabled = idle;
        ReceiveEventsButton.IsEnabled = idle && !_viewModel.ReceiveEventsArmed;
        ReceiveEventsToggleButton.IsEnabled = idle || _viewModel.ReceiveEventsArmed;
        ReceiveEventsToggleButton.Content = _viewModel.ReceiveEventsArmed ? "停止接收事件" : "启动接收事件";
        ReceiveEventsToggleButton.ToolTip = _viewModel.ReceiveEventStatus;
        FlowActions.IsEnabled = idle;
        FlowRoleSelector.IsEnabled = idle && flow;
        FlowSelector.IsEnabled = idle || _running is not null || _viewModel.ReceiveEventsArmed;
        GlobalVariablesButton.IsEnabled = idle;
        CameraPalette.IsEnabled = ToolPalette.IsEnabled = InspectorFields.IsEnabled = idle && flow;
        UpdateOutputButton();
        GraphSurface.AllowDrop = idle;
        GroupRunButton.Visibility = _currentFlow?.FindEntry()?.Kind == FlowNodeKind.PartBegin
            ? Visibility.Visible : Visibility.Collapsed;
        GroupRunButton.IsEnabled = idle && flow;
        ArrangeButton.IsEnabled = idle && flow;
        ValidateButton.IsEnabled = idle && flow;
        UpdateImageActions();
        var active = GraphDraft.Flows.Where(GraphDraft.IsActiveFlow).ToArray();
        RunButton.IsEnabled = idle && !_viewModel.ReceiveEventsArmed && active.Length > 0;
        RunButton.ToolTip = _viewModel.ReceiveEventsArmed ? "请先停止单独启动的接收事件。"
            : active.Length == 0 ? "请先在「流程类型」中设置至少一个主动流程。"
            : $"启动 {active.Length} 个主动流程，已绑定接收事件的流程等待报文。\n"
                + string.Join("、", active.Select(item => item.Name));
        DebugFlowButton.IsEnabled = idle && _currentFlow is { Nodes.Count: > 0 };
        ViewWorkflowResultButton.IsEnabled = (idle || _running is not null || _viewModel.ReceiveEventsArmed) && _currentFlow is { } reviewFlow
            && _runReviews.ContainsKey(reviewFlow.Id);
        SaveButton.IsEnabled = idle;
        StopButton.IsEnabled = _running is not null;
        RenameFlowButton.IsEnabled = flow;
        RemoveFlowButton.IsEnabled = flow && GraphDraft.Flows.Count > 1;
        DeleteLinkButton.IsEnabled = idle && _selectedLink is not null;
        _dashboard?.UpdateButtons(RunButton.IsEnabled, StopButton.IsEnabled, CanEdit, _viewModel.ReceiveEventsArmed);
        UpdateEditingActions();
    }

    private void UpdateImageActions()
    {
        bool idle = CanEdit;
        var camera = idle && _currentFlow is { Nodes.Count: > 0 } current
            ? _viewModel.FindWorkflowInputCamera(GraphDraft, current.Id) : null;
        bool ready = camera != null || idle && _currentFlow is { Nodes.Count: > 0 } flow && ImageInputChoices(flow).Length > 0;
        ImportFlowImagesButton.IsEnabled = RunImagePanel.PickRunButton.IsEnabled = ready;
        string reason = idle ? "请先连接图像采集或相机检测节点，并选择工位。" : "请先停止正在运行的检测或事件监听。";
        string target = camera == null ? "先选择工位，" : $"「{camera.Name}」";
        ImportFlowImagesButton.ToolTip = ready ? $"{target}导入一张或多张待检图。" : reason;
        RunImagePanel.PickRunButton.ToolTip = ready ? $"{target}仅使用所选单张图试跑本流程，不改变待检列表。" : reason;
    }

    private void ShowFeedback(string message)
    {
        RunStatus.Text = message;
        RunStatus.ToolTip = message;
        _dashboard?.Status(message);
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (HomeHost.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.F1 && Keyboard.Modifiers == ModifierKeys.None)
            {
                e.Handled = true;
                if (!e.IsRepeat) OpenWorkflowHelp_Click(sender, e);
            }
            return;
        }
        if (Keyboard.Modifiers == ModifierKeys.None && (e.Key == Key.F11 || e.Key == Key.Escape && _largeImage))
        {
            if (e.Key == Key.Escape && (RunImagePanel.LayerPopup.IsOpen || RunImagePanel.NodeSelector.IsDropDownOpen ||
                RunImagePanel.ModeSelector.IsDropDownOpen || Keyboard.FocusedElement is ComboBox { IsDropDownOpen: true })) return;
            if (!e.IsRepeat) SetLargeImage(!_largeImage);
            e.Handled = true;
            return;
        }
        if (!_largeImage && EditShortcut(e)) { e.Handled = true; return; }
        if (e.Key == Key.F1 && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            OpenWorkflowHelp_Click(sender, e);
        }
        else if (e.Key == Key.Escape && _pendingOutput is not null)
        {
            _pendingOutput = null;
            UpdateCards();
            ResetCanvasHint();
            e.Handled = true;
        }
        else if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control)
        {
            SaveDraft();
            e.Handled = true;
        }
        else if (e.Key == Key.Delete && Keyboard.Modifiers == ModifierKeys.None && CanEdit
            && (GraphSurface.IsKeyboardFocusWithin || LinkList.IsKeyboardFocusWithin))
        {
            if (_selectedLink is not null) DeleteLink(); else DeleteNode();
            e.Handled = true;
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel) return;
        if (_dashboard?.Exporting == true)
        {
            ShowFeedback("正在导出批次数据，完成后可退出。");
            e.Cancel = true;
            return;
        }
        if (_running is not null)
        {
            RequestStop();
            e.Cancel = true;
            return;
        }
        if (PreventExitDuringInspection())
        {
            e.Cancel = true;
            return;
        }
        e.Cancel = !ConfirmDraftSave("保存对项目流程的修改？") || PreventExitDuringInspection();
    }

    private bool PreventExitDuringInspection()
    {
        if (!_isPrimaryWindow || _viewModel.CanChangeProductRecipe) return false;
        ShowFeedback("检测仍在进行，请等待结束后再退出。");
        return true;
    }

    private bool ConfirmDraftSave(string message)
    {
        if (!_dirty) return true;
        var answer = MessageBox.Show(this, message, "项目流程", MessageBoxButton.YesNoCancel,
            MessageBoxImage.Question, MessageBoxResult.Yes);
        return answer == MessageBoxResult.No || (answer == MessageBoxResult.Yes && SaveDraft());
    }

    protected override void OnClosed(EventArgs e)
    {
        _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
        _viewModel.Communication.StateChanged -= CommunicationPeersChanged;
        _viewModel.ProjectImageUpdated -= ReceiveProjectImage;
        RunImagePanel.PickRunRequested -= PickRunImage_Click;
        _dashboard?.Dispose();
        ClearMeasurements();
        RunImagePanel.Dispose();
        if (_isPrimaryWindow)
        {
            _viewModel.ReceiveTriggeredRunStarted -= StartReceiveReview;
            _viewModel.ReceiveTriggeredRunFinished -= FinishReceiveReview;
            _viewModel.ReceiveTriggeredRunEvent -= ReceiveRunEvent;
        }
        base.OnClosed(e);
    }

    private sealed record PaletteItem(FlowNodeKind Kind, string Title, string Detail, string Category, string Glyph,
        string? CameraId = null, string? ToolId = null);
    private sealed record ComparisonChoice(FlowComparison Value, string Title);
    private sealed record TcpMatchChoice(FlowTcpMatch Value, string Title);
    private sealed record TcpEndingChoice(FlowTcpSendEnding Value, string Title);
    private sealed record ToolChoice(string Id, string Title);
    private sealed record FlowChoice(ProjectFlow Flow, string Title);
    private sealed record LinkChoice(FlowLink Link, string Title);
    private sealed record RunReview(string Status, IReadOnlyList<FlowRunArtifact> Artifacts);
    private sealed record NodeCard(Border Box, TextBlock Title, TextBlock Detail, TextBlock Status, TextBlock Entry,
        Dictionary<FlowPort, Button> Outputs);
}
