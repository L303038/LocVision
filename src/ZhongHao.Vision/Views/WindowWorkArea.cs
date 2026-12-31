using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace ZhongHao.Vision.Views;

// CenterOwner can open a large editor beyond the taskbar, particularly after moving to a
// different-DPI monitor. Fit its initial bounds once without restricting later user resizes.
internal static class WindowWorkArea
{
    internal static void Register() => EventManager.RegisterClassHandler(typeof(Window),
        FrameworkElement.LoadedEvent, new RoutedEventHandler(OnLoaded));

    private static void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Window { WindowState: WindowState.Normal } window || e.OriginalSource != sender
            || window.GetType().Assembly != typeof(App).Assembly) return;
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero || !GetWindowRect(handle, out var bounds)) return;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromWindow(handle, 2), ref info)) return;
        var desired = Fit(bounds.ToRect(), info.WorkArea.ToRect());
        if (bounds.ToRect() == desired) return;
        const uint noZOrder = 4, noActivate = 16;
        SetWindowPos(handle, IntPtr.Zero, desired.X, desired.Y, desired.Width, desired.Height, noZOrder | noActivate);
    }

    internal static Int32Rect Fit(Int32Rect current, Int32Rect work)
    {
        int width = Math.Min(current.Width, work.Width), height = Math.Min(current.Height, work.Height);
        return new(Math.Clamp(current.X, work.X, work.X + work.Width - width),
            Math.Clamp(current.Y, work.Y, work.Y + work.Height - height), width, height);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
        internal readonly Int32Rect ToRect() => new(Left, Top, Right - Left, Bottom - Top);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor, WorkArea;
        public uint Flags;
    }

    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint handle, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint handle, out NativeRect bounds);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint handle, nint after, int x, int y, int width, int height, uint flags);
}
