using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

public sealed class CameraWorkspaceService
{
    private readonly string? _workspaceDirectory;
    private readonly JsonSerializerOptions _options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true
    };

    public CameraWorkspaceService() { }

    internal CameraWorkspaceService(string workspaceDirectory) => _workspaceDirectory = workspaceDirectory;

    public string WorkspaceDirectory => _workspaceDirectory ?? Path.Combine(App.DataRoot, "Workspace");
    public string WorkspacePath => Path.Combine(WorkspaceDirectory, "cameras.zhworkspace.json");

    internal CameraWorkspace LoadExisting()
    {
        using var input = File.OpenRead(WorkspacePath);
        var workspace = JsonSerializer.Deserialize<CameraWorkspace>(input, _options)
            ?? throw new InvalidDataException("配方文件内容为空。");
        ValidateRecipeWorkspace(workspace);
        Normalize(workspace);
        return workspace;
    }

    private static void ValidateRecipeWorkspace(CameraWorkspace workspace)
    {
        if (workspace.Cameras is not { Count: > 0 })
            throw new InvalidDataException("产品配方至少需要一台相机。");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var camera in workspace.Cameras)
            if (camera?.Id is not { Length: 8 or 32 } id || !id.All(char.IsAsciiHexDigit) || !ids.Add(id))
                throw new InvalidDataException("产品配方内的相机编号无效或重复。");
    }

    public CameraWorkspace LoadOrCreate()
    {
        try
        {
            if (File.Exists(WorkspacePath))
            {
                var workspace = JsonSerializer.Deserialize<CameraWorkspace>(File.ReadAllText(WorkspacePath), _options);
                if (workspace?.Cameras.Count > 0)
                {
                    for (int i = 0; i < workspace.Cameras.Count; i++)
                    {
                        var camera = workspace.Cameras[i];
                        var cameraPath = GetCameraPath(camera.Id);
                        if (!File.Exists(cameraPath)) continue;
                        try
                        {
                            var saved = JsonSerializer.Deserialize<CameraProfile>(File.ReadAllText(cameraPath), _options);
                            if (saved is null) continue;
                            // 保留工作空间里的启用状态，避免独立文件缺失时状态漂移
                            saved.Enabled = camera.Enabled;
                            workspace.Cameras[i] = saved;
                        }
                        catch (Exception ex)
                        {
                            // 单个相机文件损坏时只跳过它，不丢掉其他相机配置
                            AppLog.Error($"相机配置读取失败，已保留工作空间中的记录：{cameraPath}", ex);
                        }
                    }
                    Normalize(workspace);
                    AppLog.Info($"已加载多相机工作空间：{workspace.Cameras.Count} 台相机");
                    return workspace;
                }
            }
        }
        catch (Exception ex) { AppLog.Error("多相机工作空间读取失败，已创建默认配置", ex); }
        // 极端情况下仍读取失败：先备份原始文件，绝不静默覆盖用户数据
        BackupExistingWorkspace();
        var created = CreateDefault();
        Save(created);
        return created;
    }

    private void BackupExistingWorkspace()
    {
        try
        {
            if (!File.Exists(WorkspacePath)) return;
            var backup = WorkspacePath + ".bak." + DateTime.Now.ToString("yyyyMMddHHmmss");
            File.Copy(WorkspacePath, backup, true);
            AppLog.Info($"已备份原工作空间：{backup}");
        }
        catch (Exception ex) { AppLog.Error("工作空间备份失败", ex); }
    }

    public CameraWorkspace CreateDefault()
    {
        var workspace = new CameraWorkspace();
        workspace.Cameras.Add(CreateCamera(1, "外观检测"));
        workspace.Cameras.Add(CreateCamera(2, "尺寸检测"));
        workspace.SelectedCameraId = workspace.Cameras[0].Id;
        return workspace;
    }

    public CameraProfile CreateCamera(int index, string purpose = "视觉检测")
    {
        var camera = new CameraProfile { Name = $"相机 {index:00} · {purpose}", RunFixedTools = true };
        var tool = VisionToolCatalog.Create("BlobCount");
        tool.Name = "主体计数";
        tool.UseTemplateAlignment = false;
        tool.Roi.Row1 = 80;
        tool.Roi.Column1 = 360;
        tool.Roi.Row2 = 770;
        tool.Roi.Column2 = 840;
        camera.Tools.Add(tool);
        return camera;
    }

    public void Save(CameraWorkspace workspace)
    {
        Directory.CreateDirectory(WorkspaceDirectory);
        if (_workspaceDirectory is null)
        {
            foreach (var camera in workspace.Cameras)
            {
                var path = GetCameraPath(camera.Id);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                WriteJson(path, camera);
            }
        }
        else ValidateRecipeWorkspace(workspace);
        WriteJson(WorkspacePath, workspace);
    }

    private void WriteJson<T>(string path, T value)
    {
        string temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(stream, value, _options);
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public CameraProfile Snapshot(CameraProfile camera)
    {
        var json = JsonSerializer.Serialize(camera, _options);
        return JsonSerializer.Deserialize<CameraProfile>(json, _options) ?? CreateCamera(1);
    }

    public string GetCameraPath(string cameraId) => Path.Combine(App.DataRoot, "Cameras", cameraId, "camera.json");

    private static void Normalize(CameraWorkspace workspace)
    {
        workspace.ProjectWorkflow ??= ProjectWorkflow.CreateDefault();
        foreach (var camera in workspace.Cameras) NormalizeCamera(camera);
        if (!workspace.Cameras.Any(c => c.Id == workspace.SelectedCameraId))
            workspace.SelectedCameraId = workspace.Cameras[0].Id;
    }

    internal static void NormalizeCamera(CameraProfile camera)
    {
        camera.Preprocess ??= new PreprocessConfig();
        camera.Template ??= new TemplateConfig();
        camera.Template.Roi ??= new RoiSettings();
        camera.Template.Regions ??= new();
        camera.Ai ??= new AiModelConfig();
        camera.Tools ??= new();
        foreach (var tool in camera.Tools)
        {
            tool.Roi ??= new RoiSettings();
            tool.Parameters ??= new();
            foreach (var parameter in VisionToolCatalog.Get(tool.Type).Parameters)
                if (!tool.Parameters.ContainsKey(parameter.Key)) tool.Parameters[parameter.Key] = parameter.DefaultValue;
        }
    }
}
