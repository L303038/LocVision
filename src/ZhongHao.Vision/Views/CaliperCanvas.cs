using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ZhongHao.Vision.Services;
using P=ZhongHao.Vision.Services.MeasurementGeometry.Point;
using Segment=ZhongHao.Vision.Services.MeasurementGeometry.Segment;

namespace ZhongHao.Vision.Views;

public sealed partial class CaliperCanvas : FrameworkElement
{
    internal enum Drag { None, Draw, Start, End, Move, Width, Range, Rotate, Sweep, Radius, Band, Pan }
    private Drag _drag;
    private BitmapSource? _image;
    private Point _mouse;
    private P _anchor;
    private Vector _pan;
    private double _zoom=1;
    private CaliperPlan? _before;
    private readonly List<P> _three=[];
    private bool _picking;
    private static readonly Brush Ink=Brushes.DeepSkyBlue, Knob=Brushes.White, Shape=Brushes.LimeGreen;
    private static readonly Brush Night=new SolidColorBrush(Color.FromRgb(15,25,39));
    internal CaliperPlan? Plan { get; set; }
    internal CaliperKind Kind { get; set; }
    internal EdgeCalipers.Reading? FitResult { get; set; }
    internal bool ShowSamples { get; set; }=true;
    internal bool ShowEdges { get; set; }=true;
    internal bool Picking=>_picking;
    internal bool GeometryOnly { get; set; }
    internal Segment? OtherLine { get; set; }
    internal (double Inner,double Outer,int Rays)? ReferenceBand { get; set; }
    internal bool EditBand { get; set; }
    internal bool Inward { get; set; }
    internal double ReferenceWidth { get; set; }=1;
    internal MeasurementGeometry.Circle? FittedReference { get; set; }
    internal readonly record struct Adjustment(Segment Stroke,double? Range=null,double? HalfWidth=null,double? Sweep=null,double? Band=null,bool Turn=false);
    internal event Action<Adjustment,bool>? Changed;
    internal event Action<string>? Hint;
    private int W=>_image?.PixelWidth ?? 1;
    private int H=>_image?.PixelHeight ?? 1;
    private double Scale=>Math.Max(.00001,Math.Min((ActualWidth-24)/W,(ActualHeight-24)/H)*_zoom);
    private Rect Bounds=>new((ActualWidth-W*Scale)/2+_pan.X,(ActualHeight-H*Scale)/2+_pan.Y,W*Scale,H*Scale);
    internal Point Screen(P p)=>new(Bounds.Left+(p.X+.5)*Scale,Bounds.Top+(p.Y+.5)*Scale);
    internal P Reference(Point p)=>new(Math.Clamp((p.X-Bounds.Left)/Scale-.5,0,W-1),Math.Clamp((p.Y-Bounds.Top)/Scale-.5,0,H-1));

    public CaliperCanvas()
    {
        ClipToBounds=true;
        Focusable=true;
        Cursor=Cursors.Cross;
        SizeChanged+=(_,_)=>InvalidateVisual();
        RenderOptions.SetBitmapScalingMode(this,BitmapScalingMode.NearestNeighbor);
    }
    internal void Load(BitmapSource image)
    {
        _image=image;
        _picking=false; _three.Clear();
        Fit();
    }
    internal void Fit() { _zoom=1; _pan=default; InvalidateVisual(); }
    internal void PickCircle(bool start)
    {
        _picking=start;
        _three.Clear();
        Hint?.Invoke(start ? "依次点击圆周上的三个点，尽量拉开间距。" : "");
        InvalidateVisual();
    }
    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        dc.DrawRectangle(Night,null,new Rect(RenderSize));
        if(_image==null) return;
        dc.DrawImage(_image,Bounds);
        if(OtherLine is { } other)
        {
            Point p=Screen(other.A),q=Screen(other.B);
            dc.DrawLine(new Pen(Brushes.Black,4),p,q);
            dc.DrawLine(new Pen(Brushes.Gold,2){ DashStyle=DashStyles.Dash },p,q);
        }
        if(GeometryOnly && Plan is { } sketch && !_picking)
        {
            var origin=Screen(sketch.Stroke.A);
            var edge=Screen(sketch.Stroke.B);
            double r=sketch.Stroke.Length*Scale;
            if(Kind==CaliperKind.Circle)
            {
                if(ReferenceBand is { } band)
                {
                    double inner=band.Inner*r,outer=band.Outer*r;
                    dc.DrawEllipse(null,new Pen(new SolidColorBrush(Color.FromArgb(54,12,190,247)),Math.Max(.1,outer-inner)),
                        origin,(inner+outer)/2,(inner+outer)/2);
                    var border=new Pen(Ink,1.3);
                    dc.DrawEllipse(null,border,origin,inner,inner);
                    dc.DrawEllipse(null,border,origin,outer,outer);
                    var ray=new Pen(Ink,.8);
                    var arrow=new Pen(Brushes.Orange,1.6);
                    for(int i=0;i<band.Rays;i++)
                    {
                        var unit=CaliperPlan.UnitAt(i*Math.Tau/band.Rays);
                        var v=new Vector(unit.X,unit.Y);
                        var side=new Vector(-v.Y,v.X);
                        if(ReferenceWidth>1 && i%Math.Max(1,band.Rays/20)==0)
                        {
                            Vector offset=side*(Scale*ReferenceWidth*.5);
                            dc.DrawLine(ray,origin+v*inner+offset,origin+v*outer+offset);
                            dc.DrawLine(ray,origin+v*inner-offset,origin+v*outer-offset);
                            dc.DrawLine(ray,origin+v*outer-offset,origin+v*outer+offset);
                        }
                        else dc.DrawLine(ray,origin+v*inner,origin+v*outer);
                        if(EditBand && i%Math.Max(1,band.Rays/12)==0)
                        {
                            double length=Math.Clamp((outer-inner)*.5,3,9);
                            var tip=origin+v*(Inward ? inner : outer);
                            var basePt=tip+v*(Inward ? length : -length);
                            dc.DrawLine(arrow,tip,basePt+side*(length*.5));
                            dc.DrawLine(arrow,tip,basePt-side*(length*.5));
                        }
                    }
                }
                dc.DrawEllipse(null,EditBand ? new Pen(Ink,1.4){DashStyle=DashStyles.Dash} : new Pen(Shape,2.5),origin,r,r);
                if(FittedReference is { } fitted)
                    dc.DrawEllipse(null,new Pen(Shape,2.4),Screen(fitted.Center),fitted.R*Scale,fitted.R*Scale);
            }
            if(Kind==CaliperKind.Point) Mark(origin,Brushes.Yellow,12);
            else
            {
                dc.DrawLine(new Pen(Kind==CaliperKind.Line ? Shape : Ink,2),origin,edge);
                if(sketch.Stroke.Length>=1) DrawHandles(dc,sketch);
            }
        }
        else if(Plan is { } p && p.Stroke.Length>0 && !_picking)
        {
            var a=Screen(p.Stroke.A); var b=Screen(p.Stroke.B);
            var guide=new Pen(Ink,1.3){ DashStyle=DashStyles.Dash };
            if(ShowSamples)
            {
                if(Kind==CaliperKind.Circle)
                {
                    double r=p.Stroke.Length*Scale;
                    dc.DrawEllipse(null,guide,a,r,r);
                }
                dc.DrawLine(guide,a,b);
                var border=new Pen(Ink,1.2);
                var fill=new SolidColorBrush(Color.FromArgb(32,27,171,248));
                var arrow=new Pen(Brushes.Orange,1.65);
                foreach(var box in p.Boxes())
                {
                    if(box.HalfLength<=0 || box.HalfWidth<=0) continue;
                    var axial=box.Direction*box.HalfLength;
                    var side=box.Direction.Left*box.HalfWidth;
                    var start=box.Center-axial; var end=box.Center+axial;
                    var outline=new StreamGeometry();
                    using(var ctx=outline.Open())
                    {
                        ctx.BeginFigure(Screen(start-side),true,true);
                        ctx.LineTo(Screen(start+side),true,false);
                        ctx.LineTo(Screen(end+side),true,false);
                        ctx.LineTo(Screen(end-side),true,false);
                    }
                    dc.DrawGeometry(fill,border,outline);
                    double length=Math.Min(8/Scale,box.HalfLength*.65);
                    var tip=Kind==CaliperKind.Point ? end-box.Direction*Math.Min(11/Scale,box.HalfLength*.65) : end;
                    var shoulder=tip-box.Direction*length;
                    dc.DrawLine(arrow,Screen(tip),Screen(shoulder+box.Direction.Left*(.6*length)));
                    dc.DrawLine(arrow,Screen(tip),Screen(shoulder-box.Direction.Left*(.6*length)));
                    if(Kind==CaliperKind.Point || p.Samples<12)
                        dc.DrawLine(arrow,Screen(start),Screen(end));
                }
            }
            if(FitResult is { } fit)
            {
                var edge=new Pen(Shape,2.6);
                if(fit.Line is { } line) dc.DrawLine(edge,Screen(line.A),Screen(line.B));
                if(fit.Ring is { } circle)
                {
                    double radius=circle.R*Scale;
                    dc.DrawEllipse(null,edge,Screen(circle.Center),radius,radius);
                    Mark(Screen(circle.Center),Shape,9);
                }
                if(Kind==CaliperKind.Point && fit.Found) dc.DrawEllipse(null,new Pen(Shape,2.5),Screen(fit.Center),7,7);
                if(ShowEdges || Kind==CaliperKind.Point)
                    foreach(var hit in fit.Hits) Mark(Screen(hit.At),fit.Found ? Brushes.Yellow : Brushes.OrangeRed,
                        Kind==CaliperKind.Point ? 10 : 3.5);
            }
            if(ShowSamples) DrawHandles(dc,p);
        }
        foreach(var pt in _three) Mark(Screen(pt),Brushes.Yellow,8);
        void Mark(Point at,Brush color,double len)
        {
            foreach(var pen in new[]{new Pen(Night,3.1),new Pen(color,1.65)})
            {
                dc.DrawLine(pen,new Point(at.X-len,at.Y),new Point(at.X+len,at.Y));
                dc.DrawLine(pen,new Point(at.X,at.Y-len),new Point(at.X,at.Y+len));
            }
        }
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if(_image==null || _drag!=Drag.None) return;
        var at=e.GetPosition(this);
        var p=Reference(at);
        _zoom=Math.Clamp(_zoom*Math.Pow(1.2,e.Delta/120d),.5,80);
        _pan+=at-Screen(p);
        InvalidateVisual(); e.Handled=true;
    }
    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        if(_image==null || _drag!=Drag.None) return;
        Focus();
        _mouse=e.GetPosition(this);
        if(e.ChangedButton==MouseButton.Middle)
        {
            _drag=Drag.Pan;
            Cursor=Cursors.Hand; CaptureMouse(); e.Handled=true;
        }
        else if(e.ChangedButton==MouseButton.Left)
        {
            if(Begin(_mouse)) CaptureMouse();
            e.Handled=true;
        }
    }
    internal bool Begin(Point pos)
    {
        if(_image==null) return false;
        var action=Hit(pos);
        if(!Bounds.Contains(pos) && (action==Drag.Draw || _picking)) return false;
        _anchor=ImageAt(pos);
        if(action==Drag.Draw || _picking) _anchor=Reference(pos);
        if(_picking)
        {
            _three.Add(_anchor);
            if(_three.Count==3)
            {
                try
                {
                    var ring=MeasurementGeometry.Through(_three[0],_three[1],_three[2]);
                    if(ring.R>Math.Max(W,H)*2) throw new MeasurementUnavailable("三点接近共线，请沿圆周重新点三下。");
                    var stroke=new Segment(ring.Center,_three[0]);
                    PickCircle(false);
                    Changed?.Invoke(new(stroke),true);
                }
                catch(MeasurementUnavailable ex) { _three.Clear(); Hint?.Invoke(ex.Message); }
            }
            else Hint?.Invoke($"已选 {_three.Count} 个点。再点 {3-_three.Count} 个圆周点。");
            InvalidateVisual();
            return false;
        }
        _before=Plan;
        _drag=action;
        _lastBand=ReferenceBand;
        _beforeWidth=ReferenceWidth;
        return true;
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        var at=e.GetPosition(this);
        if(_drag==Drag.Pan)
        {
            _pan+=at-_mouse; _mouse=at; InvalidateVisual();
        }
        else if(_drag==Drag.None)
            Hover(at);
        else if(IsMouseCaptured && e.LeftButton==MouseButtonState.Pressed) DragTo(at,false);
    }
    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        if(!IsMouseCaptured) return;
        if(_drag==Drag.Pan && e.ChangedButton!=MouseButton.Middle || _drag!=Drag.Pan && e.ChangedButton!=MouseButton.Left) return;
        if(_drag!=Drag.Pan) DragTo(e.GetPosition(this),true);
        ReleaseMouseCapture(); e.Handled=true;
    }
    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        bool interrupted=_drag is not (Drag.None or Drag.Pan);
        _drag=Drag.None;
        _hover=Drag.None;
        if(interrupted && Plan is { } last) Changed?.Invoke(new(last.Stroke),true);
        Cursor=Cursors.Cross;
        base.OnLostMouseCapture(e);
    }
}
