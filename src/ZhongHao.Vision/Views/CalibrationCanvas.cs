using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ZhongHao.Vision.Services;
using P = ZhongHao.Vision.Services.MeasurementGeometry.Point;
using Line = ZhongHao.Vision.Services.MeasurementGeometry.Segment;

namespace ZhongHao.Vision.Views;

public sealed class CalibrationCanvas : FrameworkElement
{
    private BitmapSource? _image;
    private Vector _pan;
    private double _zoom=1;
    private Point? _panning;
    private P? _start;
    private P _end;
    private Line? _a,_b;
    private bool _second;
    private int WidthPx => _image?.PixelWidth ?? 1;
    private int HeightPx => _image?.PixelHeight ?? 1;
    private double Scale => Math.Max(1e-6, Math.Min((ActualWidth-20)/WidthPx,(ActualHeight-20)/HeightPx)*_zoom);
    private Rect Bounds => new((ActualWidth-WidthPx*Scale)/2+_pan.X,(ActualHeight-HeightPx*Scale)/2+_pan.Y,
        WidthPx*Scale,HeightPx*Scale);
    internal Point Screen(P p)=>new(Bounds.Left+(p.X+.5)*Scale,Bounds.Top+(p.Y+.5)*Scale);
    internal P Reference(Point p)=>new(Math.Clamp((p.X-Bounds.Left)/Scale-.5,0,WidthPx-1),Math.Clamp((p.Y-Bounds.Top)/Scale-.5,0,HeightPx-1));
    internal event Action<Line>? LineDrawn;
    internal bool CanDraw { get; set; }=true;
    internal double SearchRange { get; set; }=12;
    internal Line? Guide { get; set; }
    internal Line? GuideB { get; set; }
    internal CaliperPlan? PlanA { get; set; }
    internal CaliperPlan? PlanB { get; set; }
    internal P[]? HitsA { get; set; }
    internal P[]? HitsB { get; set; }
    internal bool LabelEdges { get; set; }
    internal int ImageWidth => _image?.PixelWidth ?? 0;
    internal int ImageHeight => _image?.PixelHeight ?? 0;

    public CalibrationCanvas()
    {
        ClipToBounds=true;
        Cursor=Cursors.Cross;
        RenderOptions.SetBitmapScalingMode(this,BitmapScalingMode.NearestNeighbor);
        SizeChanged+=(_,_)=>InvalidateVisual();
    }

    internal void Load(BitmapSource bitmap)
    {
        _image=bitmap;
        _a=_b=null;
        Fit();
    }
    internal void Fit() { _pan=default; _zoom=1; InvalidateVisual(); }
    internal void SetLines(Line? a,Line? b,bool second) { _a=a; _b=b; _second=second; InvalidateVisual(); }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(16,24,36)),null,new Rect(RenderSize));
        if (_image==null) return;
        dc.DrawImage(_image,Bounds);
        if (Guide is { } hint && _start==null && PlanA==null)
        {
            var fromHint=Screen(hint.A); var toHint=Screen(hint.B);
            dc.DrawLine(new Pen(new SolidColorBrush(Color.FromArgb(55,17,181,255)),2*SearchRange*Scale),fromHint,toHint);
            dc.DrawLine(new Pen(Brushes.White,1) { DashStyle=DashStyles.Dash },fromHint,toHint);
        }
        void Paint(Line line,Brush brush,double width=2.2)
        {
            var start=Screen(line.A); var end=Screen(line.B);
            dc.DrawLine(new Pen(new SolidColorBrush(Color.FromArgb(170,0,0,0)),width+2),start,end);
            dc.DrawLine(new Pen(brush,width),start,end);
        }
        void Feature(Line line,Brush brush,string label)
        {
            Paint(line,brush);
            var start=Screen(line.A);
            foreach (var p in new[]{start,Screen(line.B)}) dc.DrawEllipse(brush,new Pen(Brushes.Black,1),p,4,4);
            if (!LabelEdges && Guide!=null) return;
            var text=new FormattedText(label,CultureInfo.CurrentCulture,FlowDirection.LeftToRight,
                new Typeface("Segoe UI Semibold"),13,Brushes.Black,VisualTreeHelper.GetDpi(this).PixelsPerDip);
            var x=Math.Clamp(start.X-27,2,Math.Max(2,ActualWidth-24));
            var y=Math.Clamp(start.Y-11,2,Math.Max(2,ActualHeight-24));
            dc.DrawRoundedRectangle(brush,null,new Rect(x,y,21,22),4,4);
            dc.DrawText(text,new Point(x+(21-text.Width)/2,y+(22-text.Height)/2));
        }
        void Samples(Line? axis,Brush brush,P[]? hits,CaliperPlan? plan=null)
        {
            if(axis is not { } source || source.Length<1) return;
            var boxes=plan?.Boxes() ?? TwoLineCalibration.Centers(source).Select(at=>
                new CaliperPlan.Box(at,source.Unit.Left,SearchRange,TwoLineCalibration.SampleHalfWidth(source)));
            var pen=new Pen(brush,1);
            foreach(var box in boxes)
            {
                var p=box.Center;
                var normal=box.Direction*box.HalfLength;
                var half=box.Direction.Left*box.HalfWidth;
                var a=Screen(p-normal-half); var b=Screen(p-normal+half);
                var c=Screen(p+normal+half); var d=Screen(p+normal-half);
                dc.DrawLine(pen,a,b);dc.DrawLine(pen,b,c);dc.DrawLine(pen,c,d);dc.DrawLine(pen,d,a);
            }
            if(hits!=null)
                foreach(var hit in hits) dc.DrawEllipse(Brushes.Yellow,new Pen(Brushes.Black,.8),Screen(hit),2.3,2.3);
        }
        if (_a is { } a && _b is { } b)
        {
            var u=a.Unit;
            double p=(b.A-a.A).Dot(u), q=(b.B-a.A).Dot(u);
            double lo=Math.Max(0,Math.Min(p,q)),hi=Math.Min(a.Length,Math.Max(p,q));
            if (hi>lo && Math.Abs(q-p)>1e-9)
                for (int i=0;i<5;i++)
                {
                    double offset=lo+(hi-lo)*i/4;
                    Paint(new(a.A+u*offset,b.A+(b.B-b.A)*((offset-p)/(q-p))),Brushes.SpringGreen,1.5);
                }
        }
        if (_a is { } first) Feature(first,Brushes.DeepSkyBlue,"A");
        if (_b is { } second) Feature(second,Brushes.HotPink,"B");
        if(_start==null)
        {
            Samples(Guide,Brushes.DeepSkyBlue,HitsA,PlanA);
            Samples(GuideB,Brushes.HotPink,HitsB,PlanB);
        }
        if (_start is { } from)
        {
            var color=_second ? Brushes.HotPink : Brushes.DeepSkyBlue;
            var band=color.Clone();
            band.Opacity=.22;
            dc.DrawLine(new Pen(band,2*SearchRange*Scale),Screen(from),Screen(_end));
            Paint(new(from,_end),color);
            Samples(new(from,_end),color,null);
        }
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (_image==null || _start!=null) return;
        var mouse=e.GetPosition(this);
        var anchor=Reference(mouse);
        _zoom=Math.Clamp(_zoom*Math.Pow(1.2,e.Delta/120d),.5,60);
        _pan+=mouse-Screen(anchor);
        InvalidateVisual();
        e.Handled=true;
    }
    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        if (_image==null) return;
        var p=e.GetPosition(this);
        if (e.ChangedButton==MouseButton.Middle)
        {
            _start=null; _panning=p; Cursor=Cursors.Hand; CaptureMouse();
        }
        else if (e.ChangedButton==MouseButton.Left && Begin(p)) CaptureMouse();
    }
    internal bool Begin(Point position)
    {
        if (!CanDraw || _image==null || !Bounds.Contains(position)) return false;
        _start=_end=Reference(position);
        InvalidateVisual();
        return true;
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        var p=e.GetPosition(this);
        if (_panning is { } origin) { _pan+=p-origin; _panning=p; InvalidateVisual(); }
        else if (_start!=null) { _end=Reference(p); InvalidateVisual(); }
    }
    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        if (e.ChangedButton==MouseButton.Middle && _panning!=null) ReleaseMouseCapture();
        else if (e.ChangedButton==MouseButton.Left && _start!=null) Finish(e.GetPosition(this));
    }
    internal void Finish(Point position)
    {
        var first=_start;
        _start=null;
        if (IsMouseCaptured) ReleaseMouseCapture();
        if (first.HasValue) LineDrawn?.Invoke(new(first.Value,Reference(position)));
        InvalidateVisual();
    }
    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        _start=null; _panning=null; Cursor=Cursors.Cross;
        InvalidateVisual();
        base.OnLostMouseCapture(e);
    }
}
