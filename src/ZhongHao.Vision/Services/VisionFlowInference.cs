using System.IO;
using System.Runtime.InteropServices;
using LocVision.Imaging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace ZhongHao.Vision.Services;

// Converted models carry their original BGR means in the graph and the label order in metadata.
internal static class VisionFlowInference
{
    internal static VisionObject Segment(string modelPath, VisionObject image, string label, double threshold, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!double.IsFinite(threshold) || threshold < 0 || threshold > 1)
            throw new ArgumentOutOfRangeException(nameof(threshold), "分割置信度范围为 0 到 1。");

        using var session = Open(modelPath);
        var model = Describe(session, "segmentation");
        int target = Array.IndexOf(model.Labels, label);
        if (target < 1)
            throw new InvalidDataException($"分割模型没有前景类别「{label}」，可选类别为 {string.Join("、", model.Labels.Skip(1))}。");
        VisionOps.GetImageSize(image, out VisionValues sourceWidth, out VisionValues sourceHeight);
        using var width = sourceWidth;
        using var height = sourceHeight;
        byte[][] channels = ResizeBgr(image, model.Width, model.Height);
        var mask = new byte[model.Width * model.Height];
        // Split on the exported tile grid to bound memory, then connect components across tile borders.
        int tile = model.TileSize;
        var input = new DenseTensor<float>(new float[3 * tile * tile], [1, 3, tile, tile]);
        var tensor = NamedOnnxValue.CreateFromTensor("pixels", input);
        for (int top = 0; top < model.Height; top += tile)
        for (int left = 0; left < model.Width; left += tile)
        {
            token.ThrowIfCancellationRequested();
            CopyTile(channels, model.Width, top, left, tile, input.Buffer.Span);
            using var outputs = session.Run([tensor]);
            var probabilities = ReadOutput(outputs.Single(), model.Labels.Length, tile);
            for (int y = 0; y < tile; y++)
            for (int x = 0; x < tile; x++)
            {
                int offset = y * tile + x;
                float score = probabilities[target * tile * tile + offset];
                if (!float.IsFinite(score)) throw new InvalidDataException("分割模型返回无效置信度。");
                if (score < threshold) continue;
                bool best = true;
                for (int c = 0; c < model.Labels.Length; c++)
                {
                    if (c == target || probabilities[c * tile * tile + offset] < score) continue;
                    best = false;
                    break;
                }
                if (best) mask[(top + y) * model.Width + left + x] = 255;
            }
        }
        token.ThrowIfCancellationRequested();
        return ToRegions(mask, model.Width, model.Height, width.I, height.I, image);
    }

    // Reuse the network across all candidate crops on the same frame.
    internal sealed class Classifier(string path) : IDisposable
    {
        private InferenceSession? _session;
        private ModelInfo? _model;
        internal string Classify(VisionObject image)
        {
            _session ??= Open(path);
            _model ??= Describe(_session, "classification");
            return Predict(_session, _model, image);
        }
        public void Dispose() => _session?.Dispose();
    }

    private static string Predict(InferenceSession session, ModelInfo model, VisionObject image)
    {
        var channels = ResizeBgr(image, model.Width, model.Height);
        var input = new DenseTensor<float>(new float[3 * model.Width * model.Height], [1, 3, model.Height, model.Width]);
        CopyTile(channels, model.Width, 0, 0, model.Width, input.Buffer.Span);
        using var outputs = session.Run([NamedOnnxValue.CreateFromTensor("pixels", input)]);
        var scores = ReadOutput(outputs.Single(), model.Labels.Length, 0);
        int index = 0;
        for (int i = 0; i < scores.Length; i++)
        {
            if (!float.IsFinite(scores[i])) throw new InvalidDataException("分类模型返回无效置信度。");
            if (scores[i] > scores[index]) index = i;
        }
        return model.Labels[index];
    }

    private static InferenceSession Open(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException($"找不到推理模型「{path}」。", path);
        using var options = new SessionOptions
        {
            IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
            InterOpNumThreads = 1,
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR
        };
        return new InferenceSession(path, options);
    }

    private sealed record ModelInfo(int Width, int Height, int TileSize, string[] Labels);

    private static ModelInfo Describe(InferenceSession session, string task)
    {
        var metadata = session.ModelMetadata.CustomMetadataMap;
        if (!metadata.TryGetValue("task", out var type) || type != task
            || !metadata.TryGetValue("layout", out var layout) || layout != "BGR byte NCHW"
            || !metadata.TryGetValue("labels", out var labels)
            || !metadata.TryGetValue("input_width", out var w) || !int.TryParse(w, out int width)
            || !metadata.TryGetValue("input_height", out var h) || !int.TryParse(h, out int height)
            || !metadata.TryGetValue("tile_size", out var size) || !int.TryParse(size, out int tile)
            || tile is < 1 or > 2048 || width is < 1 or > 8192 || height is < 1 or > 8192
            || width % tile != 0 || height % tile != 0
            || (task == "classification" && (width != tile || height != tile))
            || !session.InputMetadata.ContainsKey("pixels") || !session.OutputMetadata.ContainsKey("probabilities"))
            throw new InvalidDataException("请选用与当前任务匹配的 VisionFlow 转换模型（ONNX）。");
        var names = labels.Split('|');
        if (names.Length < 2 || names.Any(string.IsNullOrWhiteSpace))
            throw new InvalidDataException("模型的类别表不完整。");
        return new ModelInfo(width, height, tile, names);
    }

    private static ReadOnlySpan<float> ReadOutput(DisposableNamedOnnxValue output, int classes, int tile)
    {
        if (output.AsTensor<float>() is not DenseTensor<float> tensor
            || tensor.Rank != (tile == 0 ? 2 : 4) || tensor.Dimensions[0] != 1 || tensor.Dimensions[1] != classes
            || (tile != 0 && (tensor.Dimensions[2] != tile || tensor.Dimensions[3] != tile)))
            throw new InvalidDataException("模型输出尺寸与类别表或输入分块不一致。");
        return tensor.Buffer.Span;
    }

    private static byte[][] ResizeBgr(VisionObject image, int width, int height)
    {
        VisionOps.ZoomImageSize(image, out var resized, width, height, "bilinear");
        using var scaled = resized;
        VisionOps.ConvertImageType(scaled, out var converted, "byte");
        using var pixels = converted;
        VisionOps.CountChannels(pixels, out VisionValues count);
        using var channelCount = count;
        if (count.I == 1)
        {
            VisionOps.GetImagePointer1(pixels, out VisionValues ptr, out VisionValues type, out VisionValues w, out VisionValues h);
            using (ptr) using (type) using (w) using (h)
            {
                var plane = new byte[width * height];
                Marshal.Copy(ptr.IP, plane, 0, plane.Length);
                return [plane, plane, plane];
            }
        }
        if (count.I != 3) throw new InvalidDataException("推理需要灰度或三通道图像。");
        VisionOps.GetImagePointer3(pixels, out VisionValues red, out VisionValues green, out VisionValues blue,
            out VisionValues pixelType, out VisionValues cols, out VisionValues rows);
        using (red) using (green) using (blue) using (pixelType) using (cols) using (rows)
        {
            int length = width * height;
            byte[][] planes = [new byte[length], new byte[length], new byte[length]];
            Marshal.Copy(blue.IP, planes[0], 0, length);
            Marshal.Copy(green.IP, planes[1], 0, length);
            Marshal.Copy(red.IP, planes[2], 0, length);
            return planes;
        }
    }

    private static void CopyTile(byte[][] planes, int width, int top, int left, int size, Span<float> destination)
    {
        int index = 0;
        foreach (var plane in planes)
        for (int y = top; y < top + size; y++)
        {
            int offset = y * width + left;
            for (int x = 0; x < size; x++) destination[index++] = plane[offset + x];
        }
    }

    private static VisionObject ToRegions(byte[] mask, int width, int height, int sourceWidth, int sourceHeight, VisionObject image)
    {
        var handle = GCHandle.Alloc(mask, GCHandleType.Pinned);
        VisionObject binary;
        try { VisionOps.GenImage1(out binary, "byte", width, height, handle.AddrOfPinnedObject().ToInt64()); }
        finally { handle.Free(); }
        using var maskImage = binary;
        VisionOps.ZoomImageSize(maskImage, out var restored, sourceWidth, sourceHeight, "nearest_neighbor");
        using var fullSize = restored;
        VisionOps.Threshold(fullSize, out var foreground, 1, 255);
        using var region = foreground;
        VisionOps.GetDomain(image, out VisionObject domain);
        using var valid = domain;
        VisionOps.Intersection(region, valid, out VisionObject restricted);
        using var clipped = restricted;
        VisionOps.Connection(clipped, out var components);
        using var connected = components;
        VisionOps.SelectShape(connected, out var selected, "area", "and", 1.0, (double)sourceWidth * sourceHeight);
        return selected;
    }
}
