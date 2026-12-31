using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;
using ZhongHao.Vision.ViewModels;

namespace ZhongHao.Vision.Views;

public partial class FlowReceiveEventsWindow : Window
{
    private readonly ProjectWorkflow _draft;
    private readonly ObservableCollection<FlowReceiveEvent> _rules;

    internal FlowReceiveEventsWindow(MainViewModel viewModel, ProjectWorkflow draft)
    {
        _draft = draft;
        _rules = new(draft.ReceiveEvents.Select(rule => rule.Clone()));
        InitializeComponent();
        Title = $"TCP 接收事件 · {viewModel.ActiveProductRecipeName}";
        RulesGrid.ItemsSource = _rules;
        TargetColumn.ItemsSource = draft.Flows;
        MatchColumn.ItemsSource = new MatchChoice[]
        {
            new(FlowTcpMatch.Equal, "完全匹配"), new(FlowTcpMatch.StartsWith, "前缀匹配"),
            new(FlowTcpMatch.Contains, "包含"), new(FlowTcpMatch.Regex, "正则表达式"), new(FlowTcpMatch.Any, "任意报文")
        };
    }

    private void AddRule_Click(object sender, RoutedEventArgs e)
    {
        if (_rules.Count >= 32)
        {
            Feedback.Text = "每个配方最多可设置 32 个接收事件。";
            return;
        }
        var executable = _draft.Flows.Where(flow => flow.FindEntry() is not null).ToArray();
        string target = executable.FirstOrDefault(flow => flow.Id == _draft.MainFlowId)?.Id
            ?? executable.FirstOrDefault()?.Id ?? _draft.MainFlowId;
        var rule = new FlowReceiveEvent { Name = $"接收事件 {_rules.Count + 1}", TargetFlowId = target };
        _rules.Add(rule);
        Feedback.Text = "";
        SelectRule(rule);
    }

    private void RemoveRule_Click(object sender, RoutedEventArgs e)
    {
        if (RulesGrid.SelectedItem is not FlowReceiveEvent rule) return;
        int index = _rules.IndexOf(rule);
        _rules.Remove(rule);
        Feedback.Text = "";
        if (_rules.Count > 0) SelectRule(_rules[Math.Min(index, _rules.Count - 1)]);
        UpdateRuleButtons();
    }

    private void MoveRuleUp_Click(object sender, RoutedEventArgs e) => MoveRule(-1);

    private void MoveRuleDown_Click(object sender, RoutedEventArgs e) => MoveRule(1);

    private void RuleSelection_Changed(object sender, SelectionChangedEventArgs e) => UpdateRuleButtons();

    private void MoveRule(int offset)
    {
        if (RulesGrid.SelectedItem is not FlowReceiveEvent rule) return;
        int index = _rules.IndexOf(rule);
        int target = index + offset;
        if (index < 0 || target < 0 || target >= _rules.Count || !CommitRules()) return;
        _rules.Move(index, target);
        SelectRule(rule);
        Feedback.Text = "";
        UpdateRuleButtons();
    }

    private void SelectRule(FlowReceiveEvent rule)
    {
        RulesGrid.SelectedItem = rule;
        RulesGrid.ScrollIntoView(rule);
    }

    private void UpdateRuleButtons()
    {
        int index = RulesGrid.SelectedIndex;
        MoveRuleUpButton.IsEnabled = index > 0;
        MoveRuleDownButton.IsEnabled = index >= 0 && index < _rules.Count - 1;
        RemoveRuleButton.IsEnabled = index >= 0;
    }

    private bool CommitRules() => RulesGrid.CommitEdit(DataGridEditingUnit.Cell, true)
        && RulesGrid.CommitEdit(DataGridEditingUnit.Row, true);

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (!CommitRules()) return;
        foreach (var rule in _rules)
        {
            rule.Name = rule.Name?.Trim() ?? "";
            rule.Endpoint = rule.Endpoint?.Trim() ?? "";
            var target = _draft.Flows.FirstOrDefault(flow => flow.Id == rule.TargetFlowId);
            if (rule.Name.Length is 0 or > 80 || target is null)
            {
                ShowRuleError(rule, "请填写事件名称（1 至 80 个字符）并选择目标流程。");
                return;
            }
            if (!rule.Enabled) continue;
            if (target.FindEntry() is null)
            {
                ShowRuleError(rule, $"「{rule.Name}」绑定的流程「{target.Name}」还没有可执行的节点。");
                return;
            }
            try
            {
                rule.Endpoint = WorkflowTcpAddress.Normalize(rule.Endpoint, rule.ConnectToEndpoint);
                _ = ProjectWorkflowTcpTools.CreateMatcher(rule.Endpoint, rule.Match, rule.Pattern);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                ShowRuleError(rule, $"「{rule.Name}」配置有误。{ex.Message}");
                return;
            }
        }
        _draft.ReceiveEvents = _rules.Select(rule => rule.Clone()).ToList();
        DialogResult = true;
    }

    private void ShowRuleError(FlowReceiveEvent rule, string error)
    {
        Feedback.Text = error;
        SelectRule(rule);
        RulesGrid.Focus();
    }

    private sealed record MatchChoice(FlowTcpMatch Mode, string Title);
}
