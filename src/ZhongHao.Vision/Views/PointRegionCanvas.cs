using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Views;

internal enum RegionPen { Select, Rectangle, Ellipse, Polygon, Eraser }

public sealed class PointRegionCanvas : FrameworkElement
{
    private static readonly Color Green = Color.FromRgb(44, 240, 154);
    private static readonly Color Red = Color.FromRgb(255, 83, 87);
    private static readonly Color Blue = Color.FromRgb(62, 199, 255);
    private readonly List<PointRegionDocument> _undo = [], _redo = [];
    private readonly List<Point> _polygon = [];
    private readonly Dictionary<RegionShape, Geometry> _screenPaths = new(ReferenceEqualityComparer.Instance);
    private PointRegionDocument? _cachedDocument;
    private Rect _cachedBounds;
    private Point _start, _cursor, _panStart;
    private Vector _offset;
    private double _zoom = 1;
    private bool _drag, _pan;
    private int _vertex = -1, _ring = -1;
    private RegionShape? _draft;
    private PointRegionEraser? _eraser;
    private Point? _pointer;
    private int _eraserDiameter = 96;
    private BitmapSource? _image;

    internal event Action? Changed;
    internal event Action<string>? Hint;
    internal event Action<string>? Notice;
    internal event Action<string>? Coordinates;
    internal PointRegionDocument Document { get; private set; } = new("", 1, 1, [], []);
    internal BitmapSource? Image => _image;
    internal bool Ignore { get; private set; }
    internal bool DetectionVisible { get; set; } = true;
    internal bool IgnoreVisible { get; set; } = true;
    internal bool EffectiveOnly { get; set; }
    internal RegionPen Tool { get; private set; } = RegionPen.Select;
    internal int Selected { get; private set; } = -1;
    internal bool Pending => _polygon.Count > 0 || _drag;
    internal int EraserDiameter
    {
        get => _eraserDiameter;
        set { if (_eraser == null) { _eraserDiameter = Math.Max(1, value); InvalidateVisual(); } }
    }
    internal RegionShape[] Shapes => Document.Layer(Ignore);
    internal bool CanUndo => _undo.Count > 0 || _polygon.Count > 0;
    internal bool CanRedo => _redo.Count > 0;
    private int PixelWidth => _image?.PixelWidth ?? Document.Width;
    private int PixelHeight => _image?.PixelHeight ?? Document.Height;
    private double Scale => Math.Max(0.0001, Math.Min((ActualWidth - 16) / PixelWidth, (ActualHeight - 16) / PixelHeight) * _zoom);
    private Rect Bounds => new((ActualWidth - PixelWidth * Scale) / 2 + _offset.X,
        (ActualHeight - PixelHeight * Scale) / 2 + _offset.Y, PixelWidth * Scale, PixelHeight * Scale);
    internal Point Screen(Point p) => new(Bounds.Left + p.X * Bounds.Width / Document.Width,
        Bounds.Top + p.Y * Bounds.Height / Document.Height);

    private Point Reference(Point screen) => new(
        Math.Clamp((screen.X - Bounds.Left) * Document.Width / Bounds.Width, 0, Document.Width - 1),
        Math.Clamp((screen.Y - Bounds.Top) * Document.Height / Bounds.Height, 0, Document.Height - 1));

    private Point Unclipped(Point screen) => new(
        (screen.X - Bounds.Left) * Document.Width / Bounds.Width,
        (screen.Y - Bounds.Top) * Document.Height / Bounds.Height);

    public PointRegionCanvas()
    {
        Focusable = true;
        ClipToBounds = true;
        SizeChanged += (_, _) => InvalidateVisual();
    }

    internal void Load(PointRegionDocument doc, BitmapSource? image)
    {
        Cancel();
        _pointer = null;
        Document = doc;
        _image = image;
        Selected = -1;
        _undo.Clear();
        _redo.Clear();
        Fit();
        Refresh();
    }

    internal void Fit()
    {
        _zoom = 1;
        _offset = default;
        InvalidateVisual();
    }

    internal void SetImage(BitmapSource? image)
    {
        Cancel();
        _image = image;
        if (image != null && Document.Detection.Length == 0 && Document.Ignore.Length == 0 &&
            _undo.Count == 0 && _redo.Count == 0)
            Document = Document with { Width = image.PixelWidth, Height = image.PixelHeight };
        Fit();
        Refresh();
    }

    internal void Choose(bool ignore, RegionPen tool)
    {
        Cancel();
        if (Ignore != ignore || tool == RegionPen.Eraser) Selected = -1;
        Ignore = ignore;
        Tool = tool;
        Cursor = tool == RegionPen.Select ? Cursors.Arrow : Cursors.Cross;
        Refresh();
    }

    internal void Select(int index)
    {
        Cancel();
        Selected = index >= 0 && index < Shapes.Length ? index : -1;
        InvalidateVisual();
    }

    internal void ReplaceLayer(bool ignore, RegionShape[] shapes)
    {
        Cancel();
        Ignore = ignore;
        if (_undo.Count >= 80) _undo.RemoveAt(0);
        _undo.Add(Document);
        _redo.Clear();
        Document = Document.WithLayer(ignore, shapes);
        Selected = shapes.Length - 1;
        Refresh();
    }

    internal void FullImage()
    {
        int w = Document.Width - 1, h = Document.Height - 1;
        ReplaceLayer(false, [new RegionShape([0,0, w,0, w,h, 0,h], [])]);
    }

    internal void DeleteSelected()
    {
        if (Selected >= 0) ReplaceLayer(Ignore, Shapes.Where((_, i) => i != Selected).ToArray());
    }

    internal void Undo(bool redo = false)
    {
        if (_eraser != null) { Cancel(); Refresh(); return; }
        if (!redo && _polygon.Count > 0)
        {
            _polygon.RemoveAt(_polygon.Count - 1);
            Refresh();
            return;
        }
        Cancel();
        var from = redo ? _redo : _undo;
        if (from.Count == 0) { Refresh(); return; }
        (redo ? _undo : _redo).Add(Document);
        var next = from[^1];
        Ignore = next.Ignore != Document.Ignore;
        Document = next;
        from.RemoveAt(from.Count - 1);
        Selected = -1;
        Refresh();
    }

    private void Refresh()
    {
        InvalidateVisual();
        Changed?.Invoke();
    }

    internal void Cancel()
    {
        _eraser = null;
        _draft = null;
        _polygon.Clear();
        _drag = _pan = false;
        if (IsMouseCaptured) ReleaseMouseCapture();
        InvalidateVisual();
    }

    private Geometry ToScreen(Geometry path)
    {
        var bounds = Bounds;
        if (path.IsFrozen) path = path.Clone();
        path.Transform = new MatrixTransform(bounds.Width / Document.Width, 0, 0,
            bounds.Height / Document.Height, bounds.Left, bounds.Top);
        return path;
    }

    private Geometry Shape(RegionShape shape)
    {
        if (ReferenceEquals(shape, _draft)) return ToScreen(PointRegionGeometry.Shape(shape));
        // The document is immutable between edits. Moving the brush should not
        // rebuild thousands of vertices and old cuts on every pointer event.
        var view = Bounds;
        if (!ReferenceEquals(_cachedDocument, Document) || _cachedBounds != view)
        {
            _cachedDocument = Document;
            _cachedBounds = view;
            _screenPaths.Clear();
        }
        if (_screenPaths.TryGetValue(shape, out var cached)) return cached;
        var path = ToScreen(PointRegionGeometry.Shape(shape));
        if (shape.Holes.Length > 0) path = path.GetOutlinedPathGeometry(.08, ToleranceType.Absolute);
        path.Freeze();
        return _screenPaths[shape] = path;
    }

    private Geometry Layer(RegionShape[] shapes)
    {
        Geometry? group = null;
        foreach (var shape in shapes)
            group = group == null ? Shape(shape) : new CombinedGeometry(GeometryCombineMode.Union, group, Shape(shape));
        return group ?? Geometry.Empty;
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(17, 25, 37)), null, new Rect(RenderSize));
        if (ActualWidth <= 16 || ActualHeight <= 16) return;
        var bounds = Bounds;
        Geometry? stroke = _eraser == null ? null : ToScreen(_eraser.Preview());
        dc.PushClip(new RectangleGeometry(bounds));
        if (_image != null) dc.DrawImage(_image, bounds);
        else
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(38, 49, 64)), null, bounds);
            var pen = new Pen(new SolidColorBrush(Color.FromRgb(49, 63, 79)), 1);
            for (int i = 1; i < 10; i++)
            {
                double x = bounds.Left + i * bounds.Width / 10, y = bounds.Top + i * bounds.Height / 10;
                dc.DrawLine(pen, new Point(x, bounds.Top), new Point(x, bounds.Bottom));
                dc.DrawLine(pen, new Point(bounds.Left, y), new Point(bounds.Right, y));
            }
        }
        if (EffectiveOnly)
            Draw(new CombinedGeometry(GeometryCombineMode.Exclude, Layer(Document.Detection), Layer(Document.Ignore)), Blue, false);
        else
        {
            if (DetectionVisible) DrawLayer(false);
            if (IgnoreVisible) DrawLayer(true);
            if (_draft != null) Draw(Shape(_draft), Ignore ? Red : Green, true);
            if (_polygon.Count > 0)
            {
                var pen = new Pen(new SolidColorBrush(Ignore ? Red : Green), 2);
                Point previous = Screen(_polygon[0]);
                foreach (var p in _polygon)
                {
                    Point screen = Screen(p);
                    dc.DrawLine(pen, previous, screen);
                    dc.DrawEllipse(Brushes.White, pen, screen, 3.5, 3.5);
                    previous = screen;
                }
                dc.DrawLine(pen, previous, Screen(_cursor));
                dc.DrawLine(new Pen(pen.Brush, 1) { DashStyle = DashStyles.Dash }, Screen(_cursor), Screen(_polygon[0]));
            }
        }
        if (Tool == RegionPen.Eraser && !EffectiveOnly && (Ignore ? IgnoreVisible : DetectionVisible)
            && _pointer is Point at && bounds.Contains(at) && !_pan)
        {
            double rx = _eraserDiameter * .5 * bounds.Width / Document.Width;
            double ry = _eraserDiameter * .5 * bounds.Height / Document.Height;
            dc.DrawEllipse(null, new Pen(Brushes.Black, 3), at, rx, ry);
            dc.DrawEllipse(null, new Pen(Brushes.White, 1.4), at, rx, ry);
            dc.DrawEllipse(new SolidColorBrush(Ignore ? Red : Green), new Pen(Brushes.Black, 1), at, 2, 2);
        }
        dc.Pop();
        dc.DrawRectangle(null, new Pen(new SolidColorBrush(Color.FromArgb(100, 255, 255, 255)), 1), bounds);

        void DrawLayer(bool ignore)
        {
            var shapes = Document.Layer(ignore);
            for (int i = 0; i < shapes.Length; i++)
            {
                bool selected = ignore == Ignore && Selected == i;
                if (selected && _draft != null && Tool == RegionPen.Select) continue;
                var path = Shape(shapes[i]);
                if (ignore == Ignore && stroke != null && path.Bounds.IntersectsWith(stroke.Bounds))
                    path = new CombinedGeometry(GeometryCombineMode.Exclude, path, stroke);
                Draw(path, ignore ? Red : Green, selected);
                if (selected && Tool == RegionPen.Select)
                {
                    var handle = new Pen(Brushes.Black, 1);
                    foreach (var ring in shapes[i].Holes.Prepend(shapes[i].Outline))
                        for (int j = 0; j < ring.Length; j += 2)
                        {
                            Point p = Screen(new Point(ring[j], ring[j + 1]));
                            if ((ring.Length <= 128 || (p - Screen(_cursor)).Length < 24)
                                && (shapes[i].Holes.Length == 0 || path.StrokeContains(handle, p)))
                                dc.DrawEllipse(Brushes.White, handle, p, 3, 3);
                        }
                }
            }
        }

        void Draw(Geometry geometry, Color color, bool selected)
        {
            var fill = new SolidColorBrush(Color.FromArgb(selected ? (byte)78 : (byte)52, color.R, color.G, color.B));
            dc.DrawGeometry(fill, new Pen(Brushes.Black, selected ? 4 : 3), geometry);
            dc.DrawGeometry(null, new Pen(new SolidColorBrush(color), selected ? 3 : 1.8), geometry);
        }
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (_drag) return;
        ZoomAt(e.GetPosition(this), e.Delta / 120d);
        e.Handled = true;
    }

    internal void ZoomAt(Point at, double steps)
    {
        _pointer = at;
        double next = Math.Clamp(_zoom * Math.Pow(1.2, steps), .25, 40);
        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        _offset = at - center - (at - center - _offset) * (next / _zoom);
        _zoom = next;
        InvalidateVisual();
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        Focus();
        var p = e.GetPosition(this);
        if (_drag) { e.Handled = true; return; }
        if (e.ChangedButton == MouseButton.Right && _polygon.Count > 0) FinishPolygon();
        else if (e.ChangedButton is MouseButton.Middle or MouseButton.Right)
        {
            _panStart = p;
            _pan = true;
            CaptureMouse();
        }
        else if (e.ChangedButton == MouseButton.Left)
        {
            Begin(p, e.ClickCount);
            if (_drag) CaptureMouse();
        }
        e.Handled = true;
    }

    internal void Begin(Point screen, int clicks = 1)
    {
        if (_pan || _drag || !Bounds.Contains(screen)) return;
        if (EffectiveOnly || (Ignore ? !IgnoreVisible : !DetectionVisible))
        {
            Hint?.Invoke("请退出有效区预览并显示当前图层后再绘制。");
            return;
        }
        if (_image == null && Tool != RegionPen.Select && !(Tool == RegionPen.Eraser && Shapes.Length != 0))
        {
            Hint?.Invoke("请先选择此点位的底图。");
            return;
        }
        _pointer = screen;
        _start = _cursor = Reference(screen);
        if (Tool == RegionPen.Eraser)
        {
            if (Shapes.Length == 0) { Notice?.Invoke("当前图层为空，没有可擦除的区域。"); return; }
            _eraser = new PointRegionEraser(_start, EraserDiameter, Document.Width, Document.Height);
            Notice?.Invoke($"正在擦除{(Ignore ? "屏蔽区" : "检测区")}，松开左键完成这一笔，按 Esc 取消。");
            _drag = true;
            Refresh();
            return;
        }
        if (Tool == RegionPen.Polygon)
        {
            if (clicks >= 2 || _polygon.Count >= 3 && (screen - Screen(_polygon[0])).Length <= 6)
            {
                FinishPolygon();
                return;
            }
            _polygon.Add(_start);
            Refresh();
            return;
        }
        _vertex = _ring = -1;
        if (Tool == RegionPen.Select)
        {
            if (Selected >= 0)
            {
                var shape = Shapes[Selected];
                Geometry? visible = shape.Holes.Length == 0 ? null : Shape(shape);
                var edge = new Pen(Brushes.Black, 1);
                double nearest = 8;
                int index = -1;
                foreach (var ring in shape.Holes.Prepend(shape.Outline))
                {
                    for (int i = 0; i < ring.Length; i += 2)
                    {
                        var candidate = Screen(new Point(ring[i], ring[i + 1]));
                        double distance = (candidate - screen).Length;
                        if (distance >= nearest || visible != null && !visible.StrokeContains(edge, candidate)) continue;
                        nearest = distance;
                        _vertex = i;
                        _ring = index;
                    }
                    index++;
                }
            }
            if (_vertex < 0)
            {
                Selected = Array.FindLastIndex(Shapes, shape => Shape(shape).FillContains(screen)
                    || Shape(shape).StrokeContains(new Pen(Brushes.Black, 9), screen));
                if (Selected < 0) { Refresh(); return; }
            }
        }
        _drag = true;
        Refresh();
    }

    protected override void OnMouseMove(MouseEventArgs e) => MovePointer(e.GetPosition(this));

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        _pointer = null;
        InvalidateVisual();
        base.OnMouseLeave(e);
    }

    internal void MovePointer(Point screen)
    {
        _pointer = screen;
        if (_pan)
        {
            _offset += screen - _panStart;
            _panStart = screen;
            InvalidateVisual();
            return;
        }
        _cursor = Reference(screen);
        Coordinates?.Invoke($"X {_cursor.X:F1}     Y {_cursor.Y:F1}     ·     {Scale:P0}");
        if (_eraser != null) _eraser.Extend(Unclipped(screen));
        else if (_drag)
            _draft = Tool == RegionPen.Select ? MoveShape(Shapes[Selected], _cursor)
                : Box(_start, _cursor, Tool == RegionPen.Ellipse);
        if (Pending || Tool == RegionPen.Eraser || Selected >= 0 && Tool == RegionPen.Select) InvalidateVisual();
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        if (_pan && e.ChangedButton is MouseButton.Right or MouseButton.Middle)
        {
            _pan = false;
            ReleaseMouseCapture();
        }
        if (e.ChangedButton == MouseButton.Left) End(e.GetPosition(this));
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        if (_drag || _pan)
        {
            if (_eraser != null) Notice?.Invoke("已取消未完成的擦除。");
            _drag = _pan = false;
            _draft = null;
            _eraser = null;
            Refresh();
        }
    }

    internal void End(Point screen)
    {
        if (!_drag) return;
        MovePointer(screen);
        _drag = false;
        if (IsMouseCaptured) ReleaseMouseCapture();
        if (_eraser is { } stroke)
        {
            _eraser = null;
            try
            {
                var next = stroke.Apply(Shapes);
                if (ReferenceEquals(next, Shapes))
                {
                    Notice?.Invoke("这笔没有碰到当前图层，区域未改变。");
                    Refresh();
                    return;
                }
                ReplaceLayer(Ignore, next);
                Selected = -1;
                Notice?.Invoke(Ignore ? "已擦除屏蔽区，可撤销。" : next.Length == 0
                    ? "检测区已擦空。请撤销或重新绘制后保存。" : "已擦除检测区，可撤销。");
            }
            catch (Exception ex) { Hint?.Invoke("无法完成擦除。" + ex.Message); }
            Refresh();
            return;
        }
        var draft = _draft;
        _draft = null;
        if (draft == null || (_cursor - _start).Length < .25) { Refresh(); return; }
        if (Tool == RegionPen.Select)
        {
            int index = Selected;
            var shapes = Shapes.ToArray();
            shapes[index] = draft;
            ReplaceLayer(Ignore, shapes);
            Selected = index;
            Refresh();
        }
        else ReplaceLayer(Ignore, [..Shapes, draft]);
    }

    private RegionShape MoveShape(RegionShape shape, Point p)
    {
        var delta = p - _start;
        if (_vertex < 0)
        {
            var bounds = new Rect();
            bool first = true;
            // A subtractive stroke can extend past the outline. Only the outline
            // itself limits how far this shape may be moved.
            var outline = shape.Outline;
            for (int i = 0; i < outline.Length; i += 2)
            {
                Point part = new(outline[i], outline[i+1]);
                if (first) { bounds = new Rect(part, part); first = false; }
                else bounds.Union(part);
            }
            delta.X = Math.Clamp(delta.X, Math.Min(0, -bounds.Left), Math.Max(0, Document.Width - 1 - bounds.Right));
            delta.Y = Math.Clamp(delta.Y, Math.Min(0, -bounds.Top), Math.Max(0, Document.Height - 1 - bounds.Bottom));
        }
        float[] Shift(float[] ring, int index)
        {
            if (_vertex < 0) return ring.Select((v, i) => (float)(v + (i % 2 == 0 ? delta.X : delta.Y))).ToArray();
            if (index != _ring) return ring;
            var next = ring.ToArray();
            next[_vertex] = (float)p.X;
            next[_vertex + 1] = (float)p.Y;
            return next;
        }
        return new(Shift(shape.Outline, -1), shape.Holes.Select(Shift).ToArray());
    }

    private static RegionShape? Box(Point a, Point b, bool ellipse)
    {
        var r = new Rect(a, b);
        if (r.Width < 1 || r.Height < 1) return null;
        float x = (float)r.X, y = (float)r.Y, u = (float)r.Right, v = (float)r.Bottom;
        if (!ellipse) return new([x,y, u,y, u,v, x,v], []);
        var ring = new float[256];
        for (int i = 0; i < ring.Length; i += 2)
        {
            double angle = Math.PI * 2 * i / ring.Length;
            ring[i] = (float)((x + u + r.Width * Math.Cos(angle)) / 2);
            ring[i + 1] = (float)((y + v + r.Height * Math.Sin(angle)) / 2);
        }
        return new(ring, []);
    }

    internal void FinishPolygon()
    {
        if (_polygon.Count < 3) { Hint?.Invoke("多边形至少需要三个点，按 Esc 取消。"); return; }
        double area = 0;
        for (int i = 0; i < _polygon.Count; i++)
        {
            var p = _polygon[i];
            var q = _polygon[(i + 1) % _polygon.Count];
            area += p.X * q.Y - p.Y * q.X;
        }
        if (Math.Abs(area) < 1) { Hint?.Invoke("多边形面积过小，请调整顶点。"); return; }
        var shape = new RegionShape(_polygon.SelectMany(p => new[] { (float)p.X, (float)p.Y }).ToArray(), []);
        ReplaceLayer(Ignore, [..Shapes, shape]);
    }
}
