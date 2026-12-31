using System.Diagnostics;
using System.IO;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using LocVision.Imaging;
using OpenCvSharp;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

/// <summary>用于相机级异常分数和 OK/NG 二分类。输入、输出约定不匹配时拒绝判定。</summary>
internal sealed class CameraOnnx : IDisposable
{
    public const string Backend = "ONNX 异常分数 / 二分类";
    private readonly object _gate = new();
    private InferenceSession? _session;
    private (string File, DateTime Stamp, long Size) _loaded;

    public AiInferenceOutput Infer(VisionObject input, AiModelConfig ai)
    {
        var clock = Stopwatch.StartNew();
        if (!string.Equals(ai.Device, "cpu", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("本版 ONNX 相机推理使用 CPU，请把 Device 设为 cpu。");
        var file = new FileInfo(ai.ModelPath);
        if (!file.Exists || !file.Extension.Equals(".onnx", StringComparison.OrdinalIgnoreCase))
            throw new FileNotFoundException("请选择实际存在的 .onnx 模型。", ai.ModelPath);
        if (!double.IsFinite(ai.NgThreshold) || ai.NgThreshold is < 0 or > 1)
            throw new InvalidDataException("NG 分数阈值必须在 0 至 1 之间。");
        lock (_gate)
        {
            var key = (file.FullName, file.LastWriteTimeUtc, file.Length);
            if (_session == null || _loaded != key)
            {
                using var options = new SessionOptions
                {
                    IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
                    InterOpNumThreads = 1,
                    LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR
                };
                var opened = new InferenceSession(file.FullName, options);
                _session?.Dispose(); _session = opened; _loaded = key;
            }
            if (_session.InputMetadata.Count != 1 || _session.OutputMetadata.Count != 1)
                throw new InvalidDataException("相机 ONNX 需要单输入、单输出。其他模型请使用外部 JSON 适配器或流程里的专用工具。");
            var arg = _session.InputMetadata.Single();
            var dims = arg.Value.Dimensions;
            if (arg.Value.ElementType != typeof(float) || dims.Length != 4 || dims[0] is not (-1 or 1) || dims[1] is not (1 or 3))
                throw new InvalidDataException("输入应为 float32 NCHW，批次 1，灰度 1 通道或 RGB 3 通道。");
            int h = dims[2] > 0 ? dims[2] : ai.InputHeight, w = dims[3] > 0 ? dims[3] : ai.InputWidth, ch = dims[1];
            if (w is < 1 or > 8192 || h is < 1 or > 8192 || (long)w * h * ch > 50000000) throw new InvalidDataException("ONNX 输入尺寸超出范围。");
            var inputTensor = Prepare(input, w, h, ch);
            int time = ai.TimeoutMs - (int)clock.ElapsedMilliseconds;
            if (time <= 0) throw new TimeoutException("加载 ONNX 模型或预处理超时。");
            using var run = new RunOptions();
            using var limit = new CancellationTokenSource(time);
            using var cancellation = limit.Token.Register(() => run.Terminate = true);
            using var results = _session.Run(new[] { NamedOnnxValue.CreateFromTensor(arg.Key, inputTensor) },
                _session.OutputMetadata.Keys.ToArray(), run);
            if (limit.IsCancellationRequested || clock.ElapsedMilliseconds > ai.TimeoutMs)
                throw new TimeoutException("ONNX 推理超时。");
            var probabilities = results.Single().AsTensor<float>();
            if (probabilities == null || probabilities.Rank > 2 || probabilities.Rank == 2 && probabilities.Dimensions[0] != 1 ||
                probabilities.Length is not (1 or 2)) throw new InvalidDataException("请选择输出异常概率或 [OK, NG] 两个概率的模型。");
            var values = probabilities.ToArray();
            if (values.Any(p => !float.IsFinite(p) || p < 0 || p > 1) || values.Length == 2 && Math.Abs(values.Sum() - 1f) > .002f)
                throw new InvalidDataException("模型必须返回 0 至 1 的概率，不接受未经归一化的分数。");
            double score = values[^1];
            bool pass = score < ai.NgThreshold;
            return new AiInferenceOutput
            {
                Result = new ToolRunResult
                {
                    ToolId = "AI",
                    ToolName = Backend,
                    ToolType = "AI",
                    IsOk = pass,
                    Score = score,
                    ValueText = $"{(pass ? "OK" : "NG")} / {score:F4}",
                    Detail = $"ONNX · {w}×{h} · NG 概率 {score:F4}，阈值 {ai.NgThreshold:F4}"
                }
            };
        }
    }
    private static DenseTensor<float> Prepare(VisionObject input, int width, int height, int channels)
    {
        if (input.Image.Depth() != 0) throw new InvalidDataException("ONNX 输入图像需为 8 位灰度或 RGB。");
        using var resized = new Mat();
        Cv2.Resize(input.Image, resized, new Size(width, height), 0, 0, InterpolationFlags.Linear);
        using var converted = new Mat();
        if (input.Image.Channels() == 3 && channels == 1) Cv2.CvtColor(resized, converted, ColorConversionCodes.BGR2GRAY);
        else if (input.Image.Channels() == 1 && channels == 3) Cv2.CvtColor(resized, converted, ColorConversionCodes.GRAY2RGB);
        else if (channels == 3) Cv2.CvtColor(resized, converted, ColorConversionCodes.BGR2RGB);
        else resized.CopyTo(converted);
        using var flat = converted.Reshape(1);
        flat.GetArray(out byte[] bytes);
        var tensor = new DenseTensor<float>(new[] { 1, channels, height, width });
        var data = tensor.Buffer.Span;
        int plane = width * height;
        for (int i = 0; i < plane; i++) for (int c = 0; c < channels; c++)
                data[c * plane + i] = bytes[channels * i + c] / 255f;
        return tensor;
    }
    public void Dispose()
    {
        lock (_gate) { _session?.Dispose(); _session = null; }
    }
}
