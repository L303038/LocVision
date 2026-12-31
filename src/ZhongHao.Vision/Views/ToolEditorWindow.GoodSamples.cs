using System.IO;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Views;

public partial class ToolEditorWindow
{
    private CancellationTokenSource? _learning;
    private WorkflowInspectionEngine.LearnedSamples? _pendingSamples;
    internal bool IsLearningSamples => _learning is not null;

    private void ConfigureSampleEditor()
    {
        LearningPanel.Visibility = Visibility.Visible;
        LearnedStatus.Text = string.IsNullOrWhiteSpace(_tool.GetString("GoodModelPath"))
            ? "尚未学习良品。默认检测整图，也可单独框选 ROI。"
            : "已配置良品模型。点击预览可核对样本数和当前图片。";
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || _learning is null) return;
            _learning.Cancel();
            e.Handled = true;
        };
    }

    private bool VerifyLearnedSettings()
    {
        if (_tool.Type != "GoodSampleDefect") return true;
        try
        {
            LearnedStatus.Text = _engine.CheckGoodSamples(_camera, _tool);
            return true;
        }
        catch (Exception ex)
        {
            PreviewFeedback.Text = LearnedStatus.Text = ex.Message;
            _result.Reset();
            LearnSamplesButton.BringIntoView();
            LearnSamplesButton.Focus();
            return false;
        }
    }

    private async void LearnSamples_Click(object sender, RoutedEventArgs e)
    {
        if (_learning is not null || !ValidateEditor()) return;
        var dialog = new OpenFileDialog
        {
            Title = "选择同一工位的多张良品图片（至少 3 张，建议 8 张以上）",
            Filter = "工业图像|*.bmp;*.png;*.jpg;*.jpeg;*.tif;*.tiff;*.jp2|所有文件|*.*",
            Multiselect = true, CheckFileExists = true,
            InitialDirectory = Directory.Exists(_camera.ImageFolder) ? _camera.ImageFolder : ""
        };
        string[]? paths = dialog.ShowDialog(this) == true ? dialog.FileNames : null;
        if (paths is not { Length: > 0 }) return;

        _channelPreviewTimer.Stop();
        ApplyParameters();
        using var cts = new CancellationTokenSource();
        _learning = cts;
        EditorProperties.IsEnabled = EditorPreviewArea.IsEnabled = false;
        EditorActions.Visibility = Visibility.Collapsed;
        LearningProgressPanel.Visibility = Visibility.Visible;
        StopLearningButton.IsEnabled = true;
        LearningProgress.Maximum = paths.Length;
        LearningProgress.Value = 0;
        PreviewFeedback.Text = $"正在读取 {paths.Length} 张良品图片…";
        try
        {
            var camera = new CameraWorkspaceService().Snapshot(_camera);
            var tool = camera.Tools.Single(item => item.Id == _tool.Id);
            var progress = new Progress<(int Done, int Count)>(step =>
            {
                if (_learning != cts || cts.IsCancellationRequested) return;
                LearningProgress.Maximum = step.Count;
                LearningProgress.Value = step.Done;
                PreviewFeedback.Text = $"正在学习良品 · {step.Done} / {step.Count}";
            });
            var learned = await Task.Run(() => _engine.LearnGoodSamples(camera, tool, paths, progress, cts.Token), cts.Token);
            if (cts.IsCancellationRequested)
            {
                _engine.DiscardDraftSamples(learned);
                cts.Token.ThrowIfCancellationRequested();
            }
            if (_pendingSamples is not null) _engine.DiscardDraftSamples(_pendingSamples);
            _pendingSamples = learned;
            _tool.Parameters["GoodModelPath"] = learned.RelativePath;
            _result.Reset();
            LearnedStatus.Text = $"已学习 {learned.Count} 张 · {learned.Width} × {learned.Height} px · 待保存";
            PreviewFeedback.Text = "学习完成。请用当前图片预览，确认后点「完成并保存」。";
            try { RefreshInputFrame(); }
            catch (Exception ex) { PreviewFeedback.Text = $"良品学习完成，当前图像预览失败。{ex.Message}"; }
        }
        catch (OperationCanceledException)
        {
            PreviewFeedback.Text = "已停止学习，保留之前的良品模型。";
        }
        catch (Exception ex)
        {
            PreviewFeedback.Text = $"未更换良品模型。{ex.Message}";
        }
        finally
        {
            _learning = null;
            EditorProperties.IsEnabled = EditorPreviewArea.IsEnabled = true;
            LearningProgressPanel.Visibility = Visibility.Collapsed;
            EditorActions.Visibility = Visibility.Visible;
        }
    }

    private void CancelLearning_Click(object sender, RoutedEventArgs e)
    {
        StopLearningButton.IsEnabled = false;
        PreviewFeedback.Text = "正在停止学习…";
        _learning?.Cancel();
    }
}
