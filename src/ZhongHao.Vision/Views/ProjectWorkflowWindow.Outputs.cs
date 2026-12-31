using System.Windows;
using System.Windows.Controls;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Views;

public partial class ProjectWorkflowWindow
{
    internal sealed record OutputRow(string Key, string Label, string Value)
    {
        public string Display => Value.Length == 0 ? "（空）" : Value.Replace("\r", "").Replace("\n", " ↵ ");
        public string Description => $"{Label}\n{(Value.Length == 0 ? "（空）" : Value)}";
    }

    private void ToggleNodeOutputs_Click(object sender, RoutedEventArgs e)
    {
        ShowOutputTable(OutputPanel.Visibility != Visibility.Visible);
        RefreshOutputTable();
    }

    private void ShowOutputTable(bool show)
    {
        OutputPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        InspectorScroll.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        ViewNodeOutputsButton.Content = show ? "看配置" : "本次输出";
        InspectorTitle.Text = show ? "节点输出" : "节点配置";
        InspectorTitle.ToolTip = null;
        ExpandInspectorButton.ToolTip = show ? "展开右侧区域查看更多字段" : "切换为完整高度，方便设置节点参数";
        ExpandInspectorButton.Content = _imageRowHeight is null ? show ? "展开输出" : "展开配置" : "恢复图像";
    }

    private void RefreshOutputTable()
    {
        ViewNodeOutputsButton.IsEnabled = _selection is not null;
        if (_selection is not { } node || _currentFlow is null)
        {
            ShowOutputTable(false);
            NodeFieldsTable.ItemsSource = null;
            return;
        }
        if (OutputPanel.Visibility != Visibility.Visible) return;
        var latest = _events.GetValueOrDefault((_currentFlow.Id, node.Id));
        InspectorTitle.Text = NodeTitle(node);
        InspectorTitle.ToolTip = NodeTitle(node);
        var selected = (NodeFieldsTable.SelectedItem as OutputRow)?.Key;
        if (latest?.Fields is not { Count: > 0 } fields)
        {
            NodeFieldsTable.ItemsSource = null;
            OutputNote.Text = latest is null ? "本轮尚无输出" : "尚未返回结果";
            OutputNote.ToolTip = latest?.Message ?? "运行流程后，点击已执行的节点查看本次字段和值。";
            UpdateOutputButton();
            return;
        }
        var labels = new WorkflowChoiceLabel();
        labels.Describe(node.Kind, fields.Select(item => item.Key), false);
        var bound = node.Outputs.Select(item => item.Source.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rows = fields.OrderBy(item => bound.Contains(item.Key) ? 0 : CalibratedMeasurements.IsMetric(item.Key) && item.Value.Length>0 ? 1 : 2)
            .Select(item => new OutputRow(item.Key, labels.Labels.GetValueOrDefault(item.Key, item.Key), item.Value)).ToArray();
        NodeFieldsTable.ItemsSource = rows;
        NodeFieldsTable.SelectedItem = rows.FirstOrDefault(item => item.Key == selected);
        OutputNote.Text = $"{rows.Length} 项 · Ctrl+C 复制";
        OutputNote.ToolTip = $"本次运行 · {NodeTitle(node)}\n选择一行复制预览，悬停查看详情。最多预览 64 项，长值只截短显示。";
        UpdateOutputButton();
    }

    private void NodeField_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateOutputButton();

    private void UpdateOutputButton()
    {
        if (BindNodeFieldButton is null) return;
        BindNodeFieldButton.IsEnabled = CanEdit && _selection is not null && NodeFieldsTable.SelectedItem is OutputRow;
    }

    private void BindNodeField_Click(object sender, RoutedEventArgs e)
    {
        if (NodeFieldsTable.SelectedItem is OutputRow field) EditVariableBindings(field.Key);
    }
}
