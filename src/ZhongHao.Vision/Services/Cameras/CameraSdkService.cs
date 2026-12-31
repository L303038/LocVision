using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using LocVision.Imaging;

namespace ZhongHao.Vision.Services.Cameras;

public sealed record CameraDevice(string Id, string Label, string? IpAddress = null);

internal interface ICameraSdkBackend
{
    IReadOnlyList<CameraDevice> Discover();
    ICameraSdkConnection Open(string deviceId, double exposureUs, double gain, CameraTrigger trigger);
}

internal interface ICameraSdkConnection : IDisposable
{
    VisionObject GrabImage(CancellationToken token);
    string FrameNumber => "";
    void SetExposure(double exposureUs);
}

internal sealed class CameraSdkService(ICameraSdkBackend? backend = null) : IDisposable
{
    internal const string Hikrobot = "海康机器人（MVS）";
    internal const string OptGigE = "奥普特 OPT（GigE · MVS 兼容）";
    internal const string Daheng = "大恒图像（Galaxy）";

    private readonly object _gate = new();
    private ICameraSdkConnection? _connection;
    private readonly SemaphoreSlim _capture=new(1,1);
    private CancellationTokenSource? _lifetime;
    private CameraTrigger _trigger;
    private string _lastFrame="";
    private double _defaultExposure;
    private double _currentExposure;
    private bool _disposed;
    private string _description = "相机未连接";

    internal string FrameNumber { get { lock (_gate) return _lastFrame; } }
    public bool IsConnected { get { lock (_gate) return _connection is not null; } }
    public string DeviceDescription { get { lock (_gate) return _description; } }

    public static IReadOnlyList<CameraDevice> Discover(string brand)
    {
        var devices = GetBackend(brand).Discover();
        var networks = NetworkInterface.GetAllNetworkInterfaces()
            .Where(nic => nic.OperationalStatus == OperationalStatus.Up && nic.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(nic => nic.GetIPProperties().UnicastAddresses)
            .Where(address => address.Address.AddressFamily == AddressFamily.InterNetwork && address.IPv4Mask is not null)
            .Select(address => (address.Address, address.IPv4Mask!)).ToArray();
        return devices.Where(device =>
            string.IsNullOrWhiteSpace(device.IpAddress) ||
            (IPAddress.TryParse(device.IpAddress, out var ip) && networks.Any(network => InSubnet(ip, network.Item1, network.Item2))))
            .ToArray();
    }

    internal static bool InSubnet(IPAddress device, IPAddress local, IPAddress mask)
    {
        if (device.AddressFamily != AddressFamily.InterNetwork || local.AddressFamily != AddressFamily.InterNetwork
            || mask.AddressFamily != AddressFamily.InterNetwork || device.Equals(IPAddress.Any) || mask.Equals(IPAddress.Any))
            return false;
        byte[] a = device.GetAddressBytes(), b = local.GetAddressBytes(), m = mask.GetAddressBytes();
        for (int i = 0; i < a.Length; i++)
            if ((a[i] & m[i]) != (b[i] & m[i])) return false;
        return true;
    }

    public void Connect(string brand, string deviceId, double exposureUs, double gain, CameraTrigger trigger=default)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            throw new InvalidOperationException("请先搜索设备并选择要连接的相机。");
        if (!double.IsFinite(exposureUs) || exposureUs <= 0 || !double.IsFinite(gain))
            throw new ArgumentException("请填写有效的曝光时间和增益。");
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_connection is not null) throw new InvalidOperationException("请先断开当前相机。");
            _connection = (backend ?? GetBackend(brand)).Open(deviceId, exposureUs, gain,trigger);
            _trigger=trigger;
            _lifetime=new CancellationTokenSource();
            _lastFrame="";
            _defaultExposure = _currentExposure = exposureUs;
            _description = $"{brand} / {deviceId} · {trigger.Description}";
        }
    }

    public VisionObject GrabImage() => GrabImage(null);

    internal VisionObject GrabImage(double? exposureUs,CancellationToken token=default,CameraTrigger? expected=null)
        => GrabImage(exposureUs,token,expected,out _);

    internal VisionObject GrabImage(double? exposureUs,CancellationToken token,CameraTrigger? expected,out string deviceFrame)
    {
        ICameraSdkConnection connection;
        CancellationTokenSource linked;
        lock (_gate)
        {
            connection=_connection ?? throw new InvalidOperationException("实时相机尚未连接，请在「相机与数据」中连接。");
            if (expected!=null && expected!=_trigger)
                throw new InvalidOperationException("触发配置已改变，请断开相机并重新连接。");
            linked=CancellationTokenSource.CreateLinkedTokenSource(token,_lifetime!.Token);
        }
        using(linked)
        {
            _capture.Wait(linked.Token);
            try
            {
                linked.Token.ThrowIfCancellationRequested();
                double requested=exposureUs ?? _defaultExposure;
                if (!double.IsFinite(requested) || requested <= 0 || requested > 60_000_000)
                    throw new ArgumentOutOfRangeException(nameof(exposureUs), "采集曝光须在 0 到 60,000,000 微秒之间。");
                if(requested!=_currentExposure)
                {
                    connection.SetExposure(requested);
                    _currentExposure=requested;
                }
                var frame=connection.GrabImage(linked.Token);
                try
                {
                    linked.Token.ThrowIfCancellationRequested();
                    lock(_gate)
                    {
                        linked.Token.ThrowIfCancellationRequested();
                        deviceFrame=_lastFrame=connection.FrameNumber;
                    }
                    return frame;
                }
                catch { frame.Dispose();throw; }
            }
            finally { _capture.Release(); }
        }
    }

    public void Disconnect()
    {
        ICameraSdkConnection? previous;
        CancellationTokenSource? lifetime;
        lock(_gate)
        {
            previous=_connection;
            lifetime=_lifetime;
            _lifetime=null;
            _connection=null;
            _description="相机未连接";
            _lastFrame="";
            lifetime?.Cancel();
        }
        if(previous==null) return;
        _capture.Wait();
        try { previous.Dispose(); }
        finally { lifetime?.Dispose();_capture.Release(); }
    }

    public void Dispose()
    {
        lock(_gate) _disposed=true;
        Disconnect();
    }

    private static ICameraSdkBackend GetBackend(string brand) => brand switch
    {
        Hikrobot => new HikrobotCameraBackend(),
        OptGigE => new HikrobotCameraBackend(optGigE: true),
        Daheng => new DahengCameraBackend(),
        _ => throw new InvalidOperationException("请选择支持的相机品牌。")
    };
}

internal static class SdkImage
{
    public static VisionObject FromMono8(IntPtr pixels, int width, int height)
    {
        Validate(pixels, width, height);
        VisionOps.GenImage1(out VisionObject image, "byte", width, height, pixels.ToInt64());
        return image;
    }

    public static VisionObject FromRgb24(IntPtr pixels, int width, int height, bool blueFirst = false)
    {
        Validate(pixels, width, height);
        VisionOps.GenImageInterleaved(out VisionObject image, pixels.ToInt64(), blueFirst ? "bgr" : "rgb", width,
            height, -1, "byte", width, height, 0, 0, -1, 0);
        return image;
    }

    private static void Validate(IntPtr pixels, int width, int height)
    {
        if (pixels == IntPtr.Zero || width <= 0 || height <= 0)
            throw new ArgumentException("相机 SDK 返回的图像缓冲区或尺寸无效。");
    }
}
