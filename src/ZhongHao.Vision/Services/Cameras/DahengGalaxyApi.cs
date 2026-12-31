using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

namespace ZhongHao.Vision.Services.Cameras;

// Native interfaces and x64 layouts follow the Daheng Galaxy C SDK.
internal sealed class DahengGalaxyApi
{
    internal const int Usb2 = 1;
    internal const int GigE = 2;
    internal const int Usb3 = 3;
    internal const int TimeoutStatus = -14;
    private const string SdkPathVariable = "ZH_DAHENG_SDK_PATH";
    private const string TransportPathVariable = "GENICAM_GENTL64_PATH";
    private static readonly object LifetimeGate = new();
    private static DahengGalaxyApi? _loaded;
    private static int _leases;

    internal static object DiscoveryGate { get; } = new();

    private readonly string _libraryDirectory;
    private readonly Lazy<BayerConversion> _bayer;
    private readonly LibraryOperation _initialize;
    private readonly LibraryOperation _shutdown;
    internal readonly UpdateDeviceList Enumerate;
    internal readonly GetDeviceBaseInfo ReadDevices;
    internal readonly GetDeviceIpInfo ReadDeviceIp;
    internal readonly OpenDevice Open;
    internal readonly DeviceOperation Close;
    internal readonly ReadBoolFeature IsImplemented;
    internal readonly ReadBoolFeature IsWritable;
    internal readonly ReadIntFeature GetInt;
    internal readonly ReadIntFeature GetEnum;
    internal readonly WriteIntFeature SetInt;
    internal readonly WriteIntFeature SetEnum;
    internal readonly ReadFloatRange GetFloatRange;
    internal readonly WriteFloatFeature SetFloat;
    internal readonly SendCommand Command;
    internal readonly DeviceOperation Flush;
    internal readonly GetFrame Capture;
    internal readonly GetPacketSize? OptimalPacketSize;

    private DahengGalaxyApi(IntPtr library, string path)
    {
        _libraryDirectory = Path.GetDirectoryName(path)!;
        _initialize = Required<LibraryOperation>(library, "GXInitLib");
        _shutdown = Required<LibraryOperation>(library, "GXCloseLib");
        Enumerate = Required<UpdateDeviceList>(library, "GXUpdateDeviceList");
        ReadDevices = Required<GetDeviceBaseInfo>(library, "GXGetAllDeviceBaseInfo");
        ReadDeviceIp = Required<GetDeviceIpInfo>(library, "GXGetDeviceIPInfo");
        Open = Required<OpenDevice>(library, "GXOpenDevice");
        Close = Required<DeviceOperation>(library, "GXCloseDevice");
        IsImplemented = Required<ReadBoolFeature>(library, "GXIsImplemented");
        IsWritable = Required<ReadBoolFeature>(library, "GXIsWritable");
        GetInt = Required<ReadIntFeature>(library, "GXGetInt");
        GetEnum = Required<ReadIntFeature>(library, "GXGetEnum");
        SetInt = Required<WriteIntFeature>(library, "GXSetInt");
        SetEnum = Required<WriteIntFeature>(library, "GXSetEnum");
        GetFloatRange = Required<ReadFloatRange>(library, "GXGetFloatRange");
        SetFloat = Required<WriteFloatFeature>(library, "GXSetFloat");
        Command = Required<SendCommand>(library, "GXSendCommand");
        Flush = Required<DeviceOperation>(library, "GXFlushQueue");
        Capture = Required<GetFrame>(library, "GXGetImage");
        if (NativeLibrary.TryGetExport(library, "GXGetOptimalPacketSize", out var packetSize))
            OptimalPacketSize = Marshal.GetDelegateForFunctionPointer<GetPacketSize>(packetSize);
        _bayer = new Lazy<BayerConversion>(LoadBayerConversion);
    }

    internal static Lease Acquire()
    {
        lock (LifetimeGate)
        {
            var api = _loaded ??= Load();
            if (_leases == 0) Check(api._initialize(), "初始化 Galaxy SDK");
            _leases++;
            return new Lease(api);
        }
    }

    internal sealed class Lease(DahengGalaxyApi api) : IDisposable
    {
        private bool _disposed;
        internal DahengGalaxyApi Api { get; } = api;

        public void Dispose()
        {
            lock (LifetimeGate)
            {
                if (_disposed) return;
                _disposed = true;
                if (--_leases == 0) Api._shutdown();
            }
        }
    }

    internal static void Check(int status, string operation)
    {
        if (status == 0) return;
        if (status == TimeoutStatus) throw new TimeoutException($"大恒相机{operation}超时。");
        string reason = status switch
        {
            -2 => "找不到 Galaxy 传输层，请检查 SDK 和相机驱动安装。",
            -3 or -4 => "设备未找到或已离线。",
            -8 => "无法取得设备访问权限，请确认相机未被其他程序占用。",
            _ => $"Galaxy SDK 状态码 {status}。"
        };
        throw new InvalidOperationException($"大恒相机{operation}失败。{reason}");
    }

    internal void ConvertBayer(IntPtr input, IntPtr output, int width, int height, int pattern)
    {
        Check(_bayer.Value(input, output, (uint)width, (uint)height, 0, pattern, false), "转换 Bayer 图像");
    }

    private static DahengGalaxyApi Load()
    {
        if (!Environment.Is64BitProcess) throw new PlatformNotSupportedException("大恒 Galaxy 相机接入需要 64 位进程。");
        Exception? failure = null;
        string? failedPath = null;
        foreach (string path in LibraryPaths().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(path)) continue;
            string? previousTransport = Environment.GetEnvironmentVariable(TransportPathVariable);
            try
            {
                AddTransportPath(path, previousTransport);
                var library = LoadFromPath(path);
                try { return new DahengGalaxyApi(library, path); }
                catch
                {
                    NativeLibrary.Free(library);
                    throw;
                }
            }
            catch (Exception ex) when (ex is EntryPointNotFoundException or Win32Exception)
            {
                Environment.SetEnvironmentVariable(TransportPathVariable, previousTransport);
                failure = ex;
                failedPath = path;
            }
        }
        throw new InvalidOperationException(failure is null
            ? "未找到大恒 Galaxy x64 SDK。请安装厂商 Galaxy Windows SDK 或 Runtime SDK。自定义目录可通过 ZH_DAHENG_SDK_PATH 指定。"
            : $"找到大恒 Galaxy x64 SDK，但加载失败。请检查同版本的 x64 GenICam 依赖和运行库。\n{failedPath}\n{failure.Message}", failure);
    }

    private static IEnumerable<string> LibraryPaths()
    {
        string? configured = Environment.GetEnvironmentVariable(SdkPathVariable);
        if (string.IsNullOrWhiteSpace(configured))
            configured = Environment.GetEnvironmentVariable(SdkPathVariable, EnvironmentVariableTarget.User);
        if (!string.IsNullOrWhiteSpace(configured) && Path.IsPathFullyQualified(configured))
        {
            if (string.Equals(Path.GetFileName(configured), "GxIAPI.dll", StringComparison.OrdinalIgnoreCase)) yield return configured;
            else
            {
                yield return Path.Combine(configured, "GxIAPI.dll");
                yield return Path.Combine(configured, "APIDll", "Win64", "GxIAPI.dll");
            }
        }
        foreach (var folder in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
        {
            var programFiles = Environment.GetFolderPath(folder);
            if (string.IsNullOrWhiteSpace(programFiles)) continue;
            string vendor = Path.Combine(programFiles, "Daheng Imaging");
            if (!Directory.Exists(vendor)) continue;
            foreach (string installation in Directory.EnumerateDirectories(vendor, "Galaxy*"))
                yield return Path.Combine(installation, "APIDll", "Win64", "GxIAPI.dll");
        }
    }

    private static string? RuntimeRoot(string path)
    {
        string? architecture = Path.GetDirectoryName(path);
        string? apiDirectory = Path.GetDirectoryName(architecture);
        return string.Equals(Path.GetFileName(architecture), "Win64", StringComparison.OrdinalIgnoreCase) &&
               string.Equals(Path.GetFileName(apiDirectory), "APIDll", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(apiDirectory)
            : null;
    }

    private static void AddTransportPath(string path, string? paths)
    {
        string? root = RuntimeRoot(path);
        if (root is null) return;
        string transport = Path.Combine(root, "GenTL", "Win64");
        if (!Directory.Exists(transport)) return;

        var current = paths?.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
        if (!current.Contains(transport, StringComparer.OrdinalIgnoreCase))
        {
            // Set this before loading the SDK, whose native runtime reads the process environment.
            string combined = string.IsNullOrEmpty(paths) ? transport : $"{paths.TrimEnd(';')};{transport}";
            Environment.SetEnvironmentVariable(TransportPathVariable, combined);
        }
    }

    private BayerConversion LoadBayerConversion()
    {
        string path = Path.Combine(_libraryDirectory, "DxImageProc.dll");
        try
        {
            var library = LoadFromPath(path);
            try { return Required<BayerConversion>(library, "DxRaw8toRGB24"); }
            catch
            {
                NativeLibrary.Free(library);
                throw;
            }
        }
        catch (Exception ex) when (ex is Win32Exception or EntryPointNotFoundException)
        {
            throw new InvalidOperationException("大恒 SDK 的 DxImageProc 彩色转换组件不可用。请检查 Galaxy SDK 安装。", ex);
        }
    }

    private static T Required<T>(IntPtr library, string name) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, name));

    private static IntPtr LoadFromPath(string path)
    {
        const uint searchDllDirectory = 0x00000100;
        const uint searchDefaultDirectories = 0x00001000;
        IntPtr cookie = IntPtr.Zero;
        string? root = RuntimeRoot(path);
        if (root is not null)
        {
            string dependencies = Path.Combine(root, "GenICam", "bin", "Win64_x64");
            if (Directory.Exists(dependencies))
            {
                cookie = AddDllDirectory(dependencies);
                if (cookie == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }
        try
        {
            IntPtr module = LoadLibraryEx(path, IntPtr.Zero, searchDllDirectory | searchDefaultDirectories);
            if (module == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            return module;
        }
        finally
        {
            if (cookie != IntPtr.Zero) RemoveDllDirectory(cookie);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr AddDllDirectory(string path);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveDllDirectory(IntPtr cookie);

    [DllImport("kernel32.dll", EntryPoint = "LoadLibraryExW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr LoadLibraryEx(string path, IntPtr reserved, uint flags);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi, Size = 672)]
    internal struct DeviceBaseInfo
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Vendor;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Model;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Serial;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 132)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 68)] public string DeviceId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 68)] public string UserId;
        public int AccessStatus;
        public int DeviceClass;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi, Size = 968)]
    internal struct DeviceIpInfo
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 68)] public string DeviceId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Mac;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string IpAddress;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct OpenParameters
    {
        public IntPtr Content;
        public int OpenMode;
        public int AccessMode;
    }

    // Galaxy SDK revisions use different trailing metadata, with a stable image-data prefix.
    [StructLayout(LayoutKind.Sequential, Size = 72)]
    internal struct Frame
    {
        public int Status;
        public IntPtr Buffer;
        public int Width;
        public int Height;
        public int PixelFormat;
        public int ImageSize;
        public ulong FrameId;
        public ulong Timestamp;
    }

    [StructLayout(LayoutKind.Explicit, Size = 64)]
    internal struct FloatRange
    {
        [FieldOffset(0)] public double Min;
        [FieldOffset(8)] public double Max;
        [FieldOffset(16)] public double Step;
        [FieldOffset(32)] public byte HasStep;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate int LibraryOperation();
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate int UpdateDeviceList(out uint count, uint timeoutMs);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate int GetDeviceBaseInfo(IntPtr devices, ref nuint length);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate int GetDeviceIpInfo(uint index, out DeviceIpInfo info);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate int OpenDevice(ref OpenParameters parameters, out IntPtr handle);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate int DeviceOperation(IntPtr handle);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate int ReadBoolFeature(IntPtr handle, int feature, [MarshalAs(UnmanagedType.I1)] out bool value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate int ReadIntFeature(IntPtr handle, int feature, out long value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate int WriteIntFeature(IntPtr handle, int feature, long value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate int ReadFloatRange(IntPtr handle, int feature, out FloatRange range);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate int WriteFloatFeature(IntPtr handle, int feature, double value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate int SendCommand(IntPtr handle, int feature);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate int GetFrame(IntPtr handle, ref Frame frame, uint timeoutMs);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate int GetPacketSize(IntPtr handle, out uint bytes);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int BayerConversion(IntPtr input, IntPtr output, uint width, uint height, int algorithm,
        int pattern, [MarshalAs(UnmanagedType.I1)] bool flip);
}
