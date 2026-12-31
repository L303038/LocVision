using System.Net;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

// Each armed collection owns its outbound clients. The communication window owns the shared connection.
internal sealed class ReceiveEventConnections(TcpTriggerServer shared) : IDisposable
{
    private readonly Dictionary<IPEndPoint, TcpTriggerServer> _clients = [];
    private bool _disposed;
    private volatile TcpTriggerServer[] _observed = [];
    // The dashboard can read connection state while the workflow opens a new client.
    internal IReadOnlyList<TcpTriggerServer> Clients => _observed;

    internal event Action<TcpTriggerServer, TcpTriggerServer.TcpIncomingMessage>? Received;
    internal event Action<string>? StatusChanged;

    internal static IPEndPoint ParseEndpoint(string? value)
    {
        return IPEndPoint.Parse(WorkflowTcpAddress.Normalize(value, requirePort: true));
    }

    internal void Start(IEnumerable<FlowReceiveEvent> rules)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var endpoints = rules.Where(rule => rule.Enabled && rule.ConnectToEndpoint)
            .Select(rule => ParseEndpoint(rule.Endpoint)).Distinct().ToArray();
        foreach (var endpoint in endpoints) CheckDestination(endpoint);
        shared.MessageReceived += SharedMessage;
        foreach (var endpoint in endpoints) GetClient(endpoint);
    }

    private void CheckDestination(IPEndPoint endpoint)
    {
        if (WorkflowTcpAddress.ListenerConflict(shared.ActiveSettings, endpoint) is { } message)
            throw new InvalidOperationException(message);
    }

    internal IEnumerable<TcpTriggerServer> All => _clients.Values.Prepend(shared);
    internal bool IsClient(TcpTriggerServer connection) => connection != shared && _clients.ContainsValue(connection);

    private TcpTriggerServer GetClient(IPEndPoint endpoint, Action<TcpTriggerServer>? beforeConnect = null)
    {
        if (_clients.TryGetValue(endpoint, out var existing)) return existing;
        var client = new TcpTriggerServer(_ => Task.FromResult("")) { CheckBeforeConnect = () => CheckDestination(endpoint) };
        _clients.Add(endpoint, client);
        _observed = _clients.Values.ToArray();
        client.MessageReceived += frame => Received?.Invoke(client, frame);
        client.StateChanged += () => StatusChanged?.Invoke($"{endpoint} · {client.Status}");
        beforeConnect?.Invoke(client);
        _ = ConnectAsync(endpoint, client);
        return client;
    }

    internal TcpTriggerServer Resolve(TcpTriggerServer? origin, string selector, bool connect,
        Action<TcpTriggerServer>? beforeConnect = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        selector = WorkflowTcpAddress.Normalize(selector, connect);
        if (selector.Length == 0) return origin ?? shared;
        if (IPEndPoint.TryParse(selector, out var target) && target.Port > 0)
        {
            CheckDestination(target);
            if (origin is not null && origin.Peers.Any(p => TcpTriggerServer.MatchesEndpoint(selector, p.Endpoint))) return origin;
            if (_clients.TryGetValue(target, out var client)) return client;
            if (shared.Peers.Any(p => TcpTriggerServer.MatchesEndpoint(selector, p.Endpoint))) return shared;
            return connect ? GetClient(target, beforeConnect) : shared;
        }
        var matches = All.Where(c => c.Peers.Any(p => TcpTriggerServer.MatchesEndpoint(selector, p.Endpoint))).ToArray();
        if (matches.Length > 1)
            throw new InvalidOperationException($"同一 IP「{selector}」有多个连接，请指定远端端口或回复最近接收方。");
        return matches.FirstOrDefault() ?? origin ?? shared;
    }

    private async Task ConnectAsync(IPEndPoint endpoint, TcpTriggerServer client)
    {
        try
        {
            await client.StartAsync(new TcpCommunicationSettings(TcpRole.Client, endpoint.Address.ToString(),
                endpoint.Port, TcpFraming.Utf8Line, UseCrLf: false, AutoReconnect: true)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!_disposed) StatusChanged?.Invoke($"{endpoint} · 连接失败。{ex.Message}");
        }
    }

    private void SharedMessage(TcpTriggerServer.TcpIncomingMessage message) => Received?.Invoke(shared, message);

    internal Task<int> SendAsync(TcpTriggerServer? origin, string payload, string endpoint,
        FlowTcpSendEnding ending, CancellationToken token)
    {
        return Resolve(origin, endpoint, false).SendWorkflowAsync(payload, endpoint, ending, token);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _observed = [];
        shared.MessageReceived -= SharedMessage;
        Received = null;
        StatusChanged = null;
        foreach (var client in _clients.Values) client.Dispose();
    }
}

