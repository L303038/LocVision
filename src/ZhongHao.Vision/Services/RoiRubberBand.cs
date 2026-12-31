using System.Windows.Input;
using LocVision.Imaging;

namespace ZhongHao.Vision.Services;

/// <summary>可在图像上编辑的矩形区域（普通模板区域或掩膜区域）。</summary>
public sealed class RoiRect
{
    public double Row1 { get; set; }
    public double Column1 { get; set; }
    public double Row2 { get; set; }
    public double Column2 { get; set; }
    public double AngleRad { get; set; }
    public bool IsMask { get; set; }
    public bool Enabled { get; set; } = true;

    public RoiRect Clone() => new()
    {
        Row1 = Row1, Column1 = Column1, Row2 = Row2, Column2 = Column2,
        AngleRad = AngleRad, IsMask = IsMask, Enabled = Enabled
    };
}

/// <summary>
/// 基于 ImageViewport 鼠标事件的可编辑矩形框。
/// 支持新建框、整体拖动、八向缩放、多框显示与掩膜区分显示。
/// 旧接口（Completed 单框回调）保留，供工具 ROI 编辑器继续使用。
/// </summary>
public sealed class RoiRubberBand : IDisposable
{
    private enum DragMode { None, Draw, Move, Resize }
    private enum Handle { None, TopLeft, Top, TopRight, Right, BottomRight, Bottom, BottomLeft, Left }

    private readonly ImageViewport _control;
    private readonly Action _redraw;
    private readonly bool _showRegionNumbers;
    private readonly List<RoiRect> _regions = new();
    private bool _armed;
    private DragMode _mode;
    private Handle _handle;
    private int _selectedIndex = -1;
    private double _pressRow, _pressCol;
    private RoiRect? _original;
    private RoiRect? _drawPreview;

    public RoiRubberBand(ImageViewport control, Action redraw, bool showRegionNumbers = true)
    {
        _control = control;
        _redraw = redraw;
        _showRegionNumbers = showRegionNumbers;
        _control.ImageMouseDown += OnMouseDown;
        _control.ImageMouseMove += OnMouseMove;
        _control.ImageMouseUp += OnMouseUp;
    }

    /// <summary>是否处于“等待新建框”状态。</summary>
    public bool IsArmed => _armed;
    /// <summary>只在直边编辑器显示起扫方向。其他工具不画箭头。</summary>
    internal bool? ScanFromEnd { get; set; }
    public int SelectedIndex => _selectedIndex;

    /// <summary>旧接口：单框框选完成，返回归一化后的 (Row1, Column1, Row2, Column2)。</summary>
    public event Action<double, double, double, double>? Completed;
    /// <summary>框选状态变化（用于更新按钮文字）。</summary>
    public event Action? StateChanged;
    /// <summary>新建了一个框。</summary>
    public event Action<double, double, double, double>? RectAdded;
    /// <summary>已有框被拖动或缩放。</summary>
    public event Action<int, RoiRect>? RectChanged;
    /// <summary>选中框发生变化。</summary>
    public event Action<int>? SelectionChanged;

    /// <summary>把外部数据模型中的区域同步到控件（内部使用副本，避免拖拽过程中污染模型）。</summary>
    public void SetRegions(IReadOnlyList<RoiRect> regions, int selectedIndex = -1)
    {
        _regions.Clear();
        foreach (var region in regions) _regions.Add(region.Clone());
        _selectedIndex = selectedIndex >= 0 && selectedIndex < _regions.Count ? selectedIndex : -1;
        Refresh();
    }

    public void SetSelectedIndex(int index)
    {
        _selectedIndex = index >= 0 && index < _regions.Count ? index : -1;
        Refresh();
    }

    public void Arm()
    {
        _armed = true;
        _mode = DragMode.None;
        _drawPreview = null;
        _control.Cursor = Cursors.Cross;
        StateChanged?.Invoke();
        Refresh();
    }

    public void Disarm()
    {
        _armed = false;
        _mode = DragMode.None;
        _drawPreview = null;
        _control.Cursor = Cursors.Arrow;
        StateChanged?.Invoke();
        Refresh();
    }

    private void OnMouseDown(object sender, ImageViewport.ImageMouseEventArgs e)
    {
        if (Mouse.LeftButton == MouseButtonState.Pressed) BeginDrag(e.Row, e.Column);
    }

    internal void BeginDrag(double row, double column)
    {
        if (_armed && ImageDisplayHelper.ImageSize(_control.Surface) is { } size &&
            (row < -.5 || column < -.5 || row >= size.Height - .5 || column >= size.Width - .5))
            return;
        if (_armed) ClampToImage(ref row, ref column);
        _pressRow = row;
        _pressCol = column;
        if (!_armed)
        {
            for (int i = _regions.Count - 1; i >= 0; i--)
            {
                var region = _regions[i];
                if (!region.Enabled) continue;
                var local = Revolve(region, row, column, -region.AngleRad);
                var handle = HitHandle(region, local.Row, local.Column, HitTolerance());
                if (handle != Handle.None)
                {
                    _selectedIndex = i;
                    _mode = DragMode.Resize;
                    _handle = handle;
                    _original = region.Clone();
                    SelectionChanged?.Invoke(i);
                    Refresh();
                    return;
                }
                if (Contains(region, local.Row, local.Column))
                {
                    _selectedIndex = i;
                    _mode = DragMode.Move;
                    _original = region.Clone();
                    SelectionChanged?.Invoke(i);
                    Refresh();
                    return;
                }
            }
        }

        _mode = _armed ? DragMode.Draw : DragMode.None;
        _drawPreview = null;
    }

    private void OnMouseMove(object sender, ImageViewport.ImageMouseEventArgs e)
        => UpdateDrag(e.Row, e.Column);

    private void OnMouseUp(object sender, ImageViewport.ImageMouseEventArgs e)
        => EndDrag(e.Row, e.Column);

    internal void UpdateDrag(double row, double column)
    {
        if (_mode == DragMode.None)
        {
            UpdateCursor(row, column);
            return;
        }
        ApplyDrag(row, column);
        Refresh();
    }

    internal void EndDrag(double row, double column)
    {
        var mode = _mode;
        if (mode == DragMode.None) return;
        if (mode == DragMode.Draw) ClampToImage(ref row, ref column);
        ApplyDrag(row, column);
        _mode = DragMode.None;

        try
        {
            if (mode == DragMode.Draw && _armed)
            {
                var rect = Normalize(_pressRow, _pressCol, row, column);
                if (rect.Row2 - rect.Row1 >= 3 && rect.Column2 - rect.Column1 >= 3)
                {
                    RectAdded?.Invoke(rect.Row1, rect.Column1, rect.Row2, rect.Column2);
                    Completed?.Invoke(rect.Row1, rect.Column1, rect.Row2, rect.Column2);
                }
                Disarm();
                return;
            }

            if ((mode == DragMode.Move || mode == DragMode.Resize) && _original is not null && _selectedIndex >= 0)
            {
                var target = _regions[_selectedIndex];
                var rect = Normalize(target.Row1, target.Column1, target.Row2, target.Column2);
                if (rect.Row2 - rect.Row1 >= 3 && rect.Column2 - rect.Column1 >= 3)
                {
                    (target.Row1, target.Column1, target.Row2, target.Column2) = rect;
                    if (Math.Abs(row - _pressRow) > .001 || Math.Abs(column - _pressCol) > .001)
                        RectChanged?.Invoke(_selectedIndex, target.Clone());
                }
                else
                    _regions[_selectedIndex] = _original.Clone();
            }
        }
        catch (Exception ex) { AppLog.Error("ROI 框选提交失败", ex); }
        finally
        {
            _original = null;
            _drawPreview = null;
            UpdateCursor(row, column);
            Refresh();
        }
    }

    private void ApplyDrag(double row, double column)
    {
        if (_mode == DragMode.Draw)
        {
            ClampToImage(ref row, ref column);
            _drawPreview = new RoiRect { Row1 = _pressRow, Column1 = _pressCol, Row2 = row, Column2 = column };
            return;
        }
        if (_original is not { } original || _selectedIndex < 0) return;
        var target = original.Clone();
        if (_mode == DragMode.Move)
        {
            Translate(target, row - _pressRow, column - _pressCol);
            if (ImageDisplayHelper.ImageSize(_control.Surface) is { } size)
            {
                double halfRows = Math.Abs(target.Row2 - target.Row1) / 2, halfCols = Math.Abs(target.Column2 - target.Column1) / 2;
                double c = Math.Abs(Math.Cos(target.AngleRad)), s = Math.Abs(Math.Sin(target.AngleRad));
                static double Offset(double center, double half, int dimension) => 2 * half > dimension - 1
                    ? 0 : Math.Clamp(center, half, dimension - 1 - half) - center;
                Translate(target, Offset((target.Row1 + target.Row2) / 2, halfRows * c + halfCols * s, size.Height),
                    Offset((target.Column1 + target.Column2) / 2, halfRows * s + halfCols * c, size.Width));
            }
        }
        else
        {
            var end = Revolve(original, row, column, -original.AngleRad);
            var start = Revolve(original, _pressRow, _pressCol, -original.AngleRad);
            ApplyResize(target, end.Row - start.Row, end.Column - start.Column);
            // 旋转框缩放时，对边在图像上的位置保持固定。
            double centerRow = (target.Row1 + target.Row2) / 2, centerCol = (target.Column1 + target.Column2) / 2;
            var center = Revolve(original, centerRow, centerCol, original.AngleRad);
            Translate(target, center.Row - centerRow, center.Column - centerCol);
            if (ImageDisplayHelper.ImageSize(_control.Surface) is { } size)
                RestrictResize(original, target, size.Width, size.Height);
        }
        _regions[_selectedIndex] = target;
    }

    private void ClampToImage(ref double row, ref double col)
    {
        if (ImageDisplayHelper.ImageSize(_control.Surface) is not { } size) return;
        row = Math.Clamp(row, 0, size.Height - 1);
        col = Math.Clamp(col, 0, size.Width - 1);
    }

    // 四角沿拖动方向线性移动，按最先碰到图像边界的一角限制位移，并保持对边不动。
    private static void RestrictResize(RoiRect start, RoiRect end, int width, int height)
    {
        double factor = 1;
        void Limit(double a, double b, int dim)
        {
            if (b < Math.Min(0, a)) factor = Math.Min(factor, Math.Max(0, a) / (a - b));
            if (b > Math.Max(dim - 1, a)) factor = Math.Min(factor, Math.Max(0, dim - 1 - a) / (b - a));
        }
        for (int i = 0; i < 4; i++)
        {
            (double Row, double Column) Corner(RoiRect rect) =>
                Revolve(rect, (i & 1) == 0 ? rect.Row1 : rect.Row2, (i & 2) == 0 ? rect.Column1 : rect.Column2, rect.AngleRad);
            var a = Corner(start);
            var b = Corner(end);
            Limit(a.Row, b.Row, height);
            Limit(a.Column, b.Column, width);
        }
        if (factor >= 1) return;
        end.Row1 = start.Row1 + (end.Row1 - start.Row1) * factor;
        end.Row2 = start.Row2 + (end.Row2 - start.Row2) * factor;
        end.Column1 = start.Column1 + (end.Column1 - start.Column1) * factor;
        end.Column2 = start.Column2 + (end.Column2 - start.Column2) * factor;
    }

    private static void Translate(RoiRect rect, double rows, double columns)
    {
        rect.Row1 += rows;
        rect.Row2 += rows;
        rect.Column1 += columns;
        rect.Column2 += columns;
    }

    private static (double Row, double Column) Revolve(RoiRect rect, double row, double column, double angle)
    {
        if (angle == 0) return (row, column);
        double centerRow = (rect.Row1 + rect.Row2) / 2, centerCol = (rect.Column1 + rect.Column2) / 2;
        double y = row - centerRow, x = column - centerCol;
        double c = Math.Cos(angle), s = Math.Sin(angle);
        return (centerRow + c * y - s * x, centerCol + s * y + c * x);
    }

    private void UpdateCursor(double row, double column)
    {
        _control.Cursor = _armed ? Cursors.Cross : Cursors.Arrow;
        if (_armed || _regions.Count == 0) return;
        double tolerance = HitTolerance();
        for (int i = _regions.Count - 1; i >= 0; i--)
        {
            var region = _regions[i];
            if (!region.Enabled) continue;
            var local = Revolve(region, row, column, -region.AngleRad);
            var handle = HitHandle(region, local.Row, local.Column, tolerance);
            if (handle == Handle.None && !Contains(region, local.Row, local.Column)) continue;
            _control.Cursor = handle switch
            {
                Handle.TopLeft or Handle.BottomRight => Cursors.SizeNWSE,
                Handle.TopRight or Handle.BottomLeft => Cursors.SizeNESW,
                Handle.Top or Handle.Bottom => Cursors.SizeNS,
                Handle.Left or Handle.Right => Cursors.SizeWE,
                _ => Cursors.SizeAll
            };
            return;
        }
    }

    private void ApplyResize(RoiRect region, double dRow, double dCol)
    {
        switch (_handle)
        {
            case Handle.TopLeft: region.Row1 += dRow; region.Column1 += dCol; break;
            case Handle.Top: region.Row1 += dRow; break;
            case Handle.TopRight: region.Row1 += dRow; region.Column2 += dCol; break;
            case Handle.Right: region.Column2 += dCol; break;
            case Handle.BottomRight: region.Row2 += dRow; region.Column2 += dCol; break;
            case Handle.Bottom: region.Row2 += dRow; break;
            case Handle.BottomLeft: region.Row2 += dRow; region.Column1 += dCol; break;
            case Handle.Left: region.Column1 += dCol; break;
        }
    }

    private static (double Row1, double Column1, double Row2, double Column2) Normalize(double r1, double c1, double r2, double c2) =>
        (Math.Min(r1, r2), Math.Min(c1, c2), Math.Max(r1, r2), Math.Max(c1, c2));

    private static bool Contains(RoiRect region, double row, double col)
    {
        double r1 = Math.Min(region.Row1, region.Row2), r2 = Math.Max(region.Row1, region.Row2);
        double c1 = Math.Min(region.Column1, region.Column2), c2 = Math.Max(region.Column1, region.Column2);
        return row >= r1 && row <= r2 && col >= c1 && col <= c2;
    }

    private double HitTolerance()
    {
        try
        {
            _control.Surface.GetPart(out int row1, out _, out int row2, out _);
            return Math.Max(.01, (row2 - row1 + 1) * 6 / Math.Max(1, _control.ActualHeight));
        }
        catch { return 10; }
    }

    private Handle HitHandle(RoiRect region, double row, double col, double tol)
    {
        double r1 = Math.Min(region.Row1, region.Row2), r2 = Math.Max(region.Row1, region.Row2);
        double c1 = Math.Min(region.Column1, region.Column2), c2 = Math.Max(region.Column1, region.Column2);
        double rows = Math.Min(tol, (r2 - r1) / 3), cols = Math.Min(tol, (c2 - c1) / 3);
        if (Math.Abs(row - r1) <= rows && Math.Abs(col - c1) <= cols) return Handle.TopLeft;
        if (Math.Abs(row - r1) <= rows && Math.Abs(col - c2) <= cols) return Handle.TopRight;
        if (Math.Abs(row - r2) <= rows && Math.Abs(col - c1) <= cols) return Handle.BottomLeft;
        if (Math.Abs(row - r2) <= rows && Math.Abs(col - c2) <= cols) return Handle.BottomRight;
        if (Math.Abs(row - r1) <= rows && col >= c1 - tol && col <= c2 + tol) return Handle.Top;
        if (Math.Abs(row - r2) <= rows && col >= c1 - tol && col <= c2 + tol) return Handle.Bottom;
        if (Math.Abs(col - c1) <= cols && row >= r1 - tol && row <= r2 + tol) return Handle.Left;
        if (Math.Abs(col - c2) <= cols && row >= r1 - tol && row <= r2 + tol) return Handle.Right;
        return Handle.None;
    }

    internal void Refresh()
    {
        try
        {
            _redraw();
            DrawRegions();
        }
        catch (Exception ex) { AppLog.Error("ROI 橡皮筋绘制失败", ex); }
    }

    private void DrawRegions()
    {
        var window = _control.Surface;
        window.SetDraw("margin");
        for (int i = 0; i < _regions.Count; i++)
        {
            var region = _regions[i];
            if (!region.Enabled) continue;
            var r = Normalize(region.Row1, region.Column1, region.Row2, region.Column2);
            bool selected = i == _selectedIndex;
            string color = selected ? "yellow" : region.IsMask ? "magenta" : "cyan";
            window.SetColor(color);
            window.SetLineWidth(selected ? 3 : 2);
            if (region.AngleRad == 0)
                window.DispRectangle1(r.Row1, r.Column1, r.Row2, r.Column2);
            else
                window.DispRectangle2((r.Row1 + r.Row2) / 2, (r.Column1 + r.Column2) / 2, region.AngleRad,
                    (r.Column2 - r.Column1) / 2, (r.Row2 - r.Row1) / 2);
            if (_showRegionNumbers)
                window.DispText($"{i + 1}{(region.IsMask ? " 掩膜" : "")}", "image",
                    r.Row1 + 4, r.Column1 + 6, color, new VisionValues(), new VisionValues());
            if (selected && !_armed)
            {
                if (ScanFromEnd is bool fromEnd) DrawScanArrow(window, region, r, fromEnd);
                DrawHandles(window, region, r);
            }
        }

        if (_drawPreview is not null)
        {
            var r = Normalize(_drawPreview.Row1, _drawPreview.Column1, _drawPreview.Row2, _drawPreview.Column2);
            window.SetColor("cyan");
            window.SetLineWidth(2);
            window.DispRectangle1(r.Row1, r.Column1, r.Row2, r.Column2);
            window.SetLineWidth(1);
            window.DispText($"{r.Column2 - r.Column1:F0} × {r.Row2 - r.Row1:F0} px", "image",
                r.Row1 + 4, r.Column1 + 6, "cyan", new VisionValues(), new VisionValues());
        }
    }

    private void DrawScanArrow(ImageSurface window, RoiRect region,
        (double Row1, double Column1, double Row2, double Column2) r, bool fromEnd)
    {
        double w = r.Column2 - r.Column1, h = r.Row2 - r.Row1;
        double angle = WorkflowInspectionEngine.ScanAngle(region.AngleRad, w, h, fromEnd);
        double dr = Math.Cos(angle), dc = Math.Sin(angle);
        // 箭尖止于起扫长边的四分之一处，避开拖动手柄和被测边缘。按当前缩放保持可读。
        double px = HitTolerance() / 6;
        double along = Math.Max(w, h) / 4, across = Math.Min(w, h) / 2 + 2 * px;
        double row = (r.Row1 + r.Row2) / 2 - dr * across + dc * along;
        double col = (r.Column1 + r.Column2) / 2 - dc * across - dr * along;
        Paint("black", 5);
        Paint("cyan", 2);

        void Paint(string color, int stroke)
        {
            window.SetColor(color);
            window.SetLineWidth(stroke);
            window.DispLine(row - 24 * dr * px, col - 24 * dc * px, row, col);
            window.DispLine(row - (8 * dr + 5 * dc) * px, col - (8 * dc - 5 * dr) * px, row, col);
            window.DispLine(row - (8 * dr - 5 * dc) * px, col - (8 * dc + 5 * dr) * px, row, col);
        }
    }

    private void DrawHandles(ImageSurface window, RoiRect region, (double Row1, double Column1, double Row2, double Column2) r)
    {
        double size = Math.Min(Math.Max(2, HitTolerance() / 2), Math.Min(r.Row2 - r.Row1, r.Column2 - r.Column1) / 5);
        window.SetColor("yellow");
        window.SetLineWidth(2);
        double midRow = (r.Row1 + r.Row2) / 2, midCol = (r.Column1 + r.Column2) / 2;
        foreach (double row in new[] { r.Row1, midRow, r.Row2 })
        foreach (double column in new[] { r.Column1, midCol, r.Column2 })
        {
            if (row == midRow && column == midCol) continue;
            var p = Revolve(region, row, column, region.AngleRad);
            window.DispRectangle1(p.Row - size, p.Column - size, p.Row + size, p.Column + size);
        }
    }

    public void Dispose()
    {
        _control.ImageMouseDown -= OnMouseDown;
        _control.ImageMouseMove -= OnMouseMove;
        _control.ImageMouseUp -= OnMouseUp;
    }
}
