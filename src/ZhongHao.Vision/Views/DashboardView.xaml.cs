using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;
using ZhongHao.Vision.ViewModels;

namespace ZhongHao.Vision.Views;

public partial class DashboardView : UserControl, IDisposable
{
    private readonly DispatcherTimer _timer;
    private MainViewModel? _vm;
    private MonitorCamera[] _cameras = [];
    private Dictionary<string, MonitorCamera> _stationCameras = new(StringComparer.OrdinalIgnoreCase);
    private long _revision;
    private event Action? DetailRefresh;
    private Dictionary<(string Flow, string Node), FlowNode> _nodes = new();
    private OperatorOptions _options = new();
    private string _recipeId = "", _optionsFile = "", _batch = "", _automatic = "", _live = "", _error = "";
    private bool _useDefaults;
    private bool _external, _history, _refresh, _refreshStats, _exporting, _canRun, _running, _idle, _armed, _disposed;
    private DashboardSession? _session;
    private ProductionStore? Db => _session?.Storage;
    internal string ManualBatch => _external ? "" : _options.ManualBatch;
    internal string CurrentBatch => _batch;
    internal string LiveBatch => _live;
    internal DashboardTotals Totals { get; private set; } = new();
    internal event Action<string>? Navigate;
    internal event Action? LiveBatchReset;

    public DashboardView()
    {
        InitializeComponent();
        StationCount.ItemsSource = Enumerable.Range(1, 32);
        TilesScroll.SizeChanged += (_, _) => FitTiles();
        App.Theme.PaletteChanged += PaletteChanged;
        UpdateStatusBrush();
        Io.ConnectionChanged += UpdateConnections;
        Io.Init();
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(125) };
        _timer.Tick += (_, _) =>
        {
            if (!IsVisible || _disposed) return;
            var now = DateTime.Now.ToString("yyyy-MM-dd  HH:mm:ss");
            if (ClockText.Text != now)
            {
                ClockText.Text = now;
                UpdateConnections();
            }
            if (_refresh && Overview.Visibility == Visibility.Visible) Flush();
        };
        _timer.Start();
    }

    private void UpdateStatusBrush()
    {
        var c = ((SolidColorBrush)Ink("CardBrush")).Color;
        Resources["GoodInk"] = Tone(.2126 * c.R + .7152 * c.G + .0722 * c.B < 135 ? "#27DBA4" : "#00835D");
    }

    private void PaletteChanged()
    {
        if (_disposed) return;
        UpdateStatusBrush();
        _headings = [];
        ModeDot.Fill = Ink(ModeText.Text == "离线图片" ? "WarningBrush" : "AccentBrush");
        ModeText.Foreground = Ink("TextBrush");
        Io.PaletteChanged();
        UpdateConnections();
        Dirty();
        Flush();
    }

    private Brush Ink(string name) => (Brush)FindResource(name);
    private static Visibility Visible(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
    internal void Status(string message)
    {
        Notice.Text = _error.Length == 0 ? message.ReplaceLineEndings("  ") : _error;
        bool problem = _error.Length != 0 || message.StartsWith("检查未通过", StringComparison.Ordinal)
            || message.StartsWith("流程运行失败", StringComparison.Ordinal) || message.StartsWith("整组未启动", StringComparison.Ordinal);
        if (problem)
        {
            Notice.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
            Notice.FontWeight = FontWeights.SemiBold;
        }
        else
        {
            Notice.ClearValue(TextBlock.ForegroundProperty);
            Notice.ClearValue(TextBlock.FontWeightProperty);
        }
    }

    internal void RefreshSources(MainViewModel vm, ProjectWorkflow graph, bool applyDefaults = true)
    {
        _allowRepeat = OfflineRepeat.Available(graph);
        _groupStations = [];
        _allowGroup = _allowRepeat && WorkflowImageGroup.DashboardFlow(graph, out _groupStations) != null;
        _flowNames = graph.Flows.GroupBy(f => f.Id).ToDictionary(g => g.Key, g => g.First().Name);
        _cameras = OperatorOptions.Cameras(graph, vm.Cameras);
        _nodes = graph.Flows.SelectMany(f => f.Nodes.Select(n => (Key: (f.Id, n.Id), Value: n)))
            .GroupBy(x => x.Key).ToDictionary(g => g.Key, g => g.First().Value);
        _stationCameras = _nodes.Values.Where(n => n.Kind == FlowNodeKind.PartRecord &&
                !n.Inputs.Any(i => i.Name.Equals("station", StringComparison.OrdinalIgnoreCase)
                    || i.Name.Equals("cameraId", StringComparison.OrdinalIgnoreCase)))
            .GroupBy(n => n.ToolSettings.GetValueOrDefault("station", "S1").Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => (g.Key, Cameras: _cameras.Where(c => g.Any(n => n.CameraId == c.Id)).ToArray()))
            .Where(g => g.Cameras.Length == 1)
            .ToDictionary(g => g.Key, g => g.Cameras[0], StringComparer.OrdinalIgnoreCase);
        var starts = _nodes.Values.Where(n => n.Kind == FlowNodeKind.PartBegin).ToArray();
        _external = (starts.Length == 0 && _nodes.Values.Any(n => n.Kind == FlowNodeKind.PartMessage)) ||
            starts.Any(n => n.Inputs.Any(i => i.Name.Equals("batch", StringComparison.OrdinalIgnoreCase)));
        _automatic = starts.Select(n => n.ToolSettings.GetValueOrDefault("batch", "离线")).FirstOrDefault(PartTracking.Identifier)
            ?? (_external ? "" : $"SP-{DateTime.Now:yyyyMMdd}-01");
        if (applyDefaults) ApplyDefaultLayout();
    }

    private void ApplyDefaultLayout()
    {
        if (_useDefaults)
        {
            _options.Stations = OperatorOptions.Defaults(_cameras);
            if (_options.Stations.Count == 0) _options.Stations.Add(new("工位 01", ""));
        }
    }

    internal void LoadRecipe(MainViewModel vm, ProjectWorkflow graph)
    {
        _vm = vm;
        Io.BindConnections(vm.Communication.PlcConnections);
        string id = vm.ActiveProductRecipe.Id;
        bool change = _recipeId != id || _session == null;
        RefreshSources(vm, graph, applyDefaults: false);
        string title = vm.ActiveProductRecipeName;
        var live = vm.Cameras.Count(c => c.SourceMode == "实时相机");
        ModeText.Text = live == 0 ? "离线图片" : live == vm.Cameras.Count ? "实时相机" : "混合图源";
        ModeDot.Fill = Ink(live == 0 ? "WarningBrush" : "AccentBrush");
        ModeText.Foreground = Ink("TextBrush");
        ModeBox.ToolTip = title;
        if (change)
        {
            _session?.Dispose();
            _session = null;
            _history = false;
            _recipeId = id;
            _error = "";
            _live = _batch = "";
            _options = new();
            // Restore batch totals without populating idle tiles with archived results.
            ResetFrames();
            _plain.Clear();
            ResetOutputs(close: true);
            string directory = OperatorOptions.DirectoryFor(id);
            _optionsFile = Path.Combine(directory, "stations.json");
            try
            {
                _session = new DashboardSession(directory);
                _options = OperatorOptions.ReadLayout(_optionsFile);
            }
            catch (Exception ex) { _options = new(); StorageError(ex); }
            _live = ManualBatch.Length > 0 ? ManualBatch :
                _external && _session?.LastBatch is { Length: > 0 } last ? last : _automatic;
            _batch = _live;
        }
        if (change) _useDefaults = _options.Stations.Count == 0;
        ApplyDefaultLayout();
        if (SettingsPanel.Visibility == Visibility.Visible) BeginSettings();
        ShowPage(Overview);
        UpdateConnections();
        Status(_trialReview ? TrialNotice : _history ? "正在查看历史批次" : $"当前配方  {title}");
        RefreshAll();
    }

    private void StorageError(Exception ex)
    {
        _error = $"统计记录异常，请先检查数据目录和占用情况。{ex.Message}";
        Status("");
        AppLog.Error("上位机统计", ex);
        RenderButtons();
    }

    internal void UpdateButtons(bool canRun, bool running, bool idle, bool armed)
    {
        (_canRun, _running, _idle, _armed) = (canRun, running, idle, armed);
        RenderButtons();
    }

    private void RenderButtons()
    {
        bool busy = _running || _armed;
        RunAction.Visibility = Visible(!busy);
        StopAction.Visibility = Visible(busy);
        RunAction.IsEnabled = _canRun && !_history && _error.Length == 0;
        RepeatAction.Visibility = Visible(!busy && _allowRepeat && !_history);
        RepeatAction.IsEnabled = RunAction.IsEnabled && _idle && !_exporting && StorageReady;
        GroupAction.Visibility = Visible(!busy && !_history && _allowGroup && !_external);
        GroupAction.IsEnabled = _allowGroup && !_external && RepeatAction.IsEnabled;
        RecipeAction.IsEnabled = CameraAction.IsEnabled = _idle && !_exporting;
        SettingsNav.IsEnabled = _idle;
        ClearAction.ToolTip = _history ? "历史记录只读。返回实时批次后才可清除当前统计。" : "清除当前生产批次的统计，保留批号和图像";
        ClearAction.IsEnabled = !_history && _idle && !_exporting && Db != null && _batch != "" && _error.Length == 0;
        ExportAction.IsEnabled = !_exporting && Db != null && _batch != "";
        BatchAction.IsEnabled = !_exporting && !InIndependentTrial && Db != null;
        FollowAction.IsEnabled = !InIndependentTrial;
        SaveSettings.IsEnabled = _idle;
        FollowAction.Visibility = Visible(_history);
        OutputAction.IsEnabled = TrendAction.IsEnabled = !_history;
        TrendAction.ToolTip = _history ? "请返回实时批次查看本次运行的趋势。" : "查看本次运行的数值变化";
        DetailAction.IsEnabled = Db != null && _batch != "";
    }

    private void UpdateConnections()
    {
        if (_disposed) return;
        var shared = _vm?.Communication;
        var clients = _vm?.WorkflowClients ?? [];
        var all = shared == null || shared.ActiveSettings?.Framing == TcpFraming.ModbusTcp
            ? clients : clients.Append(shared).ToArray();
        int online = 0, retry = 0, connecting = 0, failed = 0, listening = 0;
        var details = new List<string>();
        foreach (var tcp in all)
        {
            var peers = tcp.Peers;
            online += peers.Count;
            if (peers.Count == 0)
                switch (tcp.ConnectionState)
                {
                    case TcpConnectionState.Reconnecting:
                    case TcpConnectionState.WaitingToReconnect: retry++; break;
                    case TcpConnectionState.Connecting: connecting++; break;
                    case TcpConnectionState.Listening: listening++; break;
                    case TcpConnectionState.Failed: failed++; break;
                }
            if (tcp != shared || tcp.IsRunning || tcp.ConnectionState == TcpConnectionState.Failed)
            {
                string label = tcp == shared ? "公共通信" : "流程独立连接";
                string target = peers.Count != 0 ? string.Join("、", peers.Select(p => p.Endpoint))
                    : tcp.ActiveSettings is { } cfg ? $"{cfg.Host}:{cfg.Port}" : "";
                details.Add($"{label}  {target}   {tcp.Status}   掉线 {tcp.DisconnectCount} 次   重试 {tcp.RetryCount} 次");
            }
        }
        var statuses = new List<string>();
        if (online > 0) statuses.Add($"已连接 {online}");
        if (retry > 0) statuses.Add($"重连中 {retry}");
        if (connecting > 0) statuses.Add($"连接中 {connecting}");
        if (failed > 0) statuses.Add($"失败 {failed}");
        if (listening > 0) statuses.Add("监听中");
        TcpDot.Fill = Ink(failed > 0 ? "DangerBrush" : retry + connecting > 0 ? "WarningBrush" :
            online > 0 ? "GoodInk" : listening > 0 ? "WarningBrush" : "MutedBrush");
        TcpText.Text = "流程 TCP   " + (statuses.Count > 0 ? string.Join(" · ", statuses) : "未连接");
        TcpAction.ToolTip = string.Join("\n", details.Append("点击打开公共 TCP 通信设置"));
        var devices = shared?.PlcConnections.Online ?? [];
        bool ready = devices.Length > 0 && !Io.IsSimulation && !Io.Running;
        PlcDot.Fill = Ink(Io.IsSimulation ? "WarningBrush" : Io.IsOnline ? "GoodInk" :
            Io.Running || ready ? "WarningBrush" : "MutedBrush");
        PlcText.Text = "PLC   " + (ready ? $"已连接 {devices.Length} · 未监视" : Io.ConnectionLabel);
        IoStatusAction.ToolTip = string.Join("\n", devices.Select(p => p.Display).Append("打开 Modbus TCP 点位控制"));
    }

    private void Action_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b) return;
        switch (b.Name)
        {
            case nameof(OverviewNav): ShowPage(Overview); Flush(); break;
            case nameof(IoStatusAction):
            case nameof(IoNav): ShowPage(Io); break;
            case nameof(SettingsNav):
                if (SettingsPanel.Visibility != Visibility.Visible) BeginSettings();
                ShowPage(SettingsPanel);
                break;
            case nameof(UnitAction): _byHits = !_byHits; RenderTable(); break;
            case nameof(DetailAction): Details(); break;
            case nameof(OutputAction): ShowOutputs(); break;
            case nameof(BatchAction): ChangeBatch(); break;
            case nameof(FollowAction): SelectBatch(_live, false); break;
            case nameof(ClearAction): ClearStats(); break;
            case nameof(ExportAction): _ = ExportAsync(); break;
            default: Navigate?.Invoke(b.Name); break;
        }
    }

    private void ShowPage(FrameworkElement target)
    {
        foreach (var (page, button) in new (FrameworkElement, Button)[] { (Overview, OverviewNav), (Io, IoNav), (SettingsPanel, SettingsNav) })
        {
            page.Visibility = Visible(page == target);
            button.Tag = page == target ? "active" : null;
        }
        if (target != Io) Io.Arm.IsChecked = false;
        RenderButtons();
    }

    private void Dirty(bool stats = true)
    {
        _refreshStats |= stats;
        _refresh = true;
    }

    private void RefreshAll()
    {
        ResizeLayout();
        Dirty();
        Flush();
    }

    private void Flush()
    {
        _refresh = false;
        if (_refreshStats)
        {
            _refreshStats = false;
            try { Totals = Db?.Summary(_batch) ?? new(); }
            catch (Exception ex) { StorageError(ex); }
            RenderSummary();
            RenderTable();
            DetailRefresh?.Invoke();
        }
        RenderTiles();
    }

    private void Monitor_SizeChanged(object sender, SizeChangedEventArgs e) => ResizeLayout();

    private void ResizeLayout()
    {
        if (ActualWidth < 10 || ActualHeight < 10) return;
        double scale = Math.Min(1, Math.Min(ActualWidth / 1230, ActualHeight / 704));
        if (PageRoot.LayoutTransform is not ScaleTransform t || Math.Abs(t.ScaleX - scale) > .001)
            PageRoot.LayoutTransform = new ScaleTransform(scale, scale);
        double width = ActualWidth / scale, height = ActualHeight / scale;
        bool small = height < 810;
        TopRow.Height = new(small ? 49 : 58);
        ActionRow.Height = new(small ? 50 : 61);
        SummaryColumn.Width = new(Math.Clamp(width * .184, 260, 336));
        StationTable.RowHeight = small ? 22 : height < 955 ? 24 : 27;
        bool compact = width < 1430;
        if (_compact != compact)
        {
            _compact = compact;
            _headings = [];
            Dirty();
        }
        StationTable.FontSize = compact ? 11.5 : small ? 12 : 13;
        int rows = Math.Clamp(_options.Stations.Count, 3, 10);
        double cap = Math.Min(height * .318, height - (small ? 475 : 530));
        GridRow.Height = new(Math.Min(cap, 80 + rows * (StationTable.RowHeight + 1)));
        FitTiles();
    }

    private void FitTiles()
    {
        int n = _options.Stations.Count;
        if (n == 0) return;
        int columns = n <= 3 ? n : n == 4 ? 2 : n <= 6 ? 3 : 4;
        bool narrow = TilesScroll.ActualWidth / columns < 344;
        if (narrow != _narrowTiles) { _narrowTiles = narrow; Dirty(false); }
        Tiles.Tag = columns;
        Tiles.Height = Math.Max((n + columns - 1) / columns * 144, Math.Floor(TilesScroll.ActualHeight) - 1);
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Stop();
        ResetOutputs(close: true);
        App.Theme.PaletteChanged -= PaletteChanged;
        Io.ConnectionChanged -= UpdateConnections;
        Io.Dispose();
        _session?.Dispose();
        _session = null;
    }
}
