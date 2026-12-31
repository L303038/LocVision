using System.Diagnostics;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services.Cameras;

internal readonly record struct CameraTrigger(bool Hardware=false,int Line=0,bool Falling=false)
{
    internal const string Software="软触发",External="硬触发";
    internal static readonly string[] Modes=[Software,External];
    internal static readonly string[] Lines=["Line0","Line1","Line2","Line3"];
    internal static readonly string[] Edges=["上升沿","下降沿"];
    internal string Input => Hardware ? Lines[Line] : "Software";
    internal string Activation => Falling ? "FallingEdge" : "RisingEdge";
    internal string Description => Hardware ? $"硬触发 · {Input} · {Edges[Falling ? 1 : 0]}" : Software;

    internal static CameraTrigger Read(CameraProfile profile)
    {
        if(profile.TriggerMode==Software) return default;
        int line=Array.IndexOf(Lines,profile.TriggerLine);
        if(profile.TriggerMode!=External || line<0 || !Edges.Contains(profile.TriggerEdge))
            throw new InvalidOperationException("触发设置无效，请选择触发方式、输入线和沿。");
        return new(true,line,profile.TriggerEdge==Edges[1]);
    }

    // Only SDK "no data" may be retried. A software command is sent once, outside
    // this loop. Do not flush a queued hardware frame or reissue a trigger on timeout.
    internal void WaitForFrame(CancellationToken token,uint softwareTimeout,Func<uint,bool> read,Action checkConnection)
    {
        var clock=Stopwatch.StartNew();
        long nextHealth=1000;
        while(true)
        {
            token.ThrowIfCancellationRequested();
            long left=softwareTimeout-clock.ElapsedMilliseconds;
            if(!Hardware && left<=0) throw new TimeoutException($"软触发后 {softwareTimeout} ms 内未收到图像。");
            if(read(Hardware ? 100u : (uint)Math.Min(100,left))) return;
            if(clock.ElapsedMilliseconds>=nextHealth)
            {
                checkConnection();
                nextHealth=clock.ElapsedMilliseconds+1000;
            }
        }
    }
}
