using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Views;

public partial class ProjectWorkflowWindow
{
    private const int LogLimit = 500;
    private readonly List<(string Flow, string Node)?> _logTargets = [];
    private bool _scrollLogPending;

    private void ClearRunLog()
    {
        _logTargets.Clear();
        RunLog.Items.Clear();
        CopyLogButton.IsEnabled = LocateLogButton.IsEnabled = false;
    }

    private void AppendLog(string message, (string Flow, string Node)? target = null)
    {
        if (_logTargets.Count == LogLimit)
        {
            _logTargets.RemoveAt(0);
            RunLog.Items.RemoveAt(0);
        }
        _logTargets.Add(target);
        RunLog.Items.Add(message);
        CopyLogButton.IsEnabled = true;
        FollowLatest();
    }

    private void FollowLatest()
    {
        if (_scrollLogPending || FollowLog.IsChecked != true || WorkflowBody.Visibility != Visibility.Visible) return;
        _scrollLogPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _scrollLogPending = false;
            if (FollowLog.IsChecked == true && RunLog.Items.Count != 0)
                RunLog.ScrollIntoView(RunLog.Items[RunLog.Items.Count - 1]);
        });
    }

    private void FollowLog_Click(object sender, RoutedEventArgs e) => FollowLatest();

    private void AppendFailure(string message, Exception error)
    {
        (string Flow, string Node)? target = null;
        for (Exception? cause = error; cause is not null; cause = cause.InnerException)
            if (cause is FlowNodeException node) target = (node.FlowId, node.NodeId);
        AppendLog(message, target);
        if (target is not null) RunLog.SelectedIndex = RunLog.Items.Count - 1;
    }

    private (string Flow, string Node)? SelectedLogTarget =>
        RunLog.SelectedIndex is var index && index >= 0 && index < _logTargets.Count ? _logTargets[index] : null;

    private void RunLog_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        LocateLogButton.IsEnabled = SelectedLogTarget is not null;

    private void LocateLog_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedLogTarget is not { } target) return;
        var flow = GraphDraft.Flows.FirstOrDefault(item => item.Id == target.Flow);
        var node = flow?.Nodes.FirstOrDefault(item => item.Id == target.Node);
        if (flow is null || node is null)
        {
            ShowFeedback("该记录对应的节点已删除，可先撤销删除。");
            return;
        }
        _pendingOutput = null;
        SetLargeImage(false);
        if (_currentFlow != flow) RefreshFlowSelector(flow);
        SelectNode(node);
        InspectorScroll.ScrollToTop();
        RevealNode(node);
    }

    private void RunLog_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.OriginalSource is not DependencyObject source
            || ItemsControl.ContainerFromElement(RunLog, source) is not ListBoxItem) return;
        LocateLog_Click(sender, e);
        e.Handled = true;
    }

    private void RunLog_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) LocateLog_Click(sender, e);
        else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control) CopyLog_Click(sender, e);
        else if (e.Key == Key.Escape) RunLog.UnselectAll();
        else return;
        e.Handled = true;
    }

    private void CopyLog_Click(object sender, RoutedEventArgs e)
    {
        if (RunLog.Items.Count == 0) return;
        string content = RunLog.SelectedItem as string ?? string.Join(Environment.NewLine, RunLog.Items.OfType<string>());
        try { Clipboard.SetText(content); }
        catch (ExternalException) { ShowFeedback("剪贴板正在使用中，请稍后重试。"); }
    }
}
