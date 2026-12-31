using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

// Each workflow owns its receive cursors. The connection pool and sockets live for the enclosing batch.
// Subscribe before upstream work (including a send) so a prompt response is never missed.
internal sealed class WorkflowTcpSession : IDisposable
{
    private readonly ReceiveEventConnections _pool;
    private readonly TcpTriggerServer? _origin;
    private readonly bool _needsMessages;
    private readonly Dictionary<TcpTriggerServer, TcpTriggerServer.ReceivedDataSubscription> _subscriptions = [];
    private TcpTriggerServer? _lastSender;

    internal WorkflowTcpSession(ReceiveEventConnections pool, bool needsMessages, TcpTriggerServer? origin,
        TcpTriggerServer.TcpIncomingMessage? trigger)
    {
        _pool = pool;
        _needsMessages = needsMessages;
        _origin = _lastSender = origin;
        if (!needsMessages) return;
        foreach (var connection in pool.All)
            _subscriptions[connection] = connection.SubscribeToReceivedData(connection == origin ? trigger : null);
    }

    private void Subscribe(TcpTriggerServer connection)
    {
        if (_needsMessages && !_subscriptions.ContainsKey(connection))
            _subscriptions.Add(connection, connection.SubscribeToReceivedData());
    }

    internal async Task<ProjectWorkflowTcpTools.Received> ReceiveAsync(FlowNode node, string selector, string pattern,
        TcpTriggerServer.TcpIncomingMessage? first, CancellationToken token)
    {
        // When the triggering frame matches a bare-IP filter, its socket is already known.
        // A second endpoint on that IP must not make the initial event ambiguous.
        var connection = _origin is not null && first is not null && TcpTriggerServer.MatchesEndpoint(selector, first.Endpoint)
            ? _origin : _pool.Resolve(_origin, selector, node.TcpConnectToEndpoint, Subscribe);
        if (connection.ActiveSettings?.Framing == TcpFraming.ModbusTcp)
            throw new InvalidOperationException("Modbus TCP 专用于 I/O 控制。流程接收数据请使用文本或 HEX 通道。");
        Subscribe(connection);
        var message = await ProjectWorkflowTcpTools.ReceiveAsync(_subscriptions[connection], selector, node.TcpMatch,
            pattern, node.TcpUseBuffered, null, token, connection == _origin ? first : null);
        _lastSender = connection;
        return message;
    }

    internal async Task<TcpSendReceipt> SendAsync(FlowNode node, FlowRunContext context, string payload, string selector, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (WorkflowTcpAddress.IsReply(node))
        {
            if (_lastSender is null || context.ReceivedPeerId is not Guid peerId || selector.Length == 0)
                throw new InvalidOperationException("尚未收到报文，无法回复。请先接收数据或由接收事件触发。");
            // A new socket may have reused a disconnected peer's IP and port. Never redirect its reply.
            return await _lastSender.WriteWorkflowAsync(payload, selector, node.TcpSendEnding, token, peerId);
        }
        var connection = _pool.Resolve(_origin, selector, node.TcpConnectToEndpoint, Subscribe);
        Subscribe(connection);
        if (node.TcpConnectToEndpoint || _pool.IsClient(connection)) await WaitForClientAsync(connection, token);
        return await connection.WriteWorkflowAsync(payload, selector, node.TcpSendEnding, token);
    }

    private static async Task WaitForClientAsync(TcpTriggerServer client, CancellationToken token)
    {
        if (client.Peers.Count > 0) return;
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Changed()
        {
            if (client.Peers.Count > 0) connected.TrySetResult();
            else if (!client.IsRunning) connected.TrySetException(new InvalidOperationException($"TCP 连接已停止。{client.Status}"));
        }
        client.StateChanged += Changed;
        try
        {
            Changed();
            await connected.Task.WaitAsync(token);
        }
        finally { client.StateChanged -= Changed; }
    }

    public void Dispose()
    {
        foreach (var subscription in _subscriptions.Values) subscription.Dispose();
        _subscriptions.Clear();
    }
}
