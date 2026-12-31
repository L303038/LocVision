using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;
using Path = System.IO.Path;

namespace ZhongHao.Vision.Views;

public partial class ProjectWorkflowWindow
{
    private void AddPointRegionControls(FlowNode node, TextBox pathBox, bool bound)
    {
        var row = new WrapPanel { Margin = new Thickness(0, 5, 0, 0) };
        Button Add(string name, string label, bool primary = false)
        {
            var button = new Button
            {
                Content = label, Style = (Style)FindResource(primary ? "PrimaryButton" : "SmallButton"),
                Margin = new Thickness(0, 0, 5, 4), Padding = new Thickness(9, 4, 9, 4)
            };
            AutomationProperties.SetAutomationId(button, name);
            row.Children.Add(button);
            return button;
        }
        SetNodeShortcut("画区域…", () => Edit());
        Add("EditPointRegions", "绘制与查看区域…", true).Click += (_, _) => Edit();
        void Edit(string? initialPoint = null)
        {
            if (!CanEdit || _selection != node) return;
            if (_viewModel.ReceiveEventsArmed) { ShowFeedback("请先停止接收事件，再修改点位区域。"); return; }
            try
            {
                var window = CreatePointRegionWindow(node, initialPoint);
                window.Owner = this;
                window.ShowDialog();
                if (window.Saved) ShowFeedback("点位已独立保存，共用此目录的节点将在下次运行时读取新区域。");
            }
            catch (Exception ex) { ShowFeedback("无法打开点位区域。" + ex.Message); }
        }
        if (!bound)
        {
            Add("ChooseRegionDirectory", "选目录…").Click += (_, _) =>
            {
                if (!CanEdit) return;
                var dialog = new OpenFolderDialog { Title = "选择点位区域目录", InitialDirectory = App.DataRoot };
                if (dialog.ShowDialog(this) == true) ChoosePath(dialog.FolderName);
            };
            Add("ChooseRegionFile", "读文件…").Click += (_, _) =>
            {
                if (!CanEdit) return;
                var dialog = new OpenFileDialog
                {
                    Title = "选择点位区域文件。单点文件按所在目录匹配点位",
                    InitialDirectory = App.DataRoot, Filter = "单点区域文件|*.roi.json"
                };
                if (dialog.ShowDialog(this) != true) return;
                try
                {
                    string path = dialog.FileName;
                    if (path.EndsWith(".roi.json", StringComparison.OrdinalIgnoreCase))
                    {
                        var doc = PointRegionStore.ReadDocument(path);
                        var directory = Path.GetDirectoryName(path)!;
                        if (!Path.GetFileName(path).Equals(doc.Point + ".roi.json", StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("文件名与点位编号不一致。可在编辑器里载入单个图层。");
                        if (!ChoosePath(directory)) return;
                        ShowFeedback($"已选择 {doc.Point} 所在的点位目录。运行时仍按「点位编号」匹配。");
                        Edit(doc.Point);
                    }
                    else
                    {
                        throw new InvalidDataException("请选择 .roi.json 点位区域文件。");
                    }
                }
                catch (Exception ex) { ShowFeedback(ex.Message); }
            };
        }
        CatalogParameterFields.Children.Add(row);

        bool ChoosePath(string path)
        {
            if (node != _selection || !CanEdit) return false;
            string relative = Path.GetRelativePath(App.DataRoot, path);
            string next = relative.StartsWith("..", StringComparison.Ordinal) ? path : relative;
            if (string.Equals(next, pathBox.Text, StringComparison.OrdinalIgnoreCase)) return true;
            var related = GraphDraft.Flows.SelectMany(f => f.Nodes).Where(n => n != node && n.CameraId == node.CameraId &&
                ProjectFlowToolCatalog.Find(n.Kind)?.Parameters.Any(p => p.Key == "regions") == true && !ProjectWorkflowRunner.HasInput(n, "regions") &&
                n.ToolSettings.GetValueOrDefault("regions", PointRegionStore.DefaultFolder)
                    .Equals(pathBox.Text, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (related.Length > 0)
            {
                var answer = MessageBox.Show(this, $"同一工位另有 {related.Length} 个区域或分类节点共用原目录。\n是否同时改用新目录？选「否」仅修改当前节点。",
                    "同步区域目录", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
                if (answer == MessageBoxResult.Cancel) return false;
                if (answer == MessageBoxResult.Yes)
                    foreach (var item in related) item.ToolSettings["regions"] = next;
            }
            pathBox.Text = next;
            return true;
        }
    }

    internal PointRegionWindow CreatePointRegionWindow(FlowNode node, string? initialPoint = null)
    {
        string flow = _currentFlow?.Id ?? "";
        var last = _events.GetValueOrDefault((flow, node.Id))?.Fields;
        string LastValue(string key) => last?.FirstOrDefault(k => k.Key == key).Value ?? "";
        string Setting(string key, string fallback = "")
        {
            var binding = node.Inputs.FirstOrDefault(i => i.Name.Equals(key, StringComparison.OrdinalIgnoreCase));
            string value = binding == null ? node.ToolSettings.GetValueOrDefault(key, fallback)
                : binding.Source == FlowInputSource.Variable ? "{" + binding.Value + "}" : binding.Value;
            if (!value.Contains('{')) return value;
            if (key == "point" && LastValue("point").Length != 0) return LastValue("point");
            using var context = new FlowRunContext();
            foreach (var variable in GraphDraft.GlobalVariables) context.Variables[variable.Name] = variable.InitialValue;
            try { return ProjectWorkflowDataTools.Format(value, context); }
            catch (InvalidOperationException) when (key == "point") { return ""; }
            catch (InvalidOperationException) when (key == "regions" && LastValue("regionPath").Length > 0)
            {
                string path = LastValue("regionPath");
                return path.EndsWith(".roi.json", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(path)! : path;
            }
        }

        var store = new PointRegionStore(Setting("regions", PointRegionStore.DefaultFolder));
        string point = initialPoint ?? Setting("point", "a1");
        if (!string.IsNullOrWhiteSpace(point)) point = PointRegionStore.Key(point);
        var camera = _viewModel.Cameras.FirstOrDefault(c => c.Id == node.CameraId);
        bool bound=false;
        string source="";
        using var aligned=camera==null ? null : PositionDrawing(node,camera,out source,out bound);
        var image=bound ? aligned==null ? null : ProjectImagePanel.RegionBitmap(aligned)
            : RunImagePanel.RegionPreview(flow,node.Id,out source);
        if (image == null && !bound)
        {
            if (camera != null)
            {
                try
                {
                    using var current = _viewModel.RegionEditorImage(camera.Id);
                    if (current != null) image = ProjectImagePanel.RegionBitmap(current);
                    source = camera.Name;
                    if (image == null && camera.SourceMode == "离线图片" && !string.IsNullOrWhiteSpace(camera.LastImagePath))
                    {
                        string path = camera.LastImagePath;
                        int index = path.LastIndexOf(@"\Data\", StringComparison.OrdinalIgnoreCase);
                        if (index >= 0 && File.Exists(Path.Combine(App.DataRoot, path[(index + 6)..])))
                            path = Path.Combine(App.DataRoot, path[(index + 6)..]);
                        if (File.Exists(path)) { image = PointRegionWindow.OpenImage(path); source = Path.GetFileName(path); }
                    }
                }
                catch (Exception ex) { AppLog.Warning("点位参考图不可用，请手动选择底图。" + ex.Message); }
            }
        }
        string[] names = [];
        try
        {
            string rules = Setting("rules", Path.Combine(Path.GetDirectoryName(store.Folder)!, "point-rules.json"));
            if (File.Exists(Path.GetFullPath(rules, App.DataRoot)))
                names = InspectionPointRules.Load(Path.GetFullPath(rules, App.DataRoot)).Points.Select(p => p.Name).ToArray();
        }
        catch (Exception ex) { AppLog.Warning("无法从点位规则补充点位列表。" + ex.Message); }
        return new PointRegionWindow(store, point, (SplitFlowTools.FixedValue(node.Kind, "mode") ?? Setting("mode")) == "屏蔽区", Setting("fit") == "按图像缩放",
            image, source, names,bound);
    }
}
