using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace ZhongHao.Vision.Services;

internal enum TcpRole { Server, Client }
internal enum TcpFraming { Utf8Line, HexBytes, ModbusTcp, Utf8Idle }
internal enum TcpConnectionState { Stopped, Listening, Connecting, Connected, WaitingToReconnect, Reconnecting, Failed }

internal sealed record TcpCommunicationSettings(
    TcpRole Role = TcpRole.Server,
    string Host = "0.0.0.0",
    int Port = 5020,
    TcpFraming Framing = TcpFraming.Utf8Line,
    bool UseCrLf = true,
    bool RespondToTriggers = false,
    bool AutoReconnect = true,
    int ReconnectDelayMs = 2000,
    int MaxReconnectAttempts = 0)
{
    private static string SettingsPath => Path.Combine(App.DataRoot, "Workspace", "tcp-communication.json");

    internal static TcpCommunicationSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var settings = JsonSerializer.Deserialize<TcpCommunicationSettings>(File.ReadAllText(SettingsPath)) ?? new();
                settings.Validate();
                return settings;
            }
        }
        catch (Exception ex) { AppLog.Warning($"读取通信设置失败：{ex.Message}"); }
        return new();
    }

    internal void Save()
    {
        string path = SettingsPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    internal string LineEnding => UseCrLf ? "\r\n" : "\n";

    internal void Validate()
    {
        if (Port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(Port), "端口需在 1 至 65535 之间。");
        if (string.IsNullOrWhiteSpace(Host)) throw new ArgumentException("请填写 IP 地址或主机名。");
        if (Role == TcpRole.Server && !IPAddress.TryParse(Host, out _))
            throw new ArgumentException("监听地址需填写本机 IP，监听所有 IPv4 网卡时可填 0.0.0.0。");
        if (Role == TcpRole.Client && IPAddress.TryParse(Host, out var address)
            && (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)))
            throw new ArgumentException("客户端请填写服务端的具体 IP 地址，同一台电脑可用 127.0.0.1。");
        if (!Enum.IsDefined(Role) || !Enum.IsDefined(Framing))
            throw new ArgumentException("当前通信模式无效。");
        if (Framing == TcpFraming.Utf8Idle && RespondToTriggers)
            throw new ArgumentException("空闲分帧不能执行远端触发命令，请改用 UTF-8 行文本。");
        if (Framing == TcpFraming.ModbusTcp && RespondToTriggers)
            throw new ArgumentException("Modbus TCP 连接不能接收文本触发命令。");
        if (Role == TcpRole.Client && AutoReconnect && ReconnectDelayMs is < 100 or > 60_000)
            throw new ArgumentOutOfRangeException(nameof(ReconnectDelayMs), "重连间隔需在 100 至 60000 毫秒之间。");
        if (Role == TcpRole.Client && AutoReconnect && MaxReconnectAttempts is < 0 or > 1000)
            throw new ArgumentOutOfRangeException(nameof(MaxReconnectAttempts), "最大重试次数需在 0 至 1000 之间，0 表示持续重试。");
    }

    internal string DescribeStartFailure(Exception error)
    {
        string endpoint = IPAddress.TryParse(Host, out var address) ? new IPEndPoint(address, Port).ToString() : $"{Host}:{Port}";
        if (error is TimeoutException)
            return $"连接 {endpoint} 超时。请核对服务端地址、端口和网络连通性，并确认服务端已开启监听。";
        if (error is SocketException socket)
        {
            return socket.SocketErrorCode switch
            {
                SocketError.AddressAlreadyInUse when Role == TcpRole.Server =>
                    $"无法监听 {endpoint}，本机端口已被占用。若对接软件已在该端口监听，本软件请选择客户端。也可由一端先在空闲端口监听，另一端连接同一端口。",
                SocketError.ConnectionRefused =>
                    $"对端拒绝连接 {endpoint}。请先在对接软件启动 TCP 服务端，并确认监听地址和端口与此处一致。127.0.0.1 仅用于同一台电脑。",
                SocketError.AddressNotAvailable when Role == TcpRole.Server =>
                    $"本机没有可用于监听 {endpoint} 的地址。请填写本机网卡 IP，或用 0.0.0.0 监听全部 IPv4 网卡。",
                SocketError.HostNotFound or SocketError.NoData =>
                    $"找不到服务端 {Host}。请核对主机名，或直接填写服务端 IP。",
                SocketError.NetworkUnreachable or SocketError.HostUnreachable =>
                    $"无法到达 {endpoint}。请确认两台设备的网络可达，并填写服务端的实际 IP。",
                SocketError.AccessDenied when Role == TcpRole.Server =>
                    $"系统拒绝监听 {endpoint}。请检查该端口是否被系统保留，或与对端一起换用空闲端口。",
                _ => $"TCP {endpoint} 启动失败（{socket.SocketErrorCode}）：{socket.Message}"
            };
        }
        return $"通信启动失败：{error.Message}";
    }
}

internal sealed record TcpPeerInfo(Guid Id, string Endpoint);
internal sealed record TcpTrafficRecord(DateTime Time, string Direction, string Endpoint, string Payload)
{
    internal Guid? PeerId { get; init; }
    internal bool Truncated { get; init; }
}
