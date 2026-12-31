using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ZhongHao.Vision.Views;

// Only draw on an archive from the same station. Coordinates in the workflow
// are x,y,width,height in the original image, before WIC preview downsampling.
public sealed class ReviewFrame : Image
{
    private Rect[] _regions = [];
    private bool _marks = true;
    internal int Count => _regions.Length;
    internal int FocusedIndex { get; private set; } = -1;

    internal void SetRegions(string fields, Size pixels)
    {
        FocusedIndex = -1;
        _regions = Source == null ? [] : Parse(fields, pixels);
        InvalidateVisual();
    }

    internal static Rect[] Parse(string fields, Size pixels)
    {
        double w = pixels.Width, h = pixels.Height;
        if (w <= 0 || h <= 0 || !double.IsFinite(w) || !double.IsFinite(h)) return [];
        var result = new List<Rect>();
        foreach (var token in fields.Split('|', 49))
        {
            if (result.Count >= 48) break;
            var xy = token.Split(',', 5, StringSplitOptions.TrimEntries);
            if (xy.Length != 4 ||
                !int.TryParse(xy[0], NumberStyles.None, CultureInfo.InvariantCulture, out var x) ||
                !int.TryParse(xy[1], NumberStyles.None, CultureInfo.InvariantCulture, out var y) ||
                !int.TryParse(xy[2], NumberStyles.None, CultureInfo.InvariantCulture, out var width) ||
                !int.TryParse(xy[3], NumberStyles.None, CultureInfo.InvariantCulture, out var height) ||
                width < 1 || height < 1 || x > w - width || y > h - height) continue;
            result.Add(new Rect(x / w, y / h, width / w, height / h));
        }
        return result.ToArray();
    }

    internal void ShowMarks(bool enabled)
    {
        _marks = enabled;
        if (!enabled) FocusedIndex = -1;
        InvalidateVisual();
    }

    internal Rect LocateNext()
    {
        if (_regions.Length == 0) return Rect.Empty;
        FocusedIndex = (FocusedIndex + 1) % _regions.Length;
        InvalidateVisual();
        return _regions[FocusedIndex];
    }

    private static Pen Stroke(Color color, double width)
    {
        var pen = new Pen(new SolidColorBrush(color), width);
        pen.Freeze();
        return pen;
    }

    private static readonly Pen Halo = Stroke(Color.FromArgb(195, 14, 20, 28), 3.7);
    private static readonly Pen Mark = Stroke(Color.FromRgb(255, 180, 35), 1.8);
    private static readonly Pen Highlight = Stroke(Color.FromRgb(58, 242, 251), 2.2);

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (!_marks || Source == null || Count == 0) return;
        // Image draws its source into RenderSize. Paint in the identical rectangle
        // so letterboxing, zoom and panning cannot move a mark away from the part.
        for (int i = 0; i < Count; i++)
        {
            var r = _regions[i];
            var box = new Rect(RenderSize.Width * r.X, RenderSize.Height * r.Y,
                RenderSize.Width * r.Width, RenderSize.Height * r.Height);
            // Draw outside the measurement so a sub-5-pixel defect remains visible.
            box.Inflate(2.5, 2.5);
            dc.DrawRectangle(null, Halo, box);
            dc.DrawRectangle(null, i == FocusedIndex ? Highlight : Mark, box);
        }
    }
}
