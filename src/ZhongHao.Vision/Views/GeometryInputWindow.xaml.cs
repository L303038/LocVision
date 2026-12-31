using System.IO;
using System.Windows;
using LocVision.Imaging;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;
using static ZhongHao.Vision.Services.MeasurementGeometry;
using P=ZhongHao.Vision.Services.MeasurementGeometry.Point;

namespace ZhongHao.Vision.Views;

public partial class GeometryInputWindow : Window
{
    private readonly CameraProfile _camera;
    private readonly string _help;
    private readonly CaliperKind _kind;
    private int _width,_height;
    internal Segment? Selection { get; private set; }
    internal GeometryInputWindow(CameraProfile camera,VisionObject? image,string source,string title,CaliperKind kind,
        Segment? initial,bool positioned,(double Inner,double Outer,int Rays)? band=null)
    {
        InitializeComponent();
        _camera=camera; _kind=kind;
        Surface.Kind=kind;
        Surface.GeometryOnly=true;
        Surface.ReferenceBand=band;
        Open.Visibility=positioned ? Visibility.Collapsed : Visibility.Visible;
        Three.Visibility=kind==CaliperKind.Circle ? Visibility.Visible : Visibility.Collapsed;
        Heading.Text=camera.Name+" · "+title;
        Intro.Text=_help=kind switch
        {
            CaliperKind.Point=>"在要测量的位置单击。拖动调整位置，滚轮放大，中键平移。",
            CaliperKind.Line=>"从起点拖到终点。拖动端点调整，拖中部平移。滚轮放大，中键平移。",
            _=>"从圆心拖到圆周，或在圆周选三个点。拖白点移动，拖蓝点修改半径。"
        };
        if(band is { } region)
            Notice.Text=region.Rays>0 ? $"蓝色为径向搜索范围，共 {region.Rays} 条采样线。试跑时按图中参考圆重新找边。"
                : "蓝色为环带范围。采用后圆心来源将设为指定圆心。";
        Surface.Changed+=(change,finish)=>
        {
            if(change.Band is double ratio) SpanValue.Text=N(Math.Round(ratio*100,1));
            if(change.HalfWidth is double width) RayWidth.Text=N(Math.Clamp(Math.Round(2*width),1,31));
            Draw(change.Stroke);
            if(finish) PreviewDiameter();
        };
        Closed+=(_,_)=>{ _radialTimer.Stop(); _input?.Dispose(); _input=null; };
        Surface.Hint+=message=>
        {
            Three.Content=Surface.Picking ? "取消三点" : "三点定圆";
            Intro.Text=message.Length==0 ? _help : message;
            Apply.IsEnabled=Selection.HasValue && !Surface.Picking && _validSettings;
        };
        Apply.IsEnabled=false;
        if(image!=null) SetImage(image,source);
        if(initial.HasValue && image!=null) Draw(initial.Value);
    }
    private void SetImage(VisionObject input,string source)
    {
        var bitmap=ProjectImagePanel.RegionBitmap(input) ?? throw new MeasurementUnavailable("无法显示此图。");
        _width=bitmap.PixelWidth; _height=bitmap.PixelHeight;
        _input?.Dispose();_input=input.CopyObj(1,1);_source=source;
        Surface.Load(bitmap);
        ImageName.Text=$"{Path.GetFileName(source)}   ·   {_width} × {_height} px";
        ImageName.ToolTip=source;
        Empty.Visibility=Visibility.Collapsed;
        if(Selection is { } line) Draw(line);
    }
    private void Draw(Segment line)
    {
        Selection=null; Apply.IsEnabled=false; Surface.FittedReference=null;
        bool Inside(P p)=>p.X>=0 && p.X<_width && p.Y>=0 && p.Y<_height;
        if(!Inside(line.A) || !Inside(line.B) || (_kind!=CaliperKind.Point && line.Length<1))
        {
            Values.Text="请在图像内重新绘制。"; Surface.Plan=null; Surface.InvalidateVisual();return;
        }
        Surface.Plan=new(_kind,line);
        Surface.InvalidateVisual();
        Values.Text=_kind switch
        {
            CaliperKind.Circle=>$"圆心 ({line.A.X:0.###}, {line.A.Y:0.###})   ·   半径 {line.Length:0.###} px",
            CaliperKind.Point=>$"X {line.A.X:0.###}   Y {line.A.Y:0.###}",
            _=>$"({line.A.X:0.###}, {line.A.Y:0.###}) → ({line.B.X:0.###}, {line.B.Y:0.###})    长度 {line.Length:0.###} px"
        };
        Selection=line; Apply.IsEnabled=_validSettings;
        ScheduleDiameter();
    }
    private void Open_Click(object sender,RoutedEventArgs e)
    {
        var dialog=MeasurementImagePicker.Dialog(_camera,"选择相机底图");
        if(dialog.ShowDialog(this)!=true) return;
        try { MeasurementImagePicker.Read(dialog.FileName,SetImage); }
        catch(Exception ex) { Values.Text="底图打开失败。"+ex.Message; }
    }
    private void Fit_Click(object sender,RoutedEventArgs e)=>Surface.Fit();
    private void Three_Click(object sender,RoutedEventArgs e)=>Surface.PickCircle(!Surface.Picking);
    private void Apply_Click(object sender,RoutedEventArgs e)
    {
        if(!Apply.IsEnabled || _input==null) return;
        ImageAccepted?.Invoke(_input,_source);
        DialogResult=true;
    }
}
