using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using LocVision.Imaging;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;
using ZhongHao.Vision.ViewModels;
using Line = ZhongHao.Vision.Services.MeasurementGeometry.Segment;
using Edge = ZhongHao.Vision.Services.TwoLineCalibration.Edge;

namespace ZhongHao.Vision.Views;

public partial class PixelCalibrationWindow : Window
{
    private readonly MainViewModel _model;
    private readonly CameraProfile _camera;
    private VisionObject? _image;
    private Line? _hintA,_hintB;
    private CaliperPlan? _planA,_planB;
    private Edge? _a,_b;
    private TwoLineCalibration.Reading? _reading;
    private bool _ready,_updating;
    private string _error="";
    private bool Manual => Mode.SelectedIndex==1;
    private PixelCalibration? _candidate;
    internal PixelCalibration? Candidate=>_candidate;

    internal PixelCalibrationWindow(MainViewModel model,CameraProfile camera,VisionObject? image,string source,
        CalibrationSeed? seed=null)
    {
        _model=model; _camera=camera;
        InitializeComponent();
        MaxWidth=Math.Max(MinWidth,SystemParameters.WorkArea.Width-24);
        MaxHeight=Math.Max(MinHeight,SystemParameters.WorkArea.Height-32);
        CameraTitle.Text=camera.Name+" · 两线标定";
        Current.Text=camera.CalibrationSummary;
        Reset.Visibility=camera.Calibration==null ? Visibility.Collapsed : Visibility.Visible;
        Surface.LineDrawn+=Draw;
        if (camera.Calibration is { } prior)
        {
            Millimetres.Text=MeasurementGeometry.N(prior.Millimetres);
            Current.ToolTip=$"{prior.Method} · {prior.SavedAt:yyyy-MM-dd HH:mm} · {prior.ImageWidth} × {prior.ImageHeight}";
        }
        try
        {
            if (image!=null) LoadImage(image,source);
            if (seed!=null)
            {
                if (image==null || seed.CameraId!=camera.Id || seed.Width!=Surface.ImageWidth || seed.Height!=Surface.ImageHeight)
                    throw new MeasurementUnavailable("本次测量图像已变更，请重新试跑两线平均距离。");
                _a=new(seed.A,seed.A,0,0);
                _b=new(seed.B,seed.B,0,0);
                _hintA=seed.A; _hintB=seed.B;
                ShowEdges();
            }
            else if (camera.Calibration is { } previous && image!=null
                && previous.Problem(camera,Surface.ImageWidth,Surface.ImageHeight)=="" && previous.LineA.Length>0 && previous.LineB.Length>0)
            {
                _hintA=MeasurementGeometry.ReadLine(previous.LineA,"基准边 A");
                _hintB=MeasurementGeometry.ReadLine(previous.LineB,"基准边 B");
                _planA=LoadPlan(previous.CaliperA);
                _planB=LoadPlan(previous.CaliperB);
                _hintA=_planA?.Stroke ?? _hintA;
                _hintB=_planB?.Stroke ?? _hintB;
                Refit();
            }
            _ready=true;
            Refresh();
        }
        catch { _image?.Dispose(); _image=null; throw; }
    }

    internal void LoadImage(VisionObject image,string source)
    {
        var bitmap=ProjectImagePanel.RegionBitmap(image) ?? throw new InvalidOperationException("无法读取标定图像。");
        var copy=image.CopyObj(1,1);
        _image?.Dispose(); _image=copy;
        Surface.Load(bitmap);
        Source.Text=$"{bitmap.PixelWidth} × {bitmap.PixelHeight} px    {Path.GetFileName(source)}";
        Source.ToolTip=source;
        NoImage.Visibility=Visibility.Collapsed;
        Mode.SelectedIndex=0;
        Clear();
    }
    private void Choose_Click(object sender,RoutedEventArgs e)
    {
        var picker=MeasurementImagePicker.Dialog(_camera,"选择当前相机拍摄的标定图");
        if (picker.ShowDialog(this)!=true) return;
        try { MeasurementImagePicker.Read(picker.FileName,LoadImage); }
        catch (Exception ex) { MessageBox.Show(this,ex.Message,"标定图读取失败",MessageBoxButton.OK,MessageBoxImage.Warning); }
    }

    private static double Value(string text)=>double.TryParse(text.Trim(),NumberStyles.Float,CultureInfo.InvariantCulture,out var x)
        || double.TryParse(text.Trim(),NumberStyles.Float,CultureInfo.CurrentCulture,out x) ? x : double.NaN;
    private static CaliperPlan? LoadPlan(Dictionary<string,string>? fields)
        =>fields==null ? null : CaliperPlan.FromFlow(FlowNodeKind.GuidedLine,key=>fields.GetValueOrDefault(key,""));

    private static Dictionary<string,string>? SavePlan(CaliperPlan? plan)
    {
        if(plan==null) return null;
        Dictionary<string,string> fields=[];
        plan.WriteFlow(fields);
        return fields;
    }

    private void Tune_Click(object sender,RoutedEventArgs e)
    {
        if(Manual || _image==null) return;
        bool second=sender==TuneB;
        var line=second ? _hintB : _hintA;
        var plan=(second ? _planB : _planA) ?? new CaliperPlan(CaliperKind.Line,line ?? default)
        {
            Count=25,Minimum=10,
            HalfWidth=line is { } hint ? TwoLineCalibration.SampleHalfWidth(hint) : 3,
            HalfRange=int.TryParse(HalfRange.Text,out int range) && range is >=4 and <=256 ? range : 12,
            Threshold=Value(Threshold.Text) is >=.1 and <=255 ? Value(Threshold.Text) : 15
        };
        try
        {
            var dialog=new CaliperWindow(_camera,_image,Source.ToolTip?.ToString() ?? "",CaliperKind.Line,plan,true) { Owner=this };
            dialog.Heading.Text=dialog.Title=_camera.Name+" · 标定基准边 "+(second ? "B" : "A");
            dialog.Surface.OtherLine=second ? _a?.Line : _b?.Line;
            if(dialog.ShowDialog()!=true || dialog.Result is not { } updated) return;
            if(second) _planB=updated; else _planA=updated;
            Draw(updated.Stroke,second,keepPlan:true);
        }
        catch(Exception ex) { _error=ex.Message;Refresh(); }
    }

    private Edge Find(Line hint,CaliperPlan? plan)
    {
        if(plan!=null)
        {
            using var gray=WorkflowInspectionEngine.PrepareCaliperImage(_image!,_camera);
            var reading=EdgeCalipers.Measure(gray,plan);
            if(!reading.Found || reading.Line is not { } line) throw new MeasurementUnavailable(reading.Error);
            if(line.Length<hint.Length*.4 || Math.Abs(line.Unit.Dot(hint.Unit))<.94)
                throw new MeasurementUnavailable("拟合方向或长度与画线偏差过大，请沿同一条边重画。");
            return new(hint,line,reading.Hits.Length,reading.Rms,reading.Hits.Select(hit=>hit.At).ToArray());
        }
        if (!int.TryParse(HalfRange.Text,out int range)) throw new MeasurementUnavailable("请填写整数搜索半宽。");
        return TwoLineCalibration.Fit(_image!,hint,range,Value(Threshold.Text));
    }
    private void Draw(Line hint)=>Draw(hint,Second.IsChecked==true,false);
    private void Draw(Line hint,bool second,bool keepPlan)
    {
        if (Manual || _image==null) return;
        if(!keepPlan) { if(second) _planB=null;else _planA=null; }
        if (second) { _hintB=hint; _b=null; } else { _hintA=hint; _a=null; }
        _error="";
        try
        {
            var edge=Find(hint,second ? _planB : _planA);
            if (second) _b=edge; else _a=edge;
            if (_a==null) First.IsChecked=true;
            else if (_b==null) Second.IsChecked=true;
            else if(keepPlan) { if(second) Second.IsChecked=true;else First.IsChecked=true; }
        }
        catch (Exception ex) { _error=ex.Message; }
        ShowEdges();
        Refresh();
    }
    private void Refit()
    {
        _a=_b=null; _error="";
        if (_image!=null)
        {
            if (_hintA is { } a) try { _a=Find(a,_planA); } catch (Exception ex) { _error="A · "+ex.Message; }
            if (_hintB is { } b) try { _b=Find(b,_planB); } catch (Exception ex) { _error="B · "+ex.Message; }
        }
        ShowEdges();
    }
    private void ShowEdges()
    {
        _reading=null;
        if (_a!=null && _b!=null)
        {
            try { _reading=TwoLineCalibration.Measure(_a.Line,_b.Line); }
            catch (Exception ex) { _error=ex.Message; }
        }
        _updating=true;
        if (!Manual)
        {
            Pixels.Text=_reading is { } r ? r.Pixels.ToString("0.####",CultureInfo.InvariantCulture) : "";
            Pixels.ToolTip=_reading is { } full ? MeasurementGeometry.N(full.Pixels)+" px · 按未舍入数值换算" : null;
        }
        else Pixels.ToolTip=null;
        _updating=false;
    }

    private void Refresh()
    {
        if (!_ready || _updating) return;
        _candidate=null;
        bool manual=Manual;
        Surface.CanDraw=!manual;
        Surface.SearchRange=int.TryParse(HalfRange.Text,out var range) ? Math.Clamp(range,4,256) : 12;
        Surface.LabelEdges=true;
        Surface.PlanA=manual ? null : _planA;
        Surface.PlanB=manual ? null : _planB;
        TuneA.IsEnabled=TuneB.IsEnabled=!manual && _image!=null;
        HalfRange.IsEnabled=Threshold.IsEnabled=_planA==null || _planB==null;
        QuickHints.Text=_planA==null && _planB==null ? "快速画线的默认设置" :
            _planA!=null && _planB!=null ? "A、B 均使用独立卡尺。快速重画时恢复默认设置。" :
            (_planA!=null ? "A" : "B")+" 已单独调整。下方默认值只用于快速画线。";
        Surface.Guide=manual ? null : _hintA;
        Surface.GuideB=manual ? null : _hintB;
        Surface.HitsA=manual ? null : _a?.Points;
        Surface.HitsB=manual ? null : _b?.Points;
        Surface.SetLines(manual ? null : _a?.Line,manual ? null : _b?.Line,Second.IsChecked==true);
        LineOptions.IsEnabled=!manual;
        EdgeControls.Visibility=manual ? Visibility.Collapsed : Visibility.Visible;
        PixelTitle.Text=manual ? "已测间距（px）" : "平均间距（px）";
        Pixels.IsReadOnly=!manual;
        string Description(string name,Edge? edge)=>edge==null ? $"{name}   待画线" :
            edge.Inliers==0 ? $"{name}   本次流程拟合边" : $"{name}   {edge.Inliers} 个有效点 · 拟合误差 {edge.Residual:0.###} px";
        LineA.Text=Description("A",_a)+(_planA!=null ? $"\n{_planA.Count} 把 · {_planA.Direction} · {_planA.Transition}" : "");
        LineB.Text=Description("B",_b)+(_planB!=null ? $"\n{_planB.Count} 把 · {_planB.Direction} · {_planB.Transition}" : "");
        RangeText.Text=_reading is { } gaps
            ? $"最小 {gaps.Minimum:0.###} px    最大 {gaps.Maximum:0.###} px\n角差 {gaps.Angle:0.###}°    重叠长度 {gaps.Overlap:0.##} px" : "";
        Ratio.Text="— mm/px"; SquareRatio.Text="— mm²/px²";
        double px=manual ? Value(Pixels.Text) : _reading?.Pixels ?? 0;
        double mm=Value(Millimetres.Text);
        if (!manual && _error.Length>0) Tip.Text="未检 · "+_error;
        else if (!manual && _image==null) Tip.Text="请先打开当前相机拍摄的标定图。";
        else if (!manual && _reading==null) Tip.Text=_a==null ? "沿第一条基准边拖动鼠标。" : "沿第二条基准边拖动鼠标。";
        else if (!double.IsFinite(px) || px<=0) Tip.Text="请填写大于 0 的像素距离。";
        else if (!double.IsFinite(mm) || mm<=0) Tip.Text="请输入两条边的已知实际间距，单位为毫米。";
        else
        {
            try
            {
                var candidate=TwoLineCalibration.Create(_camera,px,mm,Surface.ImageWidth,Surface.ImageHeight,
                    manual ? "已知像素间距" : _a?.Inliers==0 && _b?.Inliers==0 ? "流程两线测量" : "图上两线标定",
                    manual ? null : _a?.Line,manual ? null : _b?.Line);
                double k=candidate.MmPerPixel;
                Ratio.Text=$"{k:G7} mm/px";
                SquareRatio.Text=$"{k*1000:G7} μm/px\n1 px² = {k*k:G7} mm²";
                Tip.Text=_image==null ? "未载入图像，无法核对分辨率。建议选择同相机标定图。" :
                    !manual && _reading is { } pair && (pair.Maximum-pair.Minimum)/px>.01
                    ? "两端间距相差超过 1%，请核对基准边与拍摄角度。" : $"100 px 对应 {100*k:G7} mm";
                _candidate=manual ? candidate : candidate with {CaliperA=SavePlan(_planA),CaliperB=SavePlan(_planB)};
            }
            catch (MeasurementUnavailable ex) { Tip.Text=ex.Message; }
        }
        Save.IsEnabled=_candidate!=null;
    }
    private void Mode_Changed(object sender,SelectionChangedEventArgs e)
    {
        if (!_ready) return;
        ShowEdges();
        Refresh();
    }
    private void Settings_Changed(object sender,TextChangedEventArgs e)
    {
        if (!_ready) return;
        Refit();
        Refresh();
    }
    private void Size_Changed(object sender,TextChangedEventArgs e)=>Refresh();
    private void Edge_Checked(object sender,RoutedEventArgs e)=>Refresh();
    private void Fit_Click(object sender,RoutedEventArgs e)=>Surface.Fit();
    private void Clear_Click(object sender,RoutedEventArgs e) { Mode.SelectedIndex=0; Clear(); }
    private void Clear()
    {
        _hintA=_hintB=null; _a=_b=null; _planA=_planB=null; _error="";
        First.IsChecked=true;
        ShowEdges(); Refresh();
    }
    private void Save_Click(object sender,RoutedEventArgs e)
    {
        Refresh();
        if (_candidate!=null) Commit(_candidate);
    }
    private void Reset_Click(object sender,RoutedEventArgs e)
    {
        if (MessageBox.Show(this,"将恢复两线标定前的像素当量，只影响当前配方的这台相机。","取消两线标定",
            MessageBoxButton.OKCancel,MessageBoxImage.Question)==MessageBoxResult.OK) Commit(null);
    }
    private void Commit(PixelCalibration? calibration)
    {
        try { _model.SaveCalibration(_camera,calibration); DialogResult=true; }
        catch (Exception ex) { MessageBox.Show(this,ex.Message,"标定保存失败",MessageBoxButton.OK,MessageBoxImage.Warning); }
    }
    protected override void OnClosed(EventArgs e) { _image?.Dispose(); _image=null; base.OnClosed(e); }
}
