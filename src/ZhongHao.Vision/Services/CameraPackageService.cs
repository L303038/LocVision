using LocVision.Imaging;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

internal sealed class CameraPackageService
{
    internal const string Extension = ".zhcamera";
    private const string ManifestName = "camera.json";
    private const string Format = "ZhongHao.Camera";
    private const string TemplateImage = "template-image.png";
    private const string TemplateModel = "template-model.ocvmodel";
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, IgnoreReadOnlyProperties = true };

    private sealed record Asset(string Name, long Length, string Sha256);
    private sealed record Manifest(string Format, int Version, CameraProfile Camera, List<Asset> Assets);
    internal sealed class ImportedCamera(CameraProfile camera, IReadOnlyList<string> notices, string directory) : IDisposable
    {
        private bool _committed;
        public CameraProfile Camera { get; } = camera;
        public IReadOnlyList<string> Notices { get; } = notices;

        public void Commit() => _committed = true;

        public void Dispose()
        {
            if (!_committed && Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    public IReadOnlyList<string> Export(string path, CameraProfile camera)
    {
        camera = new CameraWorkspaceService().Snapshot(camera);
        string destination = Path.GetFullPath(path);
        string temporary = Path.Combine(Path.GetDirectoryName(destination)!, $".zhcamera-{Guid.NewGuid():N}.tmp");
        bool created = false;
        var notices = new List<string>();
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                using var archive = new ZipArchive(output, ZipArchiveMode.Create);
                var assets = new List<Asset>();
                if (camera.Template.HasSourceImage)
                    Include(camera.TemplateImagePath, TemplateImage, "模板原图");
                if (camera.Template.IsTrained || File.Exists(camera.ShapeModelPath))
                    Include(camera.ShapeModelPath, TemplateModel, "形状模板模型");
                camera.Template.ModelPath = "";

                for (int i = 0; i < camera.Tools.Count; i++)
                {
                    var tool = camera.Tools[i];
                    if (tool.Type == "GoodSampleDefect")
                    {
                        string local = tool.GetString("GoodModelPath");
                        string portable = $"good-{i}.lvg";
                        if (string.IsNullOrWhiteSpace(local))
                        {
                            notices.Add($"{tool.Name}尚未学习良品。");
                            continue;
                        }
                        tool.Parameters["GoodModelPath"] = Include(WorkflowInspectionEngine.GoodModelFile(local), portable,
                            $"{tool.Name}的良品模型") ? portable : "";
                        continue;
                    }
                    string reference = tool.GetString("ReferenceImagePath");
                    if (tool.Type != "ReferenceDefect" || string.IsNullOrWhiteSpace(reference)) continue;
                    string source = Path.GetFullPath(Path.Combine(App.DataRoot, reference));
                    string name = $"reference-{i}" + SafeExtension(source);
                    tool.Parameters["ReferenceImagePath"] = Include(source, name, $"{tool.Name}的良品参考图") ? name : "";
                }

                string model = camera.Ai.ModelPath;
                if (!string.IsNullOrWhiteSpace(model))
                {
                    string name = "ai-model" + SafeExtension(model);
                    camera.Ai.ModelPath = Include(model, name, "AI 模型") ? name : "";
                }
                if (camera.Ai.Backend!=CameraOnnx.Backend && !string.IsNullOrWhiteSpace(camera.Ai.AdapterPath))
                    notices.Add("外部 AI 适配器需在目标电脑重新选择。");
                camera.Ai.AdapterPath = "";
                camera.ImageFolder = "";
                camera.LastImagePath = "";
                using (var manifest = archive.CreateEntry(ManifestName, CompressionLevel.Fastest).Open())
                    JsonSerializer.Serialize(manifest, new Manifest(Format, 1, camera, assets), Json);

                bool Include(string source, string name, string label)
                {
                    if (!File.Exists(source))
                    {
                        notices.Add($"{label}文件缺失，已导出其配置。");
                        return false;
                    }
                    using var input = File.OpenRead(source);
                    if (input.Length == 0)
                    {
                        notices.Add($"{label}文件为空，已导出其配置。");
                        return false;
                    }
                    using var entry = archive.CreateEntry($"assets/{name}", CompressionLevel.Fastest).Open();
                    assets.Add(new Asset(name, input.Length, CopyAndHash(input, entry, input.Length)));
                    return true;
                }
            }
            File.Move(temporary, destination, overwrite: true);
            created = false;
            return notices;
        }
        finally { if (created) File.Delete(temporary); }
    }

    public ImportedCamera Import(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
            if (!entries.TryAdd(entry.FullName, entry)) throw new InvalidDataException("相机包内有重名文件。");
        if (!entries.TryGetValue(ManifestName, out var manifestEntry) || manifestEntry.Length > 8 * 1024 * 1024)
            throw new InvalidDataException("找不到有效的相机包配置。");
        var json = new byte[(int)manifestEntry.Length];
        using (var stream = manifestEntry.Open())
        {
            stream.ReadExactly(json);
            if (stream.ReadByte() != -1) throw new InvalidDataException("相机包配置长度不符。");
        }
        var manifest = JsonSerializer.Deserialize<Manifest>(json, Json);
        if (manifest is null || manifest.Format != Format || manifest.Version != 1 || manifest.Camera is null || manifest.Assets is null)
            throw new InvalidDataException("该相机包的格式或版本不受支持。");

        var camera = manifest.Camera;
        CameraWorkspaceService.NormalizeCamera(camera);
        if (string.IsNullOrWhiteSpace(camera.Name) || camera.Tools.Any(t => string.IsNullOrWhiteSpace(t.Id))
            || camera.Tools.Select(t => t.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != camera.Tools.Count)
            throw new InvalidDataException("相机名称或工具 ID 无效。");
        camera.Id = Guid.NewGuid().ToString("N");
        camera.ImageFolder = "";
        camera.LastImagePath = "";
        camera.Ai.AdapterPath = "";

        var assets = new Dictionary<string, Asset>(StringComparer.OrdinalIgnoreCase);
        foreach (var asset in manifest.Assets)
        {
            if (asset is null || string.IsNullOrWhiteSpace(asset.Name) || !assets.TryAdd(asset.Name, asset)
                || asset.Length <= 0 || asset.Sha256?.Length != 64)
                throw new InvalidDataException("相机包的文件清单无效。");
        }
        if (entries.Count != assets.Count + 1)
            throw new InvalidDataException("相机包的文件数量与清单不一致。");

        string root = Path.GetFullPath(Path.Combine(App.DataRoot, "Cameras"));
        string target = Path.Combine(root, camera.Id);
        string staging = Path.Combine(root, $".import-{camera.Id}");
        string models = Path.Combine(staging, "Models");
        Directory.CreateDirectory(models);
        var notices = new List<string>();
        try
        {
            if (camera.Template.HasSourceImage && !Restore(TemplateImage, Path.GetFileName(camera.TemplateImagePath)))
                notices.Add("模板原图未随包导入。");
            bool restoredModel = Restore(TemplateModel, Path.GetFileName(camera.ShapeModelPath));
            camera.Template.ModelPath = restoredModel ? camera.ShapeModelPath : "";
            if (camera.Template.IsTrained && !restoredModel)
            {
                camera.Template.IsTrained = false;
                notices.Add("未导入定位模型，请重新训练模板后再检测。");
            }

            for (int i = 0; i < camera.Tools.Count; i++)
            {
                var tool = camera.Tools[i];
                if (tool.Type == "GoodSampleDefect")
                {
                    string? goodPath = RestorePortable(tool.GetString("GoodModelPath"), $"good-{i}");
                    if (goodPath is not null)
                    {
                        if (!goodPath.EndsWith(".lvg", StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("相机包的良品模型文件类型无效。");
                        _ = NormalRangeModel.Read(Path.Combine(models, Path.GetFileName(goodPath)));
                    }
                    tool.Parameters["GoodModelPath"] = goodPath is null ? "" : Path.GetRelativePath(App.DataRoot, goodPath);
                    if (goodPath is null && tool.Enabled) notices.Add($"{tool.Name}需要重新学习良品。");
                    continue;
                }
                if (tool.Type != "ReferenceDefect") continue;
                string portable = tool.GetString("ReferenceImagePath");
                string? restored = RestorePortable(portable, $"reference-{i}");
                tool.Parameters["ReferenceImagePath"] = restored is null ? "" : Path.GetRelativePath(App.DataRoot, restored);
                if (restored is null && tool.Enabled) notices.Add($"{tool.Name}需选择良品参考图。");
            }
            camera.Ai.ModelPath = RestorePortable(camera.Ai.ModelPath, "ai-model") ?? "";
            if (camera.Ai.Enabled)
            {
                if (string.IsNullOrEmpty(camera.Ai.ModelPath)) notices.Add("AI 模型需重新选择。");
                if (!camera.Ai.Backend.StartsWith("ONNX",StringComparison.OrdinalIgnoreCase))
                    notices.Add("外部 AI 适配器需重新选择。");
            }
            if (assets.Count != 0) throw new InvalidDataException("相机包内含不受支持或未引用的文件，请用当前版本导出相机包。");

            Directory.Move(staging, target);
            return new ImportedCamera(camera, notices, target);
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }

        string? RestorePortable(string portable, string stem)
        {
            if (string.IsNullOrWhiteSpace(portable)) return null;
            if (!string.Equals(portable, stem + SafeExtension(portable), StringComparison.Ordinal))
                throw new InvalidDataException($"相机包的附件路径无效（{stem}）。");
            if (!Restore(portable, portable))
                throw new InvalidDataException($"相机包缺少文件 {portable}。");
            return Path.Combine(camera.ModelDirectory, portable);
        }

        bool Restore(string name, string localName)
        {
            if (!assets.Remove(name, out var asset)) return false;
            if (!entries.TryGetValue($"assets/{name}", out var entry) || entry.Length != asset.Length)
                throw new InvalidDataException($"相机包文件长度不符（{name}）。");
            using var input = entry.Open();
            using var output = new FileStream(Path.Combine(models, localName), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            if (!string.Equals(CopyAndHash(input, output, asset.Length), asset.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"相机包文件校验失败（{name}）。");
            return true;
        }
    }

    private static string SafeExtension(string path)
    {
        string extension = Path.GetExtension(path);
        return extension.Length is >= 2 and <= 13 && extension.Skip(1).All(char.IsAsciiLetterOrDigit)
            ? extension.ToLowerInvariant() : ".bin";
    }

    private static string CopyAndHash(Stream source, Stream destination, long length)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long copied = 0;
        int count;
        while ((count = source.Read(buffer)) > 0)
        {
            copied += count;
            if (copied > length) throw new InvalidDataException("相机包附件大小超出清单。");
            hash.AppendData(buffer, 0, count);
            destination.Write(buffer, 0, count);
        }
        if (copied != length) throw new InvalidDataException("相机包附件不完整。");
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
