using System.IO;
using LocVision.Imaging;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.ViewModels;

public sealed partial class MainViewModel
{
    // A camera that hasn't been selected since startup may not have a frame yet.
    // Read its own offline file for this editor only. Never use the automatic startup
    // placeholder as a calibration reference, or resurrect an older frame after failure.
    internal VisionObject? MeasurementImage(CameraProfile camera,out string source)
    {
        source="";
        var runtime=GetRuntime(camera.Id);
        if (runtime.FrameFailure!=null) return null;
        if (runtime.PreviewOverride!=null || runtime.ExplicitDemo || runtime.SourceName!=StartupDemoName)
        {
            var displayed=runtime.LastFrame?.Original ?? runtime.CurrentImage;
            if (displayed!=null)
            {
                source=runtime.PreviewOverride ?? runtime.SourceName;
                return displayed.CopyObj(1,1);
            }
        }
        if (camera.SourceMode!="离线图片" || !File.Exists(camera.LastImagePath)) return null;
        try
        {
            var image=_engine.LoadImage(camera.LastImagePath);
            source=camera.LastImagePath;
            return image;
        }
        catch (Exception ex)
        {
            AppLog.Warning($"无法为 {camera.Name} 打开量测图，请手动选择。{ex.Message}");
            return null;
        }
    }

    internal void SaveCalibration(CameraProfile camera, PixelCalibration? calibration)
    {
        if (!CanChangeProductRecipe || !Cameras.Contains(camera))
            throw new InvalidOperationException("请先停止运行，再为当前产品的相机保存标定。");
        var previous=camera.Calibration;
        double um=camera.PixelSizeUm;
        try
        {
            camera.SetCalibration(calibration);
            _productRecipes.Save(ActiveProductRecipe.Id,Workspace);
        }
        catch
        {
            camera.PixelSizeUm=um;
            camera.Calibration=previous;
            throw;
        }
        StatusText=$"{camera.Name} · {camera.CalibrationSummary} · 下次测量生效";
    }
}
