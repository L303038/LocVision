using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Cv = OpenCvSharp;
using P = System.Windows.Point;

namespace LocVision.Imaging;

/// <summary>WPF 原生图像画布。相机帧交给界面后立即复制成只读位图，无需保持相机指针有效。</summary>
public sealed class ImageViewport : Control, IDisposable
{
    public sealed class ImageMouseEventArgs(double row, double column) : EventArgs
    {
        public double Row { get; } = row;
        public double Column { get; } = column;
    }
    public delegate void ImageMouseHandler(object sender, ImageMouseEventArgs e);
    public event EventHandler? ImageReady;
    public event ImageMouseHandler? ImageMouseDown;
    public event ImageMouseHandler? ImageMouseMove;
    public event ImageMouseHandler? ImageMouseUp;
    public bool DoubleClickToFitContent { get; set; } = true;
    public bool KeepAspectRatio { get; set; } = true;
    public string ZoomContent { get; set; } = "WheelForwardZoomsIn";
    public bool MoveContent { get; set; } = true;
    public ImageSurface Surface { get; }
    private P? _from;
    private Rect _original;
    private bool _initialized;
    public ImageViewport()
    {
        ClipToBounds = true; Focusable = true;
        Surface = new(this);
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.Linear);
        Loaded += (_, _) => { if (!_initialized) { _initialized = true; ImageReady?.Invoke(this, EventArgs.Empty); } };
    }
    public void Dispose()
    {
        ImageReady = null; ImageMouseDown = null; ImageMouseMove = null; ImageMouseUp = null;
        Surface.ClearWindow();
    }
    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (ActualWidth > 0 && ActualHeight > 0) Surface.Draw(dc, ActualWidth, ActualHeight);
    }
    private ImageMouseEventArgs Position(MouseEventArgs e)
    {
        P p = e.GetPosition(this);
        var part = Surface.Part;
        return new(part.Top + p.Y * part.Height / Math.Max(1, ActualHeight) - .5, part.Left + p.X * part.Width / Math.Max(1, ActualWidth) - .5);
    }
    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Handled) return;
        if (e.ClickCount == 2 && e.ChangedButton == MouseButton.Left && DoubleClickToFitContent)
        { Surface.Fit(); return; }
        if (e.ChangedButton == MouseButton.Middle || e.ChangedButton == MouseButton.Left && MoveContent)
        {
            _from = e.GetPosition(this); _original = Surface.Part;
            CaptureMouse(); Cursor = Cursors.SizeAll;
        }
        if (e.ChangedButton == MouseButton.Left) ImageMouseDown?.Invoke(this, Position(e));
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_from is { } p && IsMouseCaptured)
        {
            var delta = e.GetPosition(this) - p;
            Surface.View(new Rect(_original.X - delta.X * _original.Width / Math.Max(1, ActualWidth),
                _original.Y - delta.Y * _original.Height / Math.Max(1, ActualHeight), _original.Width, _original.Height));
        }
        ImageMouseMove?.Invoke(this, Position(e));
    }
    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        if (_from.HasValue) { _from = null; Cursor = null; ReleaseMouseCapture(); }
        if (e.ChangedButton == MouseButton.Left) ImageMouseUp?.Invoke(this, Position(e));
    }
    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        _from = null; Cursor = null; base.OnLostMouseCapture(e);
    }
    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (e.Handled || ZoomContent is "None" or "Disabled" || ActualWidth < 1 || ActualHeight < 1) return;
        var a = Surface.Part; var p = e.GetPosition(this);
        double k = Math.Pow(1.2, (ZoomContent == "WheelBackwardZoomsIn" ? 1 : -1) * Math.Clamp(e.Delta / 120d, -5, 5));
        if (Math.Min(a.Width, a.Height) * k < 4 || Math.Max(a.Width, a.Height) * k > 1000000) return;
        Surface.View(new Rect(a.X + p.X / ActualWidth * a.Width * (1 - k), a.Y + p.Y / ActualHeight * a.Height * (1 - k), a.Width * k, a.Height * k));
        e.Handled = true;
    }
}

public sealed class ImageSurface
{
    private readonly ImageViewport _host;
    private BitmapSource? _bitmap;
    private readonly List<(StreamGeometry Path, Brush Color, double Width, bool Fill)> _paths = [];
    private readonly List<(string Text, bool InImage, double Row, double Col, Brush Color)> _labels = [];
    private Brush _brush = Brushes.Lime;
    private double _width = 1;
    private bool _filled, _hasPart;
    internal bool AutoFlush { get; private set; } = true;
    internal Rect Part { get; private set; } = new(0, 0, 1, 1);
    internal ImageSurface(ImageViewport host) => _host = host;
    private void Refresh() { if (AutoFlush) _host.InvalidateVisual(); }
    public void FlushBuffer() => _host.InvalidateVisual();
    public void SetWindowParam(string option, string value)
    {
        if (option == "flush") AutoFlush = value == "true";
    }
    public void ClearWindow() { _bitmap = null; _paths.Clear(); _labels.Clear(); Refresh(); }
    public void GetWindowExtents(out int row, out int col, out int width, out int height)
    {
        row = col = 0;
        width = (int)Math.Round(_host.ActualWidth); height = (int)Math.Round(_host.ActualHeight);
    }
    public void GetPart(out int r1, out int c1, out int r2, out int c2)
    {
        r1 = (int)Math.Round(Part.Top); c1 = (int)Math.Round(Part.Left);
        r2 = r1 + (int)Math.Round(Part.Height) - 1; c2 = c1 + (int)Math.Round(Part.Width) - 1;
    }
    public void SetPart(int r1, int c1, int r2, int c2)
        => View(new Rect(c1, r1, Math.Max(1, c2 - c1 + 1), Math.Max(1, r2 - r1 + 1)));
    internal void View(Rect rect) { Part = rect; _hasPart = true; Refresh(); }
    internal void Fit()
    {
        if (_bitmap == null) return;
        double iw = _bitmap.PixelWidth, ih = _bitmap.PixelHeight, w = Math.Max(1, _host.ActualWidth), h = Math.Max(1, _host.ActualHeight);
        if (!_host.KeepAspectRatio || w <= 1 || h <= 1) { View(new Rect(0, 0, iw, ih)); return; }
        double scale = Math.Max(iw / w, ih / h);
        View(new Rect((iw - w * scale) * .5, (ih - h * scale) * .5, w * scale, h * scale));
    }
    private static Brush ColorFor(string name)
    {
        if (name == "green") return Brushes.Lime;
        if (name == "spring green") return Brushes.SpringGreen;
        try
        {
            if (new BrushConverter().ConvertFromInvariantString(name.Replace(" ", "")) is SolidColorBrush b)
            { b.Freeze(); return b; }
        }
        catch (FormatException) { }
        catch (NotSupportedException) { }
        return Brushes.Lime;
    }
    public void SetColor(string color) => _brush = ColorFor(color);
    public void SetLineWidth(double width) => _width = Math.Clamp(width, .1, 80);
    public void SetDraw(string mode) => _filled = mode == "fill";
    internal static BitmapSource Snapshot(Cv.Mat m)
    {
        if (m.Depth() != 0)
        {
            using var bytes = new Cv.Mat();
            m.ConvertTo(bytes, Cv.MatType.CV_8U, m.Depth() == 2 ? 1 / 257d : 1);
            return Snapshot(bytes);
        }
        int stride = checked((int)m.Step());
        var format = m.Channels() == 1 ? PixelFormats.Gray8 : PixelFormats.Bgr24;
        var bitmap = BitmapSource.Create(m.Width, m.Height, 96, 96, format, null, m.Data, checked(stride * m.Height), stride);
        bitmap.Freeze(); GC.KeepAlive(m);
        return bitmap;
    }
    public void DispObj(VisionObject item)
    {
        if (item.IsImage)
        {
            _bitmap = Snapshot(item.Image);
            if (!_hasPart) Fit();
        }
        else if (item.IsRegion)
        {
            foreach (var region in item.Regions)
                AddPaths(VisionOps.Outlines(region, true).Select(c => Array.ConvertAll(c, p => new P(p.X, p.Y))), true);
        }
        else AddPaths(item.Curves.Select(c => Array.ConvertAll(c, p => new P(p.X, p.Y))), false);
        Refresh();
    }
    private void AddPaths(IEnumerable<P[]> curves, bool close)
    {
        var path = new StreamGeometry { FillRule = FillRule.EvenOdd };
        using (var context = path.Open())
        {
            foreach (var pts in curves)
            {
                if (pts.Length == 0) continue;
                context.BeginFigure(pts[0], _filled, close || _filled);
                if (pts.Length == 1) context.LineTo(new P(pts[0].X + .5, pts[0].Y), true, false);
                else context.PolyLineTo(pts, true, false);
            }
        }
        path.Freeze();
        _paths.Add((path, _brush, _width, _filled));
    }
    public void DispLine(double y1, double x1, double y2, double x2)
    {
        AddPaths([new P[] { new(x1, y1), new(x2, y2) }], false); Refresh();
    }
    public void DispRectangle1(double y1, double x1, double y2, double x2)
    {
        AddPaths([new P[] { new(x1, y1), new(x2, y1), new(x2, y2), new(x1, y2) }], true); Refresh();
    }
    public void DispRectangle2(double y, double x, double angle, double a, double b)
    {
        VisionOps.GenRectangle2ContourXld(out var rect, y, x, angle, a, b);
        using (rect) DispObj(rect);
    }
    public void DispText(string text, string coordinate, double row, double col, string color, VisionValues keys, VisionValues values)
    {
        _labels.Add((text, coordinate == "image", row, col, ColorFor(color))); Refresh();
    }
    internal void Draw(DrawingContext dc, double width, double height)
    {
        dc.DrawRectangle(_host.Background ?? Brushes.Black, null, new Rect(0, 0, width, height));
        double sx = width / Part.Width, sy = height / Part.Height;
        if (_bitmap != null) dc.DrawImage(_bitmap, new Rect(-Part.X * sx, -Part.Y * sy, _bitmap.PixelWidth * sx, _bitmap.PixelHeight * sy));
        dc.PushTransform(new MatrixTransform(sx, 0, 0, sy, (.5 - Part.X) * sx, (.5 - Part.Y) * sy));
        foreach (var p in _paths)
        {
            var pen = new Pen(p.Color, p.Width / Math.Max(.00001, (sx + sy) * .5)) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            dc.DrawGeometry(p.Fill ? p.Color : null, pen, p.Path);
        }
        dc.Pop();
        foreach (var label in _labels)
        {
            double x = label.InImage ? (label.Col + .5 - Part.X) * sx : label.Col, y = label.InImage ? (label.Row + .5 - Part.Y) * sy : label.Row;
            var text = new FormattedText(label.Text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                new Typeface("Microsoft YaHei UI"), 14, label.Color, VisualTreeHelper.GetDpi(_host).PixelsPerDip);
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(195, 14, 22, 32)), null, new Rect(x - 4, y - 2, text.Width + 8, text.Height + 4), 3, 3);
            dc.DrawText(text, new P(x, y));
        }
    }
    public VisionObject DumpWindowImage()
    {
        GetWindowExtents(out _, out _, out int w, out int h);
        if (w < 1 || h < 1) throw new VisionException("当前图像窗口没有可保存的内容。");
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen()) Draw(dc, w, h);
        var bitmap = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32); bitmap.Render(visual);
        using var m = new Cv.Mat(h, w, Cv.MatType.CV_8UC4);
        bitmap.CopyPixels(Int32Rect.Empty, m.Data, checked(w * h * 4), w * 4);
        return new VisionObject(m.CvtColor(Cv.ColorConversionCodes.BGRA2BGR));
    }
    public void DumpWindow(string format, string path)
    { using var image = DumpWindowImage(); VisionOps.WriteImage(image, format, 0, path); }
}
public static partial class VisionOps
{
    public static void GetWindowParam(ImageSurface surface, string key, out VisionValues value)
        => value = key == "flush" && surface.AutoFlush ? "true" : "false";
}
