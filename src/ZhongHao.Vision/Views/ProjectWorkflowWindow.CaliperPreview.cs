using System.Windows.Threading;
using LocVision.Imaging;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;
using K=ZhongHao.Vision.Models.FlowNodeKind;

namespace ZhongHao.Vision.Views;

public partial class ProjectWorkflowWindow
{
    private sealed record DrawingImage(string Camera,string Source,VisionObject Input);
    private readonly Dictionary<(string Flow,string Node),DrawingImage> _drawings=[];
    private readonly HashSet<(string Flow,string Node)> _modifiedCalipers=[];
    private readonly DispatcherTimer _measureTimer=new() { Interval=TimeSpan.FromMilliseconds(115) };
    private bool _watchSelectedOutput;
    private static bool HasImageOutput(FlowNode n)=>FlowNode.UsesCamera(n.Kind) &&
        SplitFlowTools.Family(n.Kind) is not (K.SaveImage or K.ImageStatistics or K.PartRecord or K.PartCapture);

    private Action? AdjustmentFor(FlowNode n)=>IsMeasureNode(n) && _nodeShortcut!=null ?
        ()=>{ if(CanEdit && _selection==n) _nodeShortcut?.Invoke(); } : null;

    private bool IsMeasureNode(FlowNode n)=>CaliperPlan.For(n.Kind)!=null || ProfileCalipers.Supported(n.Kind) ||
        n.Kind is K.ProfileAxis or K.LocateOuterCircle or K.LocateBore or K.InnerDiameter or K.OuterDiameter ||
        n.Kind==K.InspectionTool && CaliperPlan.For(BoundSearchTool(n)?.Type)!=null;
    private void RememberDrawing(FlowNode n,VisionObject displayed,string source)
    {
        if(_currentFlow==null || _selection!=n || UsesReferenceImage(n)) return;
        var key=(_currentFlow.Id,n.Id);
        if(_drawings.Remove(key,out var previous)) previous.Input.Dispose();
        // 只在此次调参会话中借用图像；帧更新和退出时主动释放。
        while(_drawings.Count>=12)
        {
            var first=_drawings.First();
            _drawings.Remove(first.Key);
            first.Value.Input.Dispose();
        }
        _drawings[key]=new(n.CameraId,source,displayed.CopyObj(1,1));
    }

    private void ClearMeasurements(string? camera=null)
    {
        _measureTimer.Stop();
        foreach(var key in _drawings.Where(p=>camera==null || camera==p.Value.Camera).Select(p=>p.Key).ToArray())
        {
            _drawings[key].Input.Dispose();
            _drawings.Remove(key);
        }
        if(camera==null)
        {
            _modifiedCalipers.Clear();
            RunImagePanel.LeaveFocus();
        }
    }

    private void EditedMeasurement(FlowNode n,bool defer=false)
    {
        if(_currentFlow==null || _selection!=n || !IsMeasureNode(n)) return;
        var key=(_currentFlow.Id,n.Id);
        _modifiedCalipers.Add(key);
        if(_events.Remove(key)) { RefreshNodeOutput(); UpdateCards(); }
        _measureTimer.Stop();
        if(!defer) DisplayNodeImage(n);
        else
        {
            _measureTimer.Tick-=MeasureTimer_Tick;
            _measureTimer.Tick+=MeasureTimer_Tick;
            _measureTimer.Start();
        }
    }

    private void MeasureTimer_Tick(object? sender,EventArgs e)
    {
        _measureTimer.Stop();
        if(_selection is { } node && IsMeasureNode(node) && CanEdit && IsLoaded) DisplayNodeImage(node);
    }

    // 仅读取该节点的图像和参数，不执行上游、不触发设备、不累计数量、不写流程变量。
    private void DisplayNodeImage(FlowNode? n)
    {
        _measureTimer.Stop();
        _watchSelectedOutput=false;
        if(n==null || _currentFlow is not { } flow)
        {
            RunImagePanel.LeaveFocus();
            return;
        }
        var key=(flow.Id,n.Id);
        var adjust=AdjustmentFor(n);
        _events.TryGetValue(key,out var step);
        string cameraId=ProjectWorkflowRunner.HasInput(n,"cameraId") ? "" : n.CameraId;
        // 直接查看执行时保留的结果。禁止为回看而重新采集、保存、触发通信或执行脚本。
        bool changed=_modifiedCalipers.Contains(key) || _restoringHistory && IsMeasureNode(n);
        if(!changed && step?.ConfigurationError!=true &&
            RunImagePanel.FocusResult(flow.Id,n.Id,cameraId,adjust,step?.StepId ?? 0))
        {
            _watchSelectedOutput=true;
            return;
        }
        if(!HasImageOutput(n)) { RunImagePanel.LeaveFocus(); return; }
        _watchSelectedOutput=true;
        if(!IsMeasureNode(n) || !CanEdit || _running!=null || !changed && (step!=null || _events.Keys.Any(k=>k.Item1==flow.Id)))
        {
            bool failed=step?.Judgement==FlowJudgement.Undetected || step?.ConfigurationError==true;
            string note=failed ? step!.Message : step is { ElapsedMs:null } && (_running!=null || _viewModel.IsBusy)
                ? "正在执行，等待本节点的图像。" : step==null ? "本轮尚未执行此节点，请先运行流程。" : "本节点本次没有可显示的图像。";
            RunImagePanel.FocusTrial(flow.Id,n.Id,NodeTitle(n),n.CameraId,"",null,note,failed,adjust,notice:true);
            return;
        }
        var camera=_viewModel.Cameras.FirstOrDefault(c=>c.Id==n.CameraId);
        void Missing(string text)=>RunImagePanel.FocusTrial(flow.Id,n.Id,NodeTitle(n),n.CameraId,"",null,text,true,adjust);
        if(camera==null) { Missing("请先绑定相机。"); return; }
        try
        {
            bool manual=CaliperPlan.For(n.Kind)!=null;
            bool blankGuide=string.IsNullOrWhiteSpace(n.ToolSettings.GetValueOrDefault("guide"));
            if(manual && blankGuide && n.Kind!=K.LineCaliper && !LinkedSetting(n,"guide"))
            { Missing("请先在图像上画卡尺。");return; }
            var spec=ProjectFlowToolCatalog.Find(n.Kind);
            if(n.Inputs.Count>0 || spec?.Parameters.Any(p=>LinkedSetting(n,p.Key))==true)
            { Missing("参数来自上游，请试跑流程后查看此节点。");return; }
            using var image=DrawingFrame(n,camera,out string source);
            if(image==null) { Missing("没有当前相机的可用底图，请先取图或选择底图。");return; }
            using var context=new FlowRunContext();
            using var frame=Preview(image,source,context,out string note);
            bool missed=frame.Result?.IsUndetected==true || ProfileCalipers.Enabled(n) &&
                !(ProfileCalipers.Has(n,false) && ProfileCalipers.Has(n,true));
            if(frame.Result is { IsOk:false,IsUndetected:false }) note="NG · "+note;
            RunImagePanel.FocusTrial(flow.Id,n.Id,NodeTitle(n),camera.Id,source,frame,note,missed,adjust);
        }
        catch(Exception ex) { Missing(ex.Message); }

        InspectionFrame Preview(VisionObject input,string source,FlowRunContext context,out string detail)
        {
            if(n.Kind==K.InspectionTool && BoundSearchTool(n) is { } original)
            {
                var tool=PositionBinding.Stored<RoiSettings>(n,PositionBinding.Box) is { } box
                    ? CaliperPlan.Override(original,box,PositionBinding.Stored<Dictionary<string,string>>(n,CaliperPlan.NodeKey))
                    : original.InFixedImage();
                if(ReferenceEquals(tool.Roi,original.Roi) && original.UseTemplateAlignment && !UsesReferenceImage(n)
                    && PositionBinding.Selected(n)!=PositionBinding.Fixed)
                    throw new MeasurementUnavailable("请先试跑定位与工位工具，或单独画本节点卡尺。");
                var frame=_viewModel.Engine.InspectProjectTool(input,source,camera,tool,null,false,new Dictionary<string,ToolRunResult>());
                detail=frame.Result!.Summary;
                return frame;
            }
            if(RegionMeasurements.Handles(n.Kind))
            {
                var reading=RegionMeasurements.Run(n,context,camera,input,_viewModel.Engine,source,default);
                detail=reading.Detail;
                return reading.Frame;
            }
            if(ProfileCalipers.Enabled(n) && (!ProfileCalipers.Has(n,false) || !ProfileCalipers.Has(n,true)))
            {
                bool second=ProfileCalipers.Has(n,true);
                var plan=ProfileCalipers.Get(n,second)!;
                var tool=new VisionToolConfig { Id=n.Id,Name=n.Name,Type="FindLine",UseTemplateAlignment=false,
                    Roi=plan.ToRoi(),Parameters=plan.Parameters() };
                var single=_viewModel.Engine.InspectProjectTool(input,source,camera,tool,null,false,new Dictionary<string,ToolRunResult>());
                detail="还需另一组卡尺 · "+single.Result!.Summary;
                return single;
            }
            if(!PrecisionInspection.Handles(n.Kind)) throw new MeasurementUnavailable("请先选择工位工具。");
            var measured=PrecisionInspection.Run(_viewModel.Engine,n,context,camera,input,source,default);
            detail=measured.Frame.Result!.Summary;
            return measured.Frame;
        }
    }
}
