using System.IO;
using System.Runtime.InteropServices;

namespace ZhongHao.Vision.Services.Cameras;

internal sealed class HikrobotNative
{
    internal const uint GigE = 0x01;
    internal const uint Usb = 0x04;
    internal const uint VirtualGigE = 0x10;
    internal const uint VirtualUsb = 0x20;
    internal const uint GenTlGigE = 0x40;
    internal const uint Mono8 = 0x01080001;
    internal const uint Rgb8 = 0x02180014;
    internal const uint Bgr8 = 0x02180015;

    private const string LibraryName = "MvCameraControl.dll";
    private readonly IntPtr _module;

    internal readonly EnumerateDevices Enumerate;
    internal readonly CreateDevice CreateHandle;
    internal readonly OpenDevice OpenHandle;
    internal readonly DeviceAction DestroyHandle;
    internal readonly DeviceAction CloseHandle;
    internal readonly DeviceAction StartGrabbing;
    internal readonly DeviceAction StopGrabbing;
    internal readonly DeviceAction ClearImageBuffer;
    internal readonly IsDeviceOnline IsConnected;
    internal readonly DeviceAction GetOptimalPacketSize;
    internal readonly GetFrame GetImageBuffer;
    internal readonly ReleaseFrame FreeImageBuffer;
    internal readonly SetEnum SetEnumValue;
    internal readonly SetInt SetIntValue;
    internal readonly SetFloat SetFloatValue;
    internal readonly SetCommand SetCommandValue;
    internal readonly SetStrategy SetGrabStrategy;
    internal readonly ConvertFrame ConvertPixelType;

    private HikrobotNative(IntPtr module)
    {
        _module = module;
        Enumerate = Bind<EnumerateDevices>("MV_CC_EnumDevices");
        CreateHandle = Bind<CreateDevice>("MV_CC_CreateHandle");
        OpenHandle = Bind<OpenDevice>("MV_CC_OpenDevice");
        DestroyHandle = Bind<DeviceAction>("MV_CC_DestroyHandle");
        CloseHandle = Bind<DeviceAction>("MV_CC_CloseDevice");
        StartGrabbing = Bind<DeviceAction>("MV_CC_StartGrabbing");
        StopGrabbing = Bind<DeviceAction>("MV_CC_StopGrabbing");
        ClearImageBuffer = Bind<DeviceAction>("MV_CC_ClearImageBuffer");
        IsConnected = Bind<IsDeviceOnline>("MV_CC_IsDeviceConnected");
        GetOptimalPacketSize = Bind<DeviceAction>("MV_CC_GetOptimalPacketSize");
        GetImageBuffer = Bind<GetFrame>("MV_CC_GetImageBuffer");
        FreeImageBuffer = Bind<ReleaseFrame>("MV_CC_FreeImageBuffer");
        SetEnumValue = Bind<SetEnum>("MV_CC_SetEnumValueByString");
        SetIntValue = Bind<SetInt>("MV_CC_SetIntValueEx");
        SetFloatValue = Bind<SetFloat>("MV_CC_SetFloatValue");
        SetCommandValue = Bind<SetCommand>("MV_CC_SetCommandValue");
        SetGrabStrategy = Bind<SetStrategy>("MV_CC_SetGrabStrategy");
        ConvertPixelType = Bind<ConvertFrame>("MV_CC_ConvertPixelTypeEx");
        var initialize = Bind<RuntimeAction>("MV_CC_Initialize");
        var finalize = Bind<RuntimeAction>("MV_CC_Finalize");
        Check(initialize(), "初始化 SDK");
        AppDomain.CurrentDomain.ProcessExit += (_, _) => finalize();
    }

    internal static HikrobotNative Load()
    {
        const DllImportSearchPath dependencySearch = DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.SafeDirectories;
        string? problem = null;
        foreach (string directory in RuntimeDirectories().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string path = Path.Combine(directory, LibraryName);
            if (!File.Exists(path)) continue;
            if (!NativeLibrary.TryLoad(path, typeof(HikrobotNative).Assembly, dependencySearch, out IntPtr module))
            {
                problem = $"{path} 无法载入，可能缺少 MVS 的运行库或驱动。";
                continue;
            }
            try { return new HikrobotNative(module); }
            catch (EntryPointNotFoundException)
            {
                NativeLibrary.Free(module);
                problem = $"{path} 的 SDK 接口版本不兼容，请检查 MVS x64 安装。";
            }
            catch
            {
                NativeLibrary.Free(module);
                throw;
            }
        }
        throw new InvalidOperationException(problem ?? "未找到海康机器人 MVS x64 SDK。请安装 MVS 或其 x64 运行库。");
    }

    private static IEnumerable<string> RuntimeDirectories()
    {
        foreach (var folder in new[] { Environment.SpecialFolder.CommonProgramFilesX86, Environment.SpecialFolder.CommonProgramFiles })
        {
            string root = Environment.GetFolderPath(folder);
            if (root.Length != 0) yield return Path.Combine(root, "MVS", "Runtime", "Win64_x64");
        }

        string? configured = Environment.GetEnvironmentVariable("GENICAM_GENTL64_PATH");
        string runtimeSuffix = Path.Combine("MVS", "Runtime", "Win64_x64");
        foreach (string directory in (configured ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Path.IsPathFullyQualified(directory) &&
                Path.TrimEndingDirectorySeparator(directory).EndsWith(Path.DirectorySeparatorChar + runtimeSuffix, StringComparison.OrdinalIgnoreCase))
                yield return directory;
        }
    }

    internal static void Check(int code, string action)
    {
        if (code != 0) throw new InvalidOperationException($"海康 MVS {action}失败（0x{unchecked((uint)code):X8}）。");
    }

    private T Bind<T>(string export) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(_module, export));

    [StructLayout(LayoutKind.Sequential)]
    internal struct DeviceList
    {
        internal uint Count;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)]
        internal IntPtr[] Pointers;
    }

    // CameraParams.h 的 x64 MV_FRAME_OUT 布局。扩展宽高和长度覆盖大图，旧固件可使用原字段。
    [StructLayout(LayoutKind.Explicit, Size = 328)]
    internal struct Frame
    {
        [FieldOffset(0)] internal IntPtr Data;
        [FieldOffset(8)] internal ushort Width;
        [FieldOffset(10)] internal ushort Height;
        [FieldOffset(12)] internal uint PixelType;
        [FieldOffset(16)] internal uint FrameNumber;
        [FieldOffset(40)] internal uint Length;
        [FieldOffset(104)] internal uint LostPackets;
        [FieldOffset(120)] internal uint ExtendedWidth;
        [FieldOffset(124)] internal uint ExtendedHeight;
        [FieldOffset(128)] internal ulong ExtendedLength;
    }

    // MV_CC_PIXEL_CONVERT_PARAM_EX 的 x64 布局。
    [StructLayout(LayoutKind.Explicit, Size = 64)]
    internal struct PixelConversion
    {
        [FieldOffset(0)] internal uint Width;
        [FieldOffset(4)] internal uint Height;
        [FieldOffset(8)] internal uint SourcePixelType;
        [FieldOffset(16)] internal IntPtr Source;
        [FieldOffset(24)] internal uint SourceLength;
        [FieldOffset(28)] internal uint TargetPixelType;
        [FieldOffset(32)] internal IntPtr Target;
        [FieldOffset(40)] internal uint TargetLength;
        [FieldOffset(44)] internal uint TargetCapacity;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int RuntimeAction();
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate int EnumerateDevices(uint transports, ref DeviceList list);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate int CreateDevice(out IntPtr handle, IntPtr deviceInfo);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate int OpenDevice(IntPtr handle, uint access, ushort key);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate int DeviceAction(IntPtr handle);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal delegate bool IsDeviceOnline(IntPtr handle);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate int GetFrame(IntPtr handle, ref Frame frame, uint timeoutMs);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate int ReleaseFrame(IntPtr handle, ref Frame frame);
    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi)]
    internal delegate int SetEnum(IntPtr handle, string key, string value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi)]
    internal delegate int SetInt(IntPtr handle, string key, long value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi)]
    internal delegate int SetFloat(IntPtr handle, string key, float value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi)]
    internal delegate int SetCommand(IntPtr handle, string key);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate int SetStrategy(IntPtr handle, uint strategy);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate int ConvertFrame(IntPtr handle, ref PixelConversion frame);
}
