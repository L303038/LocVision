using System.Windows;
using System.Windows.Controls;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Views;

public partial class ProjectWorkflowWindow
{
    private FlowOutputBinding? _destination;
    private FlowNode? _inspectedNode;
    private GridLength? _imageRowHeight;
    private bool _largeImage;

    private void SetLargeImage(bool large)
    {
        if (_largeImage == large) return;
        _largeImage = large;
        RunImagePanel.LayerPopup.IsOpen = false;
        if (large)
        {
            _pendingOutput = null;
            ResetCanvasHint();
            UpdateCards();
        }
        // Keep the same OpenCV view, selected frame, overlays and splitter sizes.
        var panes = large ? Visibility.Hidden : Visibility.Visible;
        WorkflowToolShelf.Visibility = WorkflowCanvasCard.Visibility = SideSplitter.Visibility = panes;
        InspectorCard.Visibility = InspectorSplitter.Visibility = panes;
        WorkflowEditMenu.IsEnabled = !large;
        Grid.SetColumn(WorkflowRightSide, large ? 0 : 3);
        Grid.SetColumnSpan(WorkflowRightSide, large ? 4 : 1);
        Grid.SetRowSpan(RunImageCard, large ? 3 : 1);
        RunImagePanel.EnlargeButton.Content = large ? "还原" : "大图";
        RunImagePanel.EnlargeButton.ToolTip = large ? "恢复流程和节点配置 (Esc 或 F11)" : "放大运行图像 (F11)";
        if (large) RunImagePanel.EnlargeButton.Focus();
    }

    private void ExpandInspector_Click(object sender, RoutedEventArgs e)
    {
        if (_imageRowHeight is { } original)
        {
            RunImageRow.Height = original;
            RunImageRow.MinHeight = 165;
            InspectorDivider.Height = new GridLength(7);
            _imageRowHeight = null;
            ExpandInspectorButton.Content = OutputPanel.Visibility == Visibility.Visible ? "展开输出" : "展开配置";
        }
        else
        {
            _imageRowHeight = RunImageRow.Height;
            RunImageRow.MinHeight = 0;
            RunImageRow.Height = InspectorDivider.Height = new GridLength(0);
            ExpandInspectorButton.Content = "恢复图像";
        }
    }

    private static FlowInputBinding? BoundInput(FlowNode node, string key) =>
        node.Inputs.FirstOrDefault(item => string.Equals(item.Name?.Trim(), key, StringComparison.OrdinalIgnoreCase));

    private bool HasCodeOutput(FlowNode node)
    {
        if (SplitFlowTools.Family(node.Kind) == FlowNodeKind.Read2DCode) return true;
        if (node.Kind is not (FlowNodeKind.Camera or FlowNodeKind.InspectionTool)) return false;
        return _viewModel.Cameras.FirstOrDefault(camera => camera.Id == node.CameraId)?.Tools.Any(tool =>
            tool.Family == "DataCode" && (node.Kind == FlowNodeKind.Camera ? tool.Enabled : tool.Id == node.ToolId)) == true;
    }

    private void RefreshVariables(FlowNode? node)
    {
        if (node != _inspectedNode)
        {
            InspectorScroll.ScrollToHome();
            ReceivePreview.IsExpanded = false;
            ReceivePreviewBox.Clear();
            ReceiveExampleBox.Clear();
            _inspectedNode = node;
        }
        _destination = null;
        RefreshNodeOutput();
        if (node is null) return;
        var kind = node.Kind;
        bool capture = kind == FlowNodeKind.ReceiveData || HasCodeOutput(node);
        SetVariableFields.Visibility = capture || kind == FlowNodeKind.SetVariable ? Visibility.Visible : Visibility.Collapsed;
        if (capture || kind == FlowNodeKind.SetVariable)
        {
            DestinationLabel.Content = kind switch
            {
                FlowNodeKind.ReceiveData => "处理结果写入（可选）",
                FlowNodeKind.SetVariable => "赋值目标",
                _ => "码内容写入（可选）"
            };
            var targets = WorkflowVariableChoices.Available(GraphDraft, _currentFlow, false);
            targets.Insert(0, new("", "选变量…"));
            DestinationPicker.ItemsSource = targets;
            DestinationPicker.SelectedIndex = 0;
            if (capture)
            {
                string[] aliases = SplitFlowTools.Family(kind) switch
                {
                    FlowNodeKind.Read2DCode => ["code", "value", "text", "qr.text"],
                    FlowNodeKind.ReceiveData => ["text", "processed", "rx.text"],
                    _ => ["code", "qr.text"]
                };
                _destination = node.Outputs.FirstOrDefault(o => aliases.Contains(o.Source?.Trim(), StringComparer.OrdinalIgnoreCase));
            }
            SetVariableNameBox.Text = capture ? _destination?.Variable ?? "" : node.VariableName;
            ShowDestinationHint(node);
        }
        if (kind is FlowNodeKind.FormatText or FlowNodeKind.SendData or FlowNodeKind.SetVariable)
        {
            var options = WorkflowVariableChoices.Available(GraphDraft, _currentFlow, true);
            options.Insert(0, new("", "插入变量或节点结果…"));
            TemplateVariablePicker.ItemsSource = options;
            TemplateVariablePicker.SelectedIndex = 0;
            var binding = BoundInput(node, kind == FlowNodeKind.SetVariable ? "value" : "payload");
            TextTemplateBox.IsReadOnly = binding is not null;
            TemplateVariablePicker.Visibility = binding is null ? Visibility.Visible : Visibility.Collapsed;
            ConvertInputButton.Visibility = binding is null ? Visibility.Collapsed : Visibility.Visible;
            if (binding is not null)
            {
                TextTemplateBox.Text = binding.Source == FlowInputSource.Variable ? "{" + binding.Value + "}" : binding.Value;
                TextTemplateHint.Text = $"当前使用输入绑定 {binding.Name}。可转为模板后继续编辑。";
            }
        }
        ExposureFields.Visibility = kind is FlowNodeKind.Camera or FlowNodeKind.ImageSource ? Visibility.Visible : Visibility.Collapsed;
        if (kind is FlowNodeKind.Camera or FlowNodeKind.ImageSource) RefreshExposure(node);
        RefreshCommunication(node);
    }

    private void RefreshNodeOutput()
    {
        RefreshOutputTable();
        if (_selection is not { } node || _currentFlow is null || node.Kind is not (FlowNodeKind.ReceiveData or FlowNodeKind.SendData) && !HasCodeOutput(node))
        {
            NodeResultFields.Visibility = Visibility.Collapsed;
            return;
        }
        NodeResultFields.Visibility = Visibility.Visible;
        bool send = node.Kind == FlowNodeKind.SendData;
        bool code = !send && node.Kind != FlowNodeKind.ReceiveData;
        var latest = _events.GetValueOrDefault((_currentFlow.Id, node.Id));
        bool error = !code && latest?.Judgement == FlowJudgement.Undetected;
        NodeOutputLabel.Text = code ? "本次码内容 · 可复制" : error && latest!.OutputText==null
            ? (send ? "发送失败" : "接收失败") : send ? "本次发送内容 · 可复制" : "本次接收处理结果 · 可复制";
        string Field(string key) => latest?.Fields?.FirstOrDefault(p=>p.Key==key).Value ?? "";
        TcpReport.Text = code || latest?.ElapsedMs==null ? "" : error ? latest.Message
            : send ? $"已写入 {Field("sentTo")} · 每端 {Field("sentBytes")} B · {Field("sendEnding")}"
            : $"收到 {Field("endpoint")} · 正文 {Field("bytes")} B";
        TcpReport.Visibility = TcpReport.Text.Length>0 ? Visibility.Visible : Visibility.Collapsed;
        TcpReport.ToolTip = send ? "本机 TCP 写入完成。对方业务是否接受，须以对方回复为准。" : latest?.Message;
        TcpReport.SetResourceReference(TextBlock.ForegroundProperty,error ? "DangerBrush" : "AccentBrush");
        NodeOutputBox.Text = latest?.OutputText switch
        {
            null when error => "没有成功的收发结果",
            null => latest is null ? "等待运行" : _running==null && !_viewModel.IsBusy ? "本次已中断" : "等待结果",
            "" when code && latest.Judgement == FlowJudgement.Undetected => "本次未检，请查看运行记录",
            "" => code ? "未读到码" : "（空文本）",
            var content => content
        };
    }

    private void DestinationPicker_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || !CanEdit || DestinationPicker.SelectedIndex < 1 ||
            DestinationPicker.SelectedItem is not WorkflowVariableChoice option) return;
        if (SetVariableNameBox.Text == option.Name) Destination_Changed(SetVariableNameBox, e);
        else SetVariableNameBox.Text = option.Name;
        DestinationPicker.SelectedIndex = 0;
    }

    private void Destination_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || !CanEdit || _selection is not { } node) return;
        string name = SetVariableNameBox.Text.Trim();
        var scope = WorkflowVariableChoices.TargetScope(GraphDraft, name);
        if (node.Kind == FlowNodeKind.SetVariable)
        {
            node.VariableName = name;
            node.VariableScope = scope;
        }
        else if (node.Kind == FlowNodeKind.ReceiveData || HasCodeOutput(node))
        {
            if (node.Kind == FlowNodeKind.ReceiveData) ReceivePreviewBox.Clear();
            if (_destination is null && name.Length > 0)
            {
                _destination = new FlowOutputBinding { Source = node.Kind == FlowNodeKind.ReceiveData ? "text" : "code" };
                node.Outputs.Add(_destination);
            }
            if (_destination is not null)
            {
                _destination.Variable = name;
                _destination.Scope = scope;
                if (name.Length == 0)
                {
                    node.Outputs.Remove(_destination);
                    _destination = null;
                }
            }
            RefreshBindingCount(node);
        }
        else return;
        ShowDestinationHint(node);
        Edited();
        UpdateCards();
    }

    private void ShowDestinationHint(FlowNode node)
    {
        string name = SetVariableNameBox.Text.Trim();
        var global = GraphDraft.GlobalVariables.FirstOrDefault(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase));
        string field = node.Kind == FlowNodeKind.ReceiveData ? "{rx.text}" : "{qr.text}";
        var scope = _destination?.Scope ?? node.VariableScope;
        DestinationHint.Text = name.Length == 0
            ? "选择已有变量，或输入新名称创建局部变量。" + (node.Kind == FlowNodeKind.SetVariable ? "" : $"留空可用 {field}。")
            : !ProjectWorkflowBindings.IsName(name) || ProjectWorkflowBindings.IsBuiltIn(name) ? "请用未被占用的变量名，以字母、汉字或下划线开头。"
            : global is not null ? $"全局 · {FlowVariableValues.Label(global.Type)}，当前配方共享。"
            : scope == FlowVariableScope.Global ? "原全局变量已移除，请重新绑定。"
            : "局部 · 仅本次流程可用，后续节点可引用 {" + name + "}。";
    }

    private void TemplateVariable_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || !CanEdit || TextTemplateBox.IsReadOnly || TemplateVariablePicker.SelectedIndex < 1 ||
            TemplateVariablePicker.SelectedItem is not WorkflowVariableChoice option) return;
        TemplateVariablePicker.SelectedIndex = 0;
        string insert = "{" + option.Name + "}";
        if (TextTemplateBox.Text.Length - TextTemplateBox.SelectionLength + insert.Length > TextTemplateBox.MaxLength)
        {
            ShowFeedback("插入后超过文本模板长度上限，请先缩短内容。");
            return;
        }
        int start = TextTemplateBox.SelectionStart;
        TextTemplateBox.SelectedText = insert;
        TextTemplateBox.Focus();
        TextTemplateBox.Select(start + insert.Length, 0);
    }

    private void ConvertInput_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit || _selection is not { } node) return;
        string key = node.Kind == FlowNodeKind.SetVariable ? "value" : "payload";
        if (BoundInput(node, key) is not { } binding) return;
        node.TextTemplate = TextTemplateBox.Text;
        node.Inputs.Remove(binding);
        Edited();
        RefreshInspector();
        TextTemplateBox.Focus();
        TextTemplateBox.CaretIndex = TextTemplateBox.Text.Length;
    }

    private void RefreshBindingCount(FlowNode node) =>
        VariableBindingsButton.Content = $"输入／输出变量…（{node.Inputs.Count}／{node.Outputs.Count}）";

    private void RefreshExposure(FlowNode node)
    {
        var binding = BoundInput(node, "exposureUs");
        var choices = WorkflowVariableChoices.Available(GraphDraft, _currentFlow, false)
            .Where(item => FlowVariableValues.CanBeExposure(item.Type)).ToList();
        choices.Insert(0, new("", "工位设置或手动输入"));
        string key = "";
        if (binding is not null)
        {
            key = binding.Source == FlowInputSource.Variable ? binding.Value.Trim() : "#literal";
            if (!choices.Any(item => item.Name.Equals(key, StringComparison.OrdinalIgnoreCase)))
                choices.Add(new(key, $"输入绑定 · {binding.Value}"));
        }
        ExposureSelector.ItemsSource = choices;
        ExposureSelector.SelectedItem = choices.FirstOrDefault(item => item.Name.Equals(key, StringComparison.OrdinalIgnoreCase));
        ExposureBox.Text = node.ToolSettings.GetValueOrDefault("exposureUs", "");
        UpdateExposureHint(node);
    }

    private void ExposureSelector_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || !CanEdit || _selection is not { } node || ExposureSelector.SelectedItem is not WorkflowVariableChoice choice ||
            choice.Name == "#literal") return;
        if (BoundInput(node, "exposureUs") is { } previous) node.Inputs.Remove(previous);
        if (choice.Name.Length > 0)
            node.Inputs.Add(new() { Name = "exposureUs", Source = FlowInputSource.Variable, Value = choice.Name });
        RefreshBindingCount(node);
        UpdateExposureHint(node);
        Edited();
    }

    private void Exposure_Changed(object sender, TextChangedEventArgs e)
    {
        if (_loading || !CanEdit || _selection is not { } node) return;
        node.ToolSettings["exposureUs"] = ExposureBox.Text.Trim();
        UpdateExposureHint(node);
        Edited();
    }

    private void UpdateExposureHint(FlowNode node)
    {
        var bound = BoundInput(node, "exposureUs");
        ExposureBox.Visibility = bound is null ? Visibility.Visible : Visibility.Collapsed;
        ExposureHint.Text = bound is null
            ? "留空使用工位曝光，也可填微秒数或 {变量名}。"
            : $"实时取图前读取「{bound.Value}」。曝光须大于 0 且不超过 60,000,000 μs。";
    }
}
