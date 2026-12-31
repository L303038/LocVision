using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ZhongHao.Vision.Models;
using Choice = ZhongHao.Vision.Models.ToolParameterItem.Choice;

namespace ZhongHao.Vision.Views;

public partial class ToolEditorWindow
{
    private void PrepareParameterChoices()
    {
        foreach (var item in _parameterItems)
        {
            List<Choice>? choices = item.Definition.Key switch
            {
                "ScanDirection" when _tool.Type=="CircleCaliper" => [new("从内向外","从内向外"),new("从外向内","从外向内")],
                "ScanDirection" => [new("正向","随卡尺 · 正向"),new("反向","随卡尺 · 反向"),
                    new("从左到右","从左到右 →"),new("从右到左","从右到左 ←"),new("从上到下","从上到下 ↓"),new("从下到上","从下到上 ↑")],
                "Transition" => [new("all", "不限"), new("positive", "黑到白（暗到亮）"), new("negative", "白到黑（亮到暗）")],
                "Select" => [new("nearest", "最近边"), new("strongest", "最强边"), new("first", "第一条边"), new("last", "最后一条边"),
                    ..(item.Value=="all" ? new Choice[]{new("all","默认（第一条）")} : [])],
                "CodeType" => [new("QR Code", "QR Code 二维码"), new("Data Matrix ECC 200", "Data Matrix ECC 200"),
                    new("BarCode", "一维条码 · 自动识别")],
                "LineTool1" or "LineTool2" => Sources(lines: true),
                "FeatureTool2" when _tool.GetString("DistanceMode") == "PointLine" => Sources(lines: true),
                "FeatureTool1" or "FeatureTool2" => Sources(lines: false),
                "DistanceMode" => [new("PointPoint", "点点（两工具中心）"), new("PointLine", "点线（工具1中心到工具2找线）")],
                _ => null
            };
            if (choices is null) continue;
            if (!choices.Any(c => c.Value == item.Value))
                choices.Add(new Choice(item.Value, $"{item.Value}（当前设置）"));
            item.Choices = choices;
        }

        List<Choice> Sources(bool lines)
        {
            var choices = new List<Choice> { new("", lines ? "自动选择前面的找线工具" : "自动选择前面的有效特征") };
            if (!lines && _camera.Template.Enabled) choices.Add(new("TEMPLATE", "产品模板中心"));
            foreach (var tool in _camera.Tools.TakeWhile(other => other.Id != _tool.Id))
                if (tool.Enabled && (lines ? tool.Type == "FindLine" : VisionToolCatalog.ProvidesCenter(tool.Type)))
                    choices.Add(new(tool.Id, $"{tool.Name} · {tool.Id}"));
            return choices;
        }
    }

    private bool ValidateEditor()
    {
        var fields = TextFields(this).ToList();
        foreach (var field in fields)
        {
            var binding = field.GetBindingExpression(TextBox.TextProperty);
            if (binding is null || field.IsReadOnly || binding.DataItem != _tool
                || (!_usesRoi && binding.ParentBinding.Path?.Path.StartsWith("Roi.", StringComparison.Ordinal) == true)) continue;
            binding.UpdateSource();
            if (Validation.GetHasError(field))
                return ShowProblem("ROI 的坐标和角度需要填写有效数字。", field);
        }
        if (ToolParameterValidation.Check(_tool, _parameterItems) is { } issue)
        {
            if (issue.Key == "Name") SetupSection.IsExpanded = true;
            if (issue.Key is "MinBoxWidth" or "MaxBoxWidth" or "MinBoxHeight" or "MaxBoxHeight" or "ExcludeBorderPx")
                ShapeFilterSection.IsExpanded = true;
            var field = issue.Key switch
            {
                "Name" => ToolNameBox,
                "Roi" => RoiStartRow,
                _ => fields.FirstOrDefault(box => box.IsVisible &&
                    (box.GetBindingExpression(TextBox.TextProperty)?.ResolvedSource as ToolParameterItem)?.Definition.Key == issue.Key)
            };
            return ShowProblem(issue.Message, field);
        }
        PreviewFeedback.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        return true;

        bool ShowProblem(string message, TextBox? input)
        {
            InvalidatePreview();
            _result.Reset();
            _result.SetMessage(message);
            PreviewFeedback.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
            PreviewFeedback.Text = message;
            if (input is not null)
            {
                input.BringIntoView();
                input.Focus();
                input.SelectAll();
            }
            return false;
        }

        static IEnumerable<TextBox> TextFields(DependencyObject parent)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is TextBox box) yield return box;
                else foreach (var input in TextFields(child)) yield return input;
            }
        }
    }
}
