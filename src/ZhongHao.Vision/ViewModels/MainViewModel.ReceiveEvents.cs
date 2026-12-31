using System.Globalization;
using System.Windows;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.ViewModels;

public sealed partial class MainViewModel
{
    private ArmedReceiveEvents? _receiveEvents;
    private string _receiveEventStatus = "接收事件未启动";

    internal bool ReceiveEventsArmed => Volatile.Read(ref _receiveEvents) is not null;
    internal string ReceiveEventStatus { get => _receiveEventStatus; private set => Set(ref _receiveEventStatus, value); }
    internal event Action<string>? ReceiveTriggeredRunStarted;
    internal event Action<string, string, Exception?>? ReceiveTriggeredRunFinished;
    internal event Action<FlowRunEvent>? ReceiveTriggeredRunEvent;

    internal bool ReceiveEventsUseScripts() =>
        Workspace.ProjectWorkflow.ReceiveEvents.Any(rule => rule.Enabled
            && ProjectWorkflowRunner.UsesScripts(Workspace.ProjectWorkflow, rule.TargetFlowId));

    internal void ArmReceiveEvents(bool allowScripts)
    {
        if (ReceiveEventsArmed) return;
        if (!CanChangeProductRecipe) throw new InvalidOperationException("请先停止当前检测，再启动接收事件。");
        var graph = Workspace.ProjectWorkflow.Clone();
        var rules = graph.ReceiveEvents.Where(rule => rule.Enabled).ToArray();
        if (rules.Length is 0 or > 32)
            throw new InvalidOperationException("请先在「接收事件」中设置并启用 1 至 32 条触发规则。");

        var bindings = new List<ReceiveEventBinding>();
        foreach (var rule in rules)
        {
            var flow = graph.Flows.FirstOrDefault(item => item.Id == rule.TargetFlowId);
            if (flow?.FindEntry() is null)
                throw new InvalidOperationException($"接收事件「{rule.Name}」需要绑定包含可执行节点的流程。");
            var issues = ValidateProjectWorkflow(graph, flow.Id);
            if (issues.Count > 0)
                throw new InvalidOperationException($"接收事件「{rule.Name}」配置有误。{issues[0]}");
            if (!allowScripts && ProjectWorkflowRunner.UsesScripts(graph, flow.Id))
                throw new InvalidOperationException($"接收事件「{rule.Name}」需要授权运行本地脚本。");
            bindings.Add(BindReceiveEvent(rule));
        }

        var armed = new ArmedReceiveEvents(graph, bindings.ToArray(), allowScripts, _tcpServer);
        armed.Connections.Received += (connection, frame) => OnReceiveEventMessage(armed, connection, frame);
        armed.Connections.StatusChanged += status => ReportReceiveStatus(armed, status);
        Volatile.Write(ref _receiveEvents, armed);
        try { armed.Connections.Start(rules); }
        catch
        {
            DisarmReceiveEvents();
            throw;
        }
        ReceiveEventStatus = $"接收事件已启动 · 等待报文（{bindings.Count} 条规则）";
        OnPropertyChanged(nameof(ReceiveEventsArmed));
    }

    private static ReceiveEventBinding BindReceiveEvent(FlowReceiveEvent rule)
    {
        try
        {
            if (rule.ConnectToEndpoint)
                rule.Endpoint = ReceiveEventConnections.ParseEndpoint(rule.Endpoint).ToString();
            return new ReceiveEventBinding(rule, ProjectWorkflowTcpTools.CreateMatcher(rule.Endpoint, rule.Match, rule.Pattern));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            throw new InvalidOperationException($"接收事件「{rule.Name}」配置有误。{ex.Message}", ex);
        }
    }

    internal void DisarmReceiveEvents()
    {
        var armed = Interlocked.Exchange(ref _receiveEvents, null);
        if (armed is null) return;
        armed.Stop.Cancel();
        armed.Connections.Dispose();
        armed.Stop.Dispose();
        ReceiveEventStatus = "接收事件已停止";
        OnPropertyChanged(nameof(ReceiveEventsArmed));
    }

    private void ReportReceiveStatus(ArmedReceiveEvents armed, string status)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return;
        dispatcher.BeginInvoke(() =>
        {
            if (ReferenceEquals(armed, _receiveEvents)) ReceiveEventStatus = status;
        });
    }

    private void OnReceiveEventMessage(ArmedReceiveEvents armed, TcpTriggerServer connection,
        TcpTriggerServer.TcpIncomingMessage frame)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (!ReferenceEquals(armed, Volatile.Read(ref _receiveEvents)) || dispatcher is null
            || dispatcher.HasShutdownStarted || frame.WasConsumed) return;

        foreach (var binding in armed.Rules)
        {
            if (binding.Rule.ConnectToEndpoint != (connection != _tcpServer)) continue;
            ProjectWorkflowTcpTools.Received? message;
            try { message = binding.Match(frame); }
            catch (InvalidOperationException ex)
            {
                ReportReceiveStatus(armed, $"「{binding.Rule.Name}」匹配失败。{ex.Message}");
                continue;
            }
            if (message is null) continue;
            lock (armed.Pending)
            {
                if (armed.Token.IsCancellationRequested) return;
                // A cyclic workflow may already have consumed some of the queued messages itself.
                while (armed.Pending.TryPeek(out var next) && next.Frame.WasConsumed) armed.Pending.Dequeue();
                if (armed.Pending.Count >= TcpTriggerServer.IncomingCapacity)
                {
                    if (!armed.OverflowReported)
                    {
                        armed.OverflowReported = true;
                        string warning = $"接收事件队列已满（{TcpTriggerServer.IncomingCapacity} 条），已略过新报文。来源 {frame.Endpoint}。";
                        AppLog.Warning(warning);
                        ReportReceiveStatus(armed, warning);
                    }
                    return;
                }
                armed.Pending.Enqueue(new ReceiveTrigger(binding.Rule, connection, frame, message));
                if (armed.Draining) return;
                armed.Draining = true;
            }
            dispatcher.BeginInvoke(new Action(async () => await DrainReceiveEventsAsync(armed)));
            return;
        }
    }

    private async Task DrainReceiveEventsAsync(ArmedReceiveEvents armed)
    {
        while (ReferenceEquals(armed, _receiveEvents))
        {
            if (!CanChangeProductRecipe)
            {
                try { await Task.Delay(50, armed.Token); }
                catch (OperationCanceledException) { return; }
                continue;
            }
            ReceiveTrigger trigger;
            lock (armed.Pending)
            {
                if (armed.Pending.Count == 0)
                {
                    armed.Draining = false;
                    return;
                }
                trigger = armed.Pending.Dequeue();
                armed.OverflowReported = false;
            }
            if (!trigger.Frame.TryConsume()) continue;
            await RunReceiveEventAsync(armed, trigger);
        }
    }

    private async Task RunReceiveEventAsync(ArmedReceiveEvents armed, ReceiveTrigger trigger)
    {
        var rule = trigger.Rule;
        try
        {
            ReceiveEventStatus = $"接收事件「{rule.Name}」已触发";
            AppLog.Info($"{ReceiveEventStatus} · {trigger.Message.Endpoint}");
            ReceiveTriggeredRunStarted?.Invoke(rule.TargetFlowId);
            var result = await RunProjectWorkflowCoreAsync(armed.Graph, rule.TargetFlowId,
                item => ReceiveTriggeredRunEvent?.Invoke(item), armed.Token, armed.AllowScripts, trigger);
            string label = ProjectWorkflowRunner.JudgementLabel(result);
            ReceiveTriggeredRunFinished?.Invoke(rule.TargetFlowId, label, null);
            if (ReferenceEquals(armed, _receiveEvents))
                ReceiveEventStatus = $"「{rule.Name}」 · {label} · 等待下一条报文";
        }
        catch (OperationCanceledException) when (armed.Token.IsCancellationRequested)
        {
            ReceiveTriggeredRunFinished?.Invoke(rule.TargetFlowId, "已停止", null);
        }
        catch (Exception ex)
        {
            ReceiveTriggeredRunFinished?.Invoke(rule.TargetFlowId, $"失败 · {ex.Message}", ex);
            if (ReferenceEquals(armed, _receiveEvents))
                ReceiveEventStatus = $"接收事件「{rule.Name}」运行失败。{ex.Message}";
        }
    }

    private sealed record ReceiveTrigger(FlowReceiveEvent Rule, TcpTriggerServer Connection,
        TcpTriggerServer.TcpIncomingMessage Frame, ProjectWorkflowTcpTools.Received Message)
    {
        internal FlowRunContext CreateContext()
        {
            var context = new FlowRunContext();
            ProjectWorkflowReception.Publish(context, Message);
            context.Variables["triggerName"] = Rule.Name;
            context.Variables["triggerText"] = Message.Payload;
            context.Variables["triggerEndpoint"] = Message.Endpoint;
            context.Variables["triggerBytes"] = Message.ByteCount.ToString(CultureInfo.InvariantCulture);
            foreach (var capture in Message.Captures)
            {
                context.Variables[$"trigger.{capture.Key}"] = capture.Value;
            }
            return context;
        }
    }

    private sealed record ReceiveEventBinding(FlowReceiveEvent Rule, Func<TcpTriggerServer.TcpIncomingMessage, ProjectWorkflowTcpTools.Received?> Match);

    private sealed class ArmedReceiveEvents
    {
        internal readonly CancellationTokenSource Stop = new();
        internal CancellationToken Token { get; }
        internal readonly Queue<ReceiveTrigger> Pending = new();
        internal bool Draining;
        internal bool OverflowReported;
        internal ReceiveEventConnections Connections { get; }
        internal ProjectWorkflow Graph { get; }
        internal ReceiveEventBinding[] Rules { get; }
        internal bool AllowScripts { get; }

        internal ArmedReceiveEvents(ProjectWorkflow graph, ReceiveEventBinding[] rules, bool allowScripts,
            TcpTriggerServer shared)
        {
            Graph = graph;
            Rules = rules;
            AllowScripts = allowScripts;
            Token = Stop.Token;
            Connections = new ReceiveEventConnections(shared);
        }
    }
}
