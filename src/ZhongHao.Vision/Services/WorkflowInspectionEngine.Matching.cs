using System.Diagnostics;
using System.IO;
using LocVision.Imaging;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

public sealed partial class WorkflowInspectionEngine
{
    // The OpenCV settings below are on the model handle, not per call. Share them only
    // inside this model's lock. Unrelated cameras can search at the same time.
    private sealed class LoadedShape : IDisposable
    {
        internal VisionValues Model { get; }
        internal int Levels { get; }
        internal double HalfStep { get; }
        private int? _timeout;
        private bool? _border;
        private VisionObject? _contours;
        private byte[]? _outline;
        internal VisionObject Contours(TemplateMatch match,out MatchDrawing? projection)
        {
            if(_contours==null)
            {
                VisionOps.GetShapeModelContours(out _contours,Model,1);
                try
                {
                    using var stream=new MemoryStream();
                    _contours.Serialize(stream);
                    if(stream.Length<=4*1024*1024) _outline=stream.ToArray();
                }
                catch(Exception e) when(e is IOException or VisionException or NotSupportedException) { }
            }
            projection=match.Found && _outline!=null ? new(_outline,match.Row,match.Column,match.Angle) : null;
            return _contours.CopyObj(1,-1);
        }

        internal LoadedShape(VisionValues handle)
        {
            Model=handle;
            VisionOps.GetShapeModelParams(handle,out var levels,out var angle,out var extent,out var step,
                out var minScale,out var maxScale,out var scaleStep,out var metric,out var contrast);
            using(levels) using(angle) using(extent) using(step) using(minScale) using(maxScale)
            using(scaleStep) using(metric) using(contrast)
            {
                Levels=Math.Max(1,levels.I);
                HalfStep=step.D*90/Math.PI;
            }
        }

        internal void Configure(int timeout,bool border)
        {
            if (_timeout!=timeout)
            {
                VisionOps.SetShapeModelParam(Model,"timeout",timeout==0 ? -1 : timeout);
                _timeout=timeout;
            }
            if (_border!=border)
            {
                VisionOps.SetShapeModelParam(Model,"border_shape_models",border ? "true" : "false");
                _border=border;
            }
        }

        public void Dispose()
        {
            lock(this)
            {
                _contours?.Dispose();
                _contours=null;
                _outline=null;
                try { VisionOps.ClearShapeModel(Model); }
                finally { Model.Dispose(); }
            }
        }
    }

    private sealed record MatchAttempts(TemplateMatch Result,bool Refined,bool Relaxed,bool TimedOut);

    private static MatchAttempts MatchShape(VisionObject image,LoadedShape shape,TemplateConfig cfg,
        MatchSelection? selection,double start,double extent)
    {
        if (selection is { Valid:false }) throw new ArgumentException("目标数量或序号无效。");
        var clock=Stopwatch.StartNew();
        bool timedOut=false,refined=false,relaxed=false;
        int top=shape.Levels;
        // Large models lose distinctive edges in the topmost level. A level or two
        // below the top keeps most of the speed while preserving the outline.
        int first=top>=7 ? top-1 : top;
        int retry=top>=6 ? Math.Min(6,top-2) : Math.Max(Math.Min(3,top),top-1);
        bool multi=selection is { Multiple:true };
        int requested=multi ? selection!.Count+1 : cfg.NumMatches;
        using VisionValues subPixel=cfg.ContourTolerance==0 ? new VisionValues(cfg.SubPixel) :
            new VisionValues(new[] { cfg.SubPixel.StartsWith("least_squares",StringComparison.Ordinal) ?
                cfg.SubPixel : "least_squares", $"max_deformation {cfg.ContourTolerance}" });
        // A weaker candidate may survive the coarse pyramid only. The acceptance
        // threshold is always tested against its final, full-resolution score.
        var best=new TemplateMatch();
        bool Try(double from,double span,int level,double greed,double candidate)
        {
            int remaining=0;
            if(cfg.MatchBudgetMs>0)
            {
                remaining=cfg.MatchBudgetMs-(int)clock.ElapsedMilliseconds;
                if (remaining<=0) { timedOut=true; return false; }
            }
            shape.Configure(remaining,cfg.AllowBorder);
            try
            {
                VisionOps.FindShapeModel(image,shape.Model,from*Math.PI/180,span*Math.PI/180,
                    candidate,requested,cfg.MaxOverlap,subPixel,level,greed,
                    out var rows,out var cols,out var angles,out var scores);
                using(rows) using(cols) using(angles) using(scores)
                {
                    var accepted=new List<int>(scores.Length);
                    double peak=0;
                    int peakIndex=-1;
                    for(int i=0;i<scores.Length;i++)
                    {
                        double deg=angles[i].D*180/Math.PI;
                        double delta=Math.Abs(Math.IEEERemainder(deg-(from+span*.5),360));
                        if (span<360 && delta>span*.5+Math.Max(.001,shape.HalfStep)) continue;
                        double score=scores[i].D;
                        if (score>peak) { peak=score;peakIndex=i; }
                        if (score>=cfg.MinScore) accepted.Add(i);
                    }
                    if (accepted.Count==0 || multi && accepted.Count!=selection!.Count)
                    {
                        // Keep a rejected candidate strictly as a diagnostic. Found stays false,
                        // so production tools can never use this pose to align an inspection.
                        if(peakIndex>=0 && (accepted.Count>best.Count || accepted.Count==best.Count && peak>best.Score))
                            best=new TemplateMatch { Score=peak,Count=accepted.Count,Row=rows[peakIndex].D,
                                Column=cols[peakIndex].D,Angle=angles[peakIndex].D };
                        return false;
                    }
                    int k=accepted[0];
                    if (multi)
                    {
                        var sorted=selection!.Order switch
                        {
                            MatchSelection.Horizontal => accepted.OrderBy(i=>cols[i].D).ThenBy(i=>rows[i].D),
                            MatchSelection.Vertical => accepted.OrderBy(i=>rows[i].D).ThenBy(i=>cols[i].D),
                            _ => accepted.OrderByDescending(i=>scores[i].D).ThenBy(i=>cols[i].D)
                        };
                        k=sorted.ElementAt(selection.Index-1);
                    }
                    best=new TemplateMatch { Found=true,Count=accepted.Count,Row=rows[k].D,
                        Column=cols[k].D,Angle=angles[k].D,Score=scores[k].D };
                    return true;
                }
            }
            catch (VisionException e) when(e.GetErrorCode()==9400)
            {
                timedOut=true;
                return false;
            }
        }

        bool Range(double from,double span)
        {
            // A high final score must not also act as a high coarse-level cut-off.
            // With retry disabled, still track candidates through the image pyramid once.
            bool localFlex=cfg.ContourTolerance>0 && !cfg.RefineOnMiss;
            double initial=Math.Min(cfg.MinScore,localFlex ? .32 : cfg.RefineOnMiss ? .74 : .45);
            if (Try(from,span,localFlex ? retry : first,localFlex ? .60 : .80,initial)) return true;
            if(timedOut || multi && best.Count>selection!.Count || !cfg.RefineOnMiss) return false;
            refined=true;
            // Never start a 5-megapixel full-image scan at level 1 or 2 merely
            // because a coarse candidate was rejected. Track local candidates to 1 instead.
            var floor=Math.Min(cfg.MinScore,Math.Clamp(cfg.MinScore*.5,.19,.33));
            return Try(from,span,retry,.60,floor);
        }

        // 圆环仅靠局部圆弧可能得到错误高分。明确允许全角度时，比较所有方向。
        if(extent<360 && cfg.FallbackToFullAngle && VisionOps.NearlyCircular(shape.Model))
        {
            Range(-180,360);
            bool outside=!best.Found || Math.Abs(Math.IEEERemainder(best.Angle*180/Math.PI-(start+extent*.5),360))>extent*.5+.001;
            return new(best,refined,outside,timedOut);
        }
        if (!Range(start,extent) && !timedOut && cfg.FallbackToFullAngle && extent<360 &&
            (!multi || best.Count<=selection!.Count))
        {
            relaxed=true;
            Range(-180,360);
        }
        return new(best,refined,relaxed,timedOut);
    }
}
