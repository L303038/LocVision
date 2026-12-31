using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Views;

public partial class ModbusPanel
{
    private sealed class Watch(ModbusPeer peer, ModbusMap map, ModbusIo client)
    {
        internal readonly ModbusPeer Peer = peer;
        internal readonly ModbusMap Map = map;
        internal readonly ModbusIo Client = client;
        internal readonly ComboBoxItem Item = new();
        internal Dictionary<IoPoint, ushort>? Values;
        internal string ReadTime = "", Error = "";
        internal bool Online => Values != null && Peer.Channel.Online && Error.Length == 0;
        internal void Label() => Item.Content = $"{Peer.Display}   ·   ID {Map.Unit}   ·   " +
            (Online ? "在线" : Error.Length == 0 ? "读取中" : "已停止");
    }

    private PlcConnections? _connections;
    private readonly List<Watch> _watches = [];
    private Watch? ActiveWatch => WatchBox.SelectedItem is ComboBoxItem { Tag: Watch watch } ? watch : null;
    private string ActiveEndpoint => ActiveWatch?.Peer.Display ?? $"{_map.Host}:{_map.Port}";
    private int ActiveUnit => ActiveWatch?.Map.Unit ?? _map.Unit;
    private bool Shared => SourceBox.SelectedIndex == 1;
    private bool _disposed;

    internal void BindConnections(PlcConnections connections)
    {
        if (_connections == connections) return;
        if (_connections != null)
        {
            _connections.Changed -= QueueRefresh;
            if (_watches.Count > 0) Disconnect();
        }
        _connections = connections;
        _connections.Changed += QueueRefresh;
        RefreshPeers();
    }

    private void QueueRefresh()
    {
        if (!Dispatcher.HasShutdownStarted) Dispatcher.InvokeAsync(() => { if (!_disposed) RefreshPeers(); });
    }

    private void Source_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_loaded) return;
        Arm.IsChecked = false;
        RefreshPeers();
        Feedback.Text = Shared ? "只列出通信中已连接的 Modbus TCP 设备。停止监视不会断开公共连接。"
            : "独立直连使用下方主机和端口。若已在通信中连接，请选择「复用通信」。";
    }

    private void RefreshPeers()
    {
        if (!_loaded) return;
        ManagePlcs.IsEnabled = _connections != null;
        HostField.Visibility = PortField.Visibility = AutoReconnect.Visibility = Shared ? Visibility.Collapsed : Visibility.Visible;
        SharedField.Visibility = Shared ? Visibility.Visible : Visibility.Collapsed;
        UnitLabel.Text = Shared ? "公共连接单元 ID" : "单元 ID";
        UnitBox.ToolTip = Shared ? "只用于公共连接。多台 PLC 列表中的设备使用各自保存的 ID。" : null;
        ConnectLabel.Text = Shared ? "开始监视" : "连接 PLC";
        DisconnectLabel.Text = Shared ? "停止监视" : "断开";
        AutomationProperties.SetName(ConnectButton, ConnectLabel.Text);
        AutomationProperties.SetName(DisconnectButton, DisconnectLabel.Text);
        var peers = _connections?.Online ?? [];
        SourceHint.Text = Shared
            ? "按设备分别轮询同一份点表。列表中的 ID 优先，公共连接用右侧 ID。"
            : peers.Length > 0 ? $"通信中已有 {peers.Length} 个 Modbus TCP 连接，切换至「复用通信」可直接使用。"
            : "PLC 已在通信窗口建立 Modbus TCP 连接时，可切换到「复用通信」。";
        if (!Shared) return;
        if (_watches.Count != 0)
        {
            foreach (var watch in _watches.Where(w => w.Error == "" && !peers.Any(p => p.Id == w.Peer.Id)))
                Failed(watch, "原连接已断开。请停止监视后重新选择在线连接。");
            return;
        }
        var selected = PeerChecks.Children.OfType<CheckBox>().Where(b => b.IsChecked == true)
            .Select(b => ((ModbusPeer)b.Tag).Id).ToHashSet();
        PeerChecks.Children.Clear();
        foreach (var peer in peers)
        {
            var item = new CheckBox
            {
                Content = peer.Display + (peer.SuggestedUnit.HasValue ? $"  ID {peer.SuggestedUnit}" : ""),
                Tag = peer, IsChecked = selected.Contains(peer.Id), Margin = new Thickness(0,5,16,5),
                Foreground = Ink("TextBrush"), ToolTip = peer.Display
            };
            AutomationProperties.SetAutomationId(item, "Monitor_" + peer.Id.ToString("N"));
            PeerChecks.Children.Add(item);
        }
        if (peers.Length == 0)
            PeerChecks.Children.Add(new TextBlock
            {
                Text = _connections?.HasOtherProtocol == true
                    ? "当前为文本或 HEX 通道。请用「多台 PLC 连接」添加 Modbus TCP。"
                    : "暂无在线 PLC。请先连接 Modbus TCP 设备。",
                TextWrapping = TextWrapping.Wrap, Foreground = Ink("WarningBrush"), VerticalAlignment = VerticalAlignment.Center
            });
    }

    private void ManagePlcs_Click(object sender, RoutedEventArgs e)
    {
        if (_connections == null) return;
        Arm.IsChecked = false;
        new PlcConnectionsWindow(_connections) { Owner = Window.GetWindow(this) }.ShowDialog();
        if (_connections.Online.Length > 0 && SourceBox.IsEnabled) SourceBox.SelectedIndex = 1;
        RefreshPeers();
    }

    private void StartWatches()
    {
        var peers = PeerChecks.Children.OfType<CheckBox>().Where(c => c.IsChecked == true)
            .Select(c => (ModbusPeer)c.Tag).ToArray();
        if (peers.Length == 0) { Feedback.Text = "请先勾选一个或多个在线 Modbus TCP 连接。"; return; }
        var live = _connections?.Online ?? [];
        if (peers.Any(p => !p.Channel.Online || !live.Any(item => item.Id == p.Id)))
        {
            RefreshPeers();
            Feedback.Text = "连接已变更，请重新选择。";
            return;
        }
        try
        {
            foreach (var peer in peers)
            {
                var map = new ModbusMap { Points = _map.Points, Interval = _map.Interval,
                    Unit = peer.SuggestedUnit ?? _map.Unit, Reconnect = false };
                var watch = new Watch(peer, map, new ModbusIo(map, peer));
                watch.Item.Tag = watch;
                watch.Label();
                _watches.Add(watch);
                WatchBox.Items.Add(watch.Item);
            }
        }
        catch (Exception ex) { ClearWatches(); Feedback.Text = ex.Message; return; }
        _stop = new CancellationTokenSource();
        WatchBar.Visibility = Visibility.Visible;
        WatchBox.SelectedIndex = 0;
        foreach (var watch in _watches) _ = MonitorAsync(watch, _stop.Token);
    }

    private async Task MonitorAsync(Watch watch, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested && watch.Error.Length == 0)
            {
                var next = await watch.Client.ReadAsync(token);
                if (token.IsCancellationRequested || watch.Error.Length > 0) return;
                if (_writing && watch == ActiveWatch) { await Task.Delay(watch.Map.Interval, token); continue; }
                bool first = watch.Values == null;
                watch.Values = next;
                watch.ReadTime = DateTime.Now.ToString("HH:mm:ss.fff") + "  读取";
                if (first) { watch.Label(); ShowWatch(watch == ActiveWatch); }
                else if (watch == ActiveWatch) DisplayValues(watch);
                await Task.Delay(watch.Map.Interval, token);
            }
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested && watch.Error.Length == 0) Failed(watch, ConnectionFailure(ex));
        }
    }

    private void Failed(Watch watch, string reason)
    {
        watch.Values = null;
        watch.Error = reason;
        watch.Label();
        foreach (var box in PeerChecks.Children.OfType<CheckBox>().Where(b => b.Tag is ModbusPeer p && p.Id == watch.Peer.Id))
        {
            box.Content = $"{watch.Peer.Display} · 已停止";
            box.Foreground = Ink("WarningBrush");
            box.ToolTip = reason;
        }
        watch.Client.Dispose();
        ShowWatch(watch == ActiveWatch);
    }

    private void Watch_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (ActiveWatch == null || _stop == null) return;
        Arm.IsChecked = false;
        ShowWatch(true);
    }

    private void ShowWatch(bool feedback)
    {
        if (ActiveWatch is not { } watch) return;
        _client = watch.Client;
        int online = _watches.Count(w => w.Online);
        string status = !watch.Online && watch.Error != "" ? "当前已停止" : "监视";
        SetState($"{status} {online}/{_watches.Count}", watch.Online);
        if (watch.Online) DisplayValues(watch);
        if (feedback) Feedback.Text = watch.Error != "" ? watch.Error : watch.Online
            ? $"正在查看 {watch.Peer.Display}。手动输出只发送给此设备。"
            : "正在读取 " + watch.Peer.Display + "…";
    }

    private void DisplayValues(Watch watch)
    {
        if (watch.Values == null) return;
        _values.Clear();
        foreach (var kv in watch.Values) _values[kv.Key] = kv.Value;
        ReadTime.Text = watch.ReadTime;
        UpdateIndicators();
    }

    private void ClearWatches()
    {
        foreach (var watch in _watches) watch.Client.Dispose();
        _watches.Clear();
        WatchBox.Items.Clear();
        WatchBar.Visibility = Visibility.Collapsed;
    }

    public void Dispose()
    {
        _disposed = true;
        if (_connections != null) _connections.Changed -= QueueRefresh;
        var stop = _stop;
        _stop = null;
        stop?.Cancel();
        _client?.Dispose();
        if (_watches.Count > 0) stop?.Dispose();
        ClearWatches();
    }
}
