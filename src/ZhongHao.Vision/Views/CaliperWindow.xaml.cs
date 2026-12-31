using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Input;
using LocVision.Imaging;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;
using static ZhongHao.Vision.Services.MeasurementGeometry;

namespace ZhongHao.Vision.Views;

public partial class CaliperWindow : Window
{
    private readonly CameraProfile _camera;
    private readonly CaliperKind _kind;
    private readonly DispatcherTimer _preview=new() { Interval=TimeSpan.FromMilliseconds(64) };
    private readonly string _how;
    private VisionObject? _gray;
    private Segment? _stroke;
    private CaliperPlan? _backup;
    private bool _loading=true,_dragging;
    private string _source="";
    private string? _sizeIssue;
    internal event Action<VisionObject,string>? ImageAccepted;
    private VisionObject? _original;
    internal string Hint=>_stroke is { } line ? LineText(line.A,line.B) : "";
    private int _width,_height;
    private double _basisAngle;
    private int _preferredMinimum;
    internal CaliperPlan? Result { get; private set; }

    internal CaliperWindow(CameraProfile camera,VisionObject? image,string source,CaliperKind kind,
        CaliperPlan? plan,bool lockedImage=false)
    {
        _camera=camera; _kind=kind;
        InitializeComponent();
        Heading.Text=camera.Name+"  ·  "+CaliperPlan.Title(kind);
        Title=Heading.Text;
        Surface.Kind=kind;
        _how=kind switch
        {
            CaliperKind.Point=>"跨过目标边缘拖出扫描箭头。",
            CaliperKind.Line=>"沿边拖线。找竖边选从左到右或从右到左，找横边选从上到下或从下到上。",
            _=>"从圆心拖到圆周，或使用三点定圆。"
        };
        Tips.Text=kind switch
        {
            CaliperKind.Circle=>"按箭头从内向外或从外向内取边。蓝点决定起始角，粉色方块调弧终点。",
            CaliperKind.Point=>"多把卡尺并排横跨边缘，取最接近中位位置的一个实际命中点。",
            _=>"蓝框横跨目标边。沿箭头先筛选黑白变化，再取第一条、最后一条、最近或最强边。"
        }+" 方向键微调，按住 Shift 加速。";
        Instruction.Text=_how;
        Open.Visibility=lockedImage ? Visibility.Collapsed : Visibility.Visible;
        RangeGroup.Visibility=RangeLegend.Visibility=kind==CaliperKind.Point ? Visibility.Collapsed : Visibility.Visible;
        ArcGroup.Visibility=Three.Visibility=ArcLegend.Visibility=kind==CaliperKind.Circle ? Visibility.Visible : Visibility.Collapsed;
        var initial=plan ?? new CaliperPlan(kind,default){Count=kind==CaliperKind.Circle ? 32 : kind==CaliperKind.Point ? 1 : 15,
            Minimum=kind==CaliperKind.Circle ? 8 : kind==CaliperKind.Point ? 1 : 5};
        LengthLabel.Text=kind==CaliperKind.Circle ? "半径 px" : kind==CaliperKind.Point ? "扫描长 px" : "线长 px";
        if(kind==CaliperKind.Circle) AngleLabel.Text="起始角 °";
        SamplesSlider.Minimum=initial.MinCount;
        MinSlider.Minimum=initial.MinRequired;
        Scan.ItemsSource=CaliperPlan.Directions(kind);
        Polarity.ItemsSource=new[]{"不限","暗到亮","亮到暗"};
        Choice.ItemsSource=new[]{"最近边","最强边","第一条","最后一条"};
        Couple(LengthValue,LengthSlider);
        Couple(AngleValue,AngleSlider);
        Couple(Range,RangeSlider);
        Couple(Band,BandSlider);
        Couple(Samples,SamplesSlider);
        Couple(MinHits,MinSlider);
        Couple(Sweep,SweepSlider);
        Couple(Strength,StrengthSlider);
        Couple(Sigma,SigmaSlider);
        Scan.SelectionChanged+=(_,_) =>
        {
            if(_loading) return;
            if(Surface.Plan is { } current)
            {
                _backup=current;
                if(Scan.SelectedIndex/2!=(int)current.Axis) _basisAngle=0;
            }
            MatchPointDirection();
            Schedule();
        };
        Polarity.SelectionChanged+=(_,_)=>Schedule();
        Choice.SelectionChanged+=(_,_)=>Schedule();
        Boxes.Click+=(_,_)=>{ Surface.ShowSamples=Boxes.IsChecked==true; Surface.InvalidateVisual(); };
        Points.Click+=(_,_)=>{ Surface.ShowEdges=Points.IsChecked==true; Surface.InvalidateVisual(); };
        _preview.Tick+=(_,_)=>Refresh();
        Surface.Changed+=Drawn;
        Surface.Hint+=message=>
        {
            Three.Content=Surface.Picking ? "取消三点" : "三点定圆";
            Instruction.Text=message.Length>0 ? message : _how;
            Apply.IsEnabled=!Surface.Picking && Result!=null;
        };
        PreviewKeyDown+=(_,e)=>
        {
            if(e.Key==Key.Z && Keyboard.Modifiers==ModifierKeys.Control && Keyboard.FocusedElement is not TextBox && Undo.IsEnabled)
            { Undo_Click(this,e); e.Handled=true; }
        };
        Fill(initial);
        if(!(initial.Stroke.Length>0)) _stroke=null;
        _loading=false;
        if(image!=null) SetImage(image,source);
        else Refresh();
    }
    private void Couple(TextBox box,Slider slider)
    {
        bool adjusting=false;
        box.TextChanged+=(_,_) =>
        {
            if(adjusting) return;
            adjusting=true;
            if(double.TryParse(box.Text,NumberStyles.Float,CultureInfo.InvariantCulture,out var v) && double.IsFinite(v))
                slider.Value=Math.Clamp(v,slider.Minimum,slider.Maximum);
            adjusting=false;
            PropertyEdited(box);
        };
        slider.ValueChanged+=(_,_) =>
        {
            if(adjusting) return;
            adjusting=true;
            box.Text=N(Math.Round(slider.Value,2));
            adjusting=false;
            PropertyEdited(box);
        };
    }
    private void Fill(CaliperPlan plan)
    {
        _loading=true;
        _stroke=plan.Stroke;
        _basisAngle=plan.BasisAngle;
        Scan.ToolTip="方向以绘图时的图像为基准。跟随模板时卡尺和箭头一起旋转。";
        Range.Text=N(plan.Kind==CaliperKind.Point ? 12 : plan.HalfRange);
        Band.Text=N(plan.HalfWidth*2);
        Samples.Text=N(plan.Count); MinHits.Text=N(plan.Minimum); _preferredMinimum=plan.Minimum;
        Sweep.Text=N(plan.Sweep);
        Strength.Text=N(plan.Threshold); Sigma.Text=N(plan.Sigma);
        Scan.SelectedItem=plan.Direction; Choice.SelectedItem=plan.Select; Polarity.SelectedItem=plan.Transition;
        ShowGeometry();
        _loading=false;
    }
    internal void SetImage(VisionObject image,string source)
    {
        var bitmap=ProjectImagePanel.RegionBitmap(image) ?? throw new MeasurementUnavailable("无法显示此图像。");
        var mono=WorkflowInspectionEngine.PrepareCaliperImage(image,_camera);
        _gray?.Dispose(); _gray=mono;
        _original?.Dispose(); _original=image.CopyObj(1,1); _source=source;
        _width=bitmap.PixelWidth; _height=bitmap.PixelHeight;
        _loading=true;
        LengthSlider.Maximum=2*Math.Max(_width,_height);
        FromCalibration.Visibility=_kind==CaliperKind.Line && _camera.Calibration is { LineA.Length:>0,LineB.Length:>0 } cal
            && cal.Problem(_camera,_width,_height)=="" ? Visibility.Visible : Visibility.Collapsed;
        ShowGeometry();
        _loading=false;
        SourceName.Text=$"{Path.GetFileName(source)}     {_width} × {_height} px    ·    按相机通道和预处理提取边缘";
        SourceName.ToolTip=source;
        Empty.Visibility=Visibility.Collapsed;
        Surface.Load(bitmap);
        Refresh();
    }
    private void Open_Click(object sender,RoutedEventArgs e)
    {
        var picker=MeasurementImagePicker.Dialog(_camera,"选择相机底图");
        if(picker.ShowDialog(this)!=true) return;
        try { MeasurementImagePicker.Read(picker.FileName,SetImage); }
        catch(Exception ex) { Report.Text="打开图片失败。"+ex.Message; }
    }
    private void PropertyEdited(TextBox box)
    {
        if(_loading) return;
        if(Surface.Plan!=null && !_dragging) _backup=Surface.Plan;
        if(box==MinHits && int.TryParse(MinHits.Text,out int requested) && requested>=MinSlider.Minimum && requested<=128)
            _preferredMinimum=requested;
        if(box==Samples && int.TryParse(Samples.Text,out int count) && count>=SamplesSlider.Minimum && count<=128)
        {
            // 输入 30 时中间会经过 3，不能永久将先前设定的有效点数压成 3。
            _loading=true; MinHits.Text=N(Math.Min(count,_preferredMinimum)); _loading=false;
        }
        if((box==AngleValue || box==LengthValue) && _stroke is { } line)
        {
            _sizeIssue=null;
            if(!double.TryParse(LengthValue.Text,NumberStyles.Float,CultureInfo.InvariantCulture,out var length)
                || !double.IsFinite(length) || length<=0 || length>LengthSlider.Maximum)
                _sizeIssue="请填写有效的像素长度或半径。";
            else if(!double.TryParse(AngleValue.Text,NumberStyles.Float,CultureInfo.InvariantCulture,out var angle)
                || !double.IsFinite(angle) || Math.Abs(angle)>360)
                _sizeIssue="角度应在 -360° 到 360° 之间。";
            else
            {
                _stroke=CaliperCanvas.Resize(_kind,line,length,angle*Math.PI/180);
                if(box==AngleValue && _kind==CaliperKind.Point && Scan.SelectedIndex>=2)
                {
                    _loading=true;Scan.SelectedIndex=0;_loading=false;
                }
            }
        }
        Schedule();
    }

    private void Count_Click(object sender,RoutedEventArgs e)
    {
        int value=int.TryParse(Samples.Text,out int n) ? n : (int)SamplesSlider.Value;
        Samples.Text=N(Math.Clamp(value+(sender==CountUp ? 1 : -1),(int)SamplesSlider.Minimum,128));
        Refresh();
    }

    private void ShowGeometry()
    {
        _sizeIssue=null;
        var line=_stroke;
        bool exists=line is { Length:>0 };
        LengthValue.IsEnabled=AngleValue.IsEnabled=AngleSlider.IsEnabled=LengthSlider.IsEnabled=exists;
        AngleValue.Text=exists ? N(Math.Round(Math.Atan2(line!.Value.Unit.Y,line.Value.Unit.X)*180/Math.PI,3)) : "";
        LengthValue.Text=exists ? N(Math.Round(line!.Value.Length,3)) : "";
    }

    private void MatchPointDirection()
    {
        if(_kind!=CaliperKind.Point || _stroke is not { Length:>0 } s || Scan.SelectedIndex<2) return;
        bool paused=_loading;
        _loading=true;
        _stroke=CaliperCanvas.Resize(_kind,s,s.Length,_basisAngle+(Scan.SelectedIndex<4 ? 0 : Math.PI/2));
        ShowGeometry();
        _loading=paused;
    }
    private void LoadCalibration_Click(object sender,RoutedEventArgs e)
    {
        if(_camera.Calibration is not { } cal) return;
        try
        {
            var line=ReadLine(sender==LoadA ? cal.LineA : cal.LineB,"标定线");
            Drawn(new(line),true);
        }
        catch(MeasurementUnavailable ex) { Report.Text=ex.Message; }
    }

    private void Drawn(CaliperCanvas.Adjustment edit,bool finish)
    {
        if(!_dragging && Surface.Plan!=null) _backup=Surface.Plan;
        _dragging=!finish;
        _stroke=edit.Stroke;
        _loading=true;
        if(edit.HalfWidth is double halfWidth) Band.Text=N(Math.Round(halfWidth*2,1));
        if(edit.Range is double range) Range.Text=N(Math.Round(range,1));
        if(edit.Sweep is double sweep) Sweep.Text=N(Math.Round(sweep,1));
        if(edit.Turn && _kind==CaliperKind.Point && Scan.SelectedIndex>=2) Scan.SelectedIndex=0;
        if(!edit.Turn) MatchPointDirection();
        if(finish && _kind==CaliperKind.Circle && edit.Stroke.Length>=8 &&
            double.TryParse(Range.Text,NumberStyles.Float,CultureInfo.InvariantCulture,out double half) && half>=edit.Stroke.Length)
            Range.Text=N(Math.Max(4,Math.Floor(edit.Stroke.Length*.35)));
        Boxes.IsChecked=Surface.ShowSamples=true;
        ShowGeometry();
        _loading=false;
        Surface.FitResult=null;
        if(finish) Refresh();
        else
        {
            Synchronize();
            if(!_preview.IsEnabled) _preview.Start();
        }
    }

    private void Schedule()
    {
        if(_loading) return;
        Synchronize();
        _preview.Stop();
        _preview.Start();
    }

    private CaliperPlan? Synchronize()
    {
        Apply.IsEnabled=false;
        Result=null; Surface.FitResult=null; Surface.Plan=null;
        Undo.IsEnabled=_backup!=null;
        Direction.Text="取边条件";
        bool numeric=int.TryParse(Samples.Text,out int count);
        CountUp.IsEnabled=!numeric || count<128;
        CountDown.IsEnabled=!numeric || count>SamplesSlider.Minimum;
        CountCaption.Text=numeric ? $"共 {count} 把" : "";
        Report.SetResourceReference(TextBlock.ForegroundProperty,"TextBrush");
        Coordinates.Text="";
        if(_gray==null || _stroke is not { } line)
        {
            Report.Text=_gray==null ? "请选择同一相机的基准图。" : _how;
            Surface.InvalidateVisual();
            return null;
        }
        try
        {
            double Read(TextBox box,string name)=>Parse(box.Text,name);
            int Integer(TextBox box,string name)=>int.TryParse(box.Text,out var n) ? n :
                throw new MeasurementUnavailable(name+"需要整数。");
            if(_sizeIssue!=null) throw new MeasurementUnavailable(_sizeIssue);
            var plan=new CaliperPlan(_kind,line)
            {
                BasisAngle=_basisAngle,
                Threshold=Read(Strength,"边缘强度"),Sigma=Read(Sigma,"平滑 σ"),HalfRange=Read(Range,"搜索半宽"),
                HalfWidth=Read(Band,"采样宽度")/2,Count=Integer(Samples,"卡尺数量"),Minimum=Integer(MinHits,"最少有效点"),
                Sweep=Read(Sweep,"圆弧角度"),Transition=(string)Polarity.SelectedItem,Select=(string)Choice.SelectedItem
            }.Directed(Scan.SelectedItem as string);
            if(plan.Stroke.Length>=1 && plan.Samples is >0 and <=128 && plan.Search is >0 and <=20000 && plan.HalfWidth is >0 and <=128 &&
                plan.Sweep is >0 and <=360) Surface.Plan=plan;
            plan.Validate(_width,_height);
            Coordinates.Text=_kind==CaliperKind.Circle
                ? $"圆心 ({line.A.X:0.##}, {line.A.Y:0.##})    半径 {line.Length:0.##} px"
                : $"({line.A.X:0.##}, {line.A.Y:0.##})  →  ({line.B.X:0.##}, {line.B.Y:0.##})";
            Report.Text="正在取边…";
            return plan;
        }
        catch(MeasurementUnavailable ex) { Failure(ex.Message); return null; }
        finally { Surface.InvalidateVisual(); }
    }

    internal void Refresh()
    {
        _preview.Stop();
        if(Synchronize() is not { } plan || _gray==null) return;
        try
        {
            var fit=EdgeCalipers.Measure(_gray,plan);
            Surface.FitResult=fit;
            CountCaption.Text=$"有效 {fit.Hits.Length} / {plan.Count} 把";
            if(!fit.Found) { Failure(fit.Error); return; }
            string actual="";
            if(_camera.Calibration is { } c && c.Problem(_camera,_width,_height)=="")
            {
                if(fit.Line is { } line) actual=$"  ·  {CalibratedMeasurements.Display(line.Length*c.MmPerPixel)} mm";
                if(fit.Ring is { } ring) actual=$"  ·  直径 {CalibratedMeasurements.Display(2*ring.R*c.MmPerPixel)} mm";
            }
            Report.SetResourceReference(TextBlock.ForegroundProperty,"AccentBrush");
            Report.Text=$"已找到 · {fit.Hits.Length}/{plan.Samples} 个有效点    {fit.Summary}"+actual;
            Result=plan;
            Apply.IsEnabled=!Surface.Picking;
        }
        catch(Exception ex) { Failure(ex.Message); }
        finally { Surface.InvalidateVisual(); }
    }
    private void Failure(string message)
    {
        Result=null; Apply.IsEnabled=false;
        Report.SetResourceReference(TextBlock.ForegroundProperty,"DangerBrush");
        Report.Text="未检 · 取边失败    "+message;
    }
    private void Reverse_Click(object sender,RoutedEventArgs e)
    {
        if(Scan.SelectedIndex>=0) Scan.SelectedIndex^=1;
        Refresh();
    }
    private void Three_Click(object sender,RoutedEventArgs e)=>Surface.PickCircle(!Surface.Picking);
    private void Fit_Click(object sender,RoutedEventArgs e)=>Surface.Fit();
    private void Redraw_Click(object sender,RoutedEventArgs e)
    {
        Surface.PickCircle(false);
        if(Surface.Plan!=null) _backup=Surface.Plan;
        _stroke=null;
        _basisAngle=0;
        _loading=true; ShowGeometry(); _loading=false;
        Refresh();
    }
    private void Undo_Click(object sender,RoutedEventArgs e)
    {
        if(_backup is not { } plan) return;
        Surface.PickCircle(false);
        _backup=Surface.Plan;
        Fill(plan);
        Refresh();
    }
    private void Apply_Click(object sender,RoutedEventArgs e)
    {
        Refresh();
        if(Apply.IsEnabled && Result!=null)
        {
            if(_original!=null) ImageAccepted?.Invoke(_original,_source);
            DialogResult=true;
        }
    }
    protected override void OnClosed(EventArgs e)
    {
        _preview.Stop();
        _original?.Dispose();_original=null;
        _gray?.Dispose(); _gray=null;
        base.OnClosed(e);
    }
}
