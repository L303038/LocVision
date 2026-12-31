using System.IO;
using System.Text.Json;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

internal sealed record ProductRecipe(string Id, string Name)
{
    // Recipes created before the folder option retain the exact existing output paths.
    public bool SeparateOutputs { get; init; }
    internal string ExportFolder
    {
        get
        {
            if (!SeparateOutputs || !Guid.TryParseExact(Id, "N", out _)) return "";
            var reserved = Path.GetInvalidFileNameChars();
            string label = string.Concat(Name.EnumerateRunes().Take(20)
                .Select(r => r.IsBmp && reserved.Contains((char)r.Value) ? "_" : r.ToString()));
            return $"配方_{label}_{Id[..12]}";
        }
    }
}

internal sealed class ProductRecipeService
{
    internal const string DefaultId = "";
    private const string DefaultName = "默认配方";
    private const string MetadataFile = "recipe.json";
    private static readonly object CreateGate = new();
    private readonly CameraPackageService _packages = new();

    private static string RecipeRoot => Path.Combine(App.DataRoot, "ProductRecipes");
    private static string ActivePath => Path.Combine(RecipeRoot, "active-recipe.txt");

    internal IReadOnlyList<ProductRecipe> List()
    {
        var items = new List<ProductRecipe> { new(DefaultId, DefaultName) };
        if (!Directory.Exists(RecipeRoot)) return items;

        var saved = new List<ProductRecipe>();
        foreach (string directory in Directory.EnumerateDirectories(RecipeRoot))
        {
            string id = Path.GetFileName(directory);
            if (!IsRecipeId(id)) continue;
            try { saved.Add(ReadRecipe(id)); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
            {
                AppLog.Warning($"无法读取产品配方 {id}：{ex.Message}");
            }
        }
        items.AddRange(saved.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase));
        return items;
    }

    internal string ReadActiveId()
    {
        if (!File.Exists(ActivePath)) return DefaultId;
        try
        {
            string id = File.ReadAllText(ActivePath).Trim();
            if (id == DefaultId || IsRecipeId(id)) return id;
            AppLog.Warning("活动产品配方编号无效，已使用默认配方。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warning($"无法读取活动产品配方，已使用默认配方：{ex.Message}");
        }
        return DefaultId;
    }

    internal CameraWorkspace Load(string id)
    {
        if (id == DefaultId) return new CameraWorkspaceService().LoadOrCreate();
        var recipe = ReadRecipe(id);
        var workspace = WorkspaceFor(id).LoadExisting();
        workspace.Name = recipe.Name;
        return workspace;
    }

    internal void Activate(string id)
    {
        if (id != DefaultId) _ = ReadRecipe(id);
        Directory.CreateDirectory(RecipeRoot);
        string temporary = ActivePath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream))
                writer.Write(id);
            File.Move(temporary, ActivePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    internal void Save(string id, CameraWorkspace workspace)
    {
        if (id != DefaultId) _ = ReadRecipe(id);
        WorkspaceFor(id).Save(workspace);
    }

    internal static string? NameError(string name, IEnumerable<ProductRecipe> existing)
    {
        name = name.Trim();
        if (name.Length == 0) return "请输入新配方名称。";
        if (name.Any(char.IsControl)) return "配方名称不能包含换行或制表符。";
        return existing.Any(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase))
            ? "已有同名产品配方，请换一个名称。" : null;
    }

    internal (ProductRecipe Recipe, CameraWorkspace Workspace, IReadOnlyList<string> Notices)
        CreateCopy(string name, CameraWorkspace source, string? sourceRecipeId = null, bool separateOutputs = false)
    {
        name = name.Trim();
        if (source.Cameras.Count == 0)
            throw new InvalidOperationException("工作空间没有可复制的相机。");

        lock (CreateGate)
        {
            Directory.CreateDirectory(RecipeRoot);
            using var recipeLock = new FileStream(Path.Combine(RecipeRoot, ".create.lock"),
                FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            if (NameError(name, List()) is { } error) throw new InvalidOperationException(error);

            var recipe = new ProductRecipe(Guid.NewGuid().ToString("N"), name) { SeparateOutputs = separateOutputs };
            string staging = Path.Combine(RecipeRoot, $".create-{recipe.Id}");
            string workspaceStaging = Path.Combine(staging, "workspace");
            var copied = new List<CameraPackageService.ImportedCamera>();
            var notices = new List<string>();
            try
            {
                Directory.CreateDirectory(workspaceStaging);
                var workspace = new CameraWorkspace { Name = recipe.Name, Version = source.Version };
                var cameraIds = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var camera in source.Cameras)
                {
                    string packagePath = Path.Combine(staging, $"{copied.Count}.zhcamera");
                    var exportNotices = _packages.Export(packagePath, camera);
                    var imported = _packages.Import(packagePath);
                    copied.Add(imported);
                    File.Delete(packagePath);

                    var importedCamera = imported.Camera;
                    importedCamera.ImageFolder = camera.ImageFolder;
                    importedCamera.LastImagePath = camera.LastImagePath;
                    importedCamera.Ai.AdapterPath = camera.Ai.AdapterPath;
                    workspace.Cameras.Add(importedCamera);
                    cameraIds.Add(camera.Id, importedCamera.Id);
                    if (source.SelectedCameraId == camera.Id)
                        workspace.SelectedCameraId = importedCamera.Id;

                    bool adapterAvailable = File.Exists(importedCamera.Ai.AdapterPath);
                    notices.AddRange(exportNotices
                        .Where(notice => !notice.StartsWith("外部 AI 适配器", StringComparison.Ordinal))
                        .Concat(imported.Notices.Where(notice => !adapterAvailable ||
                            !notice.StartsWith("外部 AI 适配器", StringComparison.Ordinal)))
                        .Select(notice => $"{camera.Name}：{notice}"));
                }
                if (workspace.SelectedCameraId.Length == 0)
                    workspace.SelectedCameraId = workspace.Cameras[0].Id;
                workspace.ProjectWorkflow = source.ProjectWorkflow.Clone(cameraIds);
                CopyNodeTemplates(source,workspace,cameraIds,notices);

                new CameraWorkspaceService(workspaceStaging).Save(workspace);
                File.WriteAllText(Path.Combine(workspaceStaging, MetadataFile), JsonSerializer.Serialize(recipe));
                Directory.Move(workspaceStaging, GetRecipeDirectory(recipe.Id));
                foreach (var camera in copied) camera.Commit();
                if (sourceRecipeId != null)
                {
                    try { OperatorOptions.CopyLayout(sourceRecipeId, recipe.Id, cameraIds, notices); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
                    {
                        notices.Add($"工位布局未复制，新配方使用默认布局。请在「工位设置」中核对。{ex.Message}");
                    }
                }
                return (recipe, workspace, notices);
            }
            finally
            {
                foreach (var camera in copied)
                {
                    try { camera.Dispose(); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        AppLog.Warning($"清理产品配方的临时相机失败：{ex.Message}");
                    }
                }
                try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    AppLog.Warning($"清理产品配方临时目录失败：{ex.Message}");
                }
            }
        }
    }

    private static void CopyNodeTemplates(CameraWorkspace source,CameraWorkspace copy,
        IReadOnlyDictionary<string,string> cameraIds,List<string> notices)
    {
        var written=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var node in copy.ProjectWorkflow.Flows.SelectMany(f=>f.Nodes))
        {
            if (node.Kind==FlowNodeKind.PositionCorrection &&
                PositionBinding.Stored<PositionReference>(node,PositionBinding.Reference) is { } reference &&
                cameraIds.TryGetValue(reference.CameraId,out var station))
                node.ToolSettings[PositionBinding.Reference]=JsonSerializer.Serialize(reference with { CameraId=station });
            if(node.Kind!=FlowNodeKind.TemplateMatch ||
                PositionBinding.Stored<NodeTemplate>(node,PositionBinding.Template) is not { } model ||
                !cameraIds.TryGetValue(model.CameraId,out var targetId)) continue;
            var from=PositionBinding.ForMatch(node,source.Cameras.Single(c=>c.Id==model.CameraId));
            var dest=copy.Cameras.Single(c=>c.Id==targetId);
            foreach(string file in new[] {from.TemplateImagePath,from.ShapeModelPath})
            {
                string target=Path.Combine(dest.ModelDirectory,Path.GetFileName(file));
                if(!written.Add(target)) continue;
                if(!File.Exists(file)) { notices.Add($"「{node.Name}」缺少独立模板文件 {Path.GetFileName(file)}。"); continue; }
                if(!File.Exists(target)) File.Copy(file,target,overwrite:false);
            }
            model.Template.ModelPath=Path.Combine(dest.ModelDirectory,Path.GetFileName(from.ShapeModelPath));
            node.ToolSettings[PositionBinding.Template]=JsonSerializer.Serialize(model with { CameraId=targetId });
        }
    }

    private static ProductRecipe ReadRecipe(string id)
    {
        string directory = GetRecipeDirectory(id);
        using var stream = File.OpenRead(Path.Combine(directory, MetadataFile));
        var recipe = JsonSerializer.Deserialize<ProductRecipe>(stream);
        if (recipe is null || recipe.Id != id || string.IsNullOrWhiteSpace(recipe.Name)
            || recipe.Name.Any(char.IsControl))
            throw new InvalidDataException("产品配方信息无效。");
        return recipe;
    }

    private static CameraWorkspaceService WorkspaceFor(string id) =>
        id == DefaultId ? new CameraWorkspaceService() : new CameraWorkspaceService(GetRecipeDirectory(id));

    private static string GetRecipeDirectory(string id)
    {
        if (!IsRecipeId(id)) throw new ArgumentException("产品配方编号无效。", nameof(id));
        return Path.Combine(RecipeRoot, id);
    }

    private static bool IsRecipeId(string id) =>
        Guid.TryParseExact(id, "N", out var value) && id == value.ToString("N");
}
