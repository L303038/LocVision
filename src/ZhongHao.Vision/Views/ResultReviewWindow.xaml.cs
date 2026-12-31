using System.Windows;
using LocVision.Imaging;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Views;

public partial class ResultReviewWindow : Window
{
    private readonly InspectionResult[] _records;
    private readonly ResultArchiveService _archive = new();
    private int _index;
    private bool _loading;
    private bool _closed;
    private ImageSurface? _imageWindow;
    private InspectionFrame? _frame;

    public ResultReviewWindow(InspectionResult[] records, InspectionResult selected)
    {
        InitializeComponent();
        ImageDisplayHelper.Attach(ImageView, DrawFrame);
        int selectedIndex = Array.IndexOf(records, selected);
        _records = selectedIndex >= 0 ? records : new[] { selected };
        _index = Math.Max(0, selectedIndex);
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e) => await ShowRecordAsync(_index);
    private async void Previous_Click(object sender, RoutedEventArgs e) => await ShowRecordAsync(_index - 1);
    private async void Next_Click(object sender, RoutedEventArgs e) => await ShowRecordAsync(_index + 1);

    private async Task ShowRecordAsync(int index)
    {
        if (_loading || index < 0 || index >= _records.Length) return;
        _loading = true;
        _index = index;
        PreviousButton.IsEnabled = NextButton.IsEnabled = false;
        BoxesToggle.IsEnabled = false;
        var record = _records[index];
        DataContext = record;
        RecordPosition.Text = $"{index + 1} / {_records.Length}";
        ImageFeedback.Text = "正在读取原图…";
        _frame?.Dispose();
        _frame = null;
        try
        {
            _imageWindow?.ClearWindow();
            var (frame, source) = await Task.Run(() => _archive.LoadForReview(record));
            if (_closed) { frame?.Dispose(); return; }
            _frame = frame;
            BoxesToggle.IsEnabled = frame?.Overlays.Count > 0;
            ImageFeedback.Text = source;
            DrawFrame();
        }
        catch (Exception ex)
        {
            if (_closed) return;
            ImageFeedback.Text = $"原图读取失败。{ex.Message}";
            AppLog.Error("读取检测记录图像失败", ex);
        }
        finally
        {
            _loading = false;
            if (!_closed)
            {
                PreviousButton.IsEnabled = index > 0;
                NextButton.IsEnabled = index + 1 < _records.Length;
            }
        }
    }

    private void ImageView_ImageReady(object sender, EventArgs e)
    {
        _imageWindow = ImageView.Surface;
        DrawFrame();
    }

    private void Boxes_Changed(object sender, RoutedEventArgs e) => DrawFrame();

    private void DrawFrame()
    {
        if (_frame is not null)
            ImageDisplayHelper.Display(_imageWindow, _frame, cleanOriginal: BoxesToggle.IsChecked != true);
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _frame?.Dispose();
        _frame = null;
        base.OnClosed(e);
    }
}
