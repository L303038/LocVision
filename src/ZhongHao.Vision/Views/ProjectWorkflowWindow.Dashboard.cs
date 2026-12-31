using System.Windows;
using System.Windows.Controls;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Views;

public partial class ProjectWorkflowWindow
{
    private DashboardView? _dashboard;
    private Window? _dashboardWindow;
    internal DashboardView? Dashboard => _dashboard;

    private void Dashboard_Click(object sender, RoutedEventArgs e) => OpenDashboard();

    internal void OpenDashboard()
    {
        if (_dashboard == null)
        {
            _dashboard = new DashboardView();
            _dashboard.ReadPreview = (node, frame) => RunImagePanel.StationPreview(node, frame);
            _dashboard.ReadFullFrame = (node, frame) => RunImagePanel.StationPreview(node, frame, full: true);
            _dashboard.Navigate += DashboardAction;
            _dashboard.LiveBatchReset += ResetBatchTrend;
            HomeHost.Content = _dashboard;
        }
        if (_largeImage) SetLargeImage(false);
        WorkflowBody.Visibility = Visibility.Collapsed;
        HomeHost.Visibility = Visibility.Visible;
        SyncDashboard();
        UpdateButtons();
    }

    private void SyncDashboard()
    {
        if (_dashboard == null) return;
        _dashboard.LoadRecipe(_viewModel, GraphDraft);
        if (HomeHost.Visibility == Visibility.Visible)
            Title = $"{App.ProductName} · 检测总览 · {_viewModel.ActiveProductRecipeName}";
    }

    private void DashboardAction(string action)
    {
        var args = new RoutedEventArgs();
        switch (action)
        {
            case "WorkflowAction":
                if (_dashboard != null) _dashboard.Io.Arm.IsChecked = false;
                HomeHost.Visibility = Visibility.Collapsed;
                WorkflowBody.Visibility = Visibility.Visible;
                Title = WindowTitle;
                AdaptWorkspace();
                RefreshNodeOutput();
                UpdateCards();
                FollowLatest();
                UpdateButtons();
                break;
            case "CameraAction": OpenCameraConfiguration_Click(this, args); break;
            case "PaletteAction": OpenThemeSettings_Click(this, args); break;
            case "RecipeAction": OpenProductRecipes_Click(this, args); break;
            case "TcpAction": OpenCommunication_Click(this, args); break;
            case "RunAction": _ = RunAllActiveFlowsAsync(); break;
            case "GroupAction":
                if (CanEdit && _dashboard?.GroupAction.IsEnabled == true && OfflineRepeat.Available(GraphDraft)
                    && WorkflowImageGroup.DashboardFlow(GraphDraft) is { } single)
                    _ = ChooseGroupAsync(single, fromDashboard: true);
                break;
            case "RepeatAction":
                if (CanEdit && OfflineRepeat.Available(GraphDraft) && _dashboard?.ChooseRepeat(GraphDraft) is { } repeat)
                    _ = RunAllActiveFlowsAsync(repeat);
                break;
            case "StopAction":
                if (_viewModel.ReceiveEventsArmed) ToggleReceiveEvents_Click(this, args);
                else RequestStop();
                break;
            case "TrendAction":
                if (_dashboardWindow == null)
                {
                    _dashboardWindow = new Window { Title = "流程数值趋势", Owner = this,
                        Width = 764, Height = 478, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                        Content = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                            Content = CreateDashboardSeriesPanel(), Margin = new Thickness(18) } };
                    _dashboardWindow.SetResourceReference(BackgroundProperty, "WindowBrush");
                    _dashboardWindow.SetResourceReference(ForegroundProperty, "TextBrush");
                    _dashboardWindow.Closed += (_, _) =>
                    {
                        _dashboardWindow = null;
                        _dashboardSeriesChoice = null;
                        _seriesFilter = null;
                        _dashboardSeriesCanvas = null;
                        _dashboardSeriesInfo = null;
                        _seriesCursorText = null;
                        _seriesCursor = null;
                        _seriesTitle = null;
                        _seriesShortcuts = null;
                        _seriesBack = _seriesNext = null;
                    };
                    _dashboardWindow.Show();
                }
                _dashboardWindow.Activate();
                break;
        }
    }

    private void ResetBatchTrend()
    {
        // Changing the production batch while idle invalidates the workflow review.
        // During a PLC-triggered switch, the first event of the new run is already in flight.
        if (CanEdit && _dashboard != null)
        {
            _runReviews.Clear();
            _manualRunArtifacts.Clear();
            ResetRunIndicators();
            ViewWorkflowResultButton.IsEnabled = false;
            RunStatus.Text = $"当前批次 {_dashboard.LiveBatch} · 等待运行";
        }
        _dashboardSeries.Clear();
        _choicesDirty = true;
        if (_dashboardSeriesChoice != null)
        {
            _dashboardSeriesChoice.IsDropDownOpen = false;
            RefreshDashboardSeries();
        }
    }

    private void ResetTrend()
    {
        _dashboardSeries.Clear();
        _dashboardWindow?.Close();
    }

    // Only the runtime copy of an unbound batch is changed. PLC and variable bindings win.
    private ProjectWorkflow DashboardGraph()
    {
        if (HomeHost.Visibility != Visibility.Visible) _dashboard?.RefreshSources(_viewModel, GraphDraft);
        if (_dashboard?.ManualBatch is not { Length: > 0 } batch) return GraphDraft;
        var graph = GraphDraft.Clone();
        foreach (var n in graph.Flows.SelectMany(f => f.Nodes).Where(n => n.Kind == FlowNodeKind.PartBegin))
            if (!n.Inputs.Any(i => i.Name.Equals("batch", StringComparison.OrdinalIgnoreCase)))
                n.ToolSettings["batch"] = batch;
        return graph;
    }

    private static TextBlock DashText(string value, int size) =>
        new() { Text = value, FontSize = size, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4) };

    internal static void WriteDashboardXlsx(string path, List<string[]> rows) => DashboardWorkbook.TextSheet(path, rows);
}
