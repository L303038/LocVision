using System.Diagnostics;
using System.IO;
using System.Text.Json;
using LocVision.Imaging;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

public sealed class AiInferenceOutput
{
    public required ToolRunResult Result { get; init; }
    public IReadOnlyList<DisplayOverlay> Overlays { get; init; } = Array.Empty<DisplayOverlay>();
}

public sealed class AiInferenceService : IDisposable
{

    private readonly CameraOnnx _onnx=new();

    public AiInferenceOutput Infer(VisionObject input, CameraProfile camera) => Infer(input, camera, requireResult: false);

    internal AiInferenceOutput Infer(VisionObject input, CameraProfile camera, bool requireResult)
    {
        try
        {
            if(camera.Ai.Backend==CameraOnnx.Backend) return _onnx.Infer(input,camera.Ai);
            if(camera.Ai.Backend!="外部JSON适配器") throw new NotSupportedException("请重新选择推理后端。");
            return InferExternal(input,camera,requireResult);
        }
        catch (Exception ex)
        {
            AppLog.Error($"{camera.Name} AI 推理失败", ex);
            return new AiInferenceOutput
            {
                Result = new ToolRunResult
                {
                    ToolId = "AI", ToolName = "AI 深度学习", ToolType = "AI", IsOk = !requireResult && !camera.Ai.FailureIsNg && ex is not NotSupportedException,
                    ExecutionFailed = true, ValueText = "ERROR", Detail = "AI 推理失败：" + ex.Message
                }
            };
        }
    }

    private AiInferenceOutput InferExternal(VisionObject input, CameraProfile camera, bool requireResult)
    {
        var ai = camera.Ai;
        if (string.IsNullOrWhiteSpace(ai.AdapterPath) || !File.Exists(ai.AdapterPath))
            throw new FileNotFoundException("未配置有效的 AI 适配器程序。阿丘等模型需要由其官方 SDK 桥接为 JSON 输出。", ai.AdapterPath);
        var directory = Path.Combine(App.DataRoot, "Runtime", "AI");
        Directory.CreateDirectory(directory);
        var id = Guid.NewGuid().ToString("N");
        var imagePath = Path.Combine(directory, id + ".png");
        var outputPath = Path.Combine(directory, id + ".json");
        VisionOps.WriteImage(input, "png", 0, imagePath);
        var arguments = ai.ExtraArguments
            .Replace("{image}", imagePath, StringComparison.OrdinalIgnoreCase)
            .Replace("{model}", ai.ModelPath, StringComparison.OrdinalIgnoreCase)
            .Replace("{output}", outputPath, StringComparison.OrdinalIgnoreCase)
            .Replace("{confidence}", ai.Confidence.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{width}", ai.InputWidth.ToString(), StringComparison.OrdinalIgnoreCase)
            .Replace("{height}", ai.InputHeight.ToString(), StringComparison.OrdinalIgnoreCase)
            .Replace("{classes}", ai.ClassNames, StringComparison.OrdinalIgnoreCase);
        var start = new ProcessStartInfo
        {
            FileName = ai.AdapterPath,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(ai.AdapterPath) ?? directory
        };
        if (ai.AdapterPath.EndsWith(".py", StringComparison.OrdinalIgnoreCase))
        {
            start.FileName = "python";
            start.Arguments = $"\"{ai.AdapterPath}\" {arguments}";
        }
        using var process = Process.Start(start) ?? throw new InvalidOperationException("AI 适配器进程无法启动。");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(ai.TimeoutMs))
        {
            try { process.Kill(true); } catch { }
            throw new TimeoutException($"AI 推理超过 {ai.TimeoutMs} ms。");
        }
        Task.WaitAll(stdout, stderr);
        if (process.ExitCode != 0) throw new InvalidOperationException($"AI 适配器退出码 {process.ExitCode}：{stderr.Result}");
        if (!File.Exists(outputPath) && !string.IsNullOrWhiteSpace(stdout.Result)) File.WriteAllText(outputPath, stdout.Result);
        if (!File.Exists(outputPath)) throw new InvalidDataException("AI 适配器未生成 JSON 结果文件。");
        using var document = JsonDocument.Parse(File.ReadAllText(outputPath));
        var root = document.RootElement;
        if (requireResult && !HasExternalJudgement(root))
            throw new InvalidDataException("AI 适配器结果需包含 isOk、score 或 defects。");
        var overlays = new List<DisplayOverlay>();
        int defectCount = 0;
        if (root.TryGetProperty("defects", out var defects) && defects.ValueKind == JsonValueKind.Array)
        {
            foreach (var defect in defects.EnumerateArray().Take(ai.MaxDetections))
            {
                double row = ReadDouble(defect, "row", ReadDouble(defect, "row1", 0));
                double column = ReadDouble(defect, "column", ReadDouble(defect, "column1", 0));
                double width = ReadDouble(defect, "width", Math.Max(1, ReadDouble(defect, "column2", column + 30) - column));
                double height = ReadDouble(defect, "height", Math.Max(1, ReadDouble(defect, "row2", row + 30) - row));
                double score = ReadDouble(defect, "score", 1);
                if (score < ai.Confidence) continue;
                VisionOps.GenRectangle1(out VisionObject box, row, column, row + height, column + width);
                overlays.Add(new DisplayOverlay { Object = box, Color = "red", LineWidth = 3 });
                defectCount++;
            }
        }
        double anomalyScore = ReadDouble(root, "score", 0);
        bool isOk = ReadBool(root, "isOk", defectCount == 0 && anomalyScore < ai.NgThreshold);
        if (defectCount > 0) isOk = false;
        string label = ReadString(root, "label", isOk ? "正常" : "缺陷");
        string message = ReadString(root, "message", defectCount > 0 ? $"AI 检出 {defectCount} 处缺陷" : label);
        return new AiInferenceOutput
        {
            Result = new ToolRunResult
            {
                ToolId = "AI", ToolName = "AI 深度学习", ToolType = "AI", IsOk = isOk, Score = anomalyScore,
                ValueText = $"{label} / {anomalyScore:F3}", Detail = message, ContourCount = defectCount
            },
            Overlays = overlays
        };
    }

    private static double ReadDouble(JsonElement element, string name, double fallback) =>
        element.TryGetProperty(name, out var value) && value.TryGetDouble(out var number) ? number : fallback;

    private static bool HasExternalJudgement(JsonElement result) => result.ValueKind == JsonValueKind.Object &&
        ((result.TryGetProperty("isOk", out var ok) && ok.ValueKind is JsonValueKind.True or JsonValueKind.False)
        || (result.TryGetProperty("score", out var score) && score.ValueKind == JsonValueKind.Number && score.TryGetDouble(out double value) && double.IsFinite(value))
        || (result.TryGetProperty("defects", out var defects) && defects.ValueKind == JsonValueKind.Array));
    private static bool ReadBool(JsonElement element, string name, bool fallback) =>
        element.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : fallback;
    private static string ReadString(JsonElement element, string name, string fallback) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? fallback : fallback;

    public void Dispose() => _onnx.Dispose();
}
