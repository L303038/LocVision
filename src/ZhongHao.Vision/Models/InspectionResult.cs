using System.IO;
using LocVision.Imaging;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Models;

public sealed class InspectionResult
{
    public string Id { get; init; } = $"{DateTime.Now:yyyyMMddHHmmssfff}_{Guid.NewGuid():N}";
    public DateTime Timestamp { get; init; } = DateTime.Now;
    public string TimeText => Timestamp.ToString("HH:mm:ss.fff");
    public string CameraId { get; init; } = string.Empty;
    public string CameraName { get; init; } = string.Empty;
    public string SourceName { get; init; } = string.Empty;
    public bool IsOk { get; init; }
    /// <summary>定位或测量未完成，未检不计入 OK/NG。</summary>
    public bool IsUndetected { get; init; }
    public string Status => IsUndetected ? "未检" : IsOk ? "OK" : "NG";
    public string Summary { get; init; } = string.Empty;
    public double CycleMs { get; init; }
    public double AreaPx { get; init; }
    public double WidthPx { get; init; }
    public double HeightPx { get; init; }
    public double WidthMm { get; init; }
    public double HeightMm { get; init; }
    public double MeanGray { get; init; }
    public double Score { get; init; }
    public int ComponentCount { get; init; }
    public int DefectCount { get; init; }
    /// <summary>筛选后实际抓取的缺陷，包含未超过允许数量的结果；原 DefectCount 仍保留 NG 统计口径。</summary>
    public int CapturedDefectCount => ToolResults.Where(r => VisionToolCatalog.IsDefectTool(r.ToolType) || r.ToolType == "AI")
        .Sum(r => r.ContourCount);
    public string DecodedText { get; init; } = string.Empty;
    public string ImagePath { get; set; } = string.Empty;
    internal InspectionSourceFile? SourceFile { get; set; }
    internal MatchDrawing? MatchedOutline { get; set; }
    internal bool HadOtherMarks { get; set; }
    internal string? SequencePath { get; set; }
    internal int? SequenceIndex { get; set; }
    public int? SequenceNumber=>SequenceIndex+1;
    public string SourceLabel=>SequencePath ?? SourceFile?.Path ?? SourceName;
    public double? MatchScore=>ToolResults.Any(r=>r.ToolType=="ShapeMatch") ? Score : null;
    public IReadOnlyList<ToolRunResult> ToolResults { get; init; } = Array.Empty<ToolRunResult>();
    // The captured pitch stays with the measurement when the operator changes recipes or recalibrates.
    internal double? RecordedPitch=>ToolResults.FirstOrDefault(r=>r.CalibratedPitch.HasValue)?.CalibratedPitch;
    internal string CalibrationIssue=>ToolResults.FirstOrDefault(r=>r.ScaleIssue.Length!=0)?.ScaleIssue ?? "";
    internal double? AreaMm2=>!IsUndetected && CalibrationIssue.Length==0 && RecordedPitch is { } pitch
        ? AreaPx*pitch*pitch : null;
}

internal sealed record InspectionSourceFile(string Path, long Length, DateTime LastWriteUtc)
{
    public static InspectionSourceFile? Capture(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists ? new InspectionSourceFile(file.FullName, file.Length, file.LastWriteTimeUtc) : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    public bool StillAvailable() => this == Capture(Path);
}

public sealed class ToolRunResult
{
    public string ToolId { get; init; } = string.Empty;
    public string ToolName { get; init; } = string.Empty;
    public string ToolType { get; init; } = string.Empty;
    public bool IsOk { get; init; }
    /// <summary>没有有效定位或测量结果时，本项未检。</summary>
    public bool IsUndetected { get; init; }
    public string Status => IsUndetected ? "未检" : IsOk ? "OK" : "NG";
    public double? ElapsedMs { get; internal set; }
    public string ElapsedText => ElapsedMs is double elapsed ? $"{elapsed:F2} ms" : "—";
    public string ValueText { get; init; } = string.Empty;
    // The calibration on the inspection frame owns the display units. Reading an older record
    // must never reinterpret it with the camera currently selected in the editor.
    internal double? CalibratedPitch { get; private set; }
    internal string ScaleIssue { get; private set; }="";
    internal void AttachUnits(CameraProfile camera,int width,int height)
    {
        var calibration=camera.Calibration;
        ScaleIssue=calibration?.Problem(camera,width,height) ?? "";
        CalibratedPitch=ScaleIssue.Length==0 ? calibration?.MmPerPixel : null;
    }
    internal string LengthText(double px)=>CalibratedPitch is { } pitch
        ? CalibratedMeasurements.Display(px*pitch)+" mm" : $"{px:0.###} px";
    internal string AreaText(double px)=>CalibratedPitch is { } pitch
        ? CalibratedMeasurements.Display(px*pitch*pitch)+" mm²" : $"{px:0.###} px²";
    public string DisplayArea=>ExecutionFailed || MissingPrerequisites || IsUndetected ? "—" : AreaText(Area);
    public string DisplayValue
    {
        get
        {
            if (ExecutionFailed || MissingPrerequisites || IsUndetected || HasDecodedText) return ValueText;
            if (ScaleIssue.Length!=0) return ValueText+" · "+ScaleIssue;
            if (CalibratedPitch is not { } k) return ValueText;
            string Dimensions(double w,double h)=>$"{CalibratedMeasurements.Display(w*k)} × {LengthText(h)}";
            if (VisionToolCatalog.IsDefectTool(ToolType))
                return $"{ContourCount} 处 · {DisplayArea}"+(ContourCount>0
                    ? $" · 最大 {AreaText(MaxArea)} · 框 {Dimensions(BoxWidthPx,BoxHeightPx)}" : "");
            return CameraToolVariants.Family(ToolType) switch
            {
                "Distance" => LengthText(DistancePx),
                "EdgePointCaliper" when ContourCount>0 => $"X {CenterColumn:0.###}   Y {CenterRow:0.###}",
                "FindCircle" or "CircleCaliper" when ContourCount>0 => $"{ContourCount} 圆 · 半径 {LengthText(RadiusPx)}",
                "FindLine" when FittedLine!=null => ValueText+" · 拟合段 "+LengthText(MeasurementGeometry.ReadLine(FittedLine,"直线").Length),
                "BlobArea" when ToolType=="BlobSum" => DisplayArea,
                "BlobArea" when ToolType is not ("BlobPresence" or "BlobCount") => $"{ContourCount} 目标 · {DisplayArea} · {Dimensions(WidthPx,HeightPx)}",
                _=>ValueText
            };
        }
    }
    // Payloads (including QR codes that literally read "ERROR") are never status flags.
    internal bool ExecutionFailed { get; init; }
    internal bool MissingPrerequisites { get; init; }
    internal bool HasDecodedText => CameraToolVariants.Family(ToolType) is "DataCode" or "FindCharacters"
        && !IsUndetected && !ExecutionFailed && !string.IsNullOrWhiteSpace(ValueText);
    public string Detail { get; init; } = string.Empty;
    public double Score { get; init; }
    public double Area { get; init; }
    /// <summary>最大单个目标/缺陷面积（缺陷工具专用）。</summary>
    public double MaxArea { get; init; }
    /// <summary>最大缺陷的外接框像素数，含首尾像素，不含显示留边。</summary>
    public int BoxWidthPx { get; init; }
    public int BoxHeightPx { get; init; }
    public int ExcludedCount { get; init; }
    public double RadiusPx { get; init; }
    public double DistancePx { get; init; }
    public double MeanGray { get; init; }
    public double GrayDeviation { get; init; }
    public double WidthPx { get; init; }
    public double HeightPx { get; init; }
    public double WidthMm { get; init; }
    public double HeightMm { get; init; }
    public int ContourCount { get; init; }
    internal int MeasuredEdgePoints { get; init; }
    internal double? FitErrorPx { get; init; }
    internal double? EdgeContrast { get; init; }
    internal string? FittedLine { get; init; }
    public double CenterRow { get; init; }
    public double CenterColumn { get; init; }
    public double Angle { get; init; }
    public IReadOnlyList<DefectBox> DefectBoxes { get; init; } = Array.Empty<DefectBox>();
}

/// <summary>图像坐标中的缺陷矩形，边界像素计入矩形。</summary>
public readonly record struct DefectBox(int Top, int Left, int Bottom, int Right);

// 同一个模型的所有检测记录共用一份未变换的轮廓。每条记录只保存自己的定位。
internal sealed record MatchDrawing(byte[] Reference,double Row,double Column,double Angle)
{
    internal DisplayOverlay Restore()
    {
        using var stream=new MemoryStream(Reference,false);
        using var outline=VisionObject.Deserialize(stream);
        VisionOps.VectorAngleToRigid(0,0,0,Row,Column,Angle,out var matrix);
        using var transform=matrix;
        VisionOps.AffineTransContourXld(outline,out var moved,transform);
        return new() { Object=moved,Color="green",LineWidth=3,Projection=this,ToolId="TEMPLATE" };
    }
}

public sealed class DisplayOverlay : IDisposable
{
    public required VisionObject Object { get; init; }
    internal MatchDrawing? Projection { get; init; }
    // 同一幅图中保留每个工具自己的标记，点选工具不需要重跑整条检测流程。
    internal string ToolId { get; set; }="";
    public string Color { get; init; } = "green";
    public string DrawMode { get; init; } = "margin";
    public int LineWidth { get; init; } = 2;
    public bool OriginalOnly { get; init; }
    public void Dispose() => Object.Dispose();
}

public sealed class InspectionFrame : IDisposable
{
    public VisionObject? Original { get; init; }
    public VisionObject? ToolInput { get; init; }
    public bool HasToolMask { get; init; }
    internal bool HasExtractedRegionMask { get; init; }
    // 相机的一次检测可包含多次分割。保留每一步的 OpenCV 区域，查看时再生成所选工具的二值图。
    internal IReadOnlyDictionary<string,VisionObject>? ToolRegions { get; init; }
    internal VisionObject? MakeToolMask(string id)
    {
        if(ToolRegions==null || !ToolRegions.TryGetValue(id,out var regions)) return null;
        VisionOps.CountObj(regions,out var count);
        using(count)
        {
            if(count.I==0)
            {
                VisionOps.GenImageConst(out var empty,"byte",Width,Height);
                return empty;
            }
        }
        VisionOps.Union1(regions,out var union);
        using(union)
        {
            VisionOps.RegionToBin(union,out var mask,255,0,Width,Height);
            return mask;
        }
    }
    public VisionObject? Binary { get; init; }
    public VisionObject? Roi { get; init; }
    public VisionObject? MainRegion { get; init; }
    public VisionObject? Defects { get; init; }
    public VisionObject? MatchContours { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public InspectionResult? Result { get; init; }
    public string CameraId { get; init; } = string.Empty;
    public string CameraName { get; init; } = string.Empty;
    public IReadOnlyList<DisplayOverlay> Overlays { get; init; } = Array.Empty<DisplayOverlay>();
    private bool _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        Original?.Dispose();
        ToolInput?.Dispose();
        if(ToolRegions!=null) foreach(var region in ToolRegions.Values) region.Dispose();
        Binary?.Dispose();
        Roi?.Dispose();
        MainRegion?.Dispose();
        Defects?.Dispose();
        MatchContours?.Dispose();
        foreach (var overlay in Overlays) overlay.Dispose();
        _disposed = true;
    }
}
