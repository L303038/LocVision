using System.IO;
using System.Runtime.InteropServices;
using LocVision.Imaging;

namespace ZhongHao.Vision.Services.Cameras;

internal sealed class DahengCameraBackend : ICameraSdkBackend
{
    private const uint DiscoveryTimeoutMs = 1000;
    private const int OpenBySerialNumber = 0;
    private const int ExclusiveAccess = 4;

    public IReadOnlyList<CameraDevice> Discover()
    {
        using var lease = DahengGalaxyApi.Acquire();
        var api = lease.Api;
        // The device index and metadata belong to the SDK's current enumeration.
        lock (DahengGalaxyApi.DiscoveryGate)
        {
            DahengGalaxyApi.Check(api.Enumerate(out uint count, DiscoveryTimeoutMs), "搜索设备");
            if (count == 0) return [];

            int entrySize = Marshal.SizeOf<DahengGalaxyApi.DeviceBaseInfo>();
            int bytes = checked((int)count * entrySize);
            IntPtr buffer = Marshal.AllocHGlobal(bytes);
            try
            {
                nuint used = (nuint)bytes;
                DahengGalaxyApi.Check(api.ReadDevices(buffer, ref used), "读取设备信息");
                if (used > (nuint)bytes || used % (nuint)entrySize != 0)
                    throw new InvalidDataException("大恒 SDK 返回的设备信息长度异常。");
                var devices = new List<CameraDevice>();
                int entryCount = (int)(used / (nuint)entrySize);
                for (int index = 0; index < entryCount; index++)
                {
                    var device = Marshal.PtrToStructure<DahengGalaxyApi.DeviceBaseInfo>(IntPtr.Add(buffer, index * entrySize));
                    if (device.DeviceClass is not (DahengGalaxyApi.Usb2 or DahengGalaxyApi.GigE or DahengGalaxyApi.Usb3)
                        || string.IsNullOrWhiteSpace(device.Serial))
                        continue;
                    string serial = device.Serial.Trim();
                    string model = string.IsNullOrWhiteSpace(device.Model) ? "大恒相机" : device.Model.Trim();
                    string transport = device.DeviceClass == DahengGalaxyApi.GigE ? "GigE" : "USB";
                    string? ip = device.DeviceClass == DahengGalaxyApi.GigE && api.ReadDeviceIp((uint)index + 1, out var info) == 0
                        ? info.IpAddress?.Trim() : null;
                    string label = $"{model} [{serial}] · {transport}";
                    if (!string.IsNullOrWhiteSpace(ip)) label += $" · {ip}";
                    devices.Add(new CameraDevice(serial, label, string.IsNullOrWhiteSpace(ip) ? null : ip));
                }
                return devices;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
    }

    public ICameraSdkConnection Open(string deviceId, double exposureUs, double gain,CameraTrigger trigger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        var connection = new GalaxyConnection(DahengGalaxyApi.Acquire());
        try
        {
            connection.Open(deviceId.Trim(), exposureUs, gain,trigger);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private sealed class GalaxyConnection(DahengGalaxyApi.Lease lease) : ICameraSdkConnection
    {
        private const int IntFeature = 0x10000000;
        private const int FloatFeature = 0x20000000;
        private const int EnumFeature = 0x30000000;
        private const int CommandFeature = 0x70000000;
        private const int PixelFormat = EnumFeature | 1014;
        private const int PayloadSize = IntFeature | 2000;
        private const int PacketSize = IntFeature | 2006;
        private const int AcquisitionMode = EnumFeature | 3000;
        private const int AcquisitionStart = CommandFeature | 3001;
        private const int AcquisitionStop = CommandFeature | 3002;
        private const int TriggerMode = EnumFeature | 3005;
        private const int TriggerSoftware = CommandFeature | 3006;
        private const int TriggerActivation = EnumFeature | 3007;
        private const int ExposureTime = FloatFeature | 3009;
        private const int ExposureAuto = EnumFeature | 3010;
        private const int TriggerSource = EnumFeature | 3013;
        private const int ExposureMode = EnumFeature | 3014;
        private const int TriggerSelector = EnumFeature | 3015;
        private const int GainAuto = EnumFeature | 5000;
        private const int GainSelector = EnumFeature | 5001;
        private const int Gain = FloatFeature | 5011;

        private const int Mono8 = 0x01080001;
        private const int BayerGr8 = 0x01080008;
        private const int BayerRg8 = 0x01080009;
        private const int BayerGb8 = 0x0108000A;
        private const int BayerBg8 = 0x0108000B;
        private const int Rgb8 = 0x02180014;
        private const int Bgr8 = 0x02180015;

        private readonly object _gate = new();
        private DahengGalaxyApi Api => lease.Api;
        private IntPtr _handle;
        private IntPtr _raw;
        private IntPtr _rgb;
        private int _rawSize;
        private int _rgbSize;
        private uint _timeoutMs = 3000;
        private bool _streaming;
        private CameraTrigger _trigger;
        private ulong? _frameNumber;
        public string FrameNumber => _frameNumber?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "";

        internal void Open(string serial, double exposureUs, double gain,CameraTrigger trigger)
        {
            var parameters = new DahengGalaxyApi.OpenParameters
            {
                Content = Marshal.StringToCoTaskMemAnsi(serial),
                OpenMode = OpenBySerialNumber,
                AccessMode = ExclusiveAccess
            };
            try
            {
                lock (DahengGalaxyApi.DiscoveryGate)
                {
                    DahengGalaxyApi.Check(Api.Enumerate(out _, DiscoveryTimeoutMs), "刷新设备列表");
                    DahengGalaxyApi.Check(Api.Open(ref parameters, out _handle), "连接设备");
                }
            }
            finally { Marshal.FreeCoTaskMem(parameters.Content); }

            if (_handle == IntPtr.Zero) throw new IOException("大恒 SDK 未返回有效的相机连接。");
            _trigger=trigger;
            ConfigureTrigger();
            ConfigureFormat();
            if (Writable(PacketSize) && Api.OptimalPacketSize is { } packetSize
                && packetSize(_handle, out uint bytes) == 0 && bytes > 0)
                Api.SetInt(_handle, PacketSize, bytes);
            if (double.IsFinite(exposureUs) && exposureUs > 0)
            {
                SetOptionalEnum(ExposureMode, 1, "设置定时曝光");
                SetOptionalEnum(ExposureAuto, 0, "关闭自动曝光");
                exposureUs = SetFloat(ExposureTime, exposureUs, "曝光时间");
                _timeoutMs = (uint)Math.Clamp(Math.Ceiling(exposureUs / 1000) + 2000, 3000, 60000);
            }
            if (double.IsFinite(gain))
            {
                SetOptionalEnum(GainAuto, 0, "关闭自动增益");
                SetOptionalEnum(GainSelector, 0, "设置全通道增益");
                SetFloat(Gain, gain, "增益");
            }

            DahengGalaxyApi.Check(Api.GetInt(_handle, PayloadSize, out long payload), "读取采集缓冲区大小");
            if (payload <= 0 || payload > int.MaxValue) throw new IOException($"大恒相机返回了无效的采集缓冲区大小 {payload}。");
            _rawSize = (int)payload;
            _raw = Marshal.AllocHGlobal(_rawSize);
            DahengGalaxyApi.Check(Api.Command(_handle, AcquisitionStart), "启动图像采集");
            _streaming = true;
        }

        public void SetExposure(double exposureUs)
        {
            lock (_gate)
            {
                if (!Writable(ExposureTime)) throw new InvalidOperationException("当前相机不支持在采集时调整曝光。");
                double applied = SetFloat(ExposureTime, exposureUs, "点位曝光");
                _timeoutMs = (uint)Math.Clamp(Math.Ceiling(applied / 1000) + 2000, 3000, 60000);
            }
        }

        public VisionObject GrabImage(CancellationToken token)
        {
            lock (_gate)
            {
                if (!_streaming) throw new InvalidOperationException("请先连接大恒相机。");
                token.ThrowIfCancellationRequested();
                if(!_trigger.Hardware)
                {
                    DahengGalaxyApi.Check(Api.Flush(_handle),"软触发前清空待取图像");
                    DahengGalaxyApi.Check(Api.Command(_handle,TriggerSoftware),"发送软触发");
                }
                var frame=new DahengGalaxyApi.Frame();
                _trigger.WaitForFrame(token,_timeoutMs,ms=>
                {
                    frame=new DahengGalaxyApi.Frame { Buffer=_raw,ImageSize=_rawSize };
                    int status=Api.Capture(_handle,ref frame,ms);
                    if(status==DahengGalaxyApi.TimeoutStatus) return false;
                    DahengGalaxyApi.Check(status,"采图");
                    return true;
                },()=>DahengGalaxyApi.Check(Api.GetInt(_handle,PayloadSize,out _),"检查相机连接"));
                token.ThrowIfCancellationRequested();
                if(_trigger.Hardware && frame.FrameId!=0 && frame.FrameId==_frameNumber)
                    throw new InvalidDataException($"大恒相机收到重复帧 {frame.FrameId}。");
                _frameNumber=frame.FrameId;
                if (frame.Status != 0) throw new IOException($"大恒相机返回不完整图像（帧状态 {frame.Status}）。");
                if (frame.Width <= 0 || frame.Height <= 0 || frame.Buffer != _raw || frame.ImageSize > _rawSize)
                    throw new InvalidDataException("大恒相机返回了无效的图像缓冲区。");

                int pixels = checked(frame.Width * frame.Height);
                if (frame.PixelFormat == Mono8 && frame.ImageSize >= pixels)
                    return SdkImage.FromMono8(_raw, frame.Width, frame.Height);

                int colorSize = checked(pixels * 3);
                if (frame.PixelFormat is Rgb8 or Bgr8 && frame.ImageSize >= colorSize)
                    return SdkImage.FromRgb24(_raw, frame.Width, frame.Height, blueFirst: frame.PixelFormat == Bgr8);

                int bayerPattern = frame.PixelFormat switch
                {
                    BayerRg8 => 1,
                    BayerGb8 => 2,
                    BayerGr8 => 3,
                    BayerBg8 => 4,
                    _ => 0
                };
                if (bayerPattern != 0 && frame.ImageSize >= pixels)
                {
                    if (_rgbSize < colorSize)
                    {
                        _rgb = _rgb == IntPtr.Zero ? Marshal.AllocHGlobal(colorSize) : Marshal.ReAllocHGlobal(_rgb, (IntPtr)colorSize);
                        _rgbSize = colorSize;
                    }
                    Api.ConvertBayer(_raw, _rgb, frame.Width, frame.Height, bayerPattern);
                    return SdkImage.FromRgb24(_rgb, frame.Width, frame.Height);
                }
                throw new InvalidDataException($"大恒相机像素格式 0x{frame.PixelFormat:X8} 或帧长度无法处理。请在 GalaxyView 中选择 Mono8、Bayer8 或 RGB8。");
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_streaming) Api.Command(_handle, AcquisitionStop);
                _streaming = false;
                if (_handle != IntPtr.Zero) Api.Close(_handle);
                _handle = IntPtr.Zero;
                if (_raw != IntPtr.Zero) Marshal.FreeHGlobal(_raw);
                if (_rgb != IntPtr.Zero) Marshal.FreeHGlobal(_rgb);
                _raw = _rgb = IntPtr.Zero;
                lease.Dispose();
            }
        }

        private void ConfigureTrigger()
        {
            SetOptionalEnum(AcquisitionMode, 2, "设置连续采集");
            if(!Implemented(TriggerMode) || !Implemented(TriggerSource))
                throw new InvalidOperationException("此相机没有可配置的帧触发模式或触发源。");
            SetOptionalEnum(TriggerSelector,1,"选择帧触发");
            DahengGalaxyApi.Check(Api.SetEnum(_handle,TriggerMode,1),"启用帧触发");
            DahengGalaxyApi.Check(Api.SetEnum(_handle,TriggerSource,_trigger.Hardware ? _trigger.Line+1 : 0),
                $"选择触发源 {_trigger.Input}");
            if(_trigger.Hardware)
                DahengGalaxyApi.Check(Api.SetEnum(_handle,TriggerActivation,_trigger.Falling ? 0 : 1),"设置触发沿");
            else if(!Implemented(TriggerSoftware))
                throw new InvalidOperationException("此相机不支持发送软件触发命令。");
        }

        private void ConfigureFormat()
        {
            DahengGalaxyApi.Check(Api.GetEnum(_handle, PixelFormat, out long current), "读取像素格式");
            long supported = current switch
            {
                Mono8 or BayerGr8 or BayerRg8 or BayerGb8 or BayerBg8 or Rgb8 or Bgr8 => current,
                0x01100003 or 0x010C0004 or 0x01100005 or 0x010C0006 or 0x01100007 or 0x01100025 or 0x010A0046 or 0x010C0047 => Mono8,
                0x0110000C or 0x01100010 or 0x010C0026 or 0x010C002A or 0x0110002E => BayerGr8,
                0x0110000D or 0x01100011 or 0x010C0027 or 0x010C002B or 0x0110002F => BayerRg8,
                0x0110000E or 0x01100012 or 0x010C0028 or 0x010C002C or 0x01100030 => BayerGb8,
                0x0110000F or 0x01100013 or 0x010C0029 or 0x010C002D or 0x01100031 => BayerBg8,
                _ => throw new NotSupportedException($"大恒相机像素格式 0x{current:X8} 未适配。请在 GalaxyView 中选择 Mono8、Bayer8 或 RGB8。")
            };
            if (supported != current)
                DahengGalaxyApi.Check(Api.SetEnum(_handle, PixelFormat, supported), "设置 8 位像素格式");
        }

        private bool Implemented(int feature) => Api.IsImplemented(_handle, feature, out bool available) == 0 && available;

        private bool Writable(int feature) => Api.IsWritable(_handle, feature, out bool writable) == 0 && writable;

        private void SetOptionalEnum(int feature, long value, string operation)
        {
            if (Writable(feature)) DahengGalaxyApi.Check(Api.SetEnum(_handle, feature, value), operation);
        }

        private double SetFloat(int feature, double value, string name)
        {
            if (!Writable(feature)) return value;
            DahengGalaxyApi.Check(Api.GetFloatRange(_handle, feature, out var range), $"读取{name}范围");
            value = Math.Clamp(value, range.Min, range.Max);
            if (range.HasStep != 0 && double.IsFinite(range.Step) && range.Step > 0)
                value = Math.Clamp(range.Min + Math.Round((value - range.Min) / range.Step) * range.Step, range.Min, range.Max);
            DahengGalaxyApi.Check(Api.SetFloat(_handle, feature, value), $"设置{name}");
            return value;
        }
    }
}
