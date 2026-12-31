using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using LocVision.Imaging;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Views;

public partial class TemplateEditorWindow
{
    private static readonly JsonSerializerOptions SignatureOptions = new()
    {
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    private string TrainingSettings()
    {
        var template = _camera.Template;
        return JsonSerializer.Serialize(new
        {
            template.SourceImageId, template.Roi,
            Regions = template.Regions.Select(r => new { r.Enabled, r.IsMask, r.Roi }),
            template.Contrast, template.WeakEdgeThreshold, template.MinContourSize, template.MinContrast,
            template.NumLevels, template.Polarity, _camera.Preprocess
        }, SignatureOptions);
    }

    private bool NeedsRetraining => _image is not null && _trainedSettings is not null && _trainedSettings != TrainingSettings();

    private bool ValidSettings()
    {
        if (!NumberBinding.Check(this, message => TemplateFeedback.Text = message)) return false;
        if (_camera.Template.WeakEdgeThreshold <= _camera.Template.Contrast) return true;
        TemplateFeedback.Text = "弱边阈值不能大于强边阈值。填 0 可以关闭弱边筛选。";
        WeakEdgeBox.BringIntoView();
        WeakEdgeBox.Focus();
        WeakEdgeBox.SelectAll();
        return false;
    }

    private void FlagTrainingChanges()
    {
        if (_trainedSettings is null || _image is null) return;
        bool changed = NeedsRetraining;
        PreviewButton.IsEnabled = !changed && _camera.Template.Enabled && File.Exists(_camera.ShapeModelPath);
        if (changed) TemplateFeedback.Text = "训练区域或轮廓已调整。需重新训练才能更新模型。";
        else TemplateFeedback.Text = "当前轮廓设置与上次训练一致。";
    }

    private async void SuggestRegion_Click(object sender, RoutedEventArgs e)
    {
        if (_image is not { } image || !IsEnabled || !ValidSettings()) return;
        IsEnabled = false;
        SuggestRegionButton.Content = "正在查找…";
        try
        {
            var snapshot = _workspaceService.Snapshot(_camera);
            var roi = await Task.Run(() => _engine.SuggestTemplateRegion(image, snapshot));
            if (roi is null)
            {
                TemplateFeedback.Text = "在掩膜外未找到足够轮廓。请检查图片、通道、强边阈值和掩膜。";
                return;
            }
            var existing = _camera.Template.Regions.FirstOrDefault(region => !region.IsMask && region.Enabled &&
                region.Roi.Row1 <= roi.Row1 && region.Roi.Column1 <= roi.Column1
                && region.Roi.Row2 >= roi.Row2 && region.Roi.Column2 >= roi.Column2);
            if (existing is not null)
            {
                RegionList.SelectedItem = existing;
                TemplateFeedback.Text = "现有框已覆盖主要边缘。可调整轮廓筛选值，或框选更有辨识度的局部特征。";
                return;
            }
            _roiBand?.Disarm();
            OnRectAdded(roi.Row1, roi.Column1, roi.Row2, roi.Column2);
            TemplateFeedback.Text = "已添加建议区。请核对绿色轮廓，必要时拖动边框微调。删除所选可撤回，确认后再训练。";
        }
        catch (VisionException ex) when (ex.GetErrorCode() == 8510)
        {
            TemplateFeedback.Text = "可用轮廓点太少，未添加区域。请检查灰度对比或调整轮廓筛选。";
        }
        catch (Exception ex) { TemplateFeedback.Text = $"建议区生成失败。{ex.Message}"; }
        finally { IsEnabled = true; SuggestRegionButton.Content = "添加建议区"; }
    }
}
