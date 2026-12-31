using LocVision.Imaging;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services.Cameras;

namespace ZhongHao.Vision.ViewModels;

public sealed partial class MainViewModel
{
    public IReadOnlyList<string> TriggerModes => CameraTrigger.Modes;
    public IReadOnlyList<string> TriggerLines => CameraTrigger.Lines;
    public IReadOnlyList<string> TriggerEdges => CameraTrigger.Edges;

    private CancellationTokenSource? _manualCapture;

    private string CaptureMessage(CameraProfile p) =>
        p.TriggerMode==CameraTrigger.External
            ? $"{p.Name} · 等待硬触发 {p.TriggerLine} {p.TriggerEdge} · 停止可取消等待"
            : $"{p.Name} · 正在软触发采集…";

    // 只标记这台相机的等待状态。断开并重连后，不能把屏幕保留的旧帧当成新采集结果。
    public string LiveCaptureHint
    {
        get
        {
            if(CurrentCamera is not { } c || !_runtimes.TryGetValue(c.Id,out var r)) return "";
            if(r.WaitingForPulse>0)
                return $"{c.Name}  ·  等待硬触发 {c.TriggerLine} {c.TriggerEdge}  ·  Esc 停止"+(r.LastFrame==null ? "" : "  ·  画面为上一帧");
            if(r.AwaitingFirstFrame && r.CameraService.IsConnected)
                return $"{c.Name}  ·  {c.TriggerMode}已连接，尚未采图"+(r.LastFrame==null ? "" : "  ·  画面为上次图像");
            return "";
        }
    }

    private static string LiveLabel(string description,string number) =>
        string.IsNullOrWhiteSpace(number) ? description : $"帧 {number} · {description}";

    private async Task<LiveFrame> ReadLiveFrameAsync(CameraProfile camera,double? exposure,CancellationToken token)
    {
        var runtime=GetRuntime(camera.Id);
        bool wait=camera.TriggerMode==CameraTrigger.External;
        if(wait)
        {
            runtime.WaitingForPulse++;
            if(camera.Id==CurrentCamera.Id) OnPropertyChanged(nameof(LiveCaptureHint));
        }
        try
        {
            var received=await LiveFrame.Receive(runtime.CameraService,camera,exposure,token);
            if(received.HasImage) runtime.AwaitingFirstFrame=false;
            return received;
        }
        finally
        {
            if(wait) runtime.WaitingForPulse--;
            if(camera.Id==CurrentCamera.Id) OnPropertyChanged(nameof(LiveCaptureHint));
        }
    }

    // An acquired frame is pinned to the flow that requested it. A different camera
    // can finish its own vision nodes while this flow waits for a hardware pulse.
    private sealed class LiveFrame : IDisposable
    {
        private VisionObject? _image;
        private Exception? _failed;
        internal bool HasImage=>_image!=null;
        internal string Number { get; private set; }="";
        internal double? Exposure { get; private set; }

        internal static async Task<LiveFrame> Receive(CameraSdkService service,CameraProfile profile,
            double? exposure,CancellationToken token)
        {
            var result=new LiveFrame { Exposure=exposure };
            try
            {
                await Task.Run(()=>
                {
                    result._image=service.GrabImage(exposure,token,CameraTrigger.Read(profile),out var number);
                    result.Number=number;
                },token);
                token.ThrowIfCancellationRequested();
            }
            catch(OperationCanceledException) when(token.IsCancellationRequested)
            {
                result.Dispose();
                throw;
            }
            catch(Exception ex) { result._failed=ex; }
            return result;
        }

        internal VisionObject Take()
        {
            if(_failed!=null) throw new InvalidOperationException(_failed.Message,_failed);
            var image=_image ?? throw new InvalidOperationException("本次采集的图像已经读取。");
            _image=null;
            return image;
        }
        public void Dispose() => _image?.Dispose();
    }
}
