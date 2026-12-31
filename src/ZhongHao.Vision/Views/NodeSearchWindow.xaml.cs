using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using LocVision.Imaging;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Views;

public partial class NodeSearchWindow : Window
{
    private readonly VisionObject _image;
    private readonly int _width,_height;
    private ImageSurface? _window;
    internal RoiSettings Box { get; }
    internal RoiRubberBand? Band { get; private set; }

    // Image lifetime is owned by the caller for the modal session.
    internal NodeSearchWindow(VisionObject image,string source,string name,RoiSettings? initial,bool axisAligned=false)
    {
        _image=image;
        VisionOps.GetImageSize(image,out var w,out var h);
        using(w) using(h) { _width=w.I; _height=h.I; }
        Box=initial?.Clone() ?? new RoiSettings { Enabled=false };
        InitializeComponent();
        ImageText.Text=$"{_width} × {_height} px   ·   {source}";
        ImageText.ToolTip=ImageText.Text;
        NameText.Text=name+" · 本节点搜索框";
        if(axisAligned)
        {
            Box.Angle=0;
            ((FrameworkElement)Angle.Parent).Visibility=Visibility.Collapsed;
        }
        Angle.Text=Box.Angle.ToString("0.###",CultureInfo.InvariantCulture);
        ImageDisplayHelper.Attach(PreviewView,()=>Band?.Refresh());
    }

    private void Preview_ImageReady(object sender,EventArgs e)
    {
        _window=PreviewView.Surface;
        Band?.Dispose();
        Band=new RoiRubberBand(PreviewView,Redraw,false);
        Band.Completed+=(y1,x1,y2,x2)=>Set(y1,x1,y2,x2);
        Band.RectChanged+=(_,r)=>Set(r.Row1,r.Column1,r.Row2,r.Column2);
        Sync();
        if (!Box.Enabled) Band.Arm();
    }
    private void Redraw()
    {
        if(_window==null) return;
        ImageDisplayHelper.Fit(_window,_width,_height);
        _window.ClearWindow();
        _image.DispObj(_window);
    }
    private void Set(double y1,double x1,double y2,double x2)
    {
        Box.Row1=y1; Box.Column1=x1; Box.Row2=y2; Box.Column2=x2;
        Box.Enabled=true;
        Sync();
    }
    private void Sync()
    {
        if (Band==null) return;
        bool valid=double.TryParse(Angle.Text,NumberStyles.Float,CultureInfo.InvariantCulture,out var degrees)
            && double.IsFinite(degrees) && Math.Abs(degrees)<=360;
        if (valid) Box.Angle=degrees;
        Band.SetRegions(Box.Enabled ? [new RoiRect { Row1=Box.Row1,Column1=Box.Column1,Row2=Box.Row2,Column2=Box.Column2,
            AngleRad=Box.Angle*Math.PI/180 }] : [],0);
        Info.Text=!valid ? "请输入 −360° 到 360° 之间的角度。" : !Box.Enabled ? "拖动鼠标绘制搜索区域" :
            $"中心 X {Box.CenterColumn:0.##}   Y {Box.CenterRow:0.##}     ·     {Box.Width:0.##} × {Box.Height:0.##} px";
        Apply.IsEnabled=valid && PositionBinding.ValidBox(Box) &&
            Box.CenterColumn>=0 && Box.CenterRow>=0 && Box.CenterColumn<_width && Box.CenterRow<_height;
    }
    private void Angle_Changed(object sender,TextChangedEventArgs e) => Sync();
    private void Apply_Click(object sender,RoutedEventArgs e) { if(Apply.IsEnabled) DialogResult=true; }
    private void Draw_Click(object sender,RoutedEventArgs e) => Band?.Arm();
    private void Fit_Click(object sender,RoutedEventArgs e) { ImageDisplayHelper.ResetFit(_window); Band?.Refresh(); }
    protected override void OnClosed(EventArgs e)
    {
        Band?.Dispose();
        Band=null;
        _window=null;
        base.OnClosed(e);
    }
}
