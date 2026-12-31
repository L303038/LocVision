using System.IO;
using System.Text;
using System.Text.Json;
using LocVision.Imaging;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

public sealed class ResultArchiveService
{
    internal InspectionMarkCache CameraMarks { get; }=new();

    public void SaveImages(InspectionFrame frame, InspectionResult result, CameraProfile camera)
    {
        if (frame.Original is null || (!camera.SaveOkImages && result.IsOk) || (!camera.SaveNgImages && !result.IsOk)) return;
        string path = WorkflowOutputPath.Resolve(Path.Combine(App.DataRoot, "Images"), camera.ArchiveDirectory,
            Path.Combine(result.Status, result.Timestamp.ToString("yyyyMMdd"), $"{result.Timestamp:HHmmssfff}_{result.Status}_{result.Id}.png"));
        WorkflowOutputPath.Prepare(path);
        if(!TryArchiveOriginalPng(result.SourceFile,frame,path))
            VisionOps.WriteImage(frame.Original, "png 1", 0, path);
        result.ImagePath = path;
    }

    private static bool TryArchiveOriginalPng(InspectionSourceFile? file,InspectionFrame frame,string destination)
    {
        // 离线源图已经是 PNG 时，无需再压缩一遍。源文件变动、格式不同或来自相机时，
        // 改为写本次实际使用的内存原图。不能把运行后被替换的文件存成这一帧的证据。
        if(file==null || !Path.GetExtension(file.Path).Equals(".png",StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            using var input=new FileStream(file.Path,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.SequentialScan);
            if(!file.StillAvailable() || input.Length<33) return false;
            Span<byte> header=stackalloc byte[24];
            input.ReadExactly(header);
            if(!header[..8].SequenceEqual((ReadOnlySpan<byte>)[137,80,78,71,13,10,26,10]) ||
                !header[12..16].SequenceEqual("IHDR"u8) ||
                System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header[16..20])!=frame.Width ||
                System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header[20..24])!=frame.Height) return false;
            input.Position=0;
            using var output=new FileStream(destination,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            input.CopyTo(output);
            return true;
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { return false; }
    }

    internal (InspectionFrame? Frame, string ImageSource) LoadForReview(InspectionResult result,bool cameraView=false)
    {
        bool archived = File.Exists(result.ImagePath);
        string path;
        if (archived) path = result.ImagePath;
        else if (result.SourceFile is { } source && source.StillAvailable()) path = source.Path;
        else
        {
            return (null, result.SourceFile is null ? "这条记录没有可用的原图。"
                : "离线源图已移动或修改，当前仅显示检测记录。");
        }

        VisionObject? original = null;
        var overlays = new List<DisplayOverlay>();
        var regions = new Dictionary<string,VisionObject>(StringComparer.Ordinal);
        try
        {
            VisionOps.ReadImage(out original, path);
            VisionOps.GetImageSize(original, out VisionValues width, out VisionValues height);
            using var widthTuple=width;
            using var heightTuple=height;
            if(!cameraView || !CameraMarks.TryRead(result,overlays,regions))
            foreach (var tool in result.ToolResults)
            {
                var boxes = tool.DefectBoxes.Where(b => b.Top >= 0 && b.Left >= 0 && b.Bottom >= b.Top &&
                    b.Right >= b.Left && b.Bottom < height.I && b.Right < width.I).ToArray();
                if (boxes.Length == 0) continue;
                VisionOps.GenRectangle1(out VisionObject region,
                    new VisionValues(boxes.Select(b => b.Top).ToArray()), new VisionValues(boxes.Select(b => b.Left).ToArray()),
                    new VisionValues(boxes.Select(b => b.Bottom).ToArray()), new VisionValues(boxes.Select(b => b.Right).ToArray()));
                overlays.Add(new DisplayOverlay { Object = region, Color = "orange", LineWidth = 2, ToolId=tool.ToolId });
            }
            return (new InspectionFrame { Original = original, Width = width.I, Height = height.I, Overlays = overlays, ToolRegions=regions,
                CameraId=result.CameraId,CameraName=result.CameraName,Result=cameraView ? result : null },
                archived ? "检测时归档的原图" : "离线源图 · 文件大小和修改时间与检测时一致");
        }
        catch
        {
            original?.Dispose();
            foreach (var overlay in overlays) overlay.Dispose();
            foreach(var area in regions.Values) area.Dispose();
            throw;
        }
    }

    public string ExportCsv(IEnumerable<InspectionResult> results, string path, string recipeName = "")
    {
        var records=results as IReadOnlyList<InspectionResult> ?? results.ToArray();
        bool includeScale=records.Any(r=>r.RecordedPitch.HasValue || r.CalibrationIssue.Length!=0);
        string directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(directory);
        string pending = Path.Combine(directory, $".locvison-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var csv = new StreamWriter(pending, false, new UTF8Encoding(true)))
            {
                csv.WriteLine("时间,结果,图像来源,判定说明,周期ms,面积px,宽度px,高度px,宽度mm,高度mm,平均灰度,匹配分数,连通域数,缺陷数,识码内容,存图路径,产品配方,相机名称,相机ID,记录ID,实际抓取数,宽高触边剔除数,缺陷框JSON"+
                    (includeScale ? ",面积mm²,标定比例mm/px,标定提示" : ""));
                foreach (var r in records)
                {
                    bool suppress=r.CalibrationIssue.Length!=0 || r.RecordedPitch.HasValue && r.IsUndetected;
                    string boxes = JsonSerializer.Serialize(r.ToolResults.Where(t => t.DefectBoxes.Count > 0)
                        .Select(t => new { t.ToolId, t.ToolName, Boxes = t.DefectBoxes }));
                    var fields=new List<string>
                    {
                        r.Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff"), r.Status, r.SourceName, r.Summary,
                        r.CycleMs.ToString("F2"), r.AreaPx.ToString("F1"), r.WidthPx.ToString("F2"), r.HeightPx.ToString("F2"),
                        suppress ? "" : r.WidthMm.ToString("F3"), suppress ? "" : r.HeightMm.ToString("F3"), r.MeanGray.ToString("F2"), r.Score.ToString("F4"),
                        r.ComponentCount.ToString(), r.DefectCount.ToString(), r.DecodedText, r.ImagePath,
                        recipeName, r.CameraName, r.CameraId, r.Id, r.CapturedDefectCount.ToString(),
                        r.ToolResults.Sum(t => t.ExcludedCount).ToString(), boxes
                    };
                    if (includeScale) fields.AddRange([r.AreaMm2 is { } area ? MeasurementGeometry.N(area) : "",
                        r.RecordedPitch is { } pitch ? MeasurementGeometry.N(pitch) : "",r.CalibrationIssue]);
                    csv.WriteLine(string.Join(',',fields.Select(Escape)));
                }
            }
            File.Move(pending, path, overwrite: true);
            return path;
        }
        finally
        {
            try { File.Delete(pending); }
            catch (Exception ex) { AppLog.Warning($"清理导出临时文件失败。{ex.Message}"); }
        }
    }

    private static string Escape(string value) => $"\"{(value ?? string.Empty).Replace("\"", "\"\"")}\"";
}
