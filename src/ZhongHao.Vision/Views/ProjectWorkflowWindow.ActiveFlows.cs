using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Views;

public partial class ProjectWorkflowWindow
{
    private CancellationTokenSource? _endAfterRound;

    private async Task RunAllActiveFlowsAsync(OfflineRepeat? repeat = null)
    {
        if (!CanEdit) return;
        if (repeat != null && (!OfflineRepeat.Available(GraphDraft) || _dashboard?.StorageReady != true)) return;
        ClearRunLog();
        var roots = GraphDraft.Flows.Where(GraphDraft.IsActiveFlow).ToArray();
        if (roots.Length == 0)
        {
            ShowFeedback("请先在「流程类型」中设置至少一个主动流程。");
            return;
        }

        // Check all entry paths before starting a single camera or sending a message.
        int disconnected = 0;
        foreach (var root in roots)
        {
            if (!CheckFlow(root, out int skipped)) return;
            disconnected += skipped;
        }
        bool scripts = roots.Any(root => _viewModel.ProjectWorkflowUsesScripts(GraphDraft, root.Id));
        if (scripts && !ConfirmScripts(roots)) return;

        _pendingOutput = null;
        ResetRunIndicators();
        _manualRunArtifacts.Clear();
        var pending = roots.ToDictionary(f => f.Id, _ => new List<FlowRunArtifact>(), StringComparer.Ordinal);
        var results = new Dictionary<string, string>(StringComparer.Ordinal);
        _runReviews.Clear();
        _dashboard?.ResetOutputs();
        var listening = GraphDraft.ReceiveEvents.Where(rule => rule.Enabled).Select(rule => rule.TargetFlowId).ToHashSet();
        foreach (var root in roots)
        {
            AppendLog($"主动流程「{root.Name}」 · {(listening.Contains(root.Id) ? "接收事件待命" : "启动")}");
        }
        using var cancellation = new CancellationTokenSource();
        using var afterRound = repeat == null ? null : new CancellationTokenSource();
        _endAfterRound = afterRound;
        _running = cancellation;
        bool finished = false;
        UpdateButtons();
        ShowFeedback($"正在运行 {roots.Length} 个主动流程…");
        try
        {
            var runtime = DashboardGraph();
            using var worker = repeat is { UseLowMemory: true, Groups.Length: > 1 } ? new ReplayVisionScheduler() : null;
            int rounds = repeat?.Rounds ?? 1;
            string memoryMode = worker == null ? "" : " · 低内存";
            int done = 0;
            while (true)
            {
                finished = false;
                if (repeat != null)
                {
                    if (done > 0)
                    {
                        ResetRunIndicators();
                        _runReviews.Clear();
                        _dashboard?.ResetOutputs(nextRound: true);
                        results.Clear();
                    }
                    _dashboard?.RepeatProgress($"第 {done + 1}/{rounds} 轮{memoryMode}");
                    string detail = repeat.Groups is { } queue ? $" · 工件 {queue[done].Part}" : "";
                    ShowFeedback($"连续试跑 · 第 {done + 1}/{rounds} 轮{detail}{memoryMode}");
                }
                if (repeat?.Groups is { } groups)
                {
                    var root = roots.Single();
                    var group = groups[done];
                    if (_dashboard?.LiveBatch != group.Batch || !_dashboard.StorageReady)
                        throw new InvalidOperationException("批次变更或统计不可写，已停止清单试跑。");
                    Starting(root);
                    var judgement = await _viewModel.RunProjectWorkflowOnGroupAsync(runtime, root.Id,
                        item => Report(root, item), cancellation.Token, group, worker);
                    Completed(root, judgement);
                    if (!_dashboard.StorageReady)
                        throw new InvalidOperationException($"工件 {group.Part} 统计写入失败，已停止清单试跑。");
                }
                else
                    await _viewModel.RunActiveWorkflowsAsync(runtime, Report, Completed, Progress, cancellation.Token, scripts, Starting);
                done++;
                if (repeat == null) break;
                _dashboard!.Finish();
                FlushSeries();
                finished = true;
                if (!_dashboard.StorageReady) throw new InvalidOperationException("统计写入失败，已停止连续试跑。");
                if (done >= rounds || afterRound!.IsCancellationRequested) break;
                _dashboard.RepeatProgress($"已完成 {done}/{rounds} 轮");
                if (repeat.PauseMs > 0) ShowFeedback($"已完成第 {done} 轮 · {repeat.PauseMs} 毫秒后继续");
                try { await Task.Delay(repeat.PauseMs, afterRound.Token); }
                catch (OperationCanceledException) when (afterRound.IsCancellationRequested) { break; }
                if (afterRound.IsCancellationRequested) break;
                cancellation.Token.ThrowIfCancellationRequested();
            }
            string skipped = disconnected == 0 ? "" : $" · 跳过 {disconnected} 个未连接节点";
            string summary = roots.Length == 1 ? $"流程运行结束 · {results[roots[0].Id]}"
                : $"已完成 {results.Count} 个主动流程 · " + string.Join("　", results.Values.GroupBy(x => x)
                    .Select(group => $"{group.Key} {group.Count()}"));
            if (repeat != null)
            {
                string verdict = roots.Length == 1 ? "末轮 " + results[roots[0].Id] : summary;
                summary = $"连续试跑{(done < rounds ? "已停止" : "完成")} · {done}/{rounds} 轮 · {verdict}{memoryMode}";
                AppendLog(summary);
            }
            ShowFeedback(summary + skipped);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            foreach (var flow in roots.Where(f => !results.ContainsKey(f.Id)))
                _runReviews[flow.Id] = new RunReview("已停止", pending[flow.Id].ToArray());
            ShowFeedback($"已全部停止 · {roots.Length} 个主动流程");
            AppendLog(RunStatus.Text);
        }
        catch (Exception ex)
        {
            foreach (var flow in roots.Where(f => !results.ContainsKey(f.Id)))
                _runReviews[flow.Id] = new RunReview($"本次运行中止 · {ex.Message}", pending[flow.Id].ToArray());
            ShowFeedback($"流程运行失败，已停止本次运行。{ex.Message}");
            AppendFailure(RunStatus.Text, ex);
        }
        finally
        {
            _endAfterRound = null;
            if (repeat != null) _dashboard?.RepeatProgress("");
            if (!finished) _dashboard?.Finish();
            _running = null;
            UpdateButtons();
            UpdateCards();
        }

        void Starting(ProjectFlow root)
        {
            _dashboard?.Start(root.Id);
            // A second trigger can fail before producing any new output. Never show the
            // prior success or its artifacts as the result of this attempt.
            if (!results.Remove(root.Id)) return;
            _runReviews.Remove(root.Id);
            if (_currentFlow?.Id == root.Id) ViewWorkflowResultButton.IsEnabled = false;
            if (roots.Length == 1) ResetRunIndicators();
            else ClearRootIndicators(root.Id);
        }

        void Report(ProjectFlow root, FlowRunEvent item)
        {
            if (item.Artifact is { } artifact)
            {
                var list = pending[root.Id];
                list.Add(artifact);
                if (list.Count > 100) list.RemoveAt(0);
            }
            if (roots.Length > 1 && item.FlowId != root.Id)
                item = item with { Message = $"[{root.Name}] {item.Message}" };
            DisplayRunEvent(item, root.Id);
        }

        void Completed(ProjectFlow root, FlowJudgement result)
        {
            string label = JudgementTitle(result);
            _dashboard?.Complete(root.Id, label);
            results[root.Id] = label;
            var list = pending[root.Id];
            _runReviews[root.Id] = new RunReview(label, list.ToArray());
            if (_currentFlow?.Id == root.Id) ViewWorkflowResultButton.IsEnabled = true;
            list.Clear();
            AppendLog($"主动流程「{root.Name}」本次完成 · {label}");
            var remaining = roots.Where(f => listening.Contains(f.Id) || !results.ContainsKey(f.Id)).Select(f => f.Name).ToArray();
            if (remaining.Length != 0)
                ShowFeedback($"仍在运行 {remaining.Length} 个流程 · {string.Join("、", remaining)}");
        }

        void Progress(string message)
        {
            if (cancellation.IsCancellationRequested) return;
            AppendLog($"{DateTime.Now:HH:mm:ss.fff}  {message}");
            ShowFeedback(message);
        }
    }
}
