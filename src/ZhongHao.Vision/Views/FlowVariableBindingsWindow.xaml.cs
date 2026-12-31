using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Views;

public partial class FlowVariableBindingsWindow : Window
{
    private readonly ObservableCollection<FlowInputBinding> _inputs;
    private readonly ObservableCollection<FlowOutputBinding> _outputs;
    private readonly ProjectWorkflow _project;
    private readonly ProjectFlow? _flow;
    private readonly Dictionary<FlowOutputBinding, string> _originalTargets;

    public string[] InputNames { get; }
    public string[] OutputNames { get; }
    public string[] InputVariables { get; }
    public string[] OutputVariables { get; }
    public object[] Sources { get; } =
        [new SourceChoice(FlowInputSource.Literal, "固定值／模板"), new SourceChoice(FlowInputSource.Variable, "变量")];

    internal FlowVariableBindingsWindow(FlowNode node, ProjectWorkflow project, ProjectFlow? flow)
    {
        _project = project;
        _flow = flow;
        _inputs = new(node.Inputs.Select(item => new FlowInputBinding { Name = item.Name, Source = item.Source, Value = item.Value }));
        _outputs = new(node.Outputs.Select(item => new FlowOutputBinding { Source = item.Source, Variable = item.Variable, Scope = item.Scope }));
        _originalTargets = _outputs.ToDictionary(item => item, item => item.Variable);
        var choices = WorkflowVariableChoices.Available(project, flow, true);
        InputVariables = choices.Select(item => item.Name).ToArray();
        OutputVariables = WorkflowVariableChoices.Available(project, flow, false).Select(item => item.Name).ToArray();
        InputNames = InputFields(node.Kind).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        OutputNames = OutputFields(node).Concat(["text", "result", "camera", "node", "elapsedMs", "branch"])
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        InitializeComponent();
        if (!string.IsNullOrWhiteSpace(node.Name)) Title = $"输入和输出变量 · {node.Name}";
        ((WorkflowChoiceLabel)Resources["InputCaption"]).Describe(node.Kind, InputNames, true);
        ((WorkflowChoiceLabel)Resources["OutputCaption"]).Describe(node.Kind, OutputNames, false);
        var variables = (WorkflowChoiceLabel)Resources["VariableCaption"];
        foreach (var item in choices) variables.Labels[item.Name] = item.Title;
        InputHint.Text = $"可使用固定值、{{变量}}模板或前序变量名。{ToolInputs(node.Kind)}";
        OutputHint.Text = $"后续节点可用 {{变量名}} 引用。通用字段 result、text、camera、node、elapsedMs、branch。{ToolOutputs(node.Kind)}";
        if (FlowNode.UsesCamera(node.Kind)) OutputHint.Text += " valid 为 false 时请走异常处理，不使用本次测量值。";
        if (OutputNames.Any(name=>CalibratedMeasurements.PixelSource(node.Kind,name)!=null))
            OutputHint.Text += " 使用 mm 或 mm² 前请确认相机标定。像素值可直接绑定，已绑定的变量无需再用空值赋值。";
        if (node.Kind == FlowNodeKind.ReceiveData)
            OutputHint.Text += node.ReceiveProcessing switch
            {
                FlowReceiveProcessing.Field => "另可填写 field1 至 field4096，序号从 1 开始。",
                FlowReceiveProcessing.Regex => "另可填写 regex.组名 或 regex.序号。",
                FlowReceiveProcessing.Json => "另可填写 json.键名，例如 json.exposure。",
                _ => ""
            };
        InputGrid.ItemsSource = _inputs;
        OutputGrid.ItemsSource = _outputs;
    }

    internal List<FlowInputBinding> Inputs => _inputs.ToList();
    internal List<FlowOutputBinding> Outputs => _outputs.ToList();

    internal void SelectOutputField(string key)
    {
        var row = _outputs.FirstOrDefault(item => string.Equals(item.Source.Trim(), key, StringComparison.OrdinalIgnoreCase));
        if (row is null)
        {
            row = new FlowOutputBinding { Source = key };
            _outputs.Add(row);
        }
        Loaded += (_, _) => FocusField(OutputGrid, row, 1);
    }

    private static IEnumerable<string> InputFields(FlowNodeKind kind)
    {
        if (ProjectWorkflowRunner.RequiresCamera(kind)) yield return "cameraId";
        if (ProjectFlowToolCatalog.Find(kind) is { } tool)
            foreach (var p in tool.Parameters) yield return p.Key;
        string[] other = kind switch
        {
            FlowNodeKind.ReceiveData => ["filter", "endpoint"],
            FlowNodeKind.SendData => ["payload", "endpoint"],
            FlowNodeKind.FormatText => ["payload"],
            FlowNodeKind.SetVariable => ["value"],
            FlowNodeKind.Camera => ["exposureUs"],
            FlowNodeKind.InspectionTool => ["toolId"],
            FlowNodeKind.Condition => ["left", "right"],
            FlowNodeKind.While => ["left", "right", "count"],
            FlowNodeKind.Repeat => ["count"],
            FlowNodeKind.Delay => ["milliseconds"],
            _ when ProjectWorkflowScriptTools.IsScript(kind) => ["timeoutMs"],
            _ => []
        };
        foreach (string key in other) yield return key;
    }

    private static IEnumerable<string> OutputFields(FlowNode node)
    {
        foreach (var field in CalibratedMeasurements.WithUnits(WorkflowNodeOutputs.For(node.Kind))) yield return field;
        if (node.Kind == FlowNodeKind.ReceiveData && node.ReceiveProcessing == FlowReceiveProcessing.Field)
            for (int i = 1; i <= 12; i++) yield return $"field{i}";
        if (node.Kind == FlowNodeKind.ReceiveData && node.ReceiveProcessing == FlowReceiveProcessing.Regex)
        {
            string[] groups;
            try { groups = new System.Text.RegularExpressions.Regex(node.ReceiveArgument).GetGroupNames(); }
            catch (ArgumentException) { groups = []; }
            foreach (string group in groups) yield return "regex." + group;
        }
        if (node.Kind == FlowNodeKind.ReceiveData && node.TcpMatch == FlowTcpMatch.Regex)
        {
            string[] names;
            try { names = new System.Text.RegularExpressions.Regex(node.TcpPattern).GetGroupNames(); }
            catch (ArgumentException) { yield break; }
            foreach (var name in names.Where(ProjectWorkflowBindings.IsName)) yield return name;
        }
    }

    private static string ToolInputs(FlowNodeKind kind) => kind switch
    {
        FlowNodeKind.SendData => "常用参数 payload、endpoint。",
        FlowNodeKind.ReceiveData => "常用参数 filter、endpoint。接收持续等待至匹配报文或手动停止。",
        FlowNodeKind.Condition => "可用 left、right 覆盖两侧比较值。",
        FlowNodeKind.Repeat or FlowNodeKind.While => "可用 count 设置次数。WHILE 也可用 left、right。",
        FlowNodeKind.SetVariable => "可用 value 覆盖赋值内容。",
        FlowNodeKind.FormatText => "可用 payload 覆盖文本模板。",
        FlowNodeKind.Delay => "可用 milliseconds 设置等待时间。",
        FlowNodeKind.InspectionTool => "可用 cameraId、toolId 选择工位及工具。",
        _ when ProjectFlowToolCatalog.Find(kind) is { } tool => "可绑定参数 " + string.Join("、", tool.Parameters.Select(parameter => parameter.Key))
            + (ProjectWorkflowRunner.RequiresCamera(kind) ? "、cameraId。" : "。"),
        _ when ProjectWorkflowRunner.RequiresCamera(kind) => "可用 cameraId 选择工位。",
        _ when ProjectWorkflowScriptTools.IsScript(kind) => "脚本可从 JSON 的 inputs 读取输入，timeoutMs 可覆盖超时。",
        _ => "调用子流程时，配置的输入也可在子流程中引用。"
    };

    private static string ToolOutputs(FlowNodeKind kind) => kind switch
    {
        FlowNodeKind.ReceiveData => "text 为处理结果，rawText 为原文。另有 endpoint、peerIp、peerPort、bytes 和正则命名组。",
        FlowNodeKind.SendData => "payload 为展开后的内容，sentTo 为写入的对端，sentCount 为连接数，sentBytes 含结束符，按单个对端计算。",
        FlowNodeKind.Repeat or FlowNodeKind.While => "另有 loopCount、loopIndex。",
        FlowNodeKind.SetVariable => "另有 value。",
        FlowNodeKind.Camera => "capturedDefects 是筛选后的缺陷数，defects 只计 NG 项。excludedCount 是宽高和触边筛选剔除的数量。",
        FlowNodeKind.InspectionTool => "boxWidth、boxHeight 为最大缺陷框像素数，resultWidth、resultHeight 为跨度。按工具选择半径 radiusPx、距离 distancePx、均值 meanGray 等。",
        _ when ProjectFlowToolCatalog.Find(kind) is { } tool => $"工具输出 {tool.Outputs}",
        _ when ProjectWorkflowRunner.RequiresCamera(kind) => "按工具可用 cameraId、toolId、source、area、count、score、row、column、angle、value。",
        _ when ProjectWorkflowScriptTools.IsScript(kind) => "脚本可输出 JSON 对象，用顶层文本、数值或布尔字段名绑定。",
        _ => ""
    };

    private void AddInput_Click(object sender, RoutedEventArgs e)
    {
        var row = new FlowInputBinding();
        _inputs.Add(row);
        FocusField(InputGrid, row, 0);
    }

    private void AddOutput_Click(object sender, RoutedEventArgs e)
    {
        var row = new FlowOutputBinding();
        _outputs.Add(row);
        FocusField(OutputGrid, row, 0);
    }

    private void Field_Focused(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is DataGrid grid && e.NewFocus is FrameworkElement { DataContext: { } row }
            && row is FlowInputBinding or FlowOutputBinding && grid.Items.Contains(row))
            grid.SelectedItem = row;
    }

    private void FocusField(DataGrid grid, object row, int column, string message = "")
    {
        Feedback.Text = message;
        grid.SelectedItem = row;
        grid.ScrollIntoView(row, grid.Columns[column]);
        grid.UpdateLayout();
        grid.Columns[column].GetCellContent(row)?.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
    }

    private void RemoveInput_Click(object sender, RoutedEventArgs e)
    {
        if (InputGrid.SelectedItem is FlowInputBinding row) _inputs.Remove(row);
    }

    private void RemoveOutput_Click(object sender, RoutedEventArgs e)
    {
        if (OutputGrid.SelectedItem is FlowOutputBinding row) _outputs.Remove(row);
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        foreach (var grid in new[] { InputGrid, OutputGrid })
        {
            grid.CommitEdit(DataGridEditingUnit.Cell, true);
            grid.CommitEdit(DataGridEditingUnit.Row, true);
        }
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in _inputs)
        {
            string key = item.Name?.Trim() ?? "";
            if (!ProjectWorkflowBindings.IsName(key) || !seen.Add(key))
            {
                var prompt = ProjectWorkflowBindings.IsName(key) ? $"输入参数「{key}」重复。" : "请选择或填写有效的输入参数名。";
                FocusField(InputGrid, item, 0, $"输入第 {_inputs.IndexOf(item) + 1} 行 · {prompt}");
                return;
            }
            if (item.Source == FlowInputSource.Variable && !ProjectWorkflowBindings.IsName(item.Value.Trim()))
            {
                FocusField(InputGrid, item, 2, $"输入第 {_inputs.IndexOf(item) + 1} 行 · 请选择或填写变量名。");
                return;
            }
        }
        seen.Clear();
        foreach (var item in _outputs)
        {
            item.Variable = item.Variable?.Trim() ?? "";
            string label = $"输出第 {_outputs.IndexOf(item) + 1} 行";
            if (!ProjectWorkflowBindings.IsName(item.Source?.Trim()))
            {
                FocusField(OutputGrid, item, 0, $"{label} · 请选择或填写输出字段。");
                return;
            }
            if (!ProjectWorkflowBindings.IsName(item.Variable) || !seen.Add(item.Variable))
            {
                var prompt = ProjectWorkflowBindings.IsName(item.Variable)
                    ? $"目标变量「{item.Variable}」重复。每个变量只能接收一个字段。"
                    : "请选择变量或填写有效的局部变量名。";
                FocusField(OutputGrid, item, 1, $"{label} · {prompt}");
                return;
            }
            if (!_originalTargets.TryGetValue(item, out var old) || !string.Equals(old, item.Variable, StringComparison.OrdinalIgnoreCase)
                || item.Scope == FlowVariableScope.Local && _project.GlobalVariables.Any(v => string.Equals(v.Name, item.Variable, StringComparison.OrdinalIgnoreCase)))
                item.Scope = WorkflowVariableChoices.TargetScope(_project, item.Variable);
        }
        var test = new FlowNode { Inputs = Inputs, Outputs = Outputs };
        var names = _project.GlobalVariables.Select(item => item.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if ((ProjectWorkflowBindings.Validate(test) ?? FlowVariableValues.ValidateScope(test, names)) is string issue)
        {
            Feedback.Text = issue;
            return;
        }
        DialogResult = true;
    }

    private sealed record SourceChoice(FlowInputSource Value, string Title);
}
