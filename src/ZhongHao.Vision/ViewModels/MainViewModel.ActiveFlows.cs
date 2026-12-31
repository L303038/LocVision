using System.Threading.Channels;
using System.Windows;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.ViewModels;

public sealed partial class MainViewModel
{
    private volatile ReceiveEventConnections? _runningConnections;
    internal IReadOnlyList<TcpTriggerServer> WorkflowClients =>
        (_runningConnections ?? Volatile.Read(ref _receiveEvents)?.Connections)?.Clients ?? [];

    internal async Task RunActiveWorkflowsAsync(ProjectWorkflow draft,
        Action<ProjectFlow, FlowRunEvent> report, Action<ProjectFlow, FlowJudgement> completed,
        Action<string> progress, CancellationToken stop, bool allowScripts = false, Action<ProjectFlow>? starting = null)
    {
        if (!CanChangeProductRecipe) throw new InvalidOperationException("当前正在检测，请先停止检测。");
        if (ReceiveEventsArmed) throw new InvalidOperationException("请先停止单独启动的接收事件，避免重复触发。");
        stop.ThrowIfCancellationRequested();
        var graph = draft.Clone();
        var entries = graph.Flows.Where(graph.IsActiveFlow).ToArray();
        if (entries.Length == 0) throw new InvalidOperationException("请至少将一个流程设为主动流程。");
        var profiles = Cameras.ToDictionary(camera => camera.Id, _workspaceService.Snapshot, StringComparer.Ordinal);
        foreach (var flow in entries)
        {
            if (flow.FindEntry() is null) throw new InvalidOperationException($"主动流程「{flow.Name}」还没有入口，请先添加工具。");
            var errors = CheckProjectWorkflow(graph, flow.Id, profiles);
            if (errors.Count > 0) throw new InvalidOperationException(string.Join(Environment.NewLine, errors));
            if (!allowScripts && ProjectWorkflowRunner.UsesScripts(graph, flow.Id))
                throw new InvalidOperationException($"主动流程「{flow.Name}」包含未授权的本地脚本。");
        }

        // Only rules bound to active entries participate. Passive calls always execute inline.
        var ids = entries.Select(flow => flow.Id).ToHashSet(StringComparer.Ordinal);
        var rules = graph.ReceiveEvents.Where(rule => rule.Enabled && ids.Contains(rule.TargetFlowId)).ToArray();
        if (rules.Length > 32) throw new InvalidOperationException("一次最多可启用 32 条接收事件。");
        var bindings = rules.Select(BindReceiveEvent).ToArray();
        using var batch = new ActiveFlowBatch(graph, profiles, _tcpServer, entries.Length > 1);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var token = cancellation.Token;
        var inboxes = rules.Select(rule => rule.TargetFlowId).Distinct(StringComparer.Ordinal)
            .ToDictionary(id => id, _ => Channel.CreateBounded<ReceiveTrigger>(new BoundedChannelOptions(TcpTriggerServer.IncomingCapacity)
            {
                SingleReader = true, FullMode = BoundedChannelFullMode.Wait
            }), StringComparer.Ordinal);
        var dispatcher = Application.Current.Dispatcher;
        bool finished = false;
        void Notify(string message) => dispatcher.BeginInvoke(() =>
        {
            if (!finished && !token.IsCancellationRequested) progress(message);
        });
        void Received(TcpTriggerServer connection, TcpTriggerServer.TcpIncomingMessage frame)
        {
            if (token.IsCancellationRequested || frame.WasConsumed) return;
            foreach (var binding in bindings)
            {
                if (binding.Rule.ConnectToEndpoint != (connection != _tcpServer)) continue;
                ProjectWorkflowTcpTools.Received? message;
                try { message = binding.Match(frame); }
                catch (InvalidOperationException ex) { Notify($"「{binding.Rule.Name}」匹配失败。{ex.Message}"); continue; }
                if (message is null) continue;
                if (!inboxes[binding.Rule.TargetFlowId].Writer.TryWrite(new ReceiveTrigger(binding.Rule, connection, frame, message)))
                    Notify($"接收事件「{binding.Rule.Name}」积压超过 {TcpTriggerServer.IncomingCapacity} 条，已略过新报文。");
                break;
            }
        }

        IsBusy = true;
        try
        {
            _runningConnections = batch.Connections;
            batch.Connections.StatusChanged += Notify;
            if (rules.Length > 0)
            {
                batch.Connections.Received += Received;
                batch.Connections.Start(rules);
            }
            StatusText = $"正在运行 {entries.Length} 个主动流程";
            await Task.WhenAll(entries.Select(RunEntryAsync));
            StatusText = "主动流程已全部完成";
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            StatusText = "已停止全部主动流程";
            throw;
        }
        catch (Exception ex)
        {
            StatusText = "主动流程运行失败";
            AppLog.Error(StatusText, ex);
            throw;
        }
        finally
        {
            _runningConnections = null;
            finished = true;
            cancellation.Cancel();
            IsBusy = false;
        }

        async Task RunEntryAsync(ProjectFlow flow)
        {
            try
            {
                if (!inboxes.TryGetValue(flow.Id, out var queue))
                {
                    await Execute(null);
                    return;
                }
                progress($"「{flow.Name}」等待接收事件。");
                await foreach (var trigger in queue.Reader.ReadAllAsync(token))
                {
                    token.ThrowIfCancellationRequested();
                    if (!trigger.Frame.TryConsume()) continue;
                    progress($"「{flow.Name}」收到事件「{trigger.Rule.Name}」。");
                    await Execute(trigger);
                    progress($"「{flow.Name}」等待下一条接收事件。");
                    await Task.Yield();
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                // A fault must also release unrelated entries waiting indefinitely for a frame.
                cancellation.Cancel();
                throw new InvalidOperationException($"主动流程「{flow.Name}」失败。{ex.Message}", ex);
            }

            async Task Execute(ReceiveTrigger? trigger)
            {
                token.ThrowIfCancellationRequested();
                starting?.Invoke(flow);
                var outcome = await RunProjectWorkflowCoreAsync(graph, flow.Id, item => report(flow, item),
                    token, allowScripts, trigger, batch: batch);
                completed(flow, outcome);
            }
        }
    }

    private sealed class ActiveFlowBatch(ProjectWorkflow graph, Dictionary<string, CameraProfile> profiles,
        TcpTriggerServer shared, bool multiple) : IDisposable
    {
        internal ProjectWorkflow Graph { get; } = graph;
        internal Dictionary<string, CameraProfile> Profiles { get; } = profiles;
        internal bool Multiple { get; } = multiple;
        internal SemaphoreSlim Vision { get; } = new(1, 1);
        internal PartTracking.Ledger Parts { get; } = new();
        internal ReceiveEventConnections Connections { get; } = new(shared);
        public void Dispose()
        {
            Connections.Dispose();
            Vision.Dispose();
        }
    }
}
