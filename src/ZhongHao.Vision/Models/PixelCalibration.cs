using System.Text.Json.Serialization;

namespace ZhongHao.Vision.Models;

/// <summary>Single isotropic scale at one working plane, scoped to an individual recipe camera.</summary>
public sealed record PixelCalibration(double Pixels, double Millimetres, int ImageWidth, int ImageHeight,
    string LineA, string LineB, string Method, string DeviceId, double PreviousPixelSizeUm, DateTime SavedAt)
{
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public Dictionary<string,string>? CaliperA { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public Dictionary<string,string>? CaliperB { get; init; }
    [JsonIgnore] public double MmPerPixel => Millimetres / Pixels;
    internal bool Matches(double um) => double.IsFinite(um) && um>0 && double.IsFinite(Pixels) && Pixels>0
        && double.IsFinite(Millimetres) && Millimetres>0 && double.IsFinite(MmPerPixel*1000)
        && Math.Abs(MmPerPixel*1000-um)<=1e-10*um;

    internal string Problem(CameraProfile camera,int width,int height)
    {
        if (!Matches(camera.PixelSizeUm)) return "标定值无效，请重新标定";
        if (!string.IsNullOrEmpty(DeviceId) && camera.DeviceId!=DeviceId)
            return "相机设备已更换，请重新标定";
        if (ImageWidth>0 && ImageHeight>0 && (width!=ImageWidth || height!=ImageHeight))
            return $"标定图为 {ImageWidth} × {ImageHeight}，当前图为 {width} × {height}，请核对分辨率或重新标定";
        return "";
    }
}

public sealed partial class CameraProfile
{
    private PixelCalibration? _calibration;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PixelCalibration? Calibration
    {
        get => _calibration;
        set { if (Set(ref _calibration,value)) OnPropertyChanged(nameof(CalibrationSummary)); }
    }
    [JsonIgnore] public string CalibrationSummary => Calibration is { } c
        ? c.Problem(this,c.ImageWidth,c.ImageHeight) is { Length:>0 } warning ? warning :
            $"已标定 · {c.MmPerPixel:G8} mm/px · {c.Pixels:0.###} px = {c.Millimetres:G8} mm"
        : "未做两线标定 · 保留原有像素当量设置";

    internal void SetCalibration(PixelCalibration? calibration)
    {
        double um=calibration is null ? Calibration?.PreviousPixelSizeUm ?? PixelSizeUm : calibration.MmPerPixel*1000;
        if (!double.IsFinite(um) || um<=0) throw new ArgumentException("像素当量必须是有限正数。");
        PixelSizeUm=um;
        Calibration=calibration;
    }
}
