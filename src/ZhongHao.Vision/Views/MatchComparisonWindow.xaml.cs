using System.IO;
using System.Windows;
using System.Windows.Controls;
using LocVision.Imaging;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Views;

public partial class MatchComparisonWindow : Window
{
    internal sealed record Trial(int Tolerance,int Current,InspectionFrame Frame)
    {
        private ToolRunResult Run=>Frame.Result!.ToolResults[0];
        public string Label=>Tolerance+" px"+(Current==Tolerance ? " *" : "");
        public bool Accepted=>Run.IsOk;
        public bool Candidate=>!Accepted && Frame.Overlays.Count>0;
        public string Score=>Run.Score>0 || Accepted ? Run.Score.ToString("F4") : "—";
        public string Angle=>Accepted || Candidate ? Run.Angle.ToString("F1") : "—";
        internal double Degrees=>Run.Angle;
        public string Time=>Run.ElapsedMs?.ToString("F1") ?? "—";
        public string State=>Accepted ? "达标" : Candidate ? "分数低" : Run.ValueText=="匹配超时" ? "超时" : "未找到";
        internal string Detail=>Run.Detail;
        internal string Position=>Accepted || Candidate
            ? $"{(Accepted ? "定位" : "仅预览")}   X {Run.CenterColumn:0.0}   Y {Run.CenterRow:0.0}   ·   角度 {Run.Angle:0.00}°   ·   {Tolerance} px"
            : "无有效位置";
    }

    private readonly CameraProfile _draft;
    private readonly WorkflowInspectionEngine _engine;
    private readonly VisionObject _original;
    private readonly string _source;
    private readonly int _current;
    private readonly bool _defaultFallback;
    private sealed record SearchRange(string Name,double Start,double Span)
    {
        public override string ToString()=>Name;
    }
    private string[] _paths=[];
    private int _initial=-1, _index=-1;
    internal double AngleStart=>_draft.Template.AngleStart;
    internal double AngleExtent=>_draft.Template.AngleExtent;
    internal void SetSamples(string[] paths,int index)
    {
        if(paths.Length<2 || index<0 || index>=paths.Length) return;
        _paths=paths;
        _initial=_index=index;
        Index.Text=$"{index+1} / {paths.Length}";
        Samples.Visibility=Visibility.Visible;
    }
    private ImageSurface? _window;
    private bool _closed,_outdated;
    internal bool Running { get; private set; }
    internal int? ChosenTolerance { get; private set; }
    internal bool Refine=>_draft.Template.RefineOnMiss;
    internal bool Fallback=>_draft.Template.FallbackToFullAngle;

    internal MatchComparisonWindow(WorkflowInspectionEngine engine,CameraProfile draft,VisionObject image,string source)
    {
        InitializeComponent();
        _engine=engine;
        _draft=draft;
        _source=source;
        var config=draft.Template;
        _current=config.ContourTolerance;
        _defaultFallback=config.FallbackToFullAngle;
        _original=image.CopyObj(1,1);
        TitleText.Text=$"{draft.Name}   ·   最低分数 {config.MinScore:0.####}";
        SourceText.Text=Path.GetFileName(source)+"    ·    只做定位，不写检测记录";
        SourceText.ToolTip=source;
        Angles.ItemsSource=new SearchRange[] {
            new($"相机当前 · {config.AngleStart:0.##}° 到 {config.AngleStart+config.AngleExtent:0.##}°",config.AngleStart,config.AngleExtent),
            new("任意方向 · 全角度",-180,360),
            new("正向 · 0° ± 15°",-15,30),new("正向 · 0° ± 45°",-45,90),
            new("侧向 · 90° ± 15°",75,30),new("侧向 · −90° ± 15°",-105,30),
            new("反向 · 180° ± 15°",165,30),new("反向 · 180° ± 45°",135,90)
        };
        Angles.SelectedIndex=0;
        ExtraRefine.IsChecked=config.RefineOnMiss;
        ExtraAngle.IsChecked=config.FallbackToFullAngle;
        ExtraAngle.Visibility=config.AngleExtent>=360 ? Visibility.Collapsed : Visibility.Visible;
        ImageDisplayHelper.Attach(View,Draw);
        ContentRendered+=Start;
        Closed+=(_,_)=>{ _closed=true;ReleaseRows();_original.Dispose(); };
    }

    private async void Start(object? sender,EventArgs e)
    {
        ContentRendered-=Start;
        await CompareAsync();
    }

    private void ReleaseRows()
    {
        foreach(Trial row in Trials.Items) row.Frame.Dispose();
        Trials.Items.Clear();
    }

    private void Angles_Changed(object sender,SelectionChangedEventArgs e)
    {
        if(Angles.SelectedItem is not SearchRange range) return;
        var config=_draft.Template;
        string search=config.SearchMargin>0 ? $"位置限制 ±{config.SearchMargin} px" : "全图搜索";
        string time=config.MatchBudgetMs==0 ? "不限时" : $"每次上限 {config.MatchBudgetMs} ms";
        Rules.Text=$"{search}   ·   {time}   ·   * 为当前容差";
        ExtraAngle.Visibility=range.Span>=360 ? Visibility.Collapsed : Visibility.Visible;
        ExtraAngle.IsChecked=Angles.SelectedIndex==0 && _defaultFallback;
        if(IsLoaded) Setting_Click(sender,e);
    }

    private async Task CompareAsync(int direction=0)
    {
        if(Running || _closed) return;
        Running=true;
        Apply.IsEnabled=ExtraRefine.IsEnabled=ExtraAngle.IsEnabled=Retry.IsEnabled=Angles.IsEnabled=Next.IsEnabled=Previous.IsEnabled=false;
        _outdated=false;
        int? previous=(Trials.SelectedItem as Trial)?.Tolerance;
        var range=(SearchRange)Angles.SelectedItem;
        _draft.Template.AngleStart=range.Start;
        _draft.Template.AngleExtent=range.Span;
        _draft.Template.RefineOnMiss=ExtraRefine.IsChecked==true;
        _draft.Template.FallbackToFullAngle=ExtraAngle.IsChecked==true;
        if(direction!=0 && _paths.Length>0) _index=(_index+direction+_paths.Length)%_paths.Length;
        string source=_index==_initial ? _source : _paths[_index];
        Index.Text=$"{_index+1} / {_paths.Length}";
        SourceText.Text=Path.GetFileName(source)+"    ·    只做定位，不写检测记录";
        SourceText.ToolTip=source;
        ReleaseRows();
        Ambiguity.Visibility=Direction.Visibility=Visibility.Collapsed;
        Position.Text=Detail.Text="";
        var choices=new[] {0,2,4,8,16,24,32,_current}.Distinct().Order().ToArray();
        try
        {
            View.Visibility=Visibility.Hidden;
            Feedback.Text="正在读图…";
            using var image=_index==_initial ? _original.CopyObj(1,1) : await Task.Run(()=>_engine.LoadImage(source));
            if(_closed) return;
            if(direction!=0) ImageDisplayHelper.ResetFit(_window);
            foreach(int value in choices)
            {
                Feedback.Text=$"正在试匹配   {Trials.Items.Count+1} / {choices.Length}    ·    容差 {value} px";
                _draft.Template.ContourTolerance=value;
                var frame=await Task.Run(()=>_engine.PreviewTemplateMatch(image,source,_draft));
                if(_closed) { frame.Dispose();return; }
                View.Visibility=Visibility.Visible;
                Trials.Items.Add(new Trial(value,_current,frame));
                if(Trials.SelectedIndex<0) Trials.SelectedIndex=0;
            }
            var rows=Trials.Items.Cast<Trial>().ToArray();
            var angles=rows.Where(r=>r.Accepted || r.Candidate).Select(r=>r.Degrees).ToArray();
            if(angles.Any(a=>angles.Any(b=>Math.Abs(Math.IEEERemainder(a-b,360))>=150)))
                Ambiguity.Visibility=Visibility.Visible;
            var first=rows.FirstOrDefault(r=>r.Accepted);
            // 切换样图时保留选中档位，即使该档未达标，也让操作员看见实际失配。
            Trials.SelectedItem=rows.FirstOrDefault(r=>r.Tolerance==previous) ?? first ?? rows.OrderByDescending(r=>r.Frame.Result!.Score).First();
            Feedback.Text=first!=null ? $"本图最小达标容差为 {first.Tolerance} px。请核对轮廓后再采用。"
                : "各档均未达标。请核对搜索角度、位置限制、图像通道及模板选区。";
        }
        catch(Exception ex)
        {
            _outdated=true;
            if(!_closed) Feedback.Text="试匹配失败。"+ex.Message;
        }
        finally
        {
            Running=false;
            if(!_closed) { ExtraRefine.IsEnabled=ExtraAngle.IsEnabled=Retry.IsEnabled=Angles.IsEnabled=Next.IsEnabled=Previous.IsEnabled=true;Draw(); }
        }
    }

    private void Draw()
    {
        if(_closed) return;
        var trial=Trials.SelectedItem as Trial;
        Apply.IsEnabled=!Running && !_outdated && trial is { Accepted:true };
        if(trial==null || _outdated) return;
        Position.Text=trial.Position;
        Detail.Text=trial.Detail;
        Direction.Visibility=trial.Accepted || trial.Candidate ? Visibility.Visible : Visibility.Collapsed;
        DirectionRotation.Angle=-trial.Degrees;
        Apply.Content=Angles.SelectedIndex==0 ? $"采用 {trial.Tolerance} px 和重试设置" : $"采用 {trial.Tolerance} px、角度和重试设置";
        if(_window==null) return;
        try { ImageDisplayHelper.Display(_window,trial.Frame,cleanOriginal:ShowContour.IsChecked!=true,hideJudgement:true); }
        catch(VisionException ex) { Feedback.Text="显示轮廓失败。"+ex.Message; }
    }

    private void View_Ready(object sender,EventArgs e) { _window=View.Surface;Draw(); }
    private void Trial_Changed(object sender,SelectionChangedEventArgs e)=>Draw();
    private void Contour_Click(object sender,RoutedEventArgs e)=>Draw();
    private void Fit_Click(object sender,RoutedEventArgs e) { ImageDisplayHelper.ResetFit(_window);Draw(); }
    private void Setting_Click(object sender,RoutedEventArgs e)
    {
        _outdated=true;
        Apply.IsEnabled=false;
        Feedback.Text="设置已改变，请点「重新比较」查看新的定位结果。";
    }
    private async void Previous_Click(object sender,RoutedEventArgs e)=>await CompareAsync(-1);
    private async void Next_Click(object sender,RoutedEventArgs e)=>await CompareAsync(1);
    private async void Retry_Click(object sender,RoutedEventArgs e)=>await CompareAsync();
    private void Apply_Click(object sender,RoutedEventArgs e)
    {
        if(!Apply.IsEnabled || Trials.SelectedItem is not Trial { Accepted:true } row) return;
        ChosenTolerance=row.Tolerance;
        DialogResult=true;
    }
    private void Close_Click(object sender,RoutedEventArgs e)=>Close();
}
