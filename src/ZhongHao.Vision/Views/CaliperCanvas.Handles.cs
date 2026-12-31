using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using ZhongHao.Vision.Services;
using P=ZhongHao.Vision.Services.MeasurementGeometry.Point;
using Segment=ZhongHao.Vision.Services.MeasurementGeometry.Segment;

namespace ZhongHao.Vision.Views;

public sealed partial class CaliperCanvas
{
    private readonly record struct Grip(Drag Action,Point At,Point Base);
    private (double Inner,double Outer,int Rays)? _lastBand;
    private Drag _hover;
    private double _beforeWidth;
    private P ImageAt(Point p)=>new((p.X-Bounds.Left)/Scale-.5,(p.Y-Bounds.Top)/Scale-.5);
    private static double Phase(P v)=>Math.Atan2(v.Y,v.X);
    private static readonly Brush TurnBrush=new SolidColorBrush(Color.FromRgb(73,239,188));
    private static readonly Brush WidthBrush=new SolidColorBrush(Color.FromRgb(212,142,255));
    private static readonly Brush ArcBrush=new SolidColorBrush(Color.FromRgb(255,125,156));

    // 以屏幕像素留出抓手间距。抓手与控制位置之间画引线，调整量始终按原图像素计算。
    private IEnumerable<Grip> Handles(CaliperPlan p)
    {
        var s=p.Stroke;
        var a=Screen(s.A);
        var b=Screen(s.B);
        var center=Screen(p.Pivot);
        yield return new(Drag.Move,center,center);
        if(p.Kind!=CaliperKind.Circle) yield return new(Drag.Start,a,a);
        yield return new(Drag.End,b,b);
        if(GeometryOnly && Kind==CaliperKind.Circle)
        {
            if(EditBand && ReferenceBand is { Rays:>0 } band)
            {
                var edge=Screen(s.A+s.Unit*(s.Length*band.Outer));
                yield return new(Drag.Band,Screen(s.A+s.Unit*(s.Length+Math.Max(20/Scale,s.Length*(band.Outer-1)))),edge);
                var ray=CaliperPlan.UnitAt(Math.Round(band.Rays*.25)*Math.Tau/band.Rays);
                var guide=s.A+ray*(s.Length*band.Outer);
                var widthEdge=guide+ray.Left*(ReferenceWidth*.5);
                yield return new(Drag.Width,Screen(widthEdge+ray.Left*(18/Scale)),Screen(widthEdge));
            }
            yield break;
        }
        if(s.Length<1e-6 || p.Samples is <1 or >128) yield break;
        var normal=Kind==CaliperKind.Circle ? s.Unit : Kind==CaliperKind.Point ? p.ScanUnit.Left : p.ScanUnit;
        // 旋转始终围绕几何中心。空间不够时换到另一侧，避免贴图边的卡尺没有地方抓。
        bool Visible(Point pt)=>pt.X>=12 && pt.Y>=12 && pt.X<ActualWidth-12 && pt.Y<ActualHeight-12;
        var arm=Kind==CaliperKind.Circle ? s.Unit : s.Unit.Left*(-1);
        double extra=GeometryOnly ? 0 : Kind==CaliperKind.Point ? p.HalfWidth*p.Count : p.HalfRange;
        double lever=(Kind==CaliperKind.Circle ? s.Length : 0)+extra+38/Scale;
        var at=Screen(p.Pivot+arm*lever);
        if(!Visible(at) && Kind==CaliperKind.Circle)
        {
            lever=Math.Max(20/Scale,s.Length-extra-33/Scale);
            at=Screen(p.Pivot+arm*lever);
        }
        else if(!Visible(at))
        {
            arm=arm*(-1);
            lever+=20/Scale;
            at=Screen(p.Pivot+arm*lever);
        }
        yield return new(Drag.Rotate,at,Kind==CaliperKind.Circle ? b : center);
        if(GeometryOnly) yield break;
        if(Kind!=CaliperKind.Point)
        {
            var start=Kind==CaliperKind.Circle ? s.B : p.Pivot;
            var border=Screen(start+normal*p.HalfRange);
            yield return new(Drag.Range,Screen(start+normal*Math.Max(17/Scale,p.HalfRange)),border);
        }
        if(Kind==CaliperKind.Circle)
        {
            var ray=CaliperPlan.UnitAt(p.Angle+p.Sweep*Math.PI/180);
            double radius=s.Length+p.HalfRange+18/Scale;
            if(p.Sweep>340 && s.Length*Scale<600) radius=Math.Max(s.Length*.5,s.Length-p.HalfRange-20/Scale);
            var onArc=Screen(s.A+ray*s.Length);
            yield return new(Drag.Sweep,Screen(s.A+ray*radius),onArc);
        }
        // 取一个有代表性的实际采样框。紫色方块沿框的短边调整每把卡尺的宽度。
        var selected=p.Boxes().ElementAt(WidthIndex(p));
        var axis=selected.Direction*(p.Reverse ? -1 : 1);
        var side=axis.Left;
        var sideBase=Kind==CaliperKind.Point
            ? selected.Center+axis*(p.Search*.52) : selected.Center+axis*p.Search;
        var attachment=Screen(sideBase+side*p.HalfWidth);
        var knob=Screen(sideBase+side*(p.HalfWidth+18/Scale));
        yield return new(Drag.Width,knob,attachment);
    }

    private static int WidthIndex(CaliperPlan p)=>p.Kind switch
    {
        CaliperKind.Point=>p.Count-1,
        CaliperKind.Circle=>Math.Max(1,p.Count/4),
        _=>Math.Max(0,(p.Count-1)/4)
    };

    internal Point HandlePoint(Drag action)=>Handles(Plan!).First(g=>g.Action==action).At;

    private void DrawHandles(DrawingContext dc,CaliperPlan plan)
    {
        if(plan.Stroke.Length<.01 || plan.Samples is <1 or >128) return;
        var shadow=new Pen(Night,2);
        foreach(var g in Handles(plan))
        {
            var pos=g.At;
            var ink=g.Action switch
            {
                Drag.Rotate=>TurnBrush, Drag.Width=>WidthBrush, Drag.Range or Drag.Band=>Brushes.Orange,
                Drag.End=>Ink, Drag.Sweep=>ArcBrush,_=>Knob
            };
            bool active=g.Action==_drag || _drag==Drag.None && g.Action==_hover;
            double r=active ? 7 : 5.5;
            if((pos-g.Base).Length>2)
            {
                dc.DrawLine(new Pen(Night,3),g.Base,pos);
                dc.DrawLine(new Pen(ink,1.4),g.Base,pos);
            }
            if(g.Action==Drag.Move)
            {
                if(Kind!=CaliperKind.Circle && plan.Stroke.Length*Scale<38) continue;
                dc.DrawEllipse(Night,new Pen(Brushes.White,1.5),pos,r+1.6,r+1.6);
                var pen=new Pen(Brushes.White,1.5);
                dc.DrawLine(pen,new(pos.X-4,pos.Y),new(pos.X+4,pos.Y));
                dc.DrawLine(pen,new(pos.X,pos.Y-4),new(pos.X,pos.Y+4));
            }
            else if(g.Action is Drag.Range or Drag.Width or Drag.Band or Drag.Sweep)
            {
                dc.DrawRectangle(ink,shadow,new Rect(pos.X-r,pos.Y-r,r*2,r*2));
            }
            else if(g.Action==Drag.Rotate)
            {
                dc.DrawEllipse(ink,shadow,pos,r+3.8,r+3.8);
                var p=new Pen(Night,1.6);
                dc.DrawEllipse(null,p,pos,4.3,4.3);
                dc.DrawLine(p,new(pos.X-2,pos.Y-6.5),new(pos.X+1.5,pos.Y-4.3));
                dc.DrawLine(p,new(pos.X-2,pos.Y-1.5),new(pos.X+1.5,pos.Y-4.3));
            }
            else dc.DrawEllipse(ink,shadow,pos,r,r);
        }
    }
    private Drag Hit(Point pos)
    {
        if(!ShowSamples || _picking || Plan is not { } p || p.Stroke.Length<1) return Drag.Draw;
        var closest=Handles(p).OrderBy(g=>(g.At-pos).LengthSquared).First();
        if((closest.At-pos).Length<=10.5) return closest.Action;
        var pt=ImageAt(pos);
        var s=p.Stroke;
        if(Kind==CaliperKind.Circle)
        {
            double dist=(pt-s.A).Length;
            if(Math.Abs(dist-s.Length)*Scale<6) return Drag.Radius;
            if(dist<s.Length+(!GeometryOnly ? p.HalfRange : 0)) return Drag.Move;
        }
        else if((s.Project(pt,true)-pt).Length*Scale<9) return Drag.Move;
        if(!GeometryOnly)
        {
            // 整条蓝色卡尺带都可拖动，包括两个采样框的空隙。
            var v=pt-p.Pivot;
            var unit=p.ScanUnit;
            if(Kind==CaliperKind.Line)
            {
                double det=s.Unit.Cross(unit);
                if(Math.Abs(det)>1e-6 && Math.Abs(v.Cross(unit)/det)<=s.Length/2+4/Scale &&
                    Math.Abs(s.Unit.Cross(v)/det)<=p.HalfRange+4/Scale) return Drag.Move;
            }
            if(Kind==CaliperKind.Point && Math.Abs(v.Dot(unit))<=p.Search+4/Scale &&
                Math.Abs(v.Dot(unit.Left))<=p.HalfWidth*p.Count+4/Scale) return Drag.Move;
            foreach(var box in p.Boxes())
            {
                v=pt-box.Center;
                if(Math.Abs(v.Dot(box.Direction))<=box.HalfLength+3/Scale &&
                    Math.Abs(v.Dot(box.Direction.Left))<=box.HalfWidth+3/Scale) return Drag.Move;
            }
        }
        return Drag.Draw;
    }
    private void Hover(Point at)
    {
        var mode=Hit(at);
        if(mode==_hover) return;
        _hover=mode;
        Cursor=mode switch { Drag.Move=>Cursors.SizeAll,Drag.Draw=>Cursors.Cross,_=>Cursors.Hand };
        ToolTip=mode switch
        {
            Drag.Move=>"移动整组卡尺，方向键微调 1 px，Shift 加速",
            Drag.Start=>"拖动起点，另一端固定",
            Drag.End when Kind==CaliperKind.Circle=>"拖动蓝点调整半径与起始角",
            Drag.End=>"拖动终点，另一端固定", Drag.Radius=>"拖动圆周调整半径",
            Drag.Width=>"紫色方块 · 调整单把卡尺的采样宽度",
            Drag.Range=>"橙色方块 · 调整卡尺的搜索长度",
            Drag.Band=>"调整径向搜索范围",
            Drag.Sweep=>"粉色方块 · 调整圆弧终点",
            Drag.Rotate=>"绕中心旋转，按 Shift 每次旋转 15°",
            _=>null
        };
        InvalidateVisual();
    }

    private Segment Shift(Segment s,P change)
    {
        // 保持直线在图内。三点圆的圆心可能在画面外，只约束标出的圆周点。
        var a=Kind==CaliperKind.Circle && !GeometryOnly ? s.B : s.A;
        double dx=Math.Clamp(change.X,Math.Min(0,-Math.Min(a.X,s.B.X)),Math.Max(0,W-1-Math.Max(a.X,s.B.X)));
        double dy=Math.Clamp(change.Y,Math.Min(0,-Math.Min(a.Y,s.B.Y)),Math.Max(0,H-1-Math.Max(a.Y,s.B.Y)));
        var delta=new P(dx,dy);
        return new(s.A+delta,s.B+delta);
    }

    internal static Segment Resize(CaliperKind kind,Segment s,double length,double angle)
    {
        var v=CaliperPlan.UnitAt(angle)*length;
        if(kind==CaliperKind.Circle) return new(s.A,s.A+v);
        var center=(s.A+s.B)*.5;
        return new(center-v*.5,center+v*.5);
    }

    internal void DragTo(Point pos,bool finish)
    {
        try
        {
            var pt=Reference(pos);
            if(GeometryOnly && Kind==CaliperKind.Point) Changed?.Invoke(new(new(pt,pt)),finish);
            else if(_drag==Drag.Draw)
            {
                if((pt-_anchor).Length>=1) Changed?.Invoke(new(new(_anchor,pt)),finish);
                else if(finish && _before!=null) Changed?.Invoke(new(_before.Stroke),true);
            }
            else if(_before is { } old)
            {
                var s=old.Stroke;
                P raw=ImageAt(pos),delta=raw-_anchor;
                Adjustment result;
                switch(_drag)
                {
                    case Drag.Start: result=new(new(pt,s.B),Turn:true); break;
                    case Drag.End: result=new(new(s.A,pt),Turn:true); break;
                    case Drag.Move: result=new(Shift(s,delta));break;
                    case Drag.Radius:
                        result=new(new(s.A,s.A+s.Unit*Math.Max(1,s.Length+(raw-s.A).Length-(_anchor-s.A).Length)));break;
                    case Drag.Rotate:
                        double angle=old.Angle+Phase(raw-old.Pivot)-Phase(_anchor-old.Pivot);
                        if((Keyboard.Modifiers&ModifierKeys.Shift)!=0) angle=Math.Round(angle*12/Math.PI)*Math.PI/12;
                        result=new(Resize(Kind,s,s.Length,angle),Turn:true); break;
                    case Drag.Width when GeometryOnly && _lastBand is { Rays:>0 } radial:
                        var ray=CaliperPlan.UnitAt(Math.Round(radial.Rays*.25)*Math.Tau/radial.Rays);
                        result=new(s,HalfWidth:Math.Clamp(_beforeWidth*.5+delta.Dot(ray.Left),.5,15.5));
                        break;
                    case Drag.Width:
                        var box=old.Boxes().ElementAt(WidthIndex(old));
                        double offset=delta.Dot(box.Direction.Left)*(old.Reverse ? -1 : 1);
                        if(Kind==CaliperKind.Point) offset/=2*old.Count-1;
                        result=new(s,HalfWidth:Math.Clamp(old.HalfWidth+offset,.5,128));break;
                    case Drag.Range:
                        var normal=Kind==CaliperKind.Circle ? s.Unit : old.ScanUnit;
                        double limit=Kind==CaliperKind.Circle ? Math.Max(4,Math.Min(1024,s.Length-.1)) : 1024;
                        result=new(s,Range:Math.Clamp(old.HalfRange+delta.Dot(normal),4,limit));break;
                    case Drag.Sweep:
                        double value=old.Sweep+(Phase(raw-s.A)-Phase(_anchor-s.A))*180/Math.PI;
                        value=((value%360)+360)%360;
                        if(value<.5 || value>359.5) value=360;
                        result=new(s,Sweep:Math.Max(15,value));break;
                    case Drag.Band when _lastBand is { } band:
                        result=new(s,Band:Math.Clamp(band.Outer-1+delta.Dot(s.Unit)/s.Length,.01,.95));break;
                    default:return;
                }
                if(result.Stroke.Length>=1) Changed?.Invoke(result,finish);
                else if(finish && Plan is { } last) Changed?.Invoke(new(last.Stroke),true);
            }
        }
        finally
        {
            if(finish) { _drag=Drag.None; _hover=Drag.None; InvalidateVisual(); }
        }
    }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if(_drag==Drag.None && !_picking && Plan is { } p && e.Key is Key.Up or Key.Down or Key.Left or Key.Right)
        {
            double step=(Keyboard.Modifiers&ModifierKeys.Shift)!=0 ? 10 : 1;
            var delta=new P(e.Key==Key.Left ? -step : e.Key==Key.Right ? step : 0,e.Key==Key.Up ? -step : e.Key==Key.Down ? step : 0);
            Changed?.Invoke(new(Shift(p.Stroke,delta)),true);
            e.Handled=true;
        }
        base.OnKeyDown(e);
    }
}
