using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.ViewModels;

namespace ZhongHao.Vision.Views;

public partial class CameraConfigurationWindow
{
    private static readonly SemaphoreSlim ThumbnailWorkers=new(2,2);
    private bool _scrollPending;
    private async void PreviousFile_Click(object sender,RoutedEventArgs e) => await _viewModel.StepImageAsync(-1);
    private async void NextFile_Click(object sender,RoutedEventArgs e) => await _viewModel.StepImageAsync(1);
    private async void RunImageList_Click(object sender,RoutedEventArgs e)
    {
        if(!_viewModel.CanRunImageBatch || !CheckCameraNumbers()) return;
        AllResultsTab.IsSelected=true;
        ResultsGrid.UnselectAll();
        foreach(var column in ResultsGrid.Columns) column.SortDirection=null;
        await _viewModel.InspectAllImagesAsync();
        ScrollPending();
    }

    private void FollowBatch_Click(object sender,RoutedEventArgs e)
    {
        ResultsGrid.UnselectAll();
        _viewModel.FollowBatch();
    }

    private async void PendingImage_Pressed(object sender,MouseButtonEventArgs e)
    {
        if(FindParent<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext is not PendingImage row) return;
        e.Handled=true;
        PendingImageList.Focus();
        if(e.ClickCount==1) await _viewModel.BrowseImageAsync(row.Index);
    }

    private async void PendingImage_KeyDown(object sender,KeyEventArgs e)
    {
        var row=_viewModel.DisplayedFile;
        var count=_viewModel.PendingImages.Count;
        if(count==0) return;
        if(e.Key is Key.Up or Key.Down)
        {
            e.Handled=true;
            await _viewModel.StepImageAsync(e.Key==Key.Up ? -1 : 1);
            return;
        }
        int i=e.Key switch
        {
            Key.Home => 0, Key.End => count-1, Key.Enter or Key.Space => row?.Index ?? 0,
            _ => -1
        };
        if(i<0) return;
        e.Handled=true;
        await _viewModel.BrowseImageAsync(i);
    }

    private void PendingSelection_Changed(object sender,SelectionChangedEventArgs e)
    {
        if(_scrollPending || _viewModel.IsRunning && !_viewModel.ReviewingBatch) return;
        _scrollPending=true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded,new Action(() =>
        {
            _scrollPending=false;
            ScrollPending();
        }));
    }
    private void ScrollPending()
    {
        if(IsLoaded && PendingImageList.SelectedItem is PendingImage file)
            PendingImageList.ScrollIntoView(file);
    }

    private async void Record_Click(object sender,MouseButtonEventArgs e)
    {
        if(FindParent<DataGridRow>(e.OriginalSource as DependencyObject)?.Item is InspectionResult result)
            await _viewModel.ShowRecordAsync(result);
    }
    private async void Record_KeyDown(object sender,KeyEventArgs e)
    {
        if (e.Key!=Key.Enter || ResultsGrid.SelectedItem is not InspectionResult result) return;
        e.Handled=true;
        await _viewModel.ShowRecordAsync(result);
    }

    private void Thumb_Changed(object sender,DependencyPropertyChangedEventArgs e)
    {
        if(sender is Image { IsLoaded:true } image) LoadThumbnail(image);
    }
    private void Thumb_Loaded(object sender,RoutedEventArgs e) => LoadThumbnail((Image)sender);
    private void Thumb_Unloaded(object sender,RoutedEventArgs e) => CancelThumbnail((Image)sender);

    private static void CancelThumbnail(Image image)
    {
        if(image.Tag is CancellationTokenSource pending) pending.Cancel();
        image.Tag=null;
        image.Source=null;
    }
    private static async void LoadThumbnail(Image image)
    {
        CancelThumbnail(image);
        if (image.DataContext is not PendingImage row) return;
        using var cts=new CancellationTokenSource();
        image.Tag=cts;
        var token=cts.Token;
        try
        {
            await ThumbnailWorkers.WaitAsync(token);
            try
            {
                var thumbnail=await Task.Run(() =>
                {
                    token.ThrowIfCancellationRequested();
                    using var stream=new FileStream(row.FilePath,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
                    var src=new BitmapImage();
                    src.BeginInit();
                    src.CacheOption=BitmapCacheOption.OnLoad;
                    src.CreateOptions=BitmapCreateOptions.IgnoreColorProfile;
                    src.DecodePixelWidth=82;
                    src.StreamSource=stream;
                    src.EndInit();
                    src.Freeze();
                    return src;
                },token);
                if(!token.IsCancellationRequested && image.DataContext==row) image.Source=thumbnail;
            }
            finally { ThumbnailWorkers.Release(); }
        }
        catch(Exception) { /* Unsupported preview formats remain selectable by file name. */ }
        finally { if(ReferenceEquals(image.Tag,cts)) image.Tag=null; }
    }
}
