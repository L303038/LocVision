using System.IO;

namespace ZhongHao.Vision.Services;

// The public TCP session can itself be Modbus. Additional outbound PLC
// sessions let a text trigger connection remain active alongside several PLCs.
// Configuration is edited on the UI thread. Events only schedule UI refreshes.
internal sealed class PlcConnections : IDisposable
{
    internal sealed record Address(string Name, string Host, int Port, int Unit)
    {
        internal TcpCommunicationSettings Settings => new(TcpRole.Client, Host, Port, TcpFraming.ModbusTcp, AutoReconnect: true);
        internal void Validate()
        {
            if (Name.Length is < 1 or > 48 || Name.Any(char.IsControl)) throw new ArgumentException("设备名需为 1–48 个字符。");
            if (Uri.CheckHostName(Host) is UriHostNameType.Unknown || Unit is < 0 or > 255)
                throw new ArgumentException("请核对 PLC 地址及单元 ID（0–255）。");
            Settings.Validate();
        }
    }

    internal sealed record Device(Address Address, TcpTriggerServer Service);
    private static string FilePath => Path.Combine(App.DataRoot, "Workspace", "plc-connections.json");
    private readonly TcpTriggerServer _main;
    private readonly List<Device> _devices = [];
    internal IReadOnlyList<Device> Devices => _devices;
    internal string? LoadError { get; }
    internal event Action? Changed;
    internal ModbusPeer[] Online => _main.ModbusPeers.Concat(_devices.SelectMany(device =>
        device.Service.ModbusPeers.Select(peer => peer with
        {
            Label = device.Address.Name, SuggestedUnit = device.Address.Unit
        }))).ToArray();
    internal bool HasOtherProtocol => _main.ActiveSettings is { Framing: not TcpFraming.ModbusTcp };

    internal PlcConnections(TcpTriggerServer main)
    {
        _main = main;
        main.StateChanged += Notify;
        try
        {
            var saved = OperatorOptions.Read<List<Address>>(FilePath);
            foreach (var item in saved) { item.Validate(); Attach(item); }
        }
        catch (Exception ex)
        {
            LoadError = "读取 PLC 连接列表失败，请检查 " + FilePath + "。" + ex.Message;
            AppLog.Warning(LoadError);
        }
    }

    private Device Attach(Address address)
    {
        var device = new Device(address, new TcpTriggerServer(_ => Task.FromResult("")));
        device.Service.StateChanged += Notify;
        _devices.Add(device);
        return device;
    }

    internal Device Add(Address address)
    {
        if (LoadError != null) throw new InvalidDataException(LoadError);
        address.Validate();
        if (_devices.Exists(d => string.Equals(d.Address.Name, address.Name, StringComparison.OrdinalIgnoreCase)
            || d.Address.Port == address.Port && string.Equals(d.Address.Host, address.Host, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("设备名或主机与端口已在列表中。");
        if (_devices.Count >= 64) throw new InvalidOperationException("最多保存 64 台 PLC。");
        OperatorOptions.Save(FilePath, _devices.Select(d => d.Address).Append(address).ToArray());
        var device = Attach(address);
        Notify();
        return device;
    }

    internal Task ConnectAsync(Device device)
    {
        if (!_devices.Contains(device)) throw new InvalidOperationException("设备设置已删除。");
        if (_main.ActiveSettings is { Role: TcpRole.Client, Framing: TcpFraming.ModbusTcp } active &&
            device.Address.Port == active.Port && device.Address.Host.Equals(active.Host, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("此 PLC 已在公共通信中配置，请直接在 I/O 控制中选择。");
        return device.Service.StartAsync(device.Address.Settings);
    }

    internal void Remove(Device device)
    {
        if (LoadError != null) throw new InvalidDataException(LoadError);
        if (device.Service.IsRunning) throw new InvalidOperationException("请先断开该设备。");
        OperatorOptions.Save(FilePath, _devices.Where(d => d != device).Select(d => d.Address).ToArray());
        _devices.Remove(device);
        device.Service.StateChanged -= Notify;
        device.Service.Dispose();
        Notify();
    }

    private void Notify() => Changed?.Invoke();
    public void Dispose()
    {
        _main.StateChanged -= Notify;
        foreach (var device in _devices)
        {
            device.Service.StateChanged -= Notify;
            device.Service.Dispose();
        }
    }
}
