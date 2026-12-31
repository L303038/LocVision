using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Views;

public partial class CommunicationWindow : Window
{
    private readonly TcpTriggerServer _service;
    private bool _ready;
    private bool _closed;
    private bool _sending;
    private bool _checkingLoopback;
    private int _refreshQueued;
    private TcpRole _role;
    private string _listenAddress = "0.0.0.0";
    private string _serverAddress = "127.0.0.1";

    internal CommunicationWindow(TcpTriggerServer service)
    {
        _service = service;
        InitializeComponent();
        var settings = service.ActiveSettings ?? TcpCommunicationSettings.Load();
        _role = settings.Role;
        RoleBox.SelectedIndex = _role == TcpRole.Client ? 1 : 0;
        AddressBox.Text = settings.Host;
        PortBox.Text = settings.Port.ToString(CultureInfo.InvariantCulture);
        FramingBox.SelectedIndex = (int)settings.Framing;
        CrLfBox.IsChecked = settings.UseCrLf;
        TriggerBox.IsChecked = settings.RespondToTriggers;
        AutoReconnectBox.IsChecked = settings.AutoReconnect;
        ReconnectDelayBox.Text = settings.ReconnectDelayMs.ToString(CultureInfo.InvariantCulture);
        ReconnectLimitBox.Text = settings.MaxReconnectAttempts.ToString(CultureInfo.InvariantCulture);
        _service.StateChanged += QueueRefresh;
        _service.TrafficChanged += QueueRefresh;
        _ready = true;
        Refresh();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _service.StateChanged -= QueueRefresh;
        _service.TrafficChanged -= QueueRefresh;
        base.OnClosed(e);
    }

    private TcpFraming Framing => (TcpFraming)FramingBox.SelectedIndex;
    private bool TextFraming => Framing is TcpFraming.Utf8Line or TcpFraming.Utf8Idle;
    private bool Modbus => Framing == TcpFraming.ModbusTcp;
    private void PlcList_Click(object sender, RoutedEventArgs e) =>
        new PlcConnectionsWindow(_service.PlcConnections) { Owner = this }.ShowDialog();

    private void Role_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready) return;
        var role = RoleBox.SelectedIndex == 1 ? TcpRole.Client : TcpRole.Server;
        if (_role != role)
        {
            if (_role == TcpRole.Server) _listenAddress = AddressBox.Text;
            else _serverAddress = AddressBox.Text;
            _role = role;
            AddressBox.Text = role == TcpRole.Server ? _listenAddress : _serverAddress;
        }
        RefreshControls();
    }

    private void Framing_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready) return;
        if (Modbus && _role == TcpRole.Client && PortBox.Text == "5020") PortBox.Text = "502";
        RefreshControls();
    }

    private void AutoReconnect_Changed(object sender, RoutedEventArgs e)
    {
        if (_ready) RefreshControls();
    }

    private void Payload_Changed(object sender, TextChangedEventArgs e)
    {
        if (_ready) SetSendEnabled();
    }

    private void Peer_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_ready) SetSendEnabled();
    }

    private void QueueRefresh()
    {
        if (Dispatcher.HasShutdownStarted || Interlocked.Exchange(ref _refreshQueued, 1) != 0) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            Interlocked.Exchange(ref _refreshQueued, 0);
            if (!_closed) Refresh();
        }));
    }

    private void Refresh()
    {
        var traffic = _service.Traffic;
        if (TrafficGrid.ItemsSource is not IEnumerable<TcpTrafficRecord> displayed || !traffic.SequenceEqual(displayed))
        {
            var selected = TrafficGrid.SelectedItems.OfType<TcpTrafficRecord>().ToHashSet();
            TrafficGrid.ItemsSource = traffic;
            foreach (var record in traffic.Where(selected.Contains)) TrafficGrid.SelectedItems.Add(record);
            if (TrafficGrid.SelectedItems.Count == 0 && traffic.Count > 0) TrafficGrid.ScrollIntoView(traffic[^1]);
        }

        var peers = _service.Peers;
        var selectedPeer = PeerBox.SelectedItem as PeerOption;
        var options = new[] { new PeerOption(null, $"全部连接（{peers.Count}）") }
            .Concat(peers.Select(p => new PeerOption(p.Id, p.Endpoint))).ToArray();
        if (PeerBox.ItemsSource is not IEnumerable<PeerOption> oldOptions || !options.SequenceEqual(oldOptions))
        {
            bool firstLoad = PeerBox.ItemsSource is null;
            PeerBox.ItemsSource = options;
            // A disconnected direct target must not switch to broadcast.
            PeerBox.SelectedItem = firstLoad ? options[0]
                : selectedPeer is null ? null : options.FirstOrDefault(o => o.Id == selectedPeer.Id);
        }
        ConnectionStatus.Text = _service.RetryCount > 0 || _service.DisconnectCount > 0
            ? $"{_service.Status}　掉线 {_service.DisconnectCount} 次，已重试 {_service.RetryCount} 次"
            : _service.Status;
        if (_role == TcpRole.Server && _service.IsRunning)
            ConnectionStatus.Text += $"    ·    已连接 {peers.Count}";
        RefreshControls();
    }

    private void RefreshControls()
    {
        bool active = _service.IsRunning;
        bool server = _role == TcpRole.Server;
        RoleBox.IsEnabled = AddressBox.IsEnabled = PortBox.IsEnabled = FramingBox.IsEnabled = !active;
        StartButton.IsEnabled = !active && !_checkingLoopback;
        SaveButton.IsEnabled = !active;
        LoopbackButton.IsEnabled = !_checkingLoopback;
        CrLfBox.IsEnabled = !active && TextFraming;
        TriggerBox.IsEnabled = !active && Framing == TcpFraming.Utf8Line;
        if (Framing == TcpFraming.Utf8Idle) TriggerBox.IsChecked = false;
        CrLfBox.Visibility = TriggerBox.Visibility = ReuseButton.Visibility = Modbus ? Visibility.Collapsed : Visibility.Visible;
        StopButton.IsEnabled = active;
        ReconnectControls.Visibility = server ? Visibility.Collapsed : Visibility.Visible;
        AutoReconnectBox.IsEnabled = !active;
        ReconnectDelayBox.IsEnabled = ReconnectLimitBox.IsEnabled = !active && AutoReconnectBox.IsChecked == true;
        ReconnectButton.IsEnabled = active && !_checkingLoopback;
        AddressLabel.Text = server ? "本机监听地址" : "对端主机名或 IP";
        AddressBox.ToolTip = (server ? "输入本机 IP，0.0.0.0 监听全部 IPv4 网卡。" : "输入目标服务器的主机名或 IP 地址。")
            + "可粘贴 IP:端口，保存或连接时自动分开填写。";
        ConnectionHint.Text = server
            ? "先在此处监听，再让对端以客户端连接。对端断开后，本机继续监听。"
            : "先启动对端的 TCP 服务端。两软件同机时填 127.0.0.1，跨电脑时填服务端实际局域网 IP。";
        if (Framing == TcpFraming.Utf8Idle)
            ConnectionHint.Text = $"无换行报文可用。收到换行或空闲 {TcpTriggerServer.IdleFrameMs} ms 后提交一条。连续发送请用换行分隔，分段间隔过长会拆成多条。";
        if (Modbus) ConnectionHint.Text = server
            ? "仅适合主动连入且能响应 Modbus 请求的设备。常规 PLC 请选「TCP 客户端」或「多台 PLC 连接」。"
            : "填 PLC 的 Modbus TCP 服务地址和端口，通常为 502。连接后到 I/O 控制勾选要监视的设备。";
        SendPanel.Visibility = Modbus ? Visibility.Collapsed : Visibility.Visible;
        ModbusNote.Visibility = Modbus ? Visibility.Visible : Visibility.Collapsed;
        StartButton.Content = server ? "开始监听" : "连接服务器";
        StopButton.Content = server ? "停止监听" : "断开连接";
        PayloadBox.ToolTip = TextFraming ? "按所选换行符发送，可录入多行。" : "例如 01 03 A0，发送原始字节。";
        SetSendEnabled();
    }

    private void SetSendEnabled()
    {
        var selected = PeerBox.SelectedItem as PeerOption;
        var peers = _service.Peers;
        bool hasTarget = selected is not null && (selected.Id is Guid id ? peers.Any(peer => peer.Id == id) : peers.Count > 0);
        SendButton.IsEnabled = !Modbus && !_sending && hasTarget && !string.IsNullOrWhiteSpace(PayloadBox.Text);
        RefreshReuseButton();
        SendAvailabilityText.Text = peers.Count == 0 ? "暂无已连接的对端。连接建立后可发送。"
            : !hasTarget ? "原连接已断开，请重新选择发送对端。"
            : string.IsNullOrWhiteSpace(PayloadBox.Text) ? "请输入数据，或选择一条收发记录并点击「填入选中报文」。"
            : selected?.Id == null && peers.Count > 1 ? $"当前会发送给全部 {peers.Count} 个对端。可在「发送到」选择单个连接。" : "";
        SendAvailabilityText.Visibility = SendAvailabilityText.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private TcpCommunicationSettings ReadSettings()
    {
        if (WorkflowTcpAddress.TrySplit(AddressBox.Text, out string host, out int pastedPort))
        {
            AddressBox.Text = host;
            PortBox.Text = pastedPort.ToString(CultureInfo.InvariantCulture);
        }
        if (!int.TryParse(PortBox.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int port))
            throw new ArgumentException("请输入数字端口。");
        bool autoReconnect = AutoReconnectBox.IsChecked == true;
        bool requireRetrySettings = _role == TcpRole.Client && autoReconnect;
        var retryDelay = ReadRetryNumber(ReconnectDelayBox.Text, "重连间隔", 2000);
        var retryLimit = ReadRetryNumber(ReconnectLimitBox.Text, "最大重试次数", 0);
        var settings = new TcpCommunicationSettings(_role, AddressBox.Text.Trim(), port,
            Framing, TextFraming && CrLfBox.IsChecked == true,
            Framing == TcpFraming.Utf8Line && TriggerBox.IsChecked == true, autoReconnect, retryDelay, retryLimit);
        settings.Validate();
        return settings;

        int ReadRetryNumber(string text, string label, int fallback)
        {
            if (int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value)) return value;
            if (requireRetrySettings) throw new ArgumentException($"请输入数字{label}。");
            return fallback;
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            ReadSettings().Save();
            ShowConnectionFeedback("通信设置已保存。");
        }
        catch (Exception ex) { ShowConnectionFeedback(ex.Message, error: true); }
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        TcpCommunicationSettings? settings = null;
        try
        {
            settings = ReadSettings();
            ShowConnectionFeedback("");
            var start = _service.StartAsync(settings);
            RefreshControls();
            await start;
        }
        catch (Exception ex) { ShowConnectionFeedback(settings?.DescribeStartFailure(ex) ?? ex.Message, error: true); }
        finally { if (!_closed) Refresh(); }
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        _service.Stop();
        Refresh();
    }

    private async void Reconnect_Click(object sender, RoutedEventArgs e)
    {
        var settings = _service.ActiveSettings;
        try
        {
            ShowConnectionFeedback("");
            await _service.ReconnectAsync();
        }
        catch (Exception ex) { ShowConnectionFeedback(settings?.DescribeStartFailure(ex) ?? ex.Message, error: true); }
        finally { if (!_closed) Refresh(); }
    }

    private async void Loopback_Click(object sender, RoutedEventArgs e)
    {
        var mode = Framing;
        bool text = TextFraming;
        bool modbus = Modbus;
        _checkingLoopback = true;
        RefreshControls();
        try
        {
            ShowConnectionFeedback("正在测试本机 TCP 收发…");
            if (modbus)
            {
                var (passed, result) = await ModbusIoSelfTest.Verify();
                ShowConnectionFeedback(result, error: !passed);
                return;
            }
            int port = await TcpTriggerServer.VerifyLoopbackAsync(mode);
            string probe = text ? "PING / PONG" : "A5 / 5A";
            ShowConnectionFeedback($"本机自检通过，127.0.0.1:{port} 收发 {probe} 正常。请按上方设置连接实际对端。");
        }
        catch (Exception ex) { ShowConnectionFeedback($"本机自检失败：{ex.Message}", error: true); }
        finally
        {
            _checkingLoopback = false;
            if (!_closed) RefreshControls();
        }
    }

    private void ShowConnectionFeedback(string text, bool error = false)
    {
        if (_closed) return;
        ConnectionFeedback.Text = text;
        ConnectionFeedback.SetResourceReference(TextBlock.ForegroundProperty, error ? "DangerBrush" : "AccentBrush");
        ConnectionFeedback.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void TrafficSelection_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_ready) RefreshReuseButton();
    }

    private PeerOption? RefreshReuseButton()
    {
        var row = TrafficGrid.SelectedItems.Count == 1 ? TrafficGrid.SelectedItem as TcpTrafficRecord : null;
        // The endpoint text may already be in use by a new peer. Only reuse a live session's unique ID.
        var target = row?.PeerId is Guid id
            ? PeerBox.Items.OfType<PeerOption>().FirstOrDefault(p => p.Id == id) : null;
        string reason = row?.PeerId == null ? "请选中一条接收或发送记录"
            : row.Truncated ? "记录仅包含部分数据，无法直接填入"
            : target == null ? "原连接已断开，请重新选择有效记录"
            : string.IsNullOrWhiteSpace(row.Payload) ? "报文为空" : "";
        ReuseButton.IsEnabled = !Modbus && !_sending && reason.Length == 0;
        ReuseButton.ToolTip = reason.Length == 0 ? "将报文和原连接填入发送区。可编辑，点击发送数据才会发送。" : reason;
        return ReuseButton.IsEnabled ? target : null;
    }

    private void Reuse_Click(object sender, RoutedEventArgs e)
    {
        if (RefreshReuseButton() is not { Id: Guid id } target ||
            TrafficGrid.SelectedItem is not TcpTrafficRecord row || !_service.Peers.Any(p => p.Id == id)) return;
        PeerBox.SelectedItem = target;
        PayloadBox.SelectAll();
        PayloadBox.SelectedText = row.Payload;
        PayloadBox.Focus();
        PayloadBox.SelectAll();
        FeedbackText.Text = $"已填入 {target.Label} 的报文，请核对内容后手动发送。";
        SetSendEnabled();
    }

    private void Clear_Click(object sender, RoutedEventArgs e) => _service.ClearTraffic();

    private async void Send_Click(object sender, RoutedEventArgs e)
    {
        if (PeerBox.SelectedItem is not PeerOption peer) return;
        _sending = true;
        SetSendEnabled();
        try
        {
            int count = await _service.SendAsync(PayloadBox.Text, peer.Id);
            FeedbackText.Text = $"已向 {count} 个对端发送数据。";
        }
        catch (Exception ex) { FeedbackText.Text = $"发送失败：{ex.Message}"; }
        finally
        {
            _sending = false;
            if (!_closed) SetSendEnabled();
        }
    }

    private sealed record PeerOption(Guid? Id, string Label);
}
