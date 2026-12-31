using System.Buffers.Binary;
using System.IO;
using System.Net.Sockets;

namespace ZhongHao.Vision.Services;

internal enum IoArea { Coil = 1, Discrete = 2, Holding = 3, Input = 4 }
internal sealed record IoPoint(string Name, IoArea Area, ushort Address, int Bit = 0, bool Writable = false, bool Whole = false)
{
    internal bool Register => Area is IoArea.Input or IoArea.Holding;
    internal bool Output => Area is IoArea.Coil or IoArea.Holding;
    internal string Location => $"{AreaName(Area)} {Address}" + (Whole ? " · 整字" : Register ? "." + Bit : "");
    internal static string AreaName(IoArea kind) => kind switch
    {
        IoArea.Coil => "线圈", IoArea.Discrete => "离散输入", IoArea.Input => "输入寄存器",
        IoArea.Holding => "保持寄存器", _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
}

internal sealed class ModbusMap
{
    public string Host { get; set; } = "";
    public int Port { get; set; } = 502;
    public int Unit { get; set; } = 1;
    public int Interval { get; set; } = 400;
    public bool Reconnect { get; set; } = true;
    public List<IoPoint> Points { get; set; } =
    [
        new("工件到位", IoArea.Discrete, 0), new("转立到位", IoArea.Discrete, 1),
        new("分选到位", IoArea.Discrete, 2), new("设备就绪", IoArea.Input, 0, 0),
        new("视觉就绪", IoArea.Coil, 0), new("采图确认", IoArea.Coil, 1),
        new("检测完成", IoArea.Coil, 2), new("复拍请求", IoArea.Holding, 0, 0)
    ];

    internal void Validate(bool connecting = false)
    {
        if (connecting && Uri.CheckHostName(Host) is UriHostNameType.Unknown || Port is < 1 or > 65535
            || Unit is < 0 or > 255 || Interval is < 100 or > 60000)
            throw new ArgumentException("请核对主机、端口 1–65535、单元 ID 0–255、轮询间隔 100–60000 ms。");
        if (Points is not { Count: >= 1 and <= 256 }) throw new ArgumentException("请配置 1–256 个点位。");
        HashSet<string> locations = new(), names = new(StringComparer.OrdinalIgnoreCase);
        foreach (var p in Points)
        {
            if (string.IsNullOrWhiteSpace(p.Name) || !names.Add(p.Name.Trim()) || p.Name.Length > 64)
                throw new ArgumentException($"点位名称须唯一，长度 1–64。请检查「{p.Name}」。");
            if (!Enum.IsDefined(p.Area) || p.Bit is < 0 or > 15 || !p.Register && p.Bit != 0 || p.Whole && (!p.Register || p.Bit != 0) || p.Writable && !p.Output)
                throw new ArgumentException($"「{p.Name}」的类型、位号或写权限无效。");
            if (!locations.Add(p.Location)) throw new ArgumentException($"点位重复 · {p.Location}");
        }
    }
}

// A bit always uses FC22. Only a separately authorized whole word can use FC06.
internal sealed class OutputCancelled(string reason) : InvalidOperationException(reason);

internal sealed class ModbusIo : IDisposable
{
    private sealed record Range(IoArea Area, ushort Start, ushort Length, IoPoint[] Members);
    private readonly TcpClient? _socket;
    private ModbusChannel? _channel;
    private readonly ModbusMap _options;
    private readonly Range[] _ranges;
    private bool _disposed;
    internal ModbusIo(ModbusMap options, ModbusPeer? peer = null)
    {
        options.Validate(connecting: peer == null);
        _options = options;
        _ranges = Plan(options.Points).ToArray();
        if (peer == null) _socket = new TcpClient { NoDelay = true };
        else _channel = peer.Channel;
    }
    private ModbusChannel Channel => !_disposed && _channel is { Online: true } active ? active
        : throw new IOException("PLC 连接已断开。");

    private static IEnumerable<Range> Plan(List<IoPoint> points)
    {
        foreach (var area in points.GroupBy(p => p.Area))
        {
            var sorted = area.OrderBy(p => p.Address).ToArray();
            for (int i = 0; i < sorted.Length;)
            {
                int start = i++, first = sorted[start].Address;
                while (i < sorted.Length && sorted[i].Address <= sorted[i-1].Address + 1 &&
                       sorted[i].Address - first < (sorted[i].Register ? 125 : 2000)) i++;
                yield return new(area.Key, (ushort)first, (ushort)(sorted[i-1].Address - first + 1), sorted[start..i]);
            }
        }
    }

    internal async Task ConnectAsync(CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_socket == null) { _ = Channel; return; }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(3500);
        await _socket.ConnectAsync(_options.Host, _options.Port, timeout.Token).ConfigureAwait(false);
        _channel = new ModbusChannel(_socket);
        _ = _channel.ReceiveAsync(CancellationToken.None);
    }

    private static void Put(byte[] data, int index, ushort value) => BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(index), value);
    private static ushort Word(byte[] data, int index) => BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(index));

    private async Task<byte[]> Exchange(byte fn, ushort address, ushort value, CancellationToken token, ushort? mask = null)
    {
        var data = new byte[mask == null ? 12 : 14];
        Put(data, 4, (ushort)(data.Length - 6));
        data[6] = (byte)_options.Unit; data[7] = fn;
        Put(data, 8, address); Put(data, 10, value);
        if (mask is ushort bits) Put(data, 12, bits);
        byte[] pdu = await Channel.ExchangeAsync(data, token).ConfigureAwait(false);
        if (pdu[0] == (fn | 128))
            throw new IOException($"PLC 拒绝 FC{fn:D2}，地址 {address}，异常码 0x{pdu[1]:X2}。" +
                (fn == 22 ? "请核对 PLC 是否支持掩码写寄存器。" : ""));
        if (pdu[0] != fn || fn is 5 or 6 or 22 && !pdu.AsSpan().SequenceEqual(data.AsSpan(7)))
            throw new IOException("Modbus 功能码或写入回执不一致。");
        return pdu;
    }

    private async Task ReadBlock(Range range, Dictionary<IoPoint, ushort> values, CancellationToken token)
    {
        bool words = range.Area is IoArea.Input or IoArea.Holding;
        var data = await Exchange((byte)range.Area, range.Start, range.Length, token).ConfigureAwait(false);
        int size = words ? range.Length * 2 : (range.Length + 7) / 8;
        if (data.Length != size + 2 || data[1] != size) throw new IOException("PLC 返回的数据区长度异常。");
        foreach (var p in range.Members)
        {
            int i = p.Address - range.Start;
            if (words)
            {
                ushort word = Word(data, 2 + 2 * i);
                values[p] = p.Whole ? word : (ushort)((word >> p.Bit) & 1);
            }
            else values[p] = (ushort)((data[2 + i / 8] >> (i % 8)) & 1);
        }
    }

    internal async Task<Dictionary<IoPoint, ushort>> ReadAsync(CancellationToken token)
    {
        var gate = Channel.Gate;
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var result = new Dictionary<IoPoint, ushort>();
            foreach (var range in _ranges) await ReadBlock(range, result, token).ConfigureAwait(false);
            return result;
        }
        finally { gate.Release(); }
    }

    internal async Task WriteAsync(IoPoint point, ushort value, CancellationToken token, ushort expected)
    {
        if (!_options.Points.Contains(point) || !point.Output || !point.Writable)
            throw new InvalidOperationException("此点位没有开放写入。");
        if (!point.Whole && value > 1) throw new OutputCancelled("位输出只能写入 0 或 1。");
        var gate = Channel.Gate;
        if (!await gate.WaitAsync(300, token).ConfigureAwait(false))
            throw new OutputCancelled("通信忙，本次未发出写入指令。请核对点位后重试。");
        try
        {
            var single = new Range(point.Area, point.Address, 1, [point]);
            var before = new Dictionary<IoPoint, ushort>();
            await ReadBlock(single, before, token).ConfigureAwait(false);
            if (before[point] != expected) throw new OutputCancelled("PLC 点位已变化，本次未发出写入指令。");
            token.ThrowIfCancellationRequested();
            if (point.Area == IoArea.Coil)
                await Exchange(5, point.Address, (ushort)(value == 1 ? 0xFF00 : 0), token).ConfigureAwait(false);
            else if (point.Whole)
                await Exchange(6, point.Address, value, token).ConfigureAwait(false);
            else
            {
                ushort bit = (ushort)(1 << point.Bit);
                await Exchange(22, point.Address, (ushort)~bit, token, value == 1 ? bit : (ushort)0).ConfigureAwait(false);
            }
            var readback = new Dictionary<IoPoint, ushort>();
            await ReadBlock(single, readback, token).ConfigureAwait(false);
            if (readback[point] != value) throw new IOException("写入后读回状态不一致，请核对 PLC。");
        }
        finally { gate.Release(); }
    }

    // A shared channel belongs to the communication window, not the monitor.
    public void Dispose() { _disposed = true; _socket?.Dispose(); }
}
