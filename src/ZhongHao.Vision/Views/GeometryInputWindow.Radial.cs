using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using LocVision.Imaging;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;
using static ZhongHao.Vision.Services.MeasurementGeometry;

namespace ZhongHao.Vision.Views;

public partial class GeometryInputWindow
{
    private VisionObject? _input;
    private string _source="";
    private FlowNode? _diameter;
    private WorkflowInspectionEngine? _engine;
    private bool _validSettings=true;
    private readonly DispatcherTimer _radialTimer=new() { Interval=TimeSpan.FromMilliseconds(100) };
    internal event Action<VisionObject,string>? ImageAccepted;
    internal static readonly string[] RadialFields=["direction","transition","select","rays","search","sampleWidth"];
    internal Dictionary<string,string> RadialSettings { get; }=[];

    internal void ConfigureDiameter(FlowNode node,WorkflowInspectionEngine engine)
    {
        _engine=engine;
        var spec=ProjectFlowToolCatalog.Find(node.Kind)!;
        FlowToolParameter Parameter(string key)=>spec.Parameters.First(p=>p.Key==key);
        string Value(string key)=>ProjectFlowToolCatalog.Configured(node,Parameter(key));
        void Select(ComboBox box,string key)
        {
            box.ItemsSource=Parameter(key).Options;
            box.SelectedItem=Value(key);
            box.SelectionChanged+=(_,_)=>ScheduleDiameter();
        }
        void Adjust(Slider slider,TextBox box,string key)
        {
            bool synchronizing=false;
            box.TextChanged+=(_,_) =>
            {
                if(!synchronizing && double.TryParse(box.Text,System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture,out double value) && double.IsFinite(value))
                {
                    synchronizing=true;slider.Value=value;synchronizing=false;
                }
                ScheduleDiameter();
            };
            slider.ValueChanged+=(_,_) =>
            {
                if(synchronizing) return;
                synchronizing=true;
                box.Text=N(Math.Round(slider.Value/slider.TickFrequency)*slider.TickFrequency);
                synchronizing=false;
            };
            box.Text=Value(key);
        }
        Select(RadialDirection,"direction");Select(RadialPolarity,"transition");Select(RadialChoice,"select");
        Adjust(RaySlider,RayCount,"rays");Adjust(SpanSlider,SpanValue,"search");Adjust(RayWidthSlider,RayWidth,"sampleWidth");
        _diameter=node.Duplicate();
        _radialTimer.Tick+=(_,_)=>PreviewDiameter();
        Surface.EditBand=true;
        RadialControls.Visibility=Visibility.Visible;
        Height=Math.Max(Height,Math.Min(775,SystemParameters.WorkArea.Height-48));
        MinHeight=560;
        Apply.Content="采用参考圆";
        ScheduleDiameter();
    }

    private void ScheduleDiameter()
    {
        if(_diameter==null) return;
        _radialTimer.Stop();
        Surface.FittedReference=null;
        _validSettings=false;
        Apply.IsEnabled=false;
        try
        {
            double span=Parse(SpanValue.Text,"搜索范围");
            if(!int.TryParse(RayCount.Text,out int count) || count is <24 or >720 || count%2!=0)
                throw new MeasurementUnavailable("卡尺数量须为 24～720 之间的偶数。");
            if(span is <1 or >95) throw new MeasurementUnavailable("搜索范围为半径的 1%～95%。");
            if(!int.TryParse(RayWidth.Text,out int width) || width is <1 or >31)
                throw new MeasurementUnavailable("宽度为 1～31 之间的整数。");
            if(RadialDirection.SelectedItem is not string dir || RadialChoice.SelectedItem is not string choice ||
                RadialPolarity.SelectedItem is not string transition) throw new MeasurementUnavailable("请选好方向、极性和取边条件。");
            RadialSettings["rays"]=N(count);RadialSettings["search"]=N(span);RadialSettings["sampleWidth"]=N(width);
            RadialSettings["direction"]=dir;RadialSettings["transition"]=transition;RadialSettings["select"]=choice;
            Surface.ReferenceBand=(1-span/100,1+span/100,count);
            Surface.Inward=dir=="从外向内";
            Surface.ReferenceWidth=width;
            if(Selection is { } s && s.Length<2) throw new MeasurementUnavailable("参考半径至少 2 px。");
            _validSettings=true;
            Apply.IsEnabled=Selection.HasValue && !Surface.Picking;
            Notice.SetResourceReference(TextBlock.ForegroundProperty,"MutedBrush");
            Notice.Text=Selection==null ? "沿橙色箭头找边。橙色方块调整范围，紫色方块调整宽度。" : "正在试测…";
            if(Selection!=null) _radialTimer.Start();
        }
        catch(MeasurementUnavailable ex) { RadialMiss(ex.Message); }
        Surface.InvalidateVisual();
    }

    private void RadialMiss(string why)
    {
        Notice.SetResourceReference(TextBlock.ForegroundProperty,"DangerBrush");
        Notice.Text="未检 · "+why;
    }

    internal void PreviewDiameter()
    {
        _radialTimer.Stop();
        if(_diameter==null || _engine==null || !_validSettings || Selection is not { } line || _input==null) return;
        try
        {
            var settings=_diameter.ToolSettings;
            foreach(var item in RadialSettings) settings[item.Key]=item.Value;
            settings["centerMode"]="指定圆心";
            settings["centerX"]=N(line.A.X);settings["centerY"]=N(line.A.Y);
            settings["referenceRadius"]=N(line.Length);
            // 只试测图像上的几何特征。正式公差和单位仍由流程节点判定。
            settings["limits"]="只输出试算";
            if(_diameter.Inputs.Count>0) { RadialMiss("本节点有上游输入。请在流程中复测。");return; }
            using var context=new FlowRunContext();
            var measured=PrecisionInspection.Run(_engine,_diameter,context,_camera,_input,_source,default);
            using var frame=measured.Frame;
            if(frame.Result!.IsUndetected) { RadialMiss(frame.Result.Summary);return; }
            Surface.FittedReference=ReadCircle(measured.Values["circleXY"],"拟合圆");
            Notice.SetResourceReference(TextBlock.ForegroundProperty,"AccentBrush");
            Notice.Text="试测 · "+frame.Result.Summary+"   绿圈为拟合圆，蓝圈为参考范围。";
        }
        catch(Exception ex) { RadialMiss(ex.Message); }
        finally { Surface.InvalidateVisual(); }
    }
}
