using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

// 记录实际写入成功的远端和报文字节，包括自动补上的结束符。TCP 写入不表示对方业务已确认。
internal sealed record TcpSendReceipt(string[] Peers, int BytesPerPeer, string Ending)
{
    internal int Count => Peers.Length;
    internal string Destination => string.Join("、", Peers);
    internal string Summary => (Count == 1 ? Peers[0] : $"{Count} 个对端") + $" · {BytesPerPeer} B · {Ending}";
}

public sealed class TcpTriggerServer : IDisposable
{
    private const int MaxTextBytes = 64 * 1024;
    internal const int IncomingCapacity = 128;
    internal const int IdleFrameMs = 100;
    private static readonly TimeSpan BufferedMessageAge = TimeSpan.FromSeconds(30);
    private static readonly Encoding Utf8 = new UTF8Encoding(false);
    private readonly Func<string, Task<string>> _commandHandler;
    private readonly SemaphoreSlim _triggerLock = new(1, 1);
    private readonly object _gate = new();
    private readonly Queue<TcpTrafficRecord> _traffic = new();
    private readonly HashSet<ReceivedDataSubscription> _receivers = [];
    private Session? _session;
    private PlcConnections? _plcConnections;
    internal PlcConnections PlcConnections
    {
        get
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _plcConnections ??= new PlcConnections(this);
            }
        }
    }
    internal ModbusPeer[] ModbusPeers
    {
        get
        {
            lock (_gate) return _session?.Peers.Values.Where(p => p.Modbus is { Online: true })
                .Select(p => new ModbusPeer(p.Info.Id, p.Info.Endpoint, p.Modbus!, "")).ToArray() ?? [];
        }
    }
    private long _receiveSequence;
    private bool _disposed;
    private string _status = "未启动";
    private TcpConnectionState _connectionState;
    private int _retryCount;
    private int _disconnectCount;

    public bool IsRunning { get { lock (_gate) return _session is not null; } }
    public string Status { get { lock (_gate) return _status; } }
    internal TcpConnectionState ConnectionState { get { lock (_gate) return _connectionState; } }
    internal int RetryCount { get { lock (_gate) return _retryCount; } }
    internal int DisconnectCount { get { lock (_gate) return _disconnectCount; } }
    internal TcpCommunicationSettings? ActiveSettings { get { lock (_gate) return _session?.Settings; } }
    internal IReadOnlyList<TcpPeerInfo> Peers
    {
        get
        {
            lock (_gate)
                return _session is { } session ? session.Peers.Values.Select(p => p.Info).ToArray() : [];
        }
    }
    internal IReadOnlyList<TcpTrafficRecord> Traffic { get { lock (_gate) return _traffic.ToArray(); } }
    public event Action? StateChanged;
    internal event Action? TrafficChanged;
    internal Action? CheckBeforeConnect { get; init; }
    internal event Action<TcpIncomingMessage>? MessageReceived;

    public TcpTriggerServer(Func<string, Task<string>> commandHandler) => _commandHandler = commandHandler;

    public void Start(int port)
    {
        if (IsRunning) return;
        StartServer(new TcpCommunicationSettings(Port: port, RespondToTriggers: true), replyToUnknown: true);
    }

    internal Task StartAsync(TcpCommunicationSettings settings)
    {
        settings.Validate();
        if (settings.Role == TcpRole.Client) return ConnectAsync(settings);
        StartServer(settings);
        return Task.CompletedTask;
    }

    internal static async Task<int> VerifyLoopbackAsync(TcpFraming framing = TcpFraming.Utf8Line)
    {
        if (framing == TcpFraming.ModbusTcp) throw new ArgumentException("请使用 Modbus 本机自检。");
        static Task<string> UnexpectedCommand(string command) =>
            throw new InvalidOperationException($"本机自检收到意外指令：{command}");

        using var listener = new TcpTriggerServer(UnexpectedCommand);
        using var client = new TcpTriggerServer(UnexpectedCommand);
        bool text = framing != TcpFraming.HexBytes;
        string probe = text ? "PING" : "A5";
        string expected = text ? "PONG" : "5A";
        var settings = new TcpCommunicationSettings(Host: IPAddress.Loopback.ToString(), Port: 0, Framing: framing,
            RespondToTriggers: framing == TcpFraming.Utf8Line, AutoReconnect: false);
        listener.StartServer(settings);
        int port = listener.ActiveSettings!.Port;
        var received = AwaitPayload(listener, probe);
        var reply = AwaitPayload(client, expected);
        await client.StartAsync(settings with { Role = TcpRole.Client, Port = port, RespondToTriggers = false }).ConfigureAwait(false);
        if (framing == TcpFraming.Utf8Idle)
            await client.SendWorkflowAsync(probe, "", FlowTcpSendEnding.None, default).ConfigureAwait(false);
        else await client.SendAsync(probe, null).ConfigureAwait(false);
        try
        {
            await received.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            if (framing != TcpFraming.Utf8Line) await listener.SendAsync(expected, null).ConfigureAwait(false);
            await reply.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (TimeoutException) { throw new TimeoutException("本机自检等待回包超时。"); }
        return port;

        static Task AwaitPayload(TcpTriggerServer service, string expected)
        {
            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            service.MessageReceived += message =>
            {
                if (message.Payload == expected) signal.TrySetResult();
            };
            return signal.Task;
        }
    }

    private void StartServer(TcpCommunicationSettings settings, bool replyToUnknown = false)
    {
        var listener = new TcpListener(IPAddress.Parse(settings.Host), settings.Port);
        Session session;
        lock (_gate)
        {
            EnsureIdle();
            listener.Start();
            var endpoint = (IPEndPoint)listener.LocalEndpoint;
            session = new Session(settings with { Port = endpoint.Port }, replyToUnknown) { Listener = listener };
            _session = session;
            _status = $"监听 {endpoint}";
            _connectionState = TcpConnectionState.Listening;
            _retryCount = _disconnectCount = 0;
        }
        Record(session, "状态", "", Status);
        StateChanged?.Invoke();
        _ = AcceptLoopAsync(session, listener);
    }

    private Task ConnectAsync(TcpCommunicationSettings settings, Session? replacement = null)
    {
        var session = new Session(settings, false);
        lock (_gate)
        {
            if (replacement is null)
                EnsureIdle();
            else if (_disposed || _session != replacement)
                throw new InvalidOperationException("当前 TCP 连接已停止或变更。");
            _session = session;
            _status = $"连接中 {settings.Host}:{settings.Port}";
            _connectionState = TcpConnectionState.Connecting;
            _retryCount = _disconnectCount = 0;
        }
        if (replacement is not null) CloseResources(replacement);
        Record(session, "状态", "", replacement is null ? Status : $"手动重连 {settings.Host}:{settings.Port}");
        StateChanged?.Invoke();
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = RunClientAsync(session, first);
        return first.Task;
    }

    internal Task ReconnectAsync()
    {
        Session session;
        lock (_gate)
        {
            session = _session ?? throw new InvalidOperationException("请先配置并启动 TCP 客户端。");
            if (session.Settings.Role != TcpRole.Client)
                throw new InvalidOperationException("仅 TCP 客户端可以主动重连。");
        }
        return ConnectAsync(session.Settings, session);
    }

    private async Task RunClientAsync(Session session, TaskCompletionSource first)
    {
        var settings = session.Settings;
        int failures = 0;
        bool initial = true;
        try
        {
            while (!session.Token.IsCancellationRequested)
            {
                int attempt = initial ? 0 : failures + 1;
                if (!initial)
                    ReportClientState(session, TcpConnectionState.Reconnecting,
                        $"正在重连 {settings.Host}:{settings.Port}（第 {attempt} 次）", retry: true);
                string reason;
                using (var client = new TcpClient())
                {
                    lock (_gate)
                    {
                        if (_session != session) return;
                        session.ConnectingClient = client;
                    }
                    try
                    {
                        // 工作流等待重连期间，通信窗口可能刚在同一端口开始监听。
                        CheckBeforeConnect?.Invoke();
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
                        timeout.CancelAfter(TimeSpan.FromSeconds(5));
                        try { await client.ConnectAsync(settings.Host, settings.Port, timeout.Token).ConfigureAwait(false); }
                        catch (OperationCanceledException) when (!session.Token.IsCancellationRequested)
                        {
                            throw new TimeoutException("连接服务器超时。");
                        }
                        if (RegisterPeer(session, client) is not { } peer) return;
                        first.TrySetResult();
                        failures = 0;
                        await ReceiveAsync(session, peer).ConfigureAwait(false);
                        if (session.Token.IsCancellationRequested) return;
                        reason = "连接已断开";
                        if (!settings.AutoReconnect)
                        {
                            EndSession(session, reason);
                            return;
                        }
                    }
                    catch (Exception) when (session.Token.IsCancellationRequested) { return; }
                    catch (Exception ex) when (ex is SocketException or IOException or TimeoutException)
                    {
                        failures = attempt;
                        reason = settings.DescribeStartFailure(ex);
                        if (!settings.AutoReconnect || settings.MaxReconnectAttempts > 0 && failures >= settings.MaxReconnectAttempts)
                        {
                            string status = settings.AutoReconnect ? $"已用尽 {failures} 次重连：{reason}" : "连接失败";
                            EndSession(session, status, TcpConnectionState.Failed);
                            first.TrySetException(ex);
                            return;
                        }
                    }
                    finally
                    {
                        lock (_gate)
                        {
                            if (session.ConnectingClient == client) session.ConnectingClient = null;
                        }
                    }
                }
                int next = failures + 1;
                string retry = settings.MaxReconnectAttempts == 0 ? $"第 {next} 次" : $"{next}/{settings.MaxReconnectAttempts}";
                ReportClientState(session, TcpConnectionState.WaitingToReconnect,
                    $"{reason}。{settings.ReconnectDelayMs} 毫秒后重连（{retry}）");
                first.TrySetResult();
                initial = false;
                await Task.Delay(settings.ReconnectDelayMs, session.Token).ConfigureAwait(false);
            }
        }
        catch (Exception) when (session.Token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            EndSession(session, $"连接中断：{ex.Message}", TcpConnectionState.Failed);
            first.TrySetException(ex);
        }
        finally { first.TrySetResult(); }
    }

    private void ReportClientState(Session session, TcpConnectionState state, string status, bool retry = false)
    {
        lock (_gate)
        {
            if (_session != session) return;
            _connectionState = state;
            _status = status;
            if (retry) _retryCount++;
            AddRecord("状态", "", status);
        }
        TrafficChanged?.Invoke();
        StateChanged?.Invoke();
    }

    private void EnsureIdle()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_session is not null) throw new InvalidOperationException("请先停止当前 TCP 连接或监听。");
    }

    private async Task AcceptLoopAsync(Session session, TcpListener listener)
    {
        try
        {
            while (!session.Token.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(session.Token).ConfigureAwait(false);
                if (RegisterPeer(session, client) is { } peer) _ = ReceiveAsync(session, peer);
            }
        }
        catch (Exception) when (session.Token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Record(session, "状态", "", $"监听异常：{ex.Message}");
            EndSession(session, "监听异常");
        }
    }

    private Peer? RegisterPeer(Session session, TcpClient client)
    {
        Peer peer;
        lock (_gate)
        {
            if (_session != session)
            {
                client.Dispose();
                return null;
            }
            try
            {
                client.NoDelay = true;
                EnableKeepAlive(client.Client);
                peer = new Peer(client);
                if (session.Settings.Framing == TcpFraming.ModbusTcp)
                    peer.Modbus = new ModbusChannel(client, (sent, bytes) =>
                        Record(session, sent ? "发送" : "接收", peer.Info.Endpoint, Convert.ToHexString(bytes), peer.Info.Id));
            }
            catch
            {
                client.Dispose();
                throw;
            }
            session.Peers.Add(peer.Info.Id, peer);
            if (session.Settings.Role == TcpRole.Client)
            {
                session.ConnectingClient = null;
                _status = $"已连接 {peer.Info.Endpoint}";
                _connectionState = TcpConnectionState.Connected;
            }
        }
        Record(session, "状态", peer.Info.Endpoint, "已连接");
        StateChanged?.Invoke();
        return peer;
    }

    private static void EnableKeepAlive(Socket socket)
    {
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 10);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 3);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
        }
        catch (Exception ex) when (ex is SocketException or PlatformNotSupportedException) { }
    }

    private async Task ReceiveAsync(Session session, Peer peer)
    {
        try
        {
            if (peer.Modbus != null)
            {
                // A binary PLC response never reaches workflow messages or text triggers.
                if (await peer.Modbus.ReceiveAsync(session.Token).ConfigureAwait(false) is { } error)
                    Record(session, "状态", peer.Info.Endpoint, $"Modbus 通信中断：{error.Message}");
                return;
            }
            if (session.Settings is { Role: TcpRole.Server, Framing: TcpFraming.Utf8Line, RespondToTriggers: true })
                await SendLineAsync(session, peer, "ZH-VISION READY").ConfigureAwait(false);

            var buffer = new byte[4096];
            using var pending = new MemoryStream();
            while (!session.Token.IsCancellationRequested)
            {
                var read = peer.Stream.ReadAsync(buffer.AsMemory(), session.Token);
                int count;
                if (session.Settings.Framing == TcpFraming.Utf8Idle && pending.Length > 0 && !read.IsCompleted)
                {
                    // 保持同一笔读取在途，计时到期只提交暂存的文本，不取消套接字或并发再读。
                    var incoming = read.AsTask();
                    try { count = await incoming.WaitAsync(TimeSpan.FromMilliseconds(IdleFrameMs), session.Token).ConfigureAwait(false); }
                    catch (TimeoutException)
                    {
                        await ReceiveLineAsync(session, peer, pending).ConfigureAwait(false);
                        count = await incoming.ConfigureAwait(false);
                    }
                }
                else count = await read.ConfigureAwait(false);
                if (count == 0)
                {
                    if (session.Settings.Framing == TcpFraming.Utf8Idle && pending.Length > 0 && !session.Token.IsCancellationRequested)
                        await ReceiveLineAsync(session, peer, pending).ConfigureAwait(false);
                    break;
                }
                if (session.Settings.Framing == TcpFraming.HexBytes)
                    RecordIncoming(session, peer, Convert.ToHexString(buffer.AsSpan(0, count)));
                else
                    await ReceiveTextAsync(session, peer, pending, buffer, count).ConfigureAwait(false);
            }
            if (!session.Token.IsCancellationRequested && pending.Length > 0)
                Record(session, "状态", peer.Info.Endpoint, $"连接关闭时有 {pending.Length} 字节未组成完整文本行");
        }
        catch (Exception) when (session.Token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Record(session, "状态", peer.Info.Endpoint, $"连接中断：{ex.Message}");
        }
        finally { DisconnectPeer(session, peer); }
    }

    private async Task ReceiveTextAsync(Session session, Peer peer, MemoryStream pending, byte[] buffer, int count)
    {
        int start = 0;
        while (start < count)
        {
            int end = Array.IndexOf(buffer, (byte)'\n', start, count - start);
            int segmentLength = (end < 0 ? count : end) - start;
            if (pending.Length + segmentLength > MaxTextBytes)
                throw new InvalidDataException("单条文本超出 64 KB。");
            pending.Write(buffer, start, segmentLength);
            Volatile.Write(ref peer.PendingUtf8Bytes, (int)pending.Length);
            if (end < 0) break;
            await ReceiveLineAsync(session, peer, pending).ConfigureAwait(false);
            start = end + 1;
        }
    }

    private async Task ReceiveLineAsync(Session session, Peer peer, MemoryStream pending)
    {
        string line = Utf8.GetString(pending.GetBuffer(), 0, (int)pending.Length).TrimEnd('\r');
        pending.SetLength(0);
        Volatile.Write(ref peer.PendingUtf8Bytes, 0);
        RecordIncoming(session, peer, line);
        if (!session.Settings.RespondToTriggers) return;

        string command = line.Trim();
        if (command.Length == 0) return;
        string name = command.Split(' ', ':')[0].ToUpperInvariant();
        if (name == "PING" && command.Equals("PING", StringComparison.OrdinalIgnoreCase))
        {
            await SendLineAsync(session, peer, "PONG").ConfigureAwait(false);
            return;
        }
        if (name is not ("TRIGGER" or "RUNALL" or "STOP" or "STATUS") && !session.ReplyToUnknown) return;
        await _triggerLock.WaitAsync(session.Token).ConfigureAwait(false);
        string response;
        try { response = await _commandHandler(command).ConfigureAwait(false); }
        finally { _triggerLock.Release(); }
        await SendLineAsync(session, peer, response).ConfigureAwait(false);
    }

    private Task SendLineAsync(Session session, Peer peer, string value) =>
        WriteAsync(session, peer, Utf8.GetBytes(value + session.Settings.LineEnding), value);

    internal async Task<int> SendAsync(string value, Guid? peerId, CancellationToken token = default)
        => (await SendCoreAsync(value, peer => peerId is null || peer.Id == peerId, FlowTcpSendEnding.Connection, token)
            .ConfigureAwait(false)).Count;

    internal async Task<int> SendWorkflowAsync(string value, string endpoint, FlowTcpSendEnding ending, CancellationToken token,
        Guid? peerId = null) => (await WriteWorkflowAsync(value, endpoint, ending, token, peerId).ConfigureAwait(false)).Count;

    internal Task<TcpSendReceipt> WriteWorkflowAsync(string value, string endpoint, FlowTcpSendEnding ending, CancellationToken token,
        Guid? peerId = null)
    {
        string selector = WorkflowTcpAddress.Normalize(endpoint);
        return SendCoreAsync(value, peer => (peerId is null || peer.Id == peerId) && MatchesEndpoint(selector, peer.Endpoint),
            ending, token, selector, peerId is not null);
    }

    private async Task<TcpSendReceipt> SendCoreAsync(string value, Func<TcpPeerInfo, bool> include,
        FlowTcpSendEnding ending, CancellationToken token, string selector = "", bool reply = false)
    {
        Session session;
        Peer[] recipients;
        lock (_gate)
        {
            session = _session ?? throw new InvalidOperationException("请先建立 TCP 连接。");
            if (session.Settings.Framing == TcpFraming.ModbusTcp)
                throw new InvalidOperationException("Modbus TCP 连接仅允许通过 I/O 控制读写，不能发送普通报文。");
            recipients = session.Peers.Values.Where(peer => include(peer.Info)).ToArray();
        }
        if (recipients.Length == 0 && reply)
            throw new InvalidOperationException($"本次接收的原连接「{selector}」已断开，不向重连后的其他会话转发回复。");
        if (recipients.Length == 0 && selector.Length == 0)
            throw new InvalidOperationException("没有在线客户端。请先连接对方，再发送数据。");
        if (recipients.Length == 0)
            throw new InvalidOperationException($"未找到在线对端「{selector}」。请从连接列表重新选择实际远端端口，或使用回复最近接收方。");
        if (recipients.Length > 1 && selector.Length > 0)
            throw new InvalidOperationException($"「{selector}」匹配 {recipients.Length} 条连接。请指定远端 IP:端口或回复最近接收方，未发送数据。");
        byte[] bytes;
        string display;
        string wireEnding = "HEX";
        if (session.Settings.Framing == TcpFraming.HexBytes)
        {
            try { bytes = Convert.FromHexString(string.Concat(value.Where(c => !char.IsWhiteSpace(c)))); }
            catch (FormatException) { throw new FormatException("HEX 数据每个字节需要两个十六进制字符，例如 01 03 A0。"); }
            display = Convert.ToHexString(bytes);
        }
        else
        {
            display = value;
            string newline = ending switch
            {
                FlowTcpSendEnding.None => "",
                FlowTcpSendEnding.Lf => "\n",
                FlowTcpSendEnding.CrLf => "\r\n",
                FlowTcpSendEnding.Cr => "\r",
                _ => session.Settings.LineEnding
            };
            wireEnding = newline switch { "\r\n" => "CRLF", "\n" => "LF", "\r" => "CR", _ => "不追加" };
            string text = value;
            if (ending == FlowTcpSendEnding.Connection)
            {
                text = value.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", newline);
                if (!text.EndsWith(newline, StringComparison.Ordinal)) text += newline;
            }
            else if (newline.Length != 0)
            {
                // 显式选择结束符时只替换末尾一个行结束符，保留正文及有意留出的空行。
                if (text.EndsWith("\r\n", StringComparison.Ordinal)) text = text[..^2];
                else if (text.EndsWith('\n') || text.EndsWith('\r')) text = text[..^1];
                text += newline;
            }
            bytes = Utf8.GetBytes(text);
        }
        if (bytes.Length is 0 or > MaxTextBytes) throw new ArgumentException("发送数据长度需在 1 字节至 64 KB 之间。");

        var sent = new List<string>(recipients.Length);
        foreach (var peer in recipients)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                await WriteAsync(session, peer, bytes, display, token).ConfigureAwait(false);
                sent.Add(peer.Info.Endpoint);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
            {
                Record(session, "状态", peer.Info.Endpoint, $"发送失败：{ex.Message}");
                DisconnectPeer(session, peer);
            }
        }
        if (sent.Count == 0) throw new IOException("连接已断开或写入超时，数据未发送。");
        if (sent.Count != recipients.Length)
        {
            var failed = recipients.Select(p => p.Info.Endpoint).Except(sent);
            throw new IOException($"部分发送失败。已写入 {sent.Count}/{recipients.Length} 个对端，失败对端 {string.Join("、", failed)}。请核对后单独补发，避免重复。");
        }
        return new(sent.ToArray(), bytes.Length, wireEnding);
    }

    private async Task WriteAsync(Session session, Peer peer, byte[] bytes, string display,
        CancellationToken token = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(session.Token, token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        await peer.WriteGate.WaitAsync(timeout.Token).ConfigureAwait(false);
        try { await peer.Stream.WriteAsync(bytes, timeout.Token).ConfigureAwait(false); }
        finally { peer.WriteGate.Release(); }
        Record(session, "发送", peer.Info.Endpoint, display, peer.Info.Id);
    }

    private void DisconnectPeer(Session session, Peer peer)
    {
        bool removed;
        lock (_gate)
        {
            removed = _session == session && session.Peers.Remove(peer.Info.Id);
            if (removed) _disconnectCount++;
        }
        peer.Client.Dispose();
        if (!removed) return;
        Record(session, "状态", peer.Info.Endpoint, "已断开");
        StateChanged?.Invoke();
    }

    private void Record(Session session, string direction, string endpoint, string value, Guid? peerId = null)
    {
        lock (_gate)
        {
            if (_session != session) return;
            AddRecord(direction, endpoint, value, peerId);
        }
        TrafficChanged?.Invoke();
    }

    private void RecordIncoming(Session session, Peer peer, string value)
    {
        TcpIncomingMessage message;
        lock (_gate)
        {
            if (_session != session) return;
            AddRecord("接收", peer.Info.Endpoint, value, peer.Info.Id);
            message = new TcpIncomingMessage(session.Id, ++_receiveSequence, DateTime.UtcNow,
                peer.Info.Endpoint, value, session.Settings.Framing, peer.Info.Id);
            session.RecentReceived.Enqueue(message);
            if (session.RecentReceived.Count > IncomingCapacity) session.RecentReceived.Dequeue();
            foreach (var receiver in _receivers) receiver.Enqueue(message);
        }
        foreach (var callback in MessageReceived?.GetInvocationList() ?? [])
        {
            try { ((Action<TcpIncomingMessage>)callback)(message); }
            catch (Exception ex) { AppLog.Warning($"处理 TCP 接收事件失败：{ex.Message}"); }
        }
        TrafficChanged?.Invoke();
    }

    internal static bool MatchesEndpoint(string selector, string endpoint)
    {
        if (string.IsNullOrWhiteSpace(selector)) return true;
        string value = selector.Trim();
        if (string.Equals(value, endpoint, StringComparison.OrdinalIgnoreCase)) return true;
        if (!IPEndPoint.TryParse(endpoint, out var peer)) return false;
        if (IPAddress.TryParse(value.Trim('[', ']'), out var address))
            return address.MapToIPv6().Equals(peer.Address.MapToIPv6());
        return IPEndPoint.TryParse(value, out var target) && target.Port == peer.Port
            && target.Address.MapToIPv6().Equals(peer.Address.MapToIPv6());
    }

    internal ReceivedDataSubscription SubscribeToReceivedData(TcpIncomingMessage? triggeredBy = null)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var receiver = new ReceivedDataSubscription(this, _receiveSequence);
            if (triggeredBy is not null && _session is { } session && session.Id == triggeredBy.SessionId)
            {
                triggeredBy.TryConsume();
                foreach (var message in session.RecentReceived)
                {
                    if (message.Sequence > triggeredBy.Sequence && !message.WasConsumed)
                        receiver.Enqueue(message);
                }
            }
            _receivers.Add(receiver);
            return receiver;
        }
    }

    internal sealed record TcpIncomingMessage(Guid SessionId, long Sequence, DateTime ReceivedUtc,
        string Endpoint, string Payload, TcpFraming Framing, Guid? PeerId = null)
    {
        internal long ArrivalTick { get; } = System.Diagnostics.Stopwatch.GetTimestamp();
        // The event queue and a running receive node may both hold the same frame after history rolls over.
        private int _consumed;
        internal bool WasConsumed => Volatile.Read(ref _consumed) != 0;
        internal bool TryConsume() => Interlocked.Exchange(ref _consumed, 1) == 0;
    }

    internal sealed class ReceivedDataSubscription(TcpTriggerServer owner, long startSequence) : IDisposable
    {
        private readonly Channel<TcpIncomingMessage> _messages = Channel.CreateBounded<TcpIncomingMessage>(
            new BoundedChannelOptions(IncomingCapacity) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
        private readonly LinkedList<TcpIncomingMessage> _retained = new();
        private Session? _lastSession = owner._session;

        internal void Enqueue(TcpIncomingMessage message) => _messages.Writer.TryWrite(message);

        internal async Task<TcpIncomingMessage> ReadAsync(string endpoint, Func<TcpIncomingMessage, bool> predicate,
            bool useBuffered, int? timeoutMs, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!timeoutMs.HasValue)
                return await ReadUntilMatchAsync(endpoint, predicate, useBuffered, token).ConfigureAwait(false);
            Session? session;
            TcpIncomingMessage[] buffered;
            lock (owner._gate)
            {
                session = owner._session ?? _lastSession;
                buffered = useBuffered && owner._session == session && session is not null
                    ? session.RecentReceived.Reverse().Where(message => message.Sequence <= startSequence
                        && !message.WasConsumed
                        && DateTime.UtcNow - message.ReceivedUtc <= BufferedMessageAge).ToArray() : [];
                _lastSession = session;
            }
            if (session is null) throw new InvalidOperationException("请先在「通信」中连接 TCP 服务端或开始监听。");

            int skippedFilter = 0, skippedPeer = 0;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(timeoutMs.Value);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, session.Token);
            try
            {
                for (var node = _retained.First; node is not null;)
                {
                    var next = node.Next;
                    if (node.Value.SessionId != session.Id) _retained.Remove(node);
                    else if (Matches(node.Value) && Take(node.Value))
                    {
                        _retained.Remove(node);
                        return node.Value;
                    }
                    node = next;
                }

                if (Drain() is { } waiting) return waiting;

                foreach (var candidate in buffered)
                {
                    if (Matches(candidate) && Take(candidate)) return candidate;
                }

                while (true)
                {
                    var incoming = await _messages.Reader.ReadAsync(wait.Token).ConfigureAwait(false);
                    if (incoming.SessionId != session.Id) continue;
                    if (Matches(incoming) && Take(incoming)) return incoming;
                    Retain(incoming);
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                if (session.Token.IsCancellationRequested)
                {
                    if (!timeout.IsCancellationRequested && Drain() is { } finalMessage) return finalMessage;
                    throw new IOException("TCP 连接或监听已关闭，接收数据中断。");
                }
                throw new TimeoutException($"等待 TCP 数据超时（{timeoutMs} 毫秒）。"
                    + DescribeTimeout(session, endpoint, skippedFilter, skippedPeer));
            }

            TcpIncomingMessage? Drain()
            {
                while (_messages.Reader.TryRead(out var message))
                {
                    if (message.SessionId != session.Id) continue;
                    if (Matches(message) && Take(message)) return message;
                    Retain(message);
                }
                return null;
            }

            bool Matches(TcpIncomingMessage message)
            {
                timeout.Token.ThrowIfCancellationRequested();
                if (!MatchesEndpoint(endpoint, message.Endpoint))
                {
                    skippedPeer++;
                    return false;
                }
                if (predicate(message)) return true;
                skippedFilter++;
                return false;
            }

            static bool Take(TcpIncomingMessage message) => message.TryConsume();
        }

        private async Task<TcpIncomingMessage> ReadUntilMatchAsync(string endpoint,
            Func<TcpIncomingMessage, bool> predicate, bool useBuffered, CancellationToken token)
        {
            TcpIncomingMessage[] buffered;
            lock (owner._gate)
            {
                var session = owner._session;
                _lastSession = session ?? _lastSession;
                buffered = useBuffered && session is not null
                    ? session.RecentReceived.Reverse().Where(message => message.Sequence <= startSequence
                        && !message.WasConsumed
                        && DateTime.UtcNow - message.ReceivedUtc <= BufferedMessageAge).ToArray() : [];
            }

            for (var node = _retained.First; node is not null; node = node.Next)
            {
                if (!Take(node.Value)) continue;
                var match = node.Value;
                _retained.Remove(node);
                return match;
            }
            while (_messages.Reader.TryRead(out var waiting))
            {
                if (Take(waiting)) return waiting;
                Retain(waiting);
            }
            foreach (var candidate in buffered)
            {
                if (Take(candidate)) return candidate;
            }
            while (true)
            {
                var message = await _messages.Reader.ReadAsync(token).ConfigureAwait(false);
                if (Take(message)) return message;
                Retain(message);
            }

            bool Take(TcpIncomingMessage message)
            {
                token.ThrowIfCancellationRequested();
                if (!MatchesEndpoint(endpoint, message.Endpoint) || !predicate(message)) return false;

                lock (owner._gate)
                {
                    if (owner._session is { } current && current.Id == message.SessionId)
                        _lastSession = current;
                    return message.TryConsume();
                }
            }
        }

        private void Retain(TcpIncomingMessage message)
        {
            if (_retained.Count == IncomingCapacity) _retained.RemoveFirst();
            _retained.AddLast(message);
        }

        private string DescribeTimeout(Session session, string endpoint, int skippedFilter, int skippedPeer)
        {
            lock (owner._gate)
            {
                if (session.Peers.Count == 0)
                    return session.Settings.Role == TcpRole.Server
                        ? "当前服务端已监听，尚无对端连接。请先让设备连接此端口。"
                        : "当前客户端尚未连接对端服务端。请检查服务端地址、端口和监听状态。";
                var peers = session.Peers.Values.Where(peer => MatchesEndpoint(endpoint, peer.Info.Endpoint)).ToArray();
                if (peers.Length == 0 || skippedPeer > 0 && skippedFilter == 0 && peers.All(peer => peer.PendingUtf8Bytes == 0))
                    return "等待期间未匹配到指定对端的数据。请核对接收节点填写的对端。";
                int pending = peers.Sum(peer => Volatile.Read(ref peer.PendingUtf8Bytes));
                if (session.Settings.Framing == TcpFraming.Utf8Line && pending > 0)
                    return $"对端已有 {pending} 字节未组成完整消息。请在发送末尾加 LF（\\n）或 CRLF（\\r\\n）。";
                if (skippedFilter > 0)
                    return $"已收到 {skippedFilter} 条消息，但均未满足接收筛选条件。请核对匹配内容。";
                return session.Settings.Framing == TcpFraming.Utf8Line
                    ? "对端已连接，但本次未收到完整文本行。请在流程等待时发送，并用 LF 或 CRLF 结束消息。"
                    : "对端已连接，但未收到字节。请确认对端已在本次运行中发出数据。";
            }
        }

        public void Dispose()
        {
            lock (owner._gate)
            {
                owner._receivers.Remove(this);
                _messages.Writer.TryComplete();
            }
        }
    }

    private void AddRecord(string direction, string endpoint, string value, Guid? peerId = null)
    {
        bool truncated = value.Length > 8192;
        if (truncated) value = value[..8192] + "…";
        _traffic.Enqueue(new TcpTrafficRecord(DateTime.Now, direction, endpoint, value) { PeerId = peerId, Truncated = truncated });
        if (_traffic.Count > 1000) _traffic.Dequeue();
    }

    internal void ClearTraffic()
    {
        lock (_gate) _traffic.Clear();
        TrafficChanged?.Invoke();
    }

    public void Stop()
    {
        Session? session;
        lock (_gate) session = _session;
        if (session is not null) EndSession(session, "已停止");
    }

    private void EndSession(Session session, string status, TcpConnectionState state = TcpConnectionState.Stopped)
    {
        lock (_gate)
        {
            if (_session != session) return;
            _session = null;
            _status = status;
            _connectionState = state;
            AddRecord("状态", "", status);
        }
        CloseResources(session);
        TrafficChanged?.Invoke();
        StateChanged?.Invoke();
    }

    private void CloseResources(Session session)
    {
        session.Cancel();
        TcpClient[] clients;
        TcpClient? connecting;
        lock (_gate)
        {
            clients = session.Peers.Values.Select(peer => peer.Client).ToArray();
            session.Peers.Clear();
            connecting = session.ConnectingClient;
            session.ConnectingClient = null;
        }
        session.Listener?.Stop();
        connecting?.Dispose();
        foreach (var client in clients) client.Dispose();
    }

    public void Dispose()
    {
        ReceivedDataSubscription[] receivers;
        lock (_gate)
        {
            _disposed = true;
            receivers = _receivers.ToArray();
        }
        Stop();
        _plcConnections?.Dispose();
        foreach (var receiver in receivers) receiver.Dispose();
    }

    private sealed class Session(TcpCommunicationSettings settings, bool replyToUnknown)
    {
        private readonly CancellationTokenSource _stop = new();
        internal Guid Id { get; } = Guid.NewGuid();
        internal TcpCommunicationSettings Settings { get; } = settings;
        internal CancellationToken Token => _stop.Token;
        internal bool ReplyToUnknown { get; } = replyToUnknown;
        internal Dictionary<Guid, Peer> Peers { get; } = new();
        internal Queue<TcpIncomingMessage> RecentReceived { get; } = new();
        internal TcpListener? Listener { get; init; }
        internal TcpClient? ConnectingClient { get; set; }
        internal void Cancel() => _stop.Cancel();
    }

    private sealed class Peer(TcpClient client)
    {
        internal ModbusChannel? Modbus { get; set; }
        internal int PendingUtf8Bytes;
        internal TcpClient Client { get; } = client;
        internal NetworkStream Stream { get; } = client.GetStream();
        internal TcpPeerInfo Info { get; } = new(Guid.NewGuid(), client.Client.RemoteEndPoint is IPEndPoint remote
            ? new IPEndPoint(remote.Address.IsIPv4MappedToIPv6 ? remote.Address.MapToIPv4() : remote.Address, remote.Port).ToString()
            : "未知对端");
        internal SemaphoreSlim WriteGate { get; } = new(1, 1);
    }
}
