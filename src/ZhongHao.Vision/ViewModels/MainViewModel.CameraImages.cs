using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.ViewModels;

public sealed class PendingImage : ObservableObject
{
    internal PendingImage(string file,int index) { FilePath=file; Index=index; }
    public string FilePath { get; }
    public string Name => Path.GetFileName(FilePath);
    public int Index { get; }
    private string _status="";
    public string Status { get=>_status; internal set { if(Set(ref _status,value)) OnPropertyChanged(nameof(Caption)); } }
    public string Caption => Status.Length==0 ? $"第 {Index+1} 张" : $"{Index+1}  ·  {Status}";
}

public sealed partial class MainViewModel
{
    private const int HistorySize=2000;
    private int _historyLimit=HistorySize;
    private bool _browsing;
    private bool _fileBatch;
    private InspectionResult? _batchSelection;
    private Task _batchReview=Task.CompletedTask;
    public bool ReviewingBatch=>_fileBatch && _batchSelection!=null;
    private (int Index,InspectionResult? Record)? _nextBrowse;
    private int? _browseTarget;
    private long _lastPaint;
    internal bool IsFileBatch => _fileBatch;
    public IReadOnlyList<PendingImage> PendingImages => GetRuntime(CurrentCamera.Id).Sequence;
    public PendingImage? DisplayedFile
    {
        get
        {
            var runtime=GetRuntime(CurrentCamera.Id);
            return runtime.PreviewOverride==null && runtime.DisplayedIndex is int i &&
                (uint)i<(uint)runtime.Sequence.Length ? runtime.Sequence[i] : null;
        }
    }
    public bool CanBrowseImages => (CanChangeProductRecipe || _browsing) && !IsRunning
        && CurrentCamera.SourceMode=="离线图片" && PendingImages.Count>0;
    public bool CanRunImageBatch => CanChangeProductRecipe && CanBrowseImages;
    public string ImageListTitle => $"待检图片 · {PendingImages.Count}";

    private void RefreshImageList()
    {
        OnPropertyChanged(nameof(PendingImages));
        OnPropertyChanged(nameof(ImageListTitle));
        OnPropertyChanged(nameof(CanBrowseImages));
        OnPropertyChanged(nameof(CanRunImageBatch));
        OnPropertyChanged(nameof(DisplayedFile));
    }

    private static void SetSequence(CameraRuntime runtime,List<string> paths)
    {
        runtime.ReadAhead.Reset();
        runtime.Files=paths;
        runtime.Sequence=paths.Select((file,i)=>new PendingImage(file,i)).ToArray();
        runtime.Index=0;
        runtime.ReachedLastFile=false;
    }

    internal Task StepImageAsync(int direction)
    {
        if(!CanBrowseImages) return Task.CompletedTask;
        int count=PendingImages.Count;
        int current=_browseTarget ?? DisplayedFile?.Index ?? (direction>0 ? -1 : 0);
        return BrowseImageAsync((current+direction+count)%count);
    }

    internal Task BrowseImageAsync(int index) =>
        !CanBrowseImages || (uint)index>=(uint)PendingImages.Count
            ? Task.CompletedTask : BrowseAsync(index,null);

    internal Task ShowRecordAsync(InspectionResult result)
    {
        if(!Results.Contains(result)) return Task.CompletedTask;
        if(!_fileBatch) return IsRunning || IsBusy && !_browsing ? Task.CompletedTask : BrowseAsync(-1,result);
        _batchSelection=result;
        OnPropertyChanged(nameof(ReviewingBatch));
        if(_batchReview.IsCompleted) _batchReview=ReviewBatchAsync();
        return _batchReview;
    }

    // 批次回看只改变屏幕。采集索引继续按原顺序推进，不插队、不重跑。
    private async Task ReviewBatchAsync()
    {
        while(_batchSelection is { } target)
        {
            try { await ReplayRecordAsync(target,duringBatch:true); }
            catch(Exception ex) { StatusText="无法回看此图片。"+ex.Message; }
            if(ReferenceEquals(_batchSelection,target)) break;
        }
    }

    internal void FollowBatch()
    {
        _batchSelection=null;
        _lastPaint=0;
        OnPropertyChanged(nameof(ReviewingBatch));
    }

    private async Task BrowseAsync(int index,InspectionResult? record)
    {
        if(record==null && CheckCameraNumbers?.Invoke()==false) return;
        _browseTarget=record==null ? index : record.CameraId==CurrentCamera.Id ? record.SequenceIndex : null;
        _nextBrowse=(index,record);
        if(_browsing) return;
        _browsing=true;
        IsBusy=true;
        try
        {
            while(_nextBrowse is { } action)
            {
                _nextBrowse=null;
                if(action.Record!=null)
                {
                    await ReplayRecordAsync(action.Record);
                    continue;
                }
                var camera=CurrentCamera;
                var runtime=GetRuntime(camera.Id);
                if(camera.SourceMode!="离线图片" || (uint)action.Index>=(uint)runtime.Files.Count) continue;
                runtime.Index=action.Index;
                runtime.ReachedLastFile=false;
                StatusText=$"检测第 {action.Index+1}/{runtime.Files.Count} 张…";
                var inspected=await RunSingleCameraAsync(_workspaceService.Snapshot(camera),false);
                StatusText=$"{inspected.SourceName} · {inspected.Status} · {inspected.CycleMs:0.0} ms";
            }
        }
        catch(Exception ex) { StatusText=$"切换图片失败。{ex.Message}"; }
        finally { _nextBrowse=null;_browseTarget=null;_browsing=false;IsBusy=false; }
    }

    private async Task ReplayRecordAsync(InspectionResult result,bool duringBatch=false)
    {
        var camera=Cameras.FirstOrDefault(c=>c.Id==result.CameraId);
        if(camera==null) { StatusText="记录中的相机已移除，可双击记录复核原图。";return; }
        var runtime=GetRuntime(camera.Id);
        var path=result.SequencePath ?? result.SourceFile?.Path;
        var i=result.SequenceIndex ?? -1;
        if((uint)i>=(uint)runtime.Files.Count || !string.Equals(runtime.Files[i],path,StringComparison.OrdinalIgnoreCase))
            i=path==null ? -1 : runtime.Files.FindIndex(p=>string.Equals(p,path,StringComparison.OrdinalIgnoreCase));
        int? selected=i<0 ? null : i;
        InspectionFrame? frame=null;
        string note;
        try { (frame,note)=await Task.Run(()=>_archive.LoadForReview(result,cameraView:true)); }
        catch(Exception ex) { note=$"读取原图失败。{ex.Message}"; }
        if(_nextBrowse!=null || duringBatch && !ReferenceEquals(result,_batchSelection))
        { frame?.Dispose();return; }
        if(duringBatch) _lastPaint=0;
        if(camera!=CurrentCamera) CurrentCamera=camera;
        if(!duringBatch && selected!=null)
        {
            runtime.Index=(i+1)%runtime.Files.Count;
            runtime.ReachedLastFile=i==runtime.Files.Count-1;
        }
        if(frame!=null)
        {
            SetDisplayedSource(camera,result.SourceName,selected);
            PublishFrame(frame);
        }
        else
        {
            PublishFrameFailure(camera,result,selected);
            CurrentDetail=note+" "+result.Summary;
            ImageInfo="原图不可用";
        }
        if(!duringBatch) StatusText=$"记录回看 · {result.SourceName} · {note} · {result.Status}";
    }

    internal async Task InspectAllImagesAsync()
    {
        if(!CanRunImageBatch || CheckCameraNumbers?.Invoke()==false) return;
        var camera=_workspaceService.Snapshot(CurrentCamera);
        var runtime=GetRuntime(camera.Id);
        int count=runtime.Files.Count;
        ResetRecordsFilter();
        ResultsView.SortDescriptions.Clear();
        if(Results.Count>0) ClearWithUndo();
        else ClearResults();
        _historyLimit=HistorySize+count;
        foreach(var file in runtime.Sequence) file.Status="";
        runtime.Index=0;
        runtime.ReachedLastFile=false;
        _runCts?.Dispose();
        _runCts=new CancellationTokenSource();
        var token=_runCts.Token;
        _fileBatch=true;
        IsRunning=true;
        IsBusy=true;
        var elapsed=Stopwatch.StartNew();
        _lastPaint=0;
        int completed=0;
        try
        {
            StatusText=$"正在运行全部图片 · 0/{count}";
            await Dispatcher.Yield(DispatcherPriority.Background);
            while(completed<count)
            {
                token.ThrowIfCancellationRequested();
                runtime.Index=completed;
                await RunSingleCameraAsync(camera,false,token:token);
                completed++;
                if(completed==count || completed%4==0 || elapsed.ElapsedMilliseconds>completed*35)
                {
                    StatusText=$"正在运行全部图片 · {completed}/{count} · OK {OkCount} · NG {NgCount} · 未检 {UndetectedCount}";
                    await Dispatcher.Yield(DispatcherPriority.Background);
                }
            }
            StatusText=$"全部图片已运行 · {count} 张 · OK {OkCount} · NG {NgCount} · 未检 {UndetectedCount} · 共 {elapsed.Elapsed.TotalSeconds:0.00} 秒";
        }
        catch (OperationCanceledException) when(token.IsCancellationRequested)
        { StatusText=$"已停止 · 保留 {completed}/{count} 张检测记录"; }
        catch(Exception ex) { StatusText=$"批次中断，已完成 {completed}/{count} 张。{ex.Message}"; }
        finally
        {
            while(!_batchReview.IsCompleted) await _batchReview;
            if(_batchSelection?.SequenceIndex is int selected)
            {
                runtime.Index=(selected+1)%count;
                runtime.ReachedLastFile=selected==count-1;
            }
            _fileBatch=false;
            FollowBatch();
            IsRunning=false;
            IsBusy=false;
            RefreshCurrentFrame();
        }
    }

    private void TrackFile(InspectionResult result,int? fileIndex,bool temporary)
    {
        if(temporary || fileIndex is not int index || !_runtimes.TryGetValue(result.CameraId,out var runtime)
            || (uint)index>=(uint)runtime.Sequence.Length) return;
        var image=runtime.Sequence[index];
        result.SequenceIndex=index;
        result.SequencePath=image.FilePath;
        image.Status=result.Status;
    }
}
