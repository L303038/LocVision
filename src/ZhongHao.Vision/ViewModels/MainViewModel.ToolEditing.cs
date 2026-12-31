using System.Windows;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.ViewModels;

public sealed partial class MainViewModel
{
    private sealed record DeletedTool(VisionToolConfig Tool, int Index);
    private readonly Dictionary<CameraProfile, List<DeletedTool>> _deletedTools = [];
    private CameraProfile? _editingTemplate;
    public RelayCommand RestoreDeletedToolCommand { get; }
    public string RestoreDeletedToolHint =>
        _deletedTools.TryGetValue(CurrentCamera, out var entries) && entries.Count > 0
            ? $"恢复「{entries[^1].Tool.Name}」到原位置，保留参数、ROI 和工具 ID"
            : "当前相机没有可恢复的工具。切换配方时会清除记录。";

    private bool CanEditTool(VisionToolConfig? tool) =>
        CanChangeProductRecipe && tool is not null && CurrentCamera.Tools.Contains(tool);

    private void UpdateToolCommands()
    {
        AddToolCommand.RaiseCanExecuteChanged();
        EditToolCommand.RaiseCanExecuteChanged();
        DeleteToolCommand.RaiseCanExecuteChanged();
        MoveToolUpCommand.RaiseCanExecuteChanged();
        MoveToolDownCommand.RaiseCanExecuteChanged();
        RestoreDeletedToolCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(RestoreDeletedToolHint));
    }

    internal CameraProfile CreateCameraDraft() => _workspaceService.Snapshot(CurrentCamera);

    internal void CommitTemplateDraft(CameraProfile camera, CameraProfile draft)
    {
        if (_editingTemplate != camera || CurrentCamera != camera || IsRunning || camera.Id != draft.Id)
            throw new InvalidOperationException("相机已更改，请重新打开模板窗口。");
        var copy = _workspaceService.Snapshot(draft);
        bool replaced = camera.Template.SourceImageId != copy.Template.SourceImageId;
        camera.Template = copy.Template;
        camera.Preprocess = copy.Preprocess;
        if (replaced)
            foreach (var tool in camera.Tools.Where(item => item.HasReferencePose)) tool.ClearReferencePose();
        SaveWorkspace(false);
    }

    internal void ApplyToolDraft(VisionToolConfig original, VisionToolConfig edited)
    {
        if (!CanEditTool(original) || edited.Id != original.Id || edited.Type != original.Type)
            throw new InvalidOperationException("当前工具或相机已更改，请重新打开参数窗口。");
        CurrentCamera.Tools[CurrentCamera.Tools.IndexOf(original)] = edited;
        SelectedTool = edited;
        StatusText = $"已应用「{edited.Name}」的参数。";
    }

    internal static IEnumerable<string> ToolReferences(CameraProfile camera, VisionToolConfig tool, ProjectWorkflow graph)
    {
        foreach (var flow in graph.Flows)
            foreach (var node in flow.Nodes)
                if (node.CameraId == camera.Id && node.ToolId == tool.Id)
                    yield return $"流程「{flow.Name}」 / {node.Name}";
        foreach (var other in camera.Tools)
            if (other != tool && new[] { "FeatureTool1", "FeatureTool2", "LineTool1", "LineTool2" }
                .Any(key => string.Equals(other.GetString(key).Trim(), tool.Id, StringComparison.OrdinalIgnoreCase)))
                yield return $"相机工具「{other.Name}」";
    }

    private void DeleteTool(VisionToolConfig? tool)
    {
        if (tool is null || !CanEditTool(tool)) return;
        var camera = CurrentCamera;
        var graph = (CameraDialogOwner.Owner as Views.ProjectWorkflowWindow)?.GraphDraft ?? Workspace.ProjectWorkflow;
        var references = ToolReferences(camera, tool, graph).ToArray();
        if (references.Length != 0 && MessageBox.Show(CameraDialogOwner,
            $"以下 {references.Length} 处仍在使用「{tool.Name}」。删除后需要重新绑定。\n\n" +
            string.Join("\n", references.Take(8)) + "\n\n仍要删除这个工具吗？",
            "工具仍被引用", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        if (CurrentCamera != camera || !CanEditTool(tool)) return;
        if (!_deletedTools.TryGetValue(camera, out var stack)) _deletedTools[camera] = stack = [];
        int index = camera.Tools.IndexOf(tool);
        stack.Add(new(tool, index));
        if (stack.Count > 10) stack.RemoveAt(0);
        camera.Tools.RemoveAt(index);
        if (SelectedTool == tool) SelectedTool = null;
        StatusText = $"已删除「{tool.Name}」。可在当前相机工具链点击「撤销删除」。";
    }

    private bool CanRestoreDeletedTool() => CanChangeProductRecipe
        && _deletedTools.TryGetValue(CurrentCamera, out var stack) && stack.Count > 0
        && !CurrentCamera.Tools.Any(tool => tool.Id == stack[^1].Tool.Id);

    private void RestoreDeletedTool()
    {
        if (!CanRestoreDeletedTool()) return;
        var stack = _deletedTools[CurrentCamera];
        var deleted = stack[^1];
        stack.RemoveAt(stack.Count - 1);
        CurrentCamera.Tools.Insert(Math.Min(deleted.Index, CurrentCamera.Tools.Count), deleted.Tool);
        SelectedTool = deleted.Tool;
        StatusText = $"已恢复「{deleted.Tool.Name}」及其参数。";
    }
}
