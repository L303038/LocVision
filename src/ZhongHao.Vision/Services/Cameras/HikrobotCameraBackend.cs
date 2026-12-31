using System.IO;
using System.Runtime.InteropServices;
using LocVision.Imaging;

namespace ZhongHao.Vision.Services.Cameras;

internal sealed class HikrobotCameraBackend(bool optGigE = false) : ICameraSdkBackend
{
    private const uint ExclusiveAccess = 1;
    private const uint OneByOne = 0;
    private static readonly object EnumerationLock = new();
    private static HikrobotNative? _sdk;

    public IReadOnlyList<CameraDevice> Discover()
    {
        // 下次枚举前只保留已复制的设备标识，SDK 的设备指针不能跨枚举使用。
        lock (EnumerationLock)
        {
            var sdk = _sdk ??= HikrobotNative.Load();
            return Enumerate(sdk).Select(d => d.Device).DistinctBy(d => d.Id).ToArray();
        }
    }

    public ICameraSdkConnection Open(string deviceId, double exposureUs, double gain,CameraTrigger trigger)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) throw new InvalidOperationException("请先搜索并选择要连接的相机。");
        if (!double.IsFinite(exposureUs) || exposureUs <= 0 || exposureUs > float.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(exposureUs), "曝光时间应为有效的正数（μs）。");
        if (!double.IsFinite(gain) || Math.Abs(gain) > float.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(gain), "增益应为有效的数值。");

        HikrobotNative sdk;
        DeviceEntry device;
        IntPtr handle = IntPtr.Zero;
        lock (EnumerationLock)
        {
            sdk = _sdk ??= HikrobotNative.Load();
            var devices = Enumerate(sdk);
            string query = deviceId.Trim();
            var candidates = devices.Where(d => string.Equals(d.Device.Id, query, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (candidates.Length == 0)
            {
                candidates = devices.Where(d => string.Equals(d.Key, query, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(d.Device.IpAddress, query, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (candidates.Select(d => d.Device.Id).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any())
                    throw new InvalidOperationException("该序列号或 IP 对应多个相机，请在搜索结果中选择具体设备。");
            }
            if (candidates.Length == 0)
                throw new InvalidOperationException(optGigE
                    ? "MVS 未枚举到匹配的 OPT GigE 设备。请核对网段、厂商标识和 SDK 兼容性。"
                    : "海康 MVS 未找到选中的设备，请确认连接后重新搜索。");
            // 同一个 GigE 相机经过多个传输层枚举时，优先使用厂商直连条目。
            device = candidates.FirstOrDefault(d => d.Transport == HikrobotNative.GigE) ?? candidates[0];
            int status = sdk.CreateHandle(out handle, device.Pointer);
            if (status != 0 && handle != IntPtr.Zero) sdk.DestroyHandle(handle);
            HikrobotNative.Check(status, "创建设备句柄");
        }

        bool opened = false, grabbing = false;
        try
        {
            HikrobotNative.Check(sdk.OpenHandle(handle, ExclusiveAccess, 0), "连接设备");
            opened = true;
            if (device.Transport == HikrobotNative.GigE)
            {
                int packetSize = sdk.GetOptimalPacketSize(handle);
                if (packetSize > 0) sdk.SetIntValue(handle, "GevSCPSPacketSize", packetSize);
            }

            sdk.SetEnumValue(handle, "ExposureAuto", "Off");
            sdk.SetEnumValue(handle, "GainAuto", "Off");
            SetParameter("ExposureTime", (float)exposureUs);
            SetParameter("Gain", (float)gain);

            ConfigureTrigger(sdk,handle,trigger);
            if(trigger.Hardware) HikrobotNative.Check(sdk.SetGrabStrategy(handle,OneByOne),"设置硬触发按顺序取帧");
            HikrobotNative.Check(sdk.StartGrabbing(handle), "启动采集");
            grabbing = true;
            uint timeout = (uint)Math.Clamp(Math.Ceiling(exposureUs / 1000) + 1500, 3000, 60000);
            AppLog.Info($"海康 MVS 已连接：{device.Device.Label}（{trigger.Description}）");
            return new Connection(sdk, handle, trigger, timeout, optGigE);
        }
        catch
        {
            if (grabbing) sdk.StopGrabbing(handle);
            if (opened) sdk.CloseHandle(handle);
            sdk.DestroyHandle(handle);
            throw;
        }

        void SetParameter(string name, float value)
        {
            int code = sdk.SetFloatValue(handle, name, value);
            if (optGigE && name == "ExposureTime") HikrobotNative.Check(code, "设置 OPT 曝光");
            if (code != 0) AppLog.Warning($"海康 MVS 参数 {name} 未应用（0x{unchecked((uint)code):X8}）。");
        }
    }

    private static void ConfigureTrigger(HikrobotNative sdk,IntPtr handle,CameraTrigger trigger)
    {
        void Set(string key,string value) =>
            HikrobotNative.Check(sdk.SetEnumValue(handle,key,value),$"配置 {key} = {value}");
        Set("AcquisitionMode","Continuous");
        Set("TriggerSelector","FrameStart");
        Set("TriggerMode","On");
        Set("TriggerSource",trigger.Input);
        if(trigger.Hardware) Set("TriggerActivation",trigger.Activation);
    }

    internal static bool IsOpt(string vendor, string model)
    {
        vendor = vendor.Trim().ToUpperInvariant();
        model = model.Trim().ToUpperInvariant();
        return vendor == "OPT" || vendor.StartsWith("OPT ", StringComparison.Ordinal) ||
            vendor.StartsWith("OPT-", StringComparison.Ordinal) || vendor.Contains("奥普特", StringComparison.Ordinal) ||
            vendor.Contains("GUANGDONG OPT", StringComparison.Ordinal) || model.StartsWith("OPT-", StringComparison.Ordinal);
    }

    // uint32 SDK sequence numbers. A device reset during a connection must be reconciled by reconnecting.
    internal static bool IsNewer(uint prior, uint current) => unchecked(current - prior) is > 0 and < 0x80000000;

    private List<DeviceEntry> Enumerate(HikrobotNative sdk)
    {
        var list = new HikrobotNative.DeviceList { Pointers = new IntPtr[256] };
        HikrobotNative.Check(sdk.Enumerate(optGigE ? HikrobotNative.GigE : HikrobotNative.GigE | HikrobotNative.Usb, ref list), "搜索设备");
        var devices = new List<DeviceEntry>();
        for (int i = 0; i < Math.Min(list.Count, (uint)list.Pointers.Length); i++)
        {
            IntPtr pointer = list.Pointers[i];
            if (pointer == IntPtr.Zero) continue;

            // MV_CC_DEVICE_INFO 中的 nTLayerType 和 SpecialInfo 联合体起始位置。
            uint transport = unchecked((uint)Marshal.ReadInt32(pointer, 12));
            IntPtr info = IntPtr.Add(pointer, 32);
            if (optGigE && (transport is not (HikrobotNative.GigE or HikrobotNative.GenTlGigE)
                || !IsOpt(ReadText(info, 20, 32), ReadText(info, 52, 32)))) continue;
            CameraDevice device;
            string key;
            switch (transport)
            {
                case HikrobotNative.GigE:
                case HikrobotNative.VirtualGigE:
                case HikrobotNative.GenTlGigE:
                    uint address = unchecked((uint)Marshal.ReadInt32(info, 8));
                    string ip = $"{address >> 24}.{(address >> 16) & 255}.{(address >> 8) & 255}.{address & 255}";
                    string gigeSerial = ReadText(info, 164, 16);
                    string addressKey = $"{unchecked((uint)Marshal.ReadInt32(pointer, 4)):X8}{unchecked((uint)Marshal.ReadInt32(pointer, 8)):X8}";
                    string gigeId = gigeSerial.Length != 0 ? gigeSerial : addressKey;
                    string gigeLabel = Describe(ReadText(info, 52, 32), ReadText(info, 180, 16), gigeId, ip);
                    device = new CameraDevice($"GigE:{gigeId}", gigeLabel, ip);
                    key = gigeId;
                    break;
                case HikrobotNative.Usb:
                case HikrobotNative.VirtualUsb:
                    string usbId = ReadText(info, 396, 64);
                    if (usbId.Length == 0) usbId = ReadText(info, 12, 64);
                    if (usbId.Length == 0) usbId = $"设备 {Marshal.ReadInt32(info, 8)}";
                    string usbLabel = Describe(ReadText(info, 140, 64), ReadText(info, 460, 64), usbId, "USB3");
                    device = new CameraDevice($"USB:{usbId}", usbLabel);
                    key = usbId;
                    break;
                default:
                    continue;
            }
            devices.Add(new DeviceEntry(pointer, transport, device, key));
        }
        return devices;

        static string Describe(string model, string alias, string serial, string address) =>
            string.Join(" · ", new[] { model, alias, serial, address }.Where(value => value.Length > 0));
    }

    private static string ReadText(IntPtr info, int offset, int count)
    {
        IntPtr address = IntPtr.Add(info, offset);
        int length = 0;
        while (length < count && Marshal.ReadByte(address, length) != 0) length++;
        return length == 0 ? "" : (Marshal.PtrToStringAnsi(address, length) ?? "").Trim();
    }

    private sealed record DeviceEntry(IntPtr Pointer, uint Transport, CameraDevice Device, string Key);

    private sealed class Connection(HikrobotNative sdk, IntPtr handle, CameraTrigger trigger, uint timeout, bool checkSequence) : ICameraSdkConnection
    {
        private readonly object _captureLock = new();
        private IntPtr _handle = handle;
        private IntPtr _conversionBuffer;
        private int _conversionCapacity;
        private uint? _frameNumber;
        public string FrameNumber => _frameNumber?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "";

        public void SetExposure(double exposureUs)
        {
            lock (_captureLock)
            {
                ObjectDisposedException.ThrowIf(_handle == IntPtr.Zero, this);
                HikrobotNative.Check(sdk.SetFloatValue(_handle, "ExposureTime", (float)exposureUs), "切换采集曝光");
                timeout = (uint)Math.Clamp(Math.Ceiling(exposureUs / 1000) + 2000, 3000, 60000);
            }
        }

        public VisionObject GrabImage(CancellationToken token)
        {
            lock (_captureLock)
            {
                ObjectDisposedException.ThrowIf(_handle == IntPtr.Zero, this);
                token.ThrowIfCancellationRequested();
                if(!trigger.Hardware)
                {
                    HikrobotNative.Check(sdk.ClearImageBuffer(_handle),"软触发前清除旧帧");
                    HikrobotNative.Check(sdk.SetCommandValue(_handle,"TriggerSoftware"),"发送软件触发");
                }
                var frame=new HikrobotNative.Frame();
                trigger.WaitForFrame(token,timeout,ms=>
                {
                    frame=new HikrobotNative.Frame();
                    int code=sdk.GetImageBuffer(_handle,ref frame,ms);
                    if(unchecked((uint)code)==0x80000007) return false;
                    HikrobotNative.Check(code,"采集图像");
                    return true;
                },()=>
                {
                    if(!sdk.IsConnected(_handle)) throw new IOException("相机已断开，请重新连接。");
                });
                try
                {
                    token.ThrowIfCancellationRequested();
                    if (_frameNumber is uint previous && (checkSequence && !IsNewer(previous,frame.FrameNumber)
                        || trigger.Hardware && previous==frame.FrameNumber && previous!=0))
                        throw new InvalidDataException($"相机帧号 {frame.FrameNumber} 不晚于上一帧 {previous}，请复拍或重新连接。");
                    var result = ReadImage(frame);
                    _frameNumber = frame.FrameNumber;
                    return result;
                }
                finally
                {
                    int release = sdk.FreeImageBuffer(_handle, ref frame);
                    if (release != 0) AppLog.Warning($"海康 MVS 释放采集缓冲失败（0x{unchecked((uint)release):X8}）。");
                }
            }
        }

        private VisionObject ReadImage(HikrobotNative.Frame frame)
        {
            int width = checked((int)(frame.ExtendedWidth != 0 ? frame.ExtendedWidth : frame.Width));
            int height = checked((int)(frame.ExtendedHeight != 0 ? frame.ExtendedHeight : frame.Height));
            ulong length = frame.Length != 0 ? frame.Length : frame.ExtendedLength;
            if (frame.Data == IntPtr.Zero || width <= 0 || height <= 0 || length == 0 || frame.LostPackets > 0)
                throw new InvalidDataException("海康 MVS 返回了空图像或不完整图像。");

            int pixels = checked(width * height);
            switch (frame.PixelType)
            {
                case HikrobotNative.Mono8:
                    RequireLength(length, pixels);
                    return SdkImage.FromMono8(frame.Data, width, height);
                case HikrobotNative.Rgb8:
                case HikrobotNative.Bgr8:
                    RequireLength(length, checked(pixels * 3));
                    return SdkImage.FromRgb24(frame.Data, width, height, blueFirst: frame.PixelType == HikrobotNative.Bgr8);
            }

            // Bayer 与 Mono 在 PFNC 中共享高位标志，区分常见单色格式后交给 MVS 完成解包或去马赛克。
            bool mono = (frame.PixelType & 0xFF000000) == 0x01000000
                && (frame.PixelType & 0xFFFF) is >= 1 and <= 7 or 0x25 or >= 0x37 and <= 0x39;
            int needed = mono ? pixels : checked(pixels * 3);
            EnsureConversionBuffer(needed);
            var conversion = new HikrobotNative.PixelConversion
            {
                Width = (uint)width,
                Height = (uint)height,
                SourcePixelType = frame.PixelType,
                Source = frame.Data,
                SourceLength = checked((uint)length),
                TargetPixelType = mono ? HikrobotNative.Mono8 : HikrobotNative.Rgb8,
                Target = _conversionBuffer,
                TargetCapacity = (uint)_conversionCapacity
            };
            HikrobotNative.Check(sdk.ConvertPixelType(_handle, ref conversion), $"转换像素格式 0x{frame.PixelType:X8}");
            RequireLength(conversion.TargetLength, needed);
            return mono ? SdkImage.FromMono8(_conversionBuffer, width, height) : SdkImage.FromRgb24(_conversionBuffer, width, height);
        }

        private static void RequireLength(ulong length, int needed)
        {
            if (length < (uint)needed) throw new InvalidDataException("海康 MVS 图像缓冲区短于图像尺寸。");
        }

        private void EnsureConversionBuffer(int capacity)
        {
            if (_conversionCapacity >= capacity) return;
            IntPtr buffer = Marshal.AllocHGlobal(capacity);
            Marshal.FreeHGlobal(_conversionBuffer);
            _conversionBuffer = buffer;
            _conversionCapacity = capacity;
        }

        public void Dispose()
        {
            lock (_captureLock)
            {
                if (_handle == IntPtr.Zero) return;
                sdk.StopGrabbing(_handle);
                sdk.CloseHandle(_handle);
                sdk.DestroyHandle(_handle);
                _handle = IntPtr.Zero;
                Marshal.FreeHGlobal(_conversionBuffer);
                _conversionBuffer = IntPtr.Zero;
                _conversionCapacity = 0;
            }
        }
    }
}
