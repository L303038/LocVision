using System.Windows;
using System.Windows.Input;
using LocVision.Imaging;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;
using K=ZhongHao.Vision.Models.FlowNodeKind;

namespace ZhongHao.Vision.Views;

public partial class ProjectImagePanel
{
    // 调参试测是只读视图。它不进入运行阶段表、图层、工位记录或可绑定的测量输出。
    private NodeChoice? _trial;
    private NodeChoice? _focusedStage;
    private NodeChoice? _previousStage;
    private ProjectImageViewMode _previousMode;
    private bool _changingFocus;
    private Action? _adjust;
    internal bool IsTrial=>_trial!=null && NodeSelector.SelectedItem==_trial;
    internal string FocusMessage=>MeasureState.Text;
    internal event Action? UserChangedView;

    private static ProjectImageViewMode ResultView(StageImages? image)
    {
        if(image==null || image.Missed) return ProjectImageViewMode.NodeOverlay;
        // 二值化、滤波等的 OverlayBase 是处理前的参考图。点节点时必须直接取本步输出。
        if(image.Kind is { } kind)
        {
            var family=SplitFlowTools.Family(kind);
            if(family is K.ImageChannel or K.ImageFilter or K.ImageCrop or K.ImageThreshold or K.ImageMorphology
                or K.PositionCorrection or K.ImageSource or K.SaveInspectionView) return ProjectImageViewMode.Processed;
            if(image.Region!=null && (image.IsBlob || family is K.PointRegion or K.ConnectedRegions or K.RegionInference or K.RegionAreaFilter
                or K.RegionOverlap or K.RegionCrop or K.RegionClassify or K.AnnularBand ||
                RegionMeasurements.Handles(kind) && RegionMeasurements.ProvidesRegion(kind)))
                return ProjectImageViewMode.Region;
        }
        if(image.Overlays.Count!=0) return ProjectImageViewMode.NodeOverlay;
        return image.Region!=null ? ProjectImageViewMode.Region : ProjectImageViewMode.Processed;
    }

    private NodeChoice? Recent(string flow,string node,string camera,long step=0)
    {
        // 被动子流程被多个主动流程调用时，运行节点使用“根流程/子流程”标识。
        return _stages.Values.Where(c=>c.Key is { } k && k.NodeId==node &&
            (k.FlowId==flow || k.FlowId.EndsWith("/"+flow,StringComparison.Ordinal)) &&
            c.Images is { } stage && (camera.Length==0 || stage.CameraId==camera) && (step==0 || stage.StepId==step)).MaxBy(c=>c.LastUpdated);
    }

    private bool Superseded(NodeChoice stage) => stage.Images is { } image && (image.Expired || image.AcquisitionSource==null &&
        _stages.Values.Any(c=>c.LastUpdated>stage.LastUpdated && c.Images is { } other &&
            c.Key?.FlowId==stage.Key?.FlowId && other.CameraId==image.CameraId && other.AcquisitionId!=image.AcquisitionId));

    internal bool FocusResult(string flow,string node,string camera,Action? edit=null,long step=0)
    {
        var stage=Recent(flow,node,camera,step);
        if(stage?.Images==null || Superseded(stage)) return false;
        FocusStage(stage,edit);
        return true;
    }

    internal void FocusTrial(string flow,string node,string title,string camera,string source,InspectionFrame? frame,
        string message,bool missed,Action? edit,bool notice=false)
    {
        var item=new NodeChoice(new(flow,node),(notice ? "" : "试测 · ")+title){ IsNotice=notice };
        if(frame!=null) item.ReplaceImages(new StageImages(new ProjectImageUpdate(flow,"",node,title,source,
            frame,frame.Original,null,CameraId:camera)));
        item.TrialInfo=message;
        item.TrialMissed=missed;
        RemoveTrial();
        _trial=item;
        _choices.Add(item);
        FocusStage(item,edit);
    }

    private void FocusStage(NodeChoice item,Action? edit)
    {
        if(_disposed) return;
        if(_focusedStage==null)
        {
            _previousStage=NodeSelector.SelectedItem as NodeChoice;
            _previousMode=ModeSelector.SelectedValue is ProjectImageViewMode current ? current : ProjectImageViewMode.Overlay;
        }
        _adjust=edit;
        _focusedStage=item;
        _changingFocus=true;
        try
        {
            if(!ReferenceEquals(item,_trial)) RemoveTrial();
            var before=_shownSize;
            NodeSelector.SelectedItem=item;
            ModeSelector.SelectedValue=ResultView(item.Images);
            if(before!=null) _fitRequested=false;
            DrawSelected();
        }
        finally { _changingFocus=false; }
    }

    private void RemoveTrial()
    {
        if(_trial is not { } remove) return;
        _trial=null;
        bool changing=_changingFocus;
        _changingFocus=true;
        try
        {
            if(NodeSelector.SelectedItem==remove) NodeSelector.SelectedItem=_follow;
            _choices.Remove(remove);
            ReleaseStage(remove);
        }
        finally { _changingFocus=changing; }
    }

    internal void LeaveFocus(bool restore=true)
    {
        if(_disposed || _focusedStage==null && _trial==null) return;
        _changingFocus=true;
        try
        {
            if(restore && NodeSelector.SelectedItem==_focusedStage)
            {
                NodeSelector.SelectedItem=_previousStage!=null && _choices.Contains(_previousStage) ? _previousStage : _follow;
                ModeSelector.SelectedValue=_previousMode;
            }
            _adjust=null; _focusedStage=null; _previousStage=null;
            RemoveTrial();
            QueueRedraw();
        }
        finally { _changingFocus=false; }
    }

    private void ShowMeasurementState(NodeChoice? choice,ProjectImageViewMode mode)
    {
        var stage=choice?.Images;
        bool trial=choice!=null && choice==_trial;
        bool focus=choice!=null && choice==_focusedStage;
        bool failed=trial ? choice!.TrialMissed : stage?.Missed==true;
        string note=trial ? choice!.TrialInfo : stage?.ResultCaption ?? "";
        bool visible=trial || focus || failed;
        MeasureBar.Visibility=visible ? Visibility.Visible : Visibility.Collapsed;
        AdjustCaliper.Visibility=focus && _adjust!=null ? Visibility.Visible : Visibility.Collapsed;
        ToggleToolMask.Visibility=focus && stage is { HasToolRegion:true,Region:not null,Expired:false,Missed:false } ?
            Visibility.Visible : Visibility.Collapsed;
        ToggleToolMask.Content=mode==ProjectImageViewMode.Region ? "看标记" : "区域图";
        if(stage?.Expired==true) note="新一轮采集，此节点尚无输出。";
        MeasureState.Text=!visible ? "" : (trial && choice?.IsNotice!=true ? "试测 · " : "")+(failed ? "未检 · " : "")+
            (note.Length>0 ? note : failed ? "本节点未获得有效结果" : mode==ProjectImageViewMode.NodeOverlay ? "已显示本节点标记" : "已显示本节点输出");
        MeasureState.ToolTip=MeasureState.Text;
        MeasureState.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty,
            failed || stage?.Rejected==true ? "DangerBrush" : "AccentBrush");
    }

    private void ToggleToolMask_Click(object sender,RoutedEventArgs e)
    {
        if(CurrentAnchor()?.Images is not { HasToolRegion:true,Region:not null,Expired:false,Missed:false }) return;
        ModeSelector.SelectedValue=ModeSelector.SelectedValue is ProjectImageViewMode.Region
            ? ProjectImageViewMode.NodeOverlay : ProjectImageViewMode.Region;
        _fitRequested=_shownSize==null;
        DrawSelected();
    }

    private void CompareSource_Click(object sender,RoutedEventArgs e)
    {
        if(CurrentAnchor()?.Images is not { Raw:not null } stage) return;
        bool restore=ModeSelector.SelectedValue is ProjectImageViewMode.Raw;
        ModeSelector.SelectedValue=restore ? ResultView(stage) : ProjectImageViewMode.Raw;
        _fitRequested=_shownSize==null;
        DrawSelected();
    }

    private void AdjustCaliper_Click(object sender,RoutedEventArgs e)=>_adjust?.Invoke();
    private void ReturnToLive_Click(object sender,RoutedEventArgs e)
    {
        UserChangedView?.Invoke();
        LeaveFocus();
        NodeSelector.SelectedItem=_follow;
        ModeSelector.SelectedValue=ProjectImageViewMode.Overlay;
    }
    private void Image_DoubleClick(object sender,MouseButtonEventArgs e)
    {
        if(e.ClickCount!=2 || !AdjustCaliper.IsEnabled || _adjust==null || _focusedStage!=NodeSelector.SelectedItem) return;
        e.Handled=true; _adjust.Invoke();
    }
}
