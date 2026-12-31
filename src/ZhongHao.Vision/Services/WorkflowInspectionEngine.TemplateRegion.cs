using LocVision.Imaging;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

public sealed partial class WorkflowInspectionEngine
{
    // This is a preview operation. It never changes training regions or saves a model.
    public RoiSettings? SuggestTemplateRegion(VisionObject input, CameraProfile camera)
    {
        var temps = new List<VisionObject>();
        try
        {
            var gray = PrepareImage(input, camera, temps);
            VisionOps.GetImageSize(gray, out var width, out var height);
            using var imageWidth = width;
            using var imageHeight = height;
            using var contrast = BuildTrainingContrast(camera.Template);
            VisionOps.InspectShapeModel(gray, out var images, out var edges, 1, contrast);
            temps.Add(images);
            temps.Add(edges);
            foreach (var mask in camera.Template.Regions.Where(r => r.Enabled && r.IsMask))
            {
                var rect = CreateFixedRoi(mask.Roi, width.I, height.I, temps);
                VisionOps.Difference(edges, rect, out var left);
                temps.Add(left);
                edges = left;
            }
            VisionOps.Connection(edges, out var components);
            temps.Add(components);
            VisionOps.SelectShape(components, out var contours, "area", "and", 6, double.MaxValue);
            temps.Add(contours);
            VisionOps.CountObj(contours, out var count);
            using var kept = count;
            if (count.I == 0) return null;
            VisionOps.Union1(contours, out var union);
            temps.Add(union);
            VisionOps.AreaCenter(union, out var area, out var row, out var column);
            using var size = area;
            using var centerRow = row;
            using var centerColumn = column;
            if (size.Length == 0 || size.D < 16) return null;
            VisionOps.SmallestRectangle1(union, out var top, out var leftEdge, out var bottom, out var right);
            using var row1 = top;
            using var col1 = leftEdge;
            using var row2 = bottom;
            using var col2 = right;
            int shorter = Math.Min(width.I, height.I);
            int margin = Math.Clamp(shorter / 60, 5, 24);
            // A model that extends up to the sensor boundary cannot move even slightly
            // at a coarse pyramid level. Leave room for motion on each side.
            int levels = camera.Template.NumLevels;
            int inset = Math.Min(shorter / 12, 1 << (levels <= 0 ? 3 : Math.Min(levels, 4)));
            double r1 = Math.Max(inset, row1.D - margin), c1 = Math.Max(inset, col1.D - margin);
            double r2 = Math.Min(height.I - 1 - inset, row2.D + margin);
            double c2 = Math.Min(width.I - 1 - inset, col2.D + margin);
            if (r2 - r1 < 4 || c2 - c1 < 4) return null;
            return new RoiSettings
            {
                Enabled = true, Row1 = r1, Column1 = c1, Row2 = r2, Column2 = c2
            };
        }
        finally { foreach (var temp in temps) temp.Dispose(); }
    }
}
