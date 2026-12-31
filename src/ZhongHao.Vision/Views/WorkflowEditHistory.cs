using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Views;

// The editor owns mutable objects. History contains detached recipe definitions only, never
// camera handles, runtime global values, inspection frames or external script contents.
internal sealed class WorkflowEditHistory
{
    internal sealed record Entry(ProjectWorkflow Graph, string Action, long Revision,
        string? FlowId, string? NodeId, double Horizontal, double Vertical, double Zoom);
    private const int MaxSteps = 50;
    private const int MaxNodes = 12_000;
    private readonly List<Entry> _undo = [];
    private readonly Stack<Entry> _redo = new();
    private Entry _current = null!;
    private long _saved, _revision;
    private long _lastEdit;
    private string? _key;

    internal bool Dirty => _current.Revision != _saved;
    internal string? UndoAction => _undo.Count == 0 ? null : _current.Action;
    internal string? RedoAction => _redo.TryPeek(out var next) ? next.Action : null;

    internal void Reset(ProjectWorkflow graph)
    {
        _undo.Clear();
        _redo.Clear();
        _current = new(graph.Clone(), "", ++_revision, graph.MainFlowId, null, 0, 0, 1);
        Saved();
    }

    internal void Saved()
    {
        _saved = _current.Revision;
        _key = null;
    }

    internal void RememberView(string? flowId, string? nodeId, double x, double y, double zoom)
    {
        if (_current is null || _current.Graph.Flows.All(flow => flow.Id != flowId)) return;
        _current = _current with { FlowId = flowId, NodeId = nodeId, Horizontal = x, Vertical = y, Zoom = zoom };
    }

    internal void Record(ProjectWorkflow graph, string action, string? key)
    {
        long time = Environment.TickCount64;
        bool merge = key is not null && _key == key && time - _lastEdit <= 1200;
        if (!merge)
        {
            _undo.Add(_current);
            // Retain a usable history even for large multi-camera recipes without holding
            // an unbounded number of graphs in memory.
            int stepLimit = Math.Clamp(MaxNodes / Math.Max(1, graph.Flows.Sum(f => f.Nodes.Count)), 2, MaxSteps);
            if (_undo.Count > stepLimit) _undo.RemoveRange(0, _undo.Count - stepLimit);
        }
        _redo.Clear();
        _current = _current with { Graph = graph.Clone(), Revision = ++_revision, Action = action };
        _lastEdit = time;
        _key = key;
    }

    internal Entry? Move(bool forward)
    {
        _key = null;
        if (forward)
        {
            if (!_redo.TryPop(out var entry)) return null;
            _undo.Add(_current);
            _current = entry;
        }
        else
        {
            if (_undo.Count == 0) return null;
            _redo.Push(_current);
            _current = _undo[^1];
            _undo.RemoveAt(_undo.Count - 1);
        }
        return _current;
    }
}
