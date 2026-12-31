using System.Windows;
using System.Windows.Media;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Views;

// Geometry is expressed in the point's reference pixels, independent of zoom or the preview bitmap.
internal static class PointRegionGeometry
{
    internal static Geometry Ring(float[] xy)
    {
        var path = new StreamGeometry { FillRule = FillRule.EvenOdd };
        using (var g = path.Open())
        {
            g.BeginFigure(new Point(xy[0], xy[1]), true, true);
            for (int i = 2; i < xy.Length; i += 2)
                g.LineTo(new Point(xy[i], xy[i + 1]), true, false);
        }
        return path;
    }

    internal static Geometry Shape(RegionShape shape)
    {
        var exterior = Ring(shape.Outline);
        return shape.Holes.Length == 0 ? exterior :
            new CombinedGeometry(GeometryCombineMode.Exclude, exterior, Union(shape.Holes, 0, shape.Holes.Length));
    }

    // Keep the tree shallow even after many individual strokes. Overlapping cuts
    // are a union, never an even-odd fill that might restore an erased pixel.
    private static Geometry Union(float[][] holes, int start, int count)
    {
        if (count == 1) return Ring(holes[start]);
        int half = count / 2;
        return new CombinedGeometry(GeometryCombineMode.Union, Union(holes, start, half), Union(holes, start + half, count - half));
    }
}

internal sealed class PointRegionEraser(Point first, double diameter, int width, int height)
{
    private const double Tolerance = .08;
    private readonly List<Point> _points = [first];
    private readonly Rect _bounds = new(0, 0, width - 1, height - 1);
    private readonly Pen _pen = new(Brushes.Black, diameter)
    {
        StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round
    };

    internal void Extend(Point position)
    {
        // Leave the image naturally when the pointer exits it. Clamping at the
        // last pixel would inadvertently scrub along the entire image border.
        double r = diameter / 2 + 1;
        var p = new Point(Math.Clamp(position.X, -r, _bounds.Right + r),
            Math.Clamp(position.Y, -r, _bounds.Bottom + r));
        if ((_points[^1] - p).LengthSquared < .0001) return;
        if (_points.Count > 1)
        {
            Vector a = _points[^1] - _points[^2], b = p - _points[^1];
            if (a * b >= 0 && Math.Abs(Vector.CrossProduct(a, b)) < 1e-6)
                _points.RemoveAt(_points.Count - 1);
        }
        _points.Add(p);
    }

    internal Geometry Preview() => Sweep(0, _points.Count - 1);

    private Geometry Sweep(int start, int end)
    {
        if (start == end) return new EllipseGeometry(_points[start], diameter / 2, diameter / 2);
        var path = new StreamGeometry();
        using (var g = path.Open())
        {
            g.BeginFigure(_points[start], false, false);
            for (int i = start + 1; i <= end; i++) g.LineTo(_points[i], true, false);
        }
        return path.GetWidenedPathGeometry(_pen, Tolerance, ToleranceType.Absolute);
    }

    // Store cuts using the existing subtractive rings format. The original outline
    // is never re-tessellated: erasing one edge must not change distant pixels in OpenCV.
    internal RegionShape[] Apply(RegionShape[] source)
    {
        if (source.Length == 0 || _bounds.IsEmpty) return source;
        var cuts = new List<float[]>();
        AppendCuts(0, _points.Count - 1, cuts);
        if (cuts.Count == 0) return source;
        var rings = cuts.Select(PointRegionGeometry.Ring).ToArray();
        var result = new List<RegionShape>(source.Length);
        bool changed = false;
        foreach (var shape in source)
        {
            var visible = PointRegionGeometry.Shape(shape);
            List<float[]>? added = null;
            for (int i = 0; i < rings.Length; i++)
            {
                var cut = rings[i];
                if (!visible.Bounds.IntersectsWith(cut.Bounds)) continue;
                var overlap = Combine(visible, cut, GeometryCombineMode.Intersect);
                if (!HasArea(overlap)) continue;
                changed = true;
                visible = Combine(visible, cut, GeometryCombineMode.Exclude);
                (added ??= []).Add(cuts[i]);
                if (!HasArea(visible)) break;
            }
            if (added == null) result.Add(shape);
            else if (HasArea(visible)) result.Add(shape with { Holes = [..shape.Holes, ..added] });
        }
        return changed ? result.ToArray() : source;
    }

    private static bool HasArea(Geometry g) => g.GetArea(Tolerance, ToleranceType.Absolute) > .0001;

    private static PathGeometry Combine(Geometry first, Geometry second, GeometryCombineMode operation) =>
        Geometry.Combine(first, second, operation, Transform.Identity, Tolerance, ToleranceType.Absolute);

    private void AppendCuts(int start, int end, List<float[]> cuts)
    {
        var sweep = Sweep(start, end);
        if (!_bounds.IntersectsWith(sweep.Bounds)) return;
        var simple = _bounds.Contains(sweep.Bounds)
            ? sweep.GetOutlinedPathGeometry(Tolerance, ToleranceType.Absolute)
            : Combine(sweep, new RectangleGeometry(_bounds), GeometryCombineMode.Intersect);
        var flat = simple.GetFlattenedPathGeometry(Tolerance, ToleranceType.Absolute);
        // A loop can surround an untouched island. Decompose the stroke rather
        // than treating that island as a second filled eraser mark.
        if (flat.Figures.Count > 1 && end - start > 1)
        {
            int mid = start + (end - start) / 2;
            AppendCuts(start, mid, cuts);
            AppendCuts(mid, end, cuts);
            return;
        }
        foreach (var figure in flat.Figures)
        {
            var xy = new List<float>();
            void Add(Point p)
            {
                float x = (float)Math.Clamp(p.X, 0, _bounds.Right);
                float y = (float)Math.Clamp(p.Y, 0, _bounds.Bottom);
                if (xy.Count > 1 && xy[^2] == x && xy[^1] == y) return;
                xy.Add(x); xy.Add(y);
            }
            Add(figure.StartPoint);
            foreach (var segment in figure.Segments)
            {
                if (segment is LineSegment line) Add(line.Point);
                else if (segment is PolyLineSegment poly)
                    foreach (var p in poly.Points) Add(p);
                else throw new InvalidOperationException("无法解析橡皮擦轨迹。");
            }
            if (xy.Count > 2 && xy[^2] == xy[0] && xy[^1] == xy[1]) xy.RemoveRange(xy.Count - 2, 2);
            if (xy.Count >= 6) cuts.Add(xy.ToArray());
        }
    }
}
