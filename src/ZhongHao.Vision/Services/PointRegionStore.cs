using System.Globalization;
using System.IO;
using System.Text.Json;

namespace ZhongHao.Vision.Services;

// One point per file. Shapes in a layer are unioned. Additional rings in
// an individual shape are holes.
internal sealed record RegionShape(float[] Outline, float[][] Holes)
{
    internal RegionShape Scale(double sx, double sy)
    {
        float[] ScaleRing(float[] ring) => ring.Select((value, i) => (float)(value * (i % 2 == 0 ? sx : sy))).ToArray();
        return new(ScaleRing(Outline), Holes.Select(ScaleRing).ToArray());
    }
}

internal sealed record PointRegionDocument(string Point, int Width, int Height, RegionShape[] Detection,
    RegionShape[] Ignore, string? ReferenceImage = null)
{
    internal RegionShape[] Layer(bool ignore) => ignore ? Ignore : Detection;
    internal PointRegionDocument WithLayer(bool ignore, RegionShape[] shapes) =>
        ignore ? this with { Ignore = shapes } : this with { Detection = shapes };
}

internal sealed record PointRegionLayer(string Point, int Width, int Height, string Layer, RegionShape[] Shapes);

internal sealed class PointRegionStore
{
    internal const string DefaultFolder = "PointInspection/regions";
    private const string Suffix = ".roi.json";
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    private readonly string? _single;
    internal string Folder { get; }
    internal bool IsSingle => _single != null;

    internal PointRegionStore(string configured)
    {
        if (string.IsNullOrWhiteSpace(configured)) throw new ArgumentException("请指定点位区域目录。");
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(configured.Trim(), App.DataRoot));
        if (!Directory.Exists(path) && path.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase))
        {
            _single = path;
            Folder = Path.GetDirectoryName(path)!;
        }
        else
        {
            if (!Directory.Exists(path) && path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("请选择点位目录或单个 .roi.json 文件。");
            Folder = path;
        }
    }

    internal static string Key(string point)
    {
        string name = point.Trim();
        if (int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out int index))
            name = "a" + index.ToString(CultureInfo.InvariantCulture);
        if (name.Length is 0 or > 120 || name is "." or ".." || name.EndsWith('.') ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains('{') || name.Contains('}'))
            throw new ArgumentException("点位编号为空或含有无效文件名字符。");
        return name;
    }

    internal string PathFor(string point) => _single ?? WorkflowOutputPath.Resolve(Folder, "", Key(point) + Suffix);

    internal IReadOnlyList<string> Names()
    {
        if (_single != null) return [ReadDocument(_single).Point];
        if (!Directory.Exists(Folder)) return [];
        return Directory.EnumerateFiles(Folder, "*" + Suffix).Select(p => Path.GetFileName(p)[..^Suffix.Length])
            .OrderBy(p => p.Length).ThenBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal PointRegionDocument Read(string point)
    {
        string key = Key(point);
        string path = PathFor(key);
        if (!File.Exists(path)) throw new FileNotFoundException($"点位「{key}」尚未绘制区域。请打开「绘制与查看区域」后保存。{path}", path);
        var doc = ReadDocument(path);
        if (!string.Equals(doc.Point, key, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"文件中的点位「{doc.Point}」与当前点位「{key}」不符，已停止使用该区域。");
        return doc;
    }

    internal void Save(PointRegionDocument doc)
    {
        Validate(doc);
        string target = PathFor(doc.Point);
        if (_single != null && File.Exists(target) && !ReadDocument(target).Point.Equals(doc.Point, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("不能用其他点位覆盖此文件。");
        Write(target, doc, backup: true);
    }

    internal static PointRegionDocument ReadDocument(string path)
    {
        using var input = File.OpenRead(path);
        var doc = JsonSerializer.Deserialize<PointRegionDocument>(input, Json)
            ?? throw new InvalidDataException("点位文件为空。");
        Validate(doc);
        return doc;
    }

    internal static PointRegionLayer ReadLayer(string path)
    {
        using var input = File.OpenRead(path);
        var layer = JsonSerializer.Deserialize<PointRegionLayer>(input, Json);
        if (layer is not { Width: > 0, Height: > 0, Layer: "检测区" or "屏蔽区", Shapes: not null } || string.IsNullOrWhiteSpace(layer.Point))
            throw new InvalidDataException("请选择导出的单独检测区或屏蔽区文件。");
        ValidateShapes(layer.Shapes);
        return layer;
    }

    internal static void ExportLayer(string path, PointRegionDocument doc, bool ignore)
    {
        if (!path.EndsWith(".layer.json", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("单层文件请使用 .layer.json 后缀，以免覆盖完整的点位区域。");
        Write(path, new PointRegionLayer(doc.Point, doc.Width, doc.Height,
            ignore ? "屏蔽区" : "检测区", doc.Layer(ignore)), backup: false);
    }

    private static void Validate(PointRegionDocument doc)
    {
        if (string.IsNullOrWhiteSpace(doc.Point) || doc.Width <= 0 || doc.Height <= 0 ||
            doc.Detection is not { Length: > 0 } || doc.Ignore == null)
            throw new InvalidDataException("点位必须包含编号、参考宽高及至少一个检测区。仅需屏蔽时可选择「全图检测」。");
        _ = Key(doc.Point);
        ValidateShapes(doc.Detection);
        ValidateShapes(doc.Ignore);
    }

    private static void ValidateShapes(IEnumerable<RegionShape> shapes)
    {
        foreach (var shape in shapes)
        {
            if (shape?.Outline == null || shape.Holes == null) throw new InvalidDataException("缺少轮廓数据。");
            foreach (var ring in shape.Holes.Prepend(shape.Outline))
                if (ring is not { Length: >= 6 } || ring.Length % 2 != 0 || ring.Any(v => !float.IsFinite(v)))
                    throw new InvalidDataException("区域轮廓至少需要三个有效的 XY 坐标。");
        }
    }

    private static void Write<T>(string path, T data, bool backup)
    {
        WorkflowOutputPath.Prepare(path);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(output, data);
            if (backup && File.Exists(path)) File.Replace(temporary, path, path + ".bak");
            else File.Move(temporary, path, overwrite: !backup);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
