using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LocVision.Imaging;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Views;

public partial class ProjectImagePanel
{
    // Match the acquisition, not the most recently shown camera. Never borrow a
    // different workpiece's image when a stage is overwritten or evicted.
    private NodeChoice? StationStage(string nodeId, Guid frame) => frame == Guid.Empty ? null :
        _stages.Values.FirstOrDefault(x => x.Key?.NodeId == nodeId && x.Images?.AcquisitionId == frame);

    internal bool ShowStation(string nodeId, Guid frame)
    {
        if (StationStage(nodeId, frame) is not { } choice) return false;
        NodeSelector.SelectedItem = choice;
        ModeSelector.SelectedValue = ProjectImageViewMode.NodeOverlay;
        _fitRequested = true;
        QueueRedraw();
        return true;
    }

    internal ImageSource? StationPreview(string nodeId, Guid frame, bool full = false)
    {
        if (StationStage(nodeId, frame)?.Images is not { } stage ||
            (stage.OverlayBase ?? stage.Processed) is not { } image) return null;
        if (!full && stage.BoardPreview != null) return stage.BoardPreview;
        try
        {
            VisionOps.GetImageSize(image, out var width, out var height);
            using var w = width; using var h = height;
            double scale = Math.Min(1, Math.Min((full ? 4096d : 800d) / w.I, (full ? 3072d : 600d) / h.I));
            int cols = Math.Max(1, (int)Math.Round(w.I * scale)), rows = Math.Max(1, (int)Math.Round(h.I * scale));
            VisionOps.ZoomImageSize(image, out var small, cols, rows, "constant");
            using var resized = small;
            var plane = BitmapPlane(resized, cols, rows);
            if (plane == null) return null;
            var group = new DrawingGroup { ClipGeometry = new RectangleGeometry(new Rect(0, 0, cols, rows)) };
            using (var draw = group.Open())
            {
                draw.DrawImage(plane, new Rect(0, 0, cols, rows));
                foreach (var mark in stage.Overlays)
                {
                    try
                    {
                        VisionOps.GetObjClass(mark.Object, out var objClass);
                        using var family = objClass;
                        if (family.Length == 0) continue;
                        var color = mark.Color switch
                        {
                            "green" => Colors.SpringGreen,
                            "cyan" => Colors.DeepSkyBlue,
                            "orange" => Colors.Orange,
                            "red" => Colors.OrangeRed,
                            _ => Colors.Yellow
                        };
                        var pen = new Pen(new SolidColorBrush(color), Math.Max(1.5, mark.LineWidth * scale));
                        if (family[0].S == "region")
                        {
                            VisionOps.SmallestRectangle1(mark.Object, out var y1, out var x1, out var y2, out var x2);
                            using (y1) using (x1) using (y2) using (x2)
                            {
                                for (int i = 0; i < x1.Length; i++)
                                {
                                    var box = new Rect(new Point(x1[i].D * scale, y1[i].D * scale),
                                        new Point(x2[i].D * scale, y2[i].D * scale));
                                    box.Inflate(full ? 2 : 4, full ? 2 : 4);
                                    draw.DrawRectangle(null, new Pen(Brushes.Black, 4), box);
                                    draw.DrawRectangle(null, new Pen(Brushes.Orange, 2.5), box);
                                }
                            }
                        }
                        else if (family[0].S == "xld_cont")
                        {
                            // get_contour_xld requires one contour. A shape model normally
                            // returns a tuple containing multiple disjoint contours.
                            VisionOps.CountObj(mark.Object, out var count);
                            using var objectCount = count;
                            for (int number = 1; number <= objectCount.I; number++)
                            {
                                VisionOps.SelectObj(mark.Object, out var element, number);
                                using var contour = element;
                                VisionOps.GetContourXld(contour, out var ys, out var xs);
                                using (ys) using (xs)
                                {
                                    var x = xs.DArr; var y = ys.DArr;
                                    if (x.Length < 2) continue;
                                    var shape = new StreamGeometry();
                                    using (var path = shape.Open())
                                    {
                                        path.BeginFigure(new Point(x[0] * scale, y[0] * scale), false, false);
                                        int step = Math.Max(1, x.Length / 200);
                                        for (int k = step; k < x.Length - 1; k += step) path.LineTo(new Point(x[k] * scale, y[k] * scale), true, false);
                                        path.LineTo(new Point(x[^1] * scale, y[^1] * scale), true, false);
                                    }
                                    shape.Freeze();
                                    draw.DrawGeometry(null, pen, shape);
                                }
                            }
                        }
                    }
                    catch (Exception ex) when (ex is VisionException or ArgumentException or InvalidOperationException)
                    {
                        AppLog.Warning("已保留工位图像，叠加标记绘制失败。" + ex.Message);
                    }
                }
            }
            group.Freeze();
            var result = new DrawingImage(group);
            result.Freeze();
            if (!full) stage.BoardPreview = result;
            return result;
        }
        catch (Exception e) when (e is VisionException or ArgumentException or InvalidOperationException)
        {
            AppLog.Warning("工位预览不可用，保留检测数值。" + e.Message);
            return null;
        }
    }

    internal VisionObject? CalibrationFrame(string flow,string node,Guid acquisition,out string source)
    {
        source="";
        if (!_stages.TryGetValue(new NodeKey(flow,node),out var item) || item.Images is not { } stage
            || stage.AcquisitionId!=acquisition || (stage.Processed ?? stage.Raw) is not { } image) return null;
        source=stage.Source;
        return image.CopyObj(1,1);
    }

    internal VisionObject? DrawLineFrame(string flow,string node,string cameraId,out string source)
    {
        source="";
        var item=Recent(flow,node,cameraId);
        if (item?.Images is not { } stage || Superseded(item) || (stage.Input ?? stage.Processed ?? stage.Raw) is not { } image) return null;
        source=stage.Source;
        return image.CopyObj(1,1);
    }

    internal VisionObject? PositionFrame(string flow,string node,string cameraId,string positionId,
        string? origin,WorkPose? reference,out string source)
    {
        source="";
        var item=Recent(flow,node,cameraId);
        var stage=item==null || Superseded(item) ? null : item.Images;
        if (stage==null || stage.CameraId!=cameraId) return null;
        if (positionId==PositionBinding.Fixed)
        {
            source="固定原图 · "+stage.Source;
            return stage.Raw?.CopyObj(1,1);
        }
        if (stage.Position is not { } reading || (origin!=null && reading.Origin!=origin)) return null;
        source="位置基准 · "+stage.Source;
        if (stage.PositionId==positionId && stage.Processed!=null && (reference==null || reading.Reference==reference))
            return (stage.Input ?? stage.Processed).CopyObj(1,1);
        if (stage.Raw==null || reference==null) return null;
        return WorkflowInspectionEngine.CorrectProjectImage(stage.Raw,reference.Value,reading.Current,out _,reading.IsFeature);
    }

    internal BitmapSource? RegionPreview(string flow, string node, out string source)
    {
        source = "";
        if (!_stages.TryGetValue(new NodeKey(flow, node), out var item) || item.Images is not { } stage
            || (stage.Processed ?? stage.Raw) is not { } image) return null;
        source = stage.Source;
        return RegionBitmap(image);
    }

    internal static BitmapSource? RegionBitmap(VisionObject image)
    {
        VisionOps.GetImageSize(image, out var width, out var height);
        using var w = width;
        using var h = height;
        VisionOps.GetImageType(image, out var kind);
        using var type = kind;
        if (type.S == "byte") return BitmapPlane(image, w.I, h.I);
        VisionOps.ScaleImageMax(image, out var scaled);
        using (scaled) return BitmapPlane(scaled, w.I, h.I);
    }

    private static BitmapSource? BitmapPlane(VisionObject resized, int cols, int rows)
    {
        VisionOps.CountChannels(resized, out var channels);
        using var channelCount = channels;
        BitmapSource plane;
        if (channelCount.I == 3)
        {
            VisionOps.GetImagePointer3(resized, out var r, out var g, out var b, out var kind, out var sizeX, out var sizeY);
            using (r) using (g) using (b) using (kind) using (sizeX) using (sizeY)
            {
                if (kind.S != "byte") return null;
                int count = cols * rows;
                var rgb = new byte[count * 3];
                var temp = new byte[count];
                void Pack(IntPtr pointer, int c)
                {
                    Marshal.Copy(pointer, temp, 0, count);
                    for (int i = 0; i < count; i++) rgb[3*i+c] = temp[i];
                }
                Pack(r.IP, 0); Pack(g.IP, 1); Pack(b.IP, 2);
                plane = BitmapSource.Create(cols, rows, 96, 96, PixelFormats.Rgb24, null, rgb, cols * 3);
            }
        }
        else
        {
            VisionOps.GetImagePointer1(resized, out var ptr, out var type, out var rw, out var rh);
            using var p = ptr; using var t = type; using var iw = rw; using var ih = rh;
            if (t.S != "byte") return null;
            plane = BitmapSource.Create(cols, rows, 96, 96, PixelFormats.Gray8, null, p.IP, cols * rows, cols);
        }
        plane.Freeze();
        return plane;
    }
}
