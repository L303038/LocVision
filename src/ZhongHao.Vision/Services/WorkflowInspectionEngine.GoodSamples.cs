using System.IO;
using System.Text.Json;
using LocVision.Imaging;
using ZhongHao.Vision.Models;
using GraySample = ZhongHao.Vision.Services.NormalRangeModel.Gray;

namespace ZhongHao.Vision.Services;

public sealed partial class WorkflowInspectionEngine
{
    private readonly Dictionary<string, SampleCache> _sampleModels = new(StringComparer.OrdinalIgnoreCase);
    private sealed record SampleCache(long Length, DateTime Written, NormalRangeModel Model, string Settings);
    internal sealed record LearnedSamples(string RelativePath, int Count, int Width, int Height);
    private sealed record LearningSettings(int Shift, double Angle, bool Normalize, string Key);

    private static LearningSettings SampleSettings(CameraProfile camera, VisionToolConfig tool)
    {
        int shift = tool.GetInt("GoodShift", 6);
        double angle = tool.GetDouble("GoodAngle", 3);
        bool normalize = tool.GetBool("GoodNormalize", true);
        if (shift is < 0 or > 24 || !double.IsFinite(angle) || angle is < 0 or > 10)
            throw new ArgumentException("多良品对比平移范围为 0～24 px，角度为 0～10°。");
        var settings = camera.Preprocess;
        string requested = tool.GetString("DefectChannel", "Camera");
        string channel = requested == "Camera" ? settings.Channel : requested;
        bool custom = requested is "Custom" or "SignedCustom";
        bool preprocess = tool.GetBool("DefectUseCameraPreprocess", false);
        string key = JsonSerializer.Serialize(new
        {
            shift, angle, normalize, channel,
            weights = channel is "Custom" or "SignedCustom"
                ? custom ? new[] { tool.GetDouble("DefectRedWeight", .299), tool.GetDouble("DefectGreenWeight", .587), tool.GetDouble("DefectBlueWeight", .114) }
                    : new[] { settings.RedWeight, settings.GreenWeight, settings.BlueWeight }
                : null,
            filters = preprocess ? new
            {
                settings.UseMedian, settings.MedianRadius, settings.GaussSize, settings.UseMean, settings.MeanMask,
                settings.UseEmphasize, settings.EmphasizeMask, settings.EmphasizeFactor, settings.Contrast, settings.Brightness
            } : null
        });
        return new(shift, angle, normalize, key);
    }

    internal static string GoodModelFile(string relative)
    {
        if (string.IsNullOrWhiteSpace(relative)) throw new InvalidOperationException("请先选择至少 3 张同工位良品图进行学习。");
        var root = Path.GetFullPath(Path.Combine(App.DataRoot, "Cameras")) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(relative, Path.GetFullPath(App.DataRoot));
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !Path.GetExtension(full).Equals(".lvg", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("良品模型路径无效，请重新学习。");
        return full;
    }

    internal LearnedSamples LearnGoodSamples(CameraProfile camera, VisionToolConfig tool, IEnumerable<string> paths,
        IProgress<(int Done, int Count)>? progress = null, CancellationToken token = default)
    {
        if (tool.Type != "GoodSampleDefect") throw new ArgumentException("请使用多良品对比工具。");
        var options = SampleSettings(camera, tool);
        var files = paths.Select(path => Path.GetFullPath(path)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (files.Length < 3) throw new ArgumentException("至少需要 3 张不同的良品图片。建议选择 8 张以上，覆盖正常光照和位置波动。");
        int index = 0;
        IEnumerable<GraySample> Inputs()
        {
            foreach (var path in files)
            {
                token.ThrowIfCancellationRequested();
                var objects = new List<VisionObject>();
                GraySample sample;
                try
                {
                    using var raw = LoadImage(path);
                    sample = GraySample.From(PrepareImage(raw, camera, objects, tool));
                }
                finally { foreach (var item in objects) item.Dispose(); }
                yield return sample;
                progress?.Report((++index, files.Length));
            }
        }

        NormalRangeModel model;
        try { model = NormalRangeModel.Learn(Inputs(), options.Shift, options.Angle, options.Normalize, token); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            string name = Path.GetFileName(files[Math.Min(index, files.Length - 1)]);
            throw new InvalidDataException($"学习「{name}」失败。{ex.Message}", ex);
        }
        token.ThrowIfCancellationRequested();
        var relative = Path.GetRelativePath(App.DataRoot, Path.Combine(camera.ModelDirectory, $"good_{Guid.NewGuid():N}.lvg"));
        var final = GoodModelFile(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(final)!);
        var pending = final + ".pending";
        try
        {
            model.Write(pending, options.Key);
            token.ThrowIfCancellationRequested();
            File.Move(pending, final);
            return new LearnedSamples(relative, model.Count, model.Anchor.Width, model.Anchor.Height);
        }
        finally
        {
            try { File.Delete(pending); }
            catch (Exception ex) { AppLog.Warning($"清理良品临时文件失败。{ex.Message}"); }
        }
    }

    internal void DiscardDraftSamples(LearnedSamples pending)
    {
        var file = GoodModelFile(pending.RelativePath);
        lock (_sampleModels) _sampleModels.Remove(file);
        try { File.Delete(file); }
        catch (Exception ex) { AppLog.Warning($"清理未采用的良品模型失败。{ex.Message}"); }
    }

    private NormalRangeModel GetSampleModel(VisionToolConfig tool, string settings)
    {
        var file = new FileInfo(GoodModelFile(tool.GetString("GoodModelPath")));
        if (!file.Exists) throw new FileNotFoundException("良品模型不可用，请重新学习或从完整相机包导入。");
        lock (_sampleModels)
        {
            if (!_sampleModels.TryGetValue(file.FullName, out var entry)
                || entry.Length != file.Length || entry.Written != file.LastWriteTimeUtc)
            {
                var (model, stored) = NormalRangeModel.Read(file.FullName);
                entry = new SampleCache(file.Length, file.LastWriteTimeUtc, model, stored);
                _sampleModels.Remove(file.FullName);
                while (_sampleModels.Count > 0 && (_sampleModels.Count >= 8 ||
                       _sampleModels.Values.Sum(item => item.Length) + file.Length > 192L * 1024 * 1024))
                    _sampleModels.Remove(_sampleModels.Keys.First());
                _sampleModels.Add(file.FullName, entry);
            }
            if (!string.Equals(entry.Settings, settings, StringComparison.Ordinal))
                throw new InvalidOperationException("检测通道、预处理或对位设置与学习时不一致，请恢复原设置或重新学习。");
            return entry.Model;
        }
    }

    internal string CheckGoodSamples(CameraProfile camera, VisionToolConfig tool)
    {
        var model = GetSampleModel(tool, SampleSettings(camera, tool).Key);
        return $"已学习 {model.Count} 张良品 · 基准 {model.Anchor.Width} × {model.Anchor.Height} px";
    }

    private VisionObject SegmentGoodSamples(VisionToolConfig tool, ToolContext context, VisionObject roi, VisionObject channel)
    {
        int delta = tool.GetInt("GoodDelta", 25);
        string polarity = tool.GetString("DefectPolarity", "Both");
        if (delta is < 1 or > 255 || polarity is not ("Both" or "Dark" or "Light"))
            throw new ArgumentException("请核对明暗方向和最小灰度差，灰度差应为 1～255。");
        var settings = SampleSettings(context.Camera, tool);
        var model = GetSampleModel(tool, settings.Key);
        var input = GraySample.From(channel);
        var pose = model.Align(input, settings.Shift, settings.Angle, settings.Normalize);
        VisionOps.GenRectangle2(out var valid, (input.Height - 1) * .5 + pose.Y, (input.Width - 1) * .5 + pose.X,
            -pose.Degrees * Math.PI / 180, (model.Anchor.Width - 1) * .5, (model.Anchor.Height - 1) * .5);
        using var footprint = valid;
        VisionOps.Intersection(roi, footprint, out var clipped);
        using var overlap = clipped;
        double coverage = Area(overlap) / Math.Max(1, Area(roi));
        if (coverage < .8)
            throw new InvalidOperationException($"有效良品覆盖仅 {coverage:P0}，请核对裁切、对位和 ROI。");
        var residual = model.Deviations(input, pose, polarity);
        using var deviation = residual.Image();
        VisionOps.ReduceDomain(deviation, overlap, out var tested);
        using var restricted = tested;
        VisionOps.Threshold(tested, out var candidates, delta, 255);
        context.SampleInfo = $"{model.Count} 张良品 · 偏移 ({pose.X:F1},{pose.Y:F1}) px，{pose.Degrees:F2}° · 覆盖 {coverage:P1}";
        return candidates;

        static double Area(VisionObject region)
        {
            VisionOps.AreaCenter(region, out var area, out var y, out var x);
            using (area) using (y) using (x) return area.Length > 0 ? area[0].D : 0;
        }
    }
}
