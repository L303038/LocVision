using LocVision.Imaging;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.ViewModels;

public sealed partial class MainViewModel
{
    // 仅相机调试的离线队列预读一张。正式流程和实时相机总是从自己的图像源采集。
    // 预读既不推进索引，也不写记录。路径、文件长度或写入时间变化均会丢弃预读。
    private sealed class ImageReadAhead
    {
        private sealed record Cached(InspectionSourceFile Source,VisionObject Image);
        private sealed record Pending(string File,Task<Cached?> Work);
        private Pending? _next;
        private static readonly SemaphoreSlim Decoders=new(2);
        internal void Reset()
        {
            if(Interlocked.Exchange(ref _next,null) is not { } old) return;
            _=old.Work.ContinueWith(job=>job.Result?.Image.Dispose(),CancellationToken.None,
                TaskContinuationOptions.OnlyOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
        }
        private static Cached? Decode(string path)
        {
            if(!Decoders.Wait(0)) return null;
            try
            {
                var stamp=InspectionSourceFile.Capture(path);
                if(stamp==null || stamp.Length>64L*1024*1024) return null;
                VisionOps.ReadImage(out var image,path);
                if(stamp.StillAvailable()) return new(stamp,image);
                image.Dispose();
            }
            catch(Exception) { /* 到这一张再走正常读取和报错路径。 */ }
            finally { Decoders.Release(); }
            return null;
        }
        internal VisionObject? Take(InspectionSourceFile? source,CameraRuntime runtime,bool loop)
        {
            var pending=Interlocked.Exchange(ref _next,null);
            Cached? decoded=null;
            if(pending!=null && pending.File==source?.Path)
            {
                // 从工作线程调用，预读中不占用 UI；同一张图不重复解码。
                decoded=pending.Work.GetAwaiter().GetResult();
                if(decoded!=null && !decoded.Source.StillAvailable()) { decoded.Image.Dispose();decoded=null; }
            }
            else if(pending!=null) _=pending.Work.ContinueWith(job=>job.Result?.Image.Dispose(),CancellationToken.None,
                TaskContinuationOptions.OnlyOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
            if(runtime.Files.Count>1 && (!runtime.ReachedLastFile || loop))
            {
                string next=runtime.Files[runtime.Index];
                if(runtime.SourceFile?.Path!=next) _next=new Pending(next,Task.Run(()=>Decode(next)));
            }
            if(decoded!=null)
            {
                if(decoded.Source==source) return decoded.Image;
                decoded.Image.Dispose();
            }
            return source!=null && source==runtime.SourceFile ? runtime.CurrentImage?.CopyObj(1,1) : null;
        }
    }
}
