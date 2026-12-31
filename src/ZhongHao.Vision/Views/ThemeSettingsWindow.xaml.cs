using System.Windows;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;
using ZhongHao.Vision.ViewModels;

namespace ZhongHao.Vision.Views;

public partial class ThemeSettingsWindow : Window
{
    private readonly ThemeService _service;
    private readonly ThemeEditorViewModel _viewModel;
    private readonly ThemePalette _originalPalette;
    private bool _previewed;
    private bool _saved;

    public ThemeSettingsWindow(ThemeService service)
    {
        InitializeComponent();
        _service = service;
        _originalPalette = service.Current.Clone();
        _viewModel = new ThemeEditorViewModel(service.Current);
        DataContext = _viewModel;
        StartPicker();
    }

    private void ApplyPreview_Click(object sender, RoutedEventArgs e)
    {
        if (!CheckColors()) return;
        PreviewPalette();
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.ResetToDefault();
        Feedback.Text = "";
        PreviewPalette();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!CheckColors()) return;
        try
        {
            _service.Save(_viewModel.BuildPalette());
        }
        catch (Exception ex)
        {
            Feedback.Text = $"配色保存失败。{ex.Message}";
            return;
        }
        _saved = true;
        DialogResult = true;
    }

    private bool CheckColors()
    {
        var invalid = _viewModel.Colors.FirstOrDefault(color =>
            color.Value.Length is not (7 or 9) || !color.Value.Skip(1).All(Uri.IsHexDigit));
        Feedback.Text = invalid is null ? "" : $"请将「{invalid.Label}」改为有效的十六进制颜色，例如 #159BD8。";
        return invalid is null;
    }

    private void PreviewPalette()
    {
        _previewed = true;
        _service.Apply(_viewModel.BuildPalette());
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_previewed && !_saved) _service.Apply(_originalPalette);
        base.OnClosed(e);
    }
}
