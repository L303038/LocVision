using System.IO;
using System.Windows;
using System.Windows.Controls;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Views;

public partial class DashboardView
{
    private bool _allowGroup, _trialReview;
    private string[] _groupStations = [];
    internal bool InIndependentTrial { get; private set; }
    private readonly Dictionary<string, Shot> _trialShots = new();
    private Dictionary<string, Shot> DisplayShots => _trialReview ? _trialShots : _shots;
    private string TrialNotice => $"独立试跑 · 未计入生产批次 {(_live.Length == 0 ? "（待接收）" : _live)}。点「返回实时」可继续生产。";

    // Keep both the last production images and the trial's unsaved OK images.
    // The temporary batch has the same read-only controls as an archived batch.
    private void BeginTrial(WorkflowImageGroup group)
    {
        InIndependentTrial = _trialReview = _history = true;
        _batch = group.Batch;
        _archived.Clear();
        _archivePiece = null;
        _trialShots.Clear();
        _files.Clear();
        _processing.Clear();
        RenderButtons();
        Status($"独立试跑  ·  工件 {group.Part}  ·  不计入生产批次");
        Dirty();
    }

    private void ForgetTrial()
    {
        InIndependentTrial = _trialReview = false;
        _trialShots.Clear();
    }

    internal WorkflowImageGroup? ChooseGroup(WorkflowImageGroup group)
    {
        if (!_allowGroup || !GroupAction.IsEnabled || _history || !StorageReady || Db == null || _external) return null;
        var batch = _live;
        bool duplicate = Db.Get(batch, group.Part) != null;
        bool canRecord = !duplicate && PartTracking.Identifier(batch);
        var body = new DockPanel { Margin = new Thickness(22,16,22,18) };
        var dialog = Dialog("选组运行  /  确认工件", body, 625, 409);
        dialog.MinWidth = Math.Min(565, dialog.Width);
        dialog.MinHeight = Math.Min(380, dialog.Height);
        var top = new StackPanel();
        DockPanel.SetDock(top, Dock.Top);
        body.Children.Add(top);
        void Line(string content, string ink, int size)
        {
            var text = Caption(content, size, ink);
            text.ToolTip = content;
            text.TextWrapping = TextWrapping.NoWrap;
            text.TextTrimming = TextTrimming.CharacterEllipsis;
            top.Children.Add(text);
        }
        Line("当前批次    " + batch, "TextBrush", 15);
        Line($"工件号        {group.Part}    ·    {group.Paths.Count} 张图", "AccentBrush", 16);
        var bottom = new StackPanel();
        DockPanel.SetDock(bottom, Dock.Bottom);
        body.Children.Add(bottom);
        var tip = Caption(duplicate ? "本批已有该工件号，已禁止重复计件和覆盖。可选「独立试跑」单独复核。" :
            canRecord ? "「计入本批」会写入当前批次。「独立试跑」单独统计并留档。两种方式均只替换本次图片。" :
                "当前批次未就绪，可独立试跑。", 13, canRecord ? "MutedBrush" : "WarningBrush");
        bottom.Children.Add(tip);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0,10,0,0) };
        bottom.Children.Add(buttons);
        WorkflowImageGroup? result = null;
        var cancel = ActionButton("取消", dialog.Close);
        cancel.IsCancel = true;
        buttons.Children.Add(cancel);
        buttons.Children.Add(ActionButton("独立试跑", () => { result = group; dialog.DialogResult = true; }));
        var write = ActionButton("计入本批", () =>
        {
            if (!canRecord || _live != batch || _history || !_idle) return;
            result = group with { TargetBatch = batch };
            dialog.DialogResult = true;
        }, true);
        write.IsEnabled = canRecord;
        buttons.Children.Add(write);
        var list = new StackPanel();
        foreach (var (camera, path) in group.Paths.OrderBy(p => Array.FindIndex(_cameras, c => c.Id == p.Key)))
        {
            string name = _options.Stations.FirstOrDefault(s => s.CameraId == camera)?.Name ??
                _cameras.FirstOrDefault(c => c.Id == camera)?.Name ?? camera;
            var line = Caption($"{name}     ·     {Path.GetFileName(path)}", 13);
            line.Margin = new Thickness(4,3,4,3);
            line.ToolTip = path;
            list.Children.Add(line);
        }
        body.Children.Add(new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Margin = new Thickness(0,8,0,6) });
        if (dialog.ShowDialog() != true || result == null || !GroupAction.IsEnabled || !_idle || !StorageReady ||
            _live != batch || _history || Db == null) return null;
        if (Db.Get(result.Batch, group.Part) != null)
            throw new InvalidOperationException("该批次已登记此工件，不允许重复计件。");
        return result;
    }
}
