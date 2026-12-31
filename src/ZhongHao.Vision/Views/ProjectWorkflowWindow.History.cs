using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Views;

public partial class ProjectWorkflowWindow
{
    private readonly WorkflowEditHistory _history = new();
    private FlowNode? _copiedNode;
    private bool _dragChanged;
    private bool _restoringHistory;

    private void ResetHistory()
    {
        _history.Reset(GraphDraft);
        _copiedNode = null;
        _dirty = false;
    }

    private void RememberView() => _history.RememberView(_currentFlow?.Id, _selection?.Id,
        GraphScroll.HorizontalOffset, GraphScroll.VerticalOffset, _zoom);

    private void Edited(string? action = null)
    {
        if (_restoringHistory) return;
        string? key = null;
        if (action is null && Keyboard.FocusedElement is TextBox { IsReadOnly: false } field)
            key = $"{_currentFlow?.Id}/{_selection?.Id}/{System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(field)}";
        _history.Record(GraphDraft, action ?? "修改节点参数", key);
        RememberView();
        _dirty = true;
        Title = $"{WindowTitle} · 未保存";
        UpdateEditingActions();
        if (action is not null || _selection is { Kind: FlowNodeKind.Camera or FlowNodeKind.ImageSource
            or FlowNodeKind.CallFlow or FlowNodeKind.Repeat or FlowNodeKind.While or FlowNodeKind.SetVariable })
            UpdateImageActions();
    }

    private void UpdateEditingActions()
    {
        bool editable = CanEdit;
        bool selected = editable && _selection is not null;
        bool undo = editable && _history.UndoAction is not null;
        bool redo = editable && _history.RedoAction is not null;
        UndoButton.IsEnabled = HistoryUndoMenu.IsEnabled = undo;
        RedoButton.IsEnabled = HistoryRedoMenu.IsEnabled = redo;
        CopyNodeMenu.IsEnabled = DuplicateNodeMenu.IsEnabled = DeleteNodeMenu.IsEnabled = selected;
        PasteNodeMenu.IsEnabled = editable && _currentFlow is not null && _copiedNode is not null;
        UndoButton.ToolTip = undo ? $"撤销「{_history.UndoAction}」 (Ctrl+Z)" : "暂无可撤销的操作";
        RedoButton.ToolTip = redo ? $"重做「{_history.RedoAction}」 (Ctrl+Y)" : "暂无可重做的操作";
    }

    private void Undo_Click(object sender, RoutedEventArgs e) => RestoreHistory(false);
    private void Redo_Click(object sender, RoutedEventArgs e) => RestoreHistory(true);

    private void RestoreHistory(bool forward)
    {
        if (!CanEdit || _restoringHistory) return;
        EndNodeDrag();
        RememberView();
        var action = forward ? _history.RedoAction : _history.UndoAction;
        if (_history.Move(forward) is not { } entry) return;
        _restoringHistory = true;
        try
        {
            GraphDraft = entry.Graph.Clone();
            _dirty = _history.Dirty;
            Title = _dirty ? $"{WindowTitle} · 未保存" : WindowTitle;
            _pendingOutput = null;
            _selectedLink = null;
            _selection = null;
            ClearMeasurements();
            RunImagePanel.ClearFrames();
            _events.Clear();
            _activeNodes.Clear();
            var flow = GraphDraft.Flows.FirstOrDefault(f => f.Id == entry.FlowId)
                ?? GraphDraft.Flows.FirstOrDefault(f => f.Id == GraphDraft.MainFlowId) ?? GraphDraft.Flows.FirstOrDefault();
            RefreshFlowSelector(flow);
            if (flow?.Nodes.FirstOrDefault(n => n.Id == entry.NodeId) is { } node) SelectNode(node);
            SetZoom(entry.Zoom);
            GraphScroll.UpdateLayout();
            GraphScroll.ScrollToHorizontalOffset(entry.Horizontal);
            GraphScroll.ScrollToVerticalOffset(entry.Vertical);
            GraphSurface.Focus();
            UpdateButtons();
            ShowFeedback($"已{(forward ? "重做" : "撤销")}「{action}」。{(_dirty ? "请保存流程。" : "已回到保存时的状态。")}");
        }
        finally { _restoringHistory = false; }
    }

    private void CopyNode_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit || _selection is null) return;
        _copiedNode = _selection.Duplicate();
        UpdateEditingActions();
        ShowFeedback($"已复制「{NodeTitle(_selection)}」，可在当前配方的其他流程中粘贴。");
    }

    private void PasteNode_Click(object sender, RoutedEventArgs e)
    {
        if (_copiedNode is { } source) InsertCopy(source, false);
    }

    private void DuplicateNode_Click(object sender, RoutedEventArgs e)
    {
        if (_selection is { } source) InsertCopy(source, true);
    }

    private void InsertCopy(FlowNode source, bool sameFlow)
    {
        if (!CanEdit || _currentFlow is not { } flow) return;
        RememberView();
        var node = source.Duplicate();
        var title = NodeTitle(source);
        if (title.Length > 70) title = title[..70];
        var existing = flow.Nodes.Select(n => n.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        node.Name = $"{title} 副本";
        for (int suffix = 2; existing.Contains(node.Name); suffix++) node.Name = $"{title} 副本 {suffix}";
        double startX = sameFlow ? source.X : GraphScroll.HorizontalOffset / _zoom + 28;
        double startY = sameFlow ? source.Y : GraphScroll.VerticalOffset / _zoom + 28;
        bool free = false;
        for (int i = 0; i <= flow.Nodes.Count + 1; i++)
        {
            node.X = Coordinate(startX + (sameFlow && i == 0 ? NodeWidth + 48 : 0));
            node.Y = Coordinate(startY + i * (NodeHeight + 32));
            if (!flow.Nodes.Any(n => Math.Abs(n.X - node.X) < NodeWidth + 6 && Math.Abs(n.Y - node.Y) < NodeHeight + 6))
            {
                free = true;
                break;
            }
        }
        if (!free) { ShowFeedback("附近没有可放置的空位，请先整理流程。"); return; }
        flow.Nodes.Add(node);
        if (flow.Nodes.Count == 1) flow.EntryNodeId = node.Id;
        _selection = node;
        DisplayNodeImage(null);
        _pendingOutput = null;
        _selectedLink = null;
        Edited(sameFlow ? "创建节点副本" : "粘贴节点");
        RenderGraph();
        RefreshInspector();
        UpdateButtons();
        GraphSurface.Focus();
        RevealNode(node);
        ShowFeedback($"已创建「{node.Name}」，保留参数和绑定，请检查变量并连接节点。");
    }

    private void RevealNode(FlowNode node)
    {
        GraphScroll.UpdateLayout();
        double x = node.X * _zoom, y = node.Y * _zoom;
        if (x < GraphScroll.HorizontalOffset || x + NodeWidth * _zoom > GraphScroll.HorizontalOffset + GraphScroll.ViewportWidth)
            GraphScroll.ScrollToHorizontalOffset(Math.Max(0, x - 22));
        if (y < GraphScroll.VerticalOffset || y + NodeHeight * _zoom > GraphScroll.VerticalOffset + GraphScroll.ViewportHeight)
            GraphScroll.ScrollToVerticalOffset(Math.Max(0, y - 22));
    }

    private bool EditShortcut(KeyEventArgs e)
    {
        if (!CanEdit || NodeFieldsTable.IsKeyboardFocusWithin || Keyboard.FocusedElement is TextBoxBase or PasswordBox || _moving is not null) return false;
        var modifiers = Keyboard.Modifiers;
        if (modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.Z) { RestoreHistory(true); return true; }
        if (modifiers != ModifierKeys.Control) return false;
        switch (e.Key)
        {
            case Key.Z: RestoreHistory(false); return true;
            case Key.Y: RestoreHistory(true); return true;
            case Key.D when _selection is not null:
                if (!e.IsRepeat) DuplicateNode_Click(this, e);
                return true;
            case Key.C when _selection is not null && !RunLog.IsKeyboardFocusWithin:
                CopyNode_Click(this, e);
                return true;
            case Key.V when _copiedNode is not null:
                if (!e.IsRepeat) PasteNode_Click(this, e);
                return true;
            default: return false;
        }
    }

    private void GraphScroll_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control || e.Delta == 0) return;
        var pointer = e.GetPosition(GraphScroll);
        var point = e.GetPosition(GraphSurface);
        SetZoom(_zoom * (e.Delta > 0 ? 1.15 : 1 / 1.15));
        GraphScroll.UpdateLayout();
        GraphScroll.ScrollToHorizontalOffset(Math.Max(0, point.X * _zoom - pointer.X));
        GraphScroll.ScrollToVerticalOffset(Math.Max(0, point.Y * _zoom - pointer.Y));
        e.Handled = true;
    }
}
