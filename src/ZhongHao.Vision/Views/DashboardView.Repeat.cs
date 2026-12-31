using System.IO;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Views;

// A timed replay is a sequence of complete manual runs. Event listeners, real cameras
// and already-looping graphs keep their own trigger semantics.
internal sealed record OfflineRepeat(int Rounds, int PauseMs, WorkflowImageGroup[]? Groups = null, bool UseLowMemory = false)
{
    public static bool Available(ProjectWorkflow graph)
    {
        var roots = graph.Flows.Where(graph.IsActiveFlow).ToArray();
        if (roots.Length == 0 || graph.ReceiveEvents.Any(e => e.Enabled && roots.Any(r => r.Id == e.TargetFlowId)))
            return false;
        foreach (var root in roots)
        {
            bool hasSource = false;
            foreach (var flow in ProjectWorkflowRunner.ReachableFlows(graph, root.Id))
            {
                var nodes = ProjectWorkflowRunner.ReachableNodes(flow).ToArray();
                if (ContainsCycle(flow, nodes)) return false;
                foreach (var n in nodes)
                {
                    if (n.Kind == FlowNodeKind.ImageSource)
                    {
                        if (n.ToolSettings.GetValueOrDefault("sourcePolicy") != "仅离线图片" ||
                            n.Inputs.Any(i => i.Name.Trim().Equals("sourcePolicy", StringComparison.OrdinalIgnoreCase)))
                            return false;
                        hasSource = true;
                    }
                    if (n.Kind == FlowNodeKind.PartBegin &&
                        (!string.IsNullOrWhiteSpace(n.ToolSettings.GetValueOrDefault("part")) ||
                        n.Inputs.Any(i => i.Name.Trim().Equals("part", StringComparison.OrdinalIgnoreCase) ||
                            i.Name.Trim().Equals("batch", StringComparison.OrdinalIgnoreCase)))) return false;
                    if (n.Kind is FlowNodeKind.Camera or FlowNodeKind.SendData or FlowNodeKind.ReceiveData
                        or FlowNodeKind.PartCapture or FlowNodeKind.PartMessage or FlowNodeKind.Repeat or FlowNodeKind.While
                        or FlowNodeKind.AiInspect or FlowNodeKind.RegionInference || ProjectWorkflowScriptTools.IsScript(n.Kind))
                        return false;
                }
            }
            if (!hasSource) return false;
        }
        return true;
    }

    private static bool ContainsCycle(ProjectFlow flow, FlowNode[] nodes)
    {
        var counts = nodes.Select(n => n.Id).Distinct().ToDictionary(id => id, _ => 0);
        var edges = flow.Links.Where(l => counts.ContainsKey(l.FromNodeId) && counts.ContainsKey(l.ToNodeId)).ToLookup(l => l.FromNodeId);
        foreach (var group in edges)
            foreach (var link in group) counts[link.ToNodeId]++;
        var ready = new Queue<string>(counts.Where(p => p.Value == 0).Select(p => p.Key));
        int processed = 0;
        while (ready.TryDequeue(out var id))
        {
            processed++;
            foreach (var link in edges[id])
                if (--counts[link.ToNodeId] == 0) ready.Enqueue(link.ToNodeId);
        }
        return processed < counts.Count;
    }
}

public partial class DashboardView
{
    private bool _allowRepeat;
    internal bool StorageReady => _session != null && _error == "" && !_disposed;

    internal void RepeatProgress(string text)
    {
        RepeatState.Text = text;
        RepeatState.Visibility = Visible(text.Length != 0);
        StopLabel.Text = text.Length == 0 ? "停止" : text.StartsWith("收尾") ? "立即停止" : "本轮后停";
        StopAction.ToolTip = text.Length == 0 ? "停止运行" : text.StartsWith("收尾")
            ? "中断本轮，未完成的工件记为未检" : "完成本轮后停止，间隔等待可立即停止";
    }

    internal OfflineRepeat? ChooseRepeat(ProjectWorkflow project)
    {
        if (!_allowRepeat || !RepeatAction.IsEnabled || !StorageReady || _history) return null;
        var body = new StackPanel { Margin = new Thickness(22,14,22,12) };
        string batch = _live;
        bool canMix = _allowGroup && !_external && batch != "" && _batch == batch;
        var scroll = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var dialog = Dialog("连续试跑  /  离线图片", scroll, 620, canMix ? 410 : 350);
        dialog.MinWidth = Math.Min(555, dialog.Width);
        dialog.MinHeight = dialog.Height;
        var title = Caption($"当前批次    {_batch}", 16);
        title.TextWrapping = TextWrapping.NoWrap;
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        title.ToolTip = _batch;
        body.Children.Add(title);
        body.Children.Add(Caption("每轮执行全部主动流程，结果和存图计入本批。建议使用独立测试批次。", 13, "MutedBrush"));
        TextBox Number(string label, string value, int max, string[] choices)
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0,5,0,4) };
            var title = Caption(label);
            title.Width = 140;
            line.Children.Add(title);
            var box = new TextBox { Width = 115, Text = value, MaxLength = max, Style = (Style)FindResource("IoField") };
            System.Windows.Automation.AutomationProperties.SetName(box, label);
            line.Children.Add(box);
            foreach (string preset in choices)
            {
                var quick = ActionButton(preset, () => { box.Text = preset; box.Focus(); box.SelectAll(); });
                quick.Width = 66;
                quick.Padding = new Thickness(5,4,5,4);
                System.Windows.Automation.AutomationProperties.SetName(quick, label + " " + preset);
                line.Children.Add(quick);
            }
            body.Children.Add(line);
            return box;
        }
        var source = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0,8,0,4) };
        var mode = Caption("图源    当前配方图片", 13, "AccentBrush");
        mode.FontWeight = FontWeights.SemiBold;
        mode.TextWrapping = TextWrapping.NoWrap;
        mode.TextTrimming = TextTrimming.CharacterEllipsis;
        if (canMix) { body.Children.Add(source); body.Children.Add(mode); }
        var count = Number("试跑轮数", "5", 4, ["5", "20", "100"]);
        var pause = Number("轮间等待（毫秒）", "500", 5, ["0", "500", "1000"]);
        var hint = Caption("可设 1 至 1000 轮，轮间等待 0 至 60000 毫秒。可随时点「本轮后停」。", 13, "MutedBrush");
        hint.MinHeight = 38;
        body.Children.Add(hint);
        OfflineRepeat? choice = null;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var lowMemory = new CheckBox
        {
            Content = "低内存试跑", IsChecked = false, Visibility = Visibility.Collapsed,
            Foreground = Ink("TextBrush"), VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "本次清单复用一个视觉处理线程，减少图像缓存。部分电脑处理每件的时间会增加。"
        };
        var cancel = ActionButton("取消", dialog.Close);
        cancel.IsCancel = true;
        buttons.Children.Add(cancel);
        WorkflowImageGroup[]? groups = null;
        var start = ActionButton("开始试跑", () =>
        {
            bool okCount = int.TryParse(count.Text.Trim(), out int n) && n is >= 1 and <= 1000;
            bool okPause = int.TryParse(pause.Text.Trim(), out int ms) && ms is >= 0 and <= 60000;
            if (!okCount || !okPause)
            {
                hint.Text = !okCount ? "请输入 1 至 1000 的整数轮数。" : "轮间等待应为 0 至 60000 的整数毫秒。";
                hint.Foreground = Ink("DangerBrush");
                var box = okCount ? pause : count;
                box.Focus(); box.SelectAll();
                return;
            }
            if (!_idle || !StorageReady || _history || batch != _live || Db == null)
            {
                ShowHint("当前批次已变更或不可写，请关闭后重试。", true);
                return;
            }
            if (groups != null && n != groups.Length) return;
            choice = new(n, ms, groups, groups is { Length: > 1 } && lowMemory.IsChecked == true);
            dialog.DialogResult = true;
        }, true);
        buttons.Children.Add(start);
        var footer = new DockPanel();
        DockPanel.SetDock(buttons, Dock.Right);
        footer.Children.Add(buttons);
        footer.Children.Add(lowMemory);
        body.Children.Add(footer);
        if (canMix)
        {
            string standardHint = "每轮换一组图，请加载 CSV 清单。首列填工件号，后面每个工位一列图片路径。最多 1000 件，可用相对路径。";
            Button normal = null!;
            normal = ActionButton("重复当前图", () =>
            {
                SetRows(null);
                count.Text = "5";
                mode.Text = "图源    当前配方图片";
                mode.ToolTip = null;
                ShowHint(standardHint);
            });
            normal.Margin = new Thickness(0);
            normal.IsEnabled = false;
            source.Children.Add(normal);
            source.Children.Add(ActionButton("加载轮换清单", async () =>
            {
                string? file;
                try
                {
                    {
                        var open = new OpenFileDialog { Title = "打开轮换清单 · 一行一个工件", Filter = "CSV UTF-8|*.csv" };
                        file = open.ShowDialog(dialog) == true ? open.FileName : null;
                    }
                    if (string.IsNullOrWhiteSpace(file)) return;
                    source.IsEnabled = false;
                    lowMemory.Visibility = Visibility.Collapsed;
                    start.IsEnabled = false;
                    mode.Text = "检查中    " + Path.GetFileName(file);
                    mode.ToolTip = file;
                    ShowHint("正在检查工件号、工位和文件…");
                    var graph = project.Clone();
                    var selected = await Task.Run(() => WorkflowImageGroup.ReadManifest(graph, file, batch));
                    if (!dialog.IsVisible || Db == null) return;
                    if (Db.ExistingPart(batch, selected.Select(g => g.Part)) is { } duplicate)
                        throw new InvalidDataException($"本批已有 {duplicate}，已阻止重复计件。请新建批次或移除已跑行后再加载。");
                    SetRows(selected);
                    count.Text = selected.Length.ToString();
                    mode.Text = $"清单轮换    {Path.GetFileName(file)}    ·    {selected.Length} 件 × {_groupStations.Length} 站";
                    ShowHint($"首件 {selected[0].Part}    ·    末件 {selected[^1].Part}。按清单顺序各运行一次。");
                    hint.ToolTip = file;
                }
                catch (Exception ex)
                {
                    if (!dialog.IsVisible) return;
                    // A failed replacement may never run the prior selection or the default image.
                    SetRows(null);
                    mode.Text = "未加载清单    请重新选择或切回「重复当前图」";
                    normal.IsEnabled = true;
                    start.IsEnabled = false;
                    ShowHint(ex.Message, true);
                }
                finally { source.IsEnabled = true; }
            }));
            source.Children.Add(ActionButton("保存清单模板", () =>
            {
                var save = new SaveFileDialog { FileName = "工位轮换清单.csv", Filter = "CSV UTF-8|*.csv",
                    DefaultExt = ".csv", AddExtension = true, RestoreDirectory = true, OverwritePrompt = true };
                try
                {
                    if (save.ShowDialog(dialog) != true) return;
                    WorkflowImageGroup.WriteTemplate(save.FileName, _groupStations);
                    ShowHint(groups == null ? "已保存模板。填写图片路径后点「加载轮换清单」。" : $"已保存模板。当前仍将运行已载入的 {groups.Length} 件。");
                }
                catch (Exception ex) { ShowHint(ex.Message, true); }
            }));
            ShowHint(standardHint);
            void SetRows(WorkflowImageGroup[]? items)
            {
                groups = items;
                lowMemory.Visibility = Visible(items is { Length: > 1 });
                if (items is not { Length: > 1 }) lowMemory.IsChecked = false;
                normal.IsEnabled = groups != null;
                ((StackPanel)count.Parent).IsEnabled = groups == null;
                start.IsEnabled = true;
            }
        }

        void ShowHint(string message, bool error = false)
        {
            hint.Text = message;
            hint.ToolTip = message;
            hint.Foreground = Ink(error ? "DangerBrush" : "MutedBrush");
        }
        dialog.ContentRendered += (_, _) => { count.Focus(); count.SelectAll(); };
        return dialog.ShowDialog() == true ? choice : null;
    }
}
