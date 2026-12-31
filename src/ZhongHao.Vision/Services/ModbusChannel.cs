using System.Buffers.Binary;
using System.IO;
using System.Net.Sockets;

namespace ZhongHao.Vision.Services;

// A physical connection has exactly one MBAP reader and one transaction sequence.
// The outer gate also keeps a write's precheck, command and readback together.
internal sealed class ModbusChannel(TcpClient client, Action<bool, byte[]>? trace = null)
{
    private sealed record Pending(ushort Id, byte Unit, TaskCompletionSource<byte[]> Reply);
    private readonly NetworkStream _stream = client.GetStream();
    private readonly object _sync = new();
    private Pending? _pending;
    private Exception? _failure;
    private ushort _transaction;
    internal SemaphoreSlim Gate { get; } = new(1, 1);
    internal bool Online { get { lock (_sync) return _failure == null; } }

    internal async Task<Exception?> ReceiveAsync(CancellationToken token)
    {
        try
        {
            byte[] header = new byte[7];
            while (true)
            {
                await _stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
                int n = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4)) - 1;
                if (BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2)) != 0 || n is < 2 or > 253)
                    throw new IOException("Modbus 响应协议标识或长度不正确。");
                Pending active;
                lock (_sync)
                {
                    active = _pending ?? throw new IOException("收到未请求的 Modbus 报文，请确认对端能响应读写请求。");
                    if (BinaryPrimitives.ReadUInt16BigEndian(header) != active.Id || header[6] != active.Unit)
                        throw new IOException("Modbus 响应事务号或单元 ID 不匹配。");
                }
                var pdu = new byte[n];
                await _stream.ReadExactlyAsync(pdu, token).ConfigureAwait(false);
                trace?.Invoke(false, [..header, ..pdu]);
                lock (_sync)
                {
                    _pending = null;
                    active.Reply.TrySetResult(pdu);
                }
            }
        }
        catch (Exception ex)
        {
            Fail(ex);
            return token.IsCancellationRequested || ex is EndOfStreamException ? null : ex;
        }
    }

    internal async Task<byte[]> ExchangeAsync(byte[] data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Pending pending;
        lock (_sync)
        {
            if (_failure != null) throw new IOException("原 PLC 连接已断开，请重新选择。", _failure);
            if (_pending != null) throw new InvalidOperationException("当前 PLC 仍有请求在等待响应。");
            pending = _pending = new(++_transaction, data[6], new(TaskCreationOptions.RunContinuationsAsynchronously));
        }
        BinaryPrimitives.WriteUInt16BigEndian(data, pending.Id);
        // Once sent, drain this reply even if monitoring is stopped. Detaching
        // the panel must not leave a stale response in the shared session.
        using var timeout = new CancellationTokenSource(2000);
        try
        {
            await _stream.WriteAsync(data, timeout.Token).ConfigureAwait(false);
            trace?.Invoke(true, data);
            return await pending.Reply.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Fail(ex);
            _ = pending.Reply.Task.Exception;
            if (ex is OperationCanceledException) throw new TimeoutException("等待 PLC 响应超时，未重发指令。", ex);
            throw;
        }
    }

    private void Fail(Exception error)
    {
        lock (_sync)
        {
            if (_failure != null) return;
            _failure = error;
            _pending?.Reply.TrySetException(error is IOException ? error : new IOException("PLC 连接已中断。", error));
            _pending = null;
        }
        client.Dispose();
    }
}

internal sealed record ModbusPeer(Guid Id, string Endpoint, ModbusChannel Channel, string Label, int? SuggestedUnit = null)
{
    public string Display => string.IsNullOrEmpty(Label) ? Endpoint : $"{Label} · {Endpoint}";
}
