using System.IO;
using LocVision.Imaging;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.ViewModels;

public sealed partial class MainViewModel
{
    // The preview may start at a later readable image. Acquisition must still
    // account for each selected file in the operator's original order.
    private (VisionObject Image, InspectionSourceFile? File, InspectionFrame Preview, int Index)
        FirstReadablePreview(CameraProfile camera, IReadOnlyList<string> paths)
    {
        Exception? firstError = null;
        for (int index = 0; index < paths.Count; index++)
        {
            string path = paths[index];
            var source = InspectionSourceFile.Capture(path);
            VisionObject image;
            try { image = _engine.LoadImage(path); }
            catch (Exception ex) when (ex is VisionException or IOException or UnauthorizedAccessException)
            {
                firstError ??= ex;
                continue;
            }
            try
            {
                var frame = _engine.CreatePreview(image, camera, templateOnly: false, showConfiguredRegions: camera.Template.Enabled);
                return (image, source, frame, index);
            }
            catch { image.Dispose(); throw; }
        }
        throw new InvalidDataException($"所选 {paths.Count} 张图片均无法读取，已保留原输入。请检查「{Path.GetFileName(paths[0])}」的文件格式和访问权限。", firstError);
    }

    private void PublishFrameFailure(CameraProfile camera, InspectionResult failed, int? index, bool temporary = false)
    {
        var runtime = GetRuntime(camera.Id);
        var previous = runtime.LastFrame;
        runtime.LastFrame = null;
        runtime.FrameFailure = failed;
        SetDisplayedSource(camera, failed.SourceName, index, temporary);
        try
        {
            if (camera.Id == CurrentCamera.Id) DisplayFrameFailure(failed);
        }
        finally { previous?.Dispose(); }
    }

    private void DisplayFrameFailure(InspectionResult failed)
    {
        _currentFrame = null;
        OnPropertyChanged(nameof(CurrentFrame));
        SaveSnapshotCommand.RaiseCanExecuteChanged();
        CurrentToolResults.Clear();
        foreach (var item in failed.ToolResults) CurrentToolResults.Add(item);
        CurrentJudgement = failed.Status;
        CurrentDetail = failed.IsUndetected && failed.SourceFile is not null
            ? $"无法读取「{failed.SourceName}」。请检查图片是否损坏或格式不受支持。可继续检测下一张。"
            : failed.Summary;
        ImageInfo = failed.IsUndetected ? "未获取有效图像" : "检测失败";
        FrameReady?.Invoke(null);
    }

    private static InspectionResult FailedFrame(CameraProfile camera, string source, InspectionSourceFile? file,
        bool uninspected, string reason)
    {
        var label = uninspected ? "采图未完成" : "检测异常";
        var detail = string.IsNullOrWhiteSpace(source) ? reason : $"「{source}」{reason}";
        return new InspectionResult
        {
            CameraId = camera.Id, CameraName = camera.Name, SourceName = source, SourceFile = file,
            IsOk = false, IsUndetected = uninspected, Summary = $"{label}：{detail}",
            ToolResults = [new ToolRunResult { ToolId = "ERROR", ToolName = label, ToolType = "System",
                IsOk = false, IsUndetected = uninspected, ExecutionFailed = true, Detail = detail, ValueText = "ERROR" }]
        };
    }
}
