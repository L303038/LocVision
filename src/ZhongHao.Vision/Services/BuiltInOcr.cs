using System.IO;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace ZhongHao.Vision.Services;

internal sealed class BuiltInOcr : IDisposable
{
    private static readonly string ModelDirectory = Path.Combine(AppContext.BaseDirectory, "Assets", "Ocr");
    private readonly Lazy<LineModel> _lineModel = new(() => new LineModel());
    private readonly Lazy<GlyphModel> _glyphModel = new(() => new GlyphModel());

    internal readonly record struct Reading(string Text, double Confidence, bool Ambiguous = false);

    public Reading Read(OcrImage image, string layout)
    {
        bool glyph = layout == "Glyph";
        var lines = image.TextLines(layout == "Multiline", glyph);
        if (lines.Count == 0) return new Reading("", 0);
        if (glyph)
        {
            var local = _glyphModel.Value.Recognize(image, lines[0]);
            if (!local.Ambiguous && local.Confidence >= .93) return local;

            // 字形不够明确时，用含边缘留白的图块交给行识别模型复核。
            var padded = image.TextLines(false, false);
            if (padded.Count == 0) return local;
            var refined = _lineModel.Value.Recognize(image, padded[0]);
            string token = refined.Text.Trim();
            if (token.EnumerateRunes().Count() == 1 &&
                (refined.Confidence >= .90 || token == local.Text && refined.Confidence >= .75))
                return new Reading(token, refined.Confidence);
            return local with { Ambiguous = local.Ambiguous || !string.IsNullOrEmpty(token) && token != local.Text };
        }
        var recognized = lines.Select(line => _lineModel.Value.Recognize(image, line)).ToArray();
        return new Reading(string.Join("\n", recognized.Select(r => r.Text)), recognized.Min(r => r.Confidence));
    }

    public void Dispose()
    {
        if (_lineModel.IsValueCreated) _lineModel.Value.Dispose();
    }

    private sealed class LineModel : IDisposable
    {
        private const int InputHeight = 48;
        private readonly InferenceSession _session;
        private readonly string _input;
        private readonly string[] _characters;

        public LineModel()
        {
            _characters = JsonSerializer.Deserialize<string[]>(File.ReadAllText(Path.Combine(ModelDirectory, "paddle-characters.json")))
                ?? throw new InvalidDataException("内置 OCR 字符表无法加载。");
            using var options = new SessionOptions
            {
                IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
                LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
            };
            _session = new InferenceSession(Path.Combine(ModelDirectory, "paddle-rec.onnx"), options);
            _input = _session.InputMetadata.Keys.Single();
        }

        public Reading Recognize(OcrImage image, OcrImage.Crop line)
        {
            int textWidth = (int)Math.Ceiling(InputHeight * (double)line.Width / line.Height);
            if (textWidth > 3200) throw new ArgumentException("字符行过长或过矮，请将文字分段框选。");
            int inputWidth = Math.Max(320, (textWidth + 31) / 32 * 32);
            int plane = InputHeight * inputWidth;
            float[] samples = new float[3 * plane];
            double stepX = (double)line.Width / textWidth, stepY = (double)line.Height / InputHeight;
            for (int y = 0; y < InputHeight; y++)
            for (int x = 0; x < textWidth; x++)
            {
                float value = image.Sample(line, (x + .5) * stepX - .5, (y + .5) * stepY - .5);
                int i = y * inputWidth + x;
                samples[i] = samples[i + plane] = samples[i + 2 * plane] = value;
            }
            var input = new DenseTensor<float>(samples, [1, 3, InputHeight, inputWidth]);
            using var results = _session.Run([NamedOnnxValue.CreateFromTensor(_input, input)]);
            if (results.Single().AsTensor<float>() is not DenseTensor<float> output || output.Rank != 3)
                throw new InvalidDataException("内置 OCR 模型输出格式不正确。");
            int classes = output.Dimensions[2];
            if (classes != _characters.Length + 1 && classes != _characters.Length + 2)
                throw new InvalidDataException("内置 OCR 模型与字符表不匹配。");
            return Decode(output.Buffer.Span, classes);
        }

        private Reading Decode(ReadOnlySpan<float> values, int classes)
        {
            var text = new StringBuilder();
            double weakest = 1;
            int previous = 0;
            float peak = 0;
            for (int at = 0; at < values.Length; at += classes)
            {
                var row = values.Slice(at, classes);
                int best = 0;
                for (int i = 1; i < row.Length; i++)
                    if (row[i] > row[best]) best = i;
                if (best == previous)
                {
                    peak = Math.Max(peak, row[best]);
                    continue;
                }
                if (previous > 0) Append(previous, peak);
                previous = best;
                peak = row[best];
            }
            if (previous > 0) Append(previous, peak);
            return new Reading(text.ToString(), text.Length == 0 ? 0 : weakest);

            void Append(int index, float score)
            {
                string token = index <= _characters.Length ? _characters[index - 1] : " ";
                text.Append(token);
                if (!string.IsNullOrWhiteSpace(token)) weakest = Math.Min(weakest, Math.Clamp(score, 0, 1));
            }
        }

        public void Dispose() => _session.Dispose();
    }

    private sealed class GlyphModel
    {
        private const int CellCount = 24;
        private const int WordCount = CellCount * CellCount / 64;
        private readonly Glyph[] _glyphs;

        private readonly record struct Glyph(int CodePoint, double LogRatio, ulong[] Bits, ulong[] Dilated, int Ink);

        public GlyphModel()
        {
            using var source = new BinaryReader(File.OpenRead(Path.Combine(ModelDirectory, "industrial-glyphs.bin")));
            if (source.ReadUInt32() != 0x3147485A) throw new InvalidDataException("内置单字库格式不正确。");
            int classes = source.ReadInt32(), count = source.ReadInt32();
            if (classes <= 0 || count < classes || source.BaseStream.Length != 12L + count * (8L + WordCount * 8L))
                throw new InvalidDataException("内置单字库不完整。");
            _glyphs = new Glyph[count];
            for (int i = 0; i < _glyphs.Length; i++)
            {
                int code = source.ReadInt32();
                double ratio = Math.Log(source.ReadSingle());
                var bits = new ulong[WordCount];
                for (int j = 0; j < bits.Length; j++) bits[j] = source.ReadUInt64();
                var dilated = new ulong[WordCount];
                Dilate(bits, dilated);
                _glyphs[i] = new Glyph(code, ratio, bits, dilated, bits.Sum(BitOperations.PopCount));
            }
        }

        public Reading Recognize(OcrImage image, OcrImage.Crop box)
        {
            Span<ulong> bits = stackalloc ulong[WordCount];
            bits.Clear();
            for (int row = 0; row < CellCount; row++)
            for (int col = 0; col < CellCount; col++)
            {
                int x = box.X + (2 * col + 1) * box.Width / (2 * CellCount);
                int y = box.Y + (2 * row + 1) * box.Height / (2 * CellCount);
                if (image.IsInk(x, y))
                {
                    int index = row * CellCount + col;
                    bits[index / 64] |= 1UL << (index % 64);
                }
            }
            Span<ulong> expanded = stackalloc ulong[WordCount];
            Dilate(bits, expanded);
            int ink = 0;
            foreach (ulong word in bits) ink += BitOperations.PopCount(word);
            if (ink == 0) return new Reading("", 0);
            double logRatio = Math.Log((double)box.Width / box.Height);
            double best = 0, second = 0;
            int codePoint = 0;
            foreach (var glyph in _glyphs)
            {
                int intersection = 0, covered = 0;
                for (int i = 0; i < bits.Length; i++)
                {
                    intersection += BitOperations.PopCount(bits[i] & glyph.Bits[i]);
                    covered += BitOperations.PopCount(bits[i] & glyph.Dilated[i])
                        + BitOperations.PopCount(expanded[i] & glyph.Bits[i]);
                }
                // 允许一格的笔划位置差，同时保留原始轮廓重合度和宽高比。
                double overlap = (double)intersection / (ink + glyph.Ink - intersection);
                double coverage = (double)covered / (ink + glyph.Ink);
                double score = .70 * overlap + .30 * coverage - .16 * Math.Abs(logRatio - glyph.LogRatio);
                if (glyph.CodePoint == codePoint) best = Math.Max(best, score);
                else if (score > best)
                {
                    second = best;
                    best = score;
                    codePoint = glyph.CodePoint;
                }
                else second = Math.Max(second, score);
            }
            return codePoint == 0 ? new Reading("", 0) : new Reading(char.ConvertFromUtf32(codePoint), best, best - second < 0.02);
        }

        private static void Dilate(ReadOnlySpan<ulong> bits, Span<ulong> destination)
        {
            Span<ulong> rows = stackalloc ulong[CellCount + 2];
            rows.Clear();
            destination.Clear();
            const ulong rowMask = (1UL << CellCount) - 1;
            for (int y = 0; y < CellCount; y++)
            {
                int start = y * CellCount, word = start / 64, shift = start % 64;
                ulong row = bits[word] >> shift;
                if (shift + CellCount > 64) row |= bits[word + 1] << (64 - shift);
                rows[y + 1] = row & rowMask;
            }
            for (int y = 0; y < CellCount; y++)
            {
                ulong row = rows[y + 1] | rows[y + 1] << 1 | rows[y + 1] >> 1 | rows[y] | rows[y + 2];
                row &= rowMask;
                int start = y * CellCount, word = start / 64, shift = start % 64;
                destination[word] |= row << shift;
                if (shift + CellCount > 64) destination[word + 1] |= row >> (64 - shift);
            }
        }
    }
}
