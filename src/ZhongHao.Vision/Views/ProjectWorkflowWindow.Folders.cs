using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Views;

internal static class OutputFolderDialog
{
    internal static string? Choose(Window owner, string current, string fallback)
    {
        string initial = fallback;
        try
        {
            if (!string.IsNullOrWhiteSpace(current) && !current.Contains('{'))
                initial = Path.GetFullPath(current.Trim(), fallback);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { }
        if (!Directory.Exists(initial)) initial = Directory.Exists(fallback) ? fallback : App.DataRoot;
        var dialog = new OpenFolderDialog { Title = "选择保存目录", InitialDirectory = initial, Multiselect = false };
        return dialog.ShowDialog(owner) == true ? dialog.FolderName : null;
    }
}

public partial class ProjectWorkflowWindow
{
    private void AddOutputDirectoryPicker(FlowNode node, TextBox box)
    {
        var row = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        var choose = new Button { Content = "选择文件夹…", Style = (Style)FindResource("SmallButton") };
        var reset = new Button { Content = "使用默认目录", Margin = new Thickness(6, 0, 0, 0), Style = (Style)FindResource("SmallButton") };
        AutomationProperties.SetAutomationId(choose, "ChooseOutputFolder");
        AutomationProperties.SetAutomationId(reset, "ResetOutputFolder");
        bool image = SplitFlowTools.Family(node.Kind) is FlowNodeKind.SaveImage or FlowNodeKind.SaveInspectionView;
        string fallback = Path.Combine(App.DataRoot, "Exports", image ? "流程图像" : "Workflow",
            node.Kind == FlowNodeKind.AppendText ? "" : _viewModel.ActiveProductRecipe.ExportFolder);
        reset.ToolTip = fallback;
        SetNodeShortcut("选目录…", ChooseFolder);
        choose.Click += (_, _) => ChooseFolder();
        void ChooseFolder()
        {
            if (!CanEdit || node != _selection) return;
            if (OutputFolderDialog.Choose(this, box.Text, fallback) is { } folder) SetFolder(folder);
        }
        reset.Click += (_, _) => SetFolder("");
        row.Children.Add(choose);
        row.Children.Add(reset);
        CatalogParameterFields.Children.Add(row);

        void SetFolder(string folder)
        {
            if (!CanEdit || node != _selection) return;
            if (image && !ProjectWorkflowRunner.HasInput(node, "path") &&
                CatalogParameterFields.Children.OfType<TextBox>()
                    .FirstOrDefault(t => AutomationProperties.GetAutomationId(t) == "FlowSetting_path") is { } name
                && Path.IsPathFullyQualified(name.Text.Trim()))
                name.Text = Path.GetFileName(name.Text.Trim());
            box.Text = folder;
            box.CaretIndex = box.Text.Length;
            ShowFeedback("保存目录已设置为 " + (folder.Length > 0 ? folder : fallback) + "。文件名中的子目录会保留。");
        }
    }
}
