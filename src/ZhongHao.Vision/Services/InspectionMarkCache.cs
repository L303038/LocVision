using System.IO;
using LocVision.Imaging;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

// Copy only marks, never full camera frames. A missing cache entry still has its
// measured values and the original file snapshot, without executing a camera or tool.
internal sealed class InspectionMarkCache
{
    private sealed record Mark(byte[] Bytes,string Color,string Mode,int Width,bool OriginalOnly,string ToolId,bool IsRegion=false);
    private readonly Dictionary<string,Mark[]> _marks = new(StringComparer.Ordinal);
    private readonly Queue<(string Id,int Bytes)> _order = new();
    private int _size;
    private const int Capacity=64*1024*1024;

    internal void Remember(InspectionFrame frame)
    {
        if (frame.Result is not { } result || frame.Overlays.Count==0 && frame.ToolRegions is not {Count:>0}) return;
        try
        {
            result.MatchedOutline=frame.Overlays.FirstOrDefault(o=>o.Projection!=null)?.Projection;
            result.HadOtherMarks=frame.Overlays.Any(o=>o.Projection==null) || frame.ToolRegions is {Count:>0};
            if(!result.HadOtherMarks) return;
            var copy=new List<Mark>(frame.Overlays.Count);
            int length=0;
            foreach(var item in frame.Overlays)
            {
                if(item.Projection!=null) continue;
                using var stream=new MemoryStream();
                item.Object.Serialize(stream);
                if (stream.Length+length>2*1024*1024) return;
                length+=(int)stream.Length;
                copy.Add(new(stream.ToArray(),item.Color,item.DrawMode,item.LineWidth,item.OriginalOnly,item.ToolId));
            }
            // 追加压缩区域，仍使用每条 2 MB、总计 64 MB 的原有回看上限。
            if(frame.ToolRegions!=null)
            foreach(var (id,area) in frame.ToolRegions)
            {
                using var stream=new MemoryStream();
                area.Serialize(stream);
                if (stream.Length+length>2*1024*1024) continue;
                length+=(int)stream.Length;
                copy.Add(new(stream.ToArray(),"","",0,false,id,true));
            }
            lock(_marks)
            {
                if(_marks.ContainsKey(result.Id)) return;
                while(_order.Count>=4000 || length+_size>Capacity)
                {
                    var old=_order.Dequeue();
                    _marks.Remove(old.Id);
                    _size-=old.Bytes;
                }
                _marks[result.Id]=copy.ToArray();
                _order.Enqueue((result.Id,length));
                _size+=length;
            }
        }
        catch(Exception ex) when(ex is VisionException or IOException or NotSupportedException)
        {
            // Supplemental preview data cannot change a judgement.
        }
    }

    internal bool TryRead(InspectionResult result,List<DisplayOverlay> target,Dictionary<string,VisionObject> regions)
    {
        Mark[]? snapshot;
        lock(_marks) snapshot=_marks.GetValueOrDefault(result.Id);
        try
        {
            if(result.MatchedOutline is { } mark) target.Add(mark.Restore());
            if(snapshot==null) return !result.HadOtherMarks && target.Count>0;
            foreach(var item in snapshot)
            {
                using var stream=new MemoryStream(item.Bytes,false);
                if(item.IsRegion) { regions[item.ToolId]=VisionObject.Deserialize(stream); continue; }
                target.Add(new() { Object=VisionObject.Deserialize(stream),Color=item.Color,
                    DrawMode=item.Mode,LineWidth=item.Width,OriginalOnly=item.OriginalOnly,ToolId=item.ToolId });
            }
            return true;
        }
        catch(Exception ex) when(ex is VisionException or IOException or NotSupportedException)
        {
            foreach(var mark in target) mark.Dispose();
            target.Clear();
            foreach(var area in regions.Values) area.Dispose();
            regions.Clear();
            return false;
        }
    }
}
