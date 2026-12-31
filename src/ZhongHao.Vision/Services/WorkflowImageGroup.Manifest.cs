using System.IO;
using System.Text;
using Microsoft.VisualBasic.FileIO;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

// Offline only. Paths are bound by the station header, never sorted by name or inferred
// from the neighboring row. Do not cache or decode the actual frames during import.
internal sealed partial record WorkflowImageGroup
{
    internal static WorkflowImageGroup[] ReadManifest(ProjectWorkflow project, string file, string batch)
    {
        if (!PartTracking.Identifier(batch) || DashboardFlow(project) is not { } flow)
            throw new InvalidDataException("请先设置离线批次并确认各工位与相机一一对应。");
        var (required, bindings) = Bindings(project, flow.Id);
        if (!LocalFile(file) || !string.Equals(Path.GetExtension(file), ".csv", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择本地 CSV 清单。");
        var folder = Path.GetDirectoryName(file)!;
        using var stream = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > 8 * 1024 * 1024) throw new InvalidDataException("清单文件过大，请分为 8 MB 以内的文件。");
        using var reader = new TextFieldParser(stream, new UTF8Encoding(false, true), true)
        {
            TextFieldType = FieldType.Delimited, HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = true
        };
        reader.SetDelimiters(",");
        int line = 1;
        try
        {
            string[] header = reader.ReadFields() ?? [];
            var labels = new HashSet<string>(header.Skip(1), StringComparer.OrdinalIgnoreCase);
            if (header.Length != required.Length + 1 || header[0] != "工件号" || !labels.SetEquals(required))
                throw new InvalidDataException($"表头应为 工件号,{string.Join(",", required)}，每站一列。");
            string[] cameras = header.Skip(1).Select(s => bindings[s]).ToArray();
            var pieces = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            List<WorkflowImageGroup> result = [];
            while (!reader.EndOfData)
            {
                line = (int)reader.LineNumber;
                if (result.Count >= 1000) throw new InvalidDataException("单次最多 1000 件，请分批试跑。");
                var cells = reader.ReadFields();
                if (cells == null || cells.Length != header.Length)
                    throw new InvalidDataException($"第 {line} 行列数不符，需填写工件号和 {required.Length} 张图。");
                var part = cells[0];
                if (!PartTracking.Identifier(part)) throw new InvalidDataException($"第 {line} 行工件号无效，请用 1 至 64 个汉字、字母、数字、短横线或下划线。");
                if (!pieces.Add(part)) throw new InvalidDataException($"第 {line} 行工件号 {part} 重复。");
                var paths = new Dictionary<string, string>(StringComparer.Ordinal);
                var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 1; i < cells.Length; i++)
                {
                    string pos = $"第 {line} 行 {part} · {header[i]}";
                    var raw = cells[i];
                    if (string.IsNullOrWhiteSpace(raw) || raw.IndexOfAny(['\r','\n']) >= 0 || Path.IsPathRooted(raw) && !LocalFile(raw))
                        throw new InvalidDataException($"{pos} 需要本地图片路径。");
                    var path = Path.GetFullPath(raw, folder);
                    if (!LocalFile(path) || Path.GetExtension(path).ToLowerInvariant() is not (".bmp" or ".png" or ".jpg" or ".jpeg" or ".tif" or ".tiff"))
                        throw new InvalidDataException($"{pos} 仅支持本地 BMP、PNG、JPEG 或 TIFF 图片。");
                    if (!used.Add(path)) throw new InvalidDataException($"{pos} 与本行其它工位共用同一张图。");
                    if (files.Add(path) && (!File.Exists(path) || new FileInfo(path).Length == 0))
                        throw new InvalidDataException($"{pos} 缺图或文件为空 · {Path.GetFileName(path)}");
                    paths.Add(cameras[i-1], path);
                }
                result.Add(new(part, paths) { TargetBatch = batch });
            }
            if (result.Count == 0) throw new InvalidDataException("清单缺少数据行。每行一个工件，按行顺序执行。");
            return result.ToArray();
        }
        catch (MalformedLineException e) { throw new InvalidDataException($"第 {e.LineNumber} 行 CSV 引号或分隔符有误。", e); }
        catch (DecoderFallbackException e) { throw new InvalidDataException("请另存为 CSV UTF-8 后重新选择。", e); }
        catch (ArgumentException e) { throw new InvalidDataException($"第 {line} 行路径无效。", e); }
    }

    private static bool LocalFile(string path) => Path.IsPathFullyQualified(path) && path.Length >= 3 &&
        char.IsAsciiLetter(path[0]) && path[1] == ':' && path.IndexOf(':', 2) < 0;

    internal static void WriteTemplate(string path, string[] names)
    {
        var header = "工件号," + string.Join(",", names);
        var rows = new[] { "A001", "A002" }.Select(id => id + "," + string.Join(",", names.Select(s => $"{id}_{s}.bmp")));
        File.WriteAllLines(path, [header, ..rows], new UTF8Encoding(true));
    }
}
