using System.Runtime.CompilerServices;
using System.Windows.Input;
using System.Windows.Threading;
using LocVision.Imaging;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

public static class ImageDisplayHelper
{
    private sealed class Viewport
    {
        internal int ImageWidth, ImageHeight, WindowWidth, WindowHeight;
    }

    private static readonly ConditionalWeakTable<ImageSurface, Viewport> Views = new();

    internal static void Attach(ImageViewport view, Action redraw)
    {
        view.DoubleClickToFitContent = false;
        view.KeepAspectRatio = true;
        bool queued = false;
        void RequestFit()
        {
            if (queued || !view.IsLoaded) return;
            queued = true;
            view.Dispatcher.InvokeAsync(() =>
            {
                queued = false;
                if (!view.IsLoaded || !view.IsVisible || view.ActualWidth < 2 || view.ActualHeight < 2) return;
                try
                {
                    ResetFit(view.Surface);
                    redraw();
                }
                catch (Exception ex) when (ex is VisionException or InvalidOperationException)
                {
                    AppLog.Warning($"调整图像窗口时暂时无法重绘。{ex.Message}");
                }
            }, DispatcherPriority.ContextIdle);
        }
        view.SizeChanged += (_, _) => RequestFit();
        view.PreviewMouseDoubleClick += (_, args) =>
        {
            if (args.ChangedButton == MouseButton.Left) RequestFit();
        };
    }

    internal static void ResetFit(ImageSurface? window)
    {
        if (window is not null && Views.TryGetValue(window, out var viewport)) viewport.WindowWidth = 0;
    }

    internal static (int Width, int Height)? ImageSize(ImageSurface window) =>
        Views.TryGetValue(window, out var view) ? (view.ImageWidth, view.ImageHeight) : null;

    // SetPart uses inclusive pixel coordinates. Extend the shorter axis outside
    // the source image, leaving ROI coordinates in unscaled image pixels.
    internal static void Fit(ImageSurface window, int width, int height, bool force = false)
    {
        if (width < 1 || height < 1) return;
        window.GetWindowExtents(out _, out _, out int w, out int h);
        if (w <= 1 || h <= 1) return;
        var view = Views.GetOrCreateValue(window);
        if (!force && view.ImageWidth == width && view.ImageHeight == height && view.WindowWidth == w && view.WindowHeight == h)
            return;
        double pixelScale = Math.Max((double)width / w, (double)height / h);
        int columns = Math.Max(width, (int)Math.Round(w * pixelScale));
        int rows = Math.Max(height, (int)Math.Round(h * pixelScale));
        int top = (height - rows) / 2, left = (width - columns) / 2;
        window.SetPart(top, left, top + rows - 1, left + columns - 1);
        view.ImageWidth = width;
        view.ImageHeight = height;
        view.WindowWidth = w;
        view.WindowHeight = h;
    }

    public static void Display(ImageSurface? window, InspectionFrame? frame, bool showBinary = false, bool cleanOriginal = false, bool showToolInput = false,
        bool hideJudgement = false,string? onlyToolId=null)
    {
        if (window is null || frame?.Original is null) return;
        VisionOps.GetWindowParam(window,"flush",out var mode);
        using(mode)
        {
            bool batch=mode.S=="true";
            if(batch) window.SetWindowParam("flush","false");
            try { Draw(window,frame,showBinary,cleanOriginal,showToolInput,hideJudgement,onlyToolId); }
            finally
            {
                if(batch)
                {
                    try { window.FlushBuffer(); }
                    finally { window.SetWindowParam("flush","true"); }
                }
            }
        }
    }

    private static void Draw(ImageSurface window,InspectionFrame frame,bool showBinary,bool cleanOriginal,bool showToolInput,bool hideJudgement,string? onlyToolId)
    {
        window.ClearWindow();
        Fit(window, frame.Width, frame.Height);
        window.SetDraw("margin");
        var image = showBinary && frame.Binary is not null ? frame.Binary
            : showToolInput && frame.ToolInput is not null ? frame.ToolInput : frame.Original;
        image!.DispObj(window);
        if (cleanOriginal) return;
        foreach (var overlay in frame.Overlays)
        {
            if (showBinary && overlay.OriginalOnly || onlyToolId!=null && overlay.ToolId!=onlyToolId) continue;
            window.SetColor(overlay.Color);
            window.SetDraw(overlay.DrawMode);
            window.SetLineWidth(overlay.LineWidth);
            overlay.Object.DispObj(window);
        }
        if (!hideJudgement && frame.Result is not null)
        {
            window.SetColor(frame.Result.IsOk ? "green" : "red");
            window.SetLineWidth(2);
            var text = $"{frame.Result.Status}  {frame.Result.CycleMs:F1} ms  {frame.Result.CameraName}";
            window.DispText(text, "window", 12, 12, frame.Result.IsOk ? "green" : "red", new VisionValues(), new VisionValues());
        }
    }
}
