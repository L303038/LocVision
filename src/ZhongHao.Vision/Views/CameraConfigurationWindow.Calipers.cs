using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;
namespace ZhongHao.Vision.Views;

public partial class CameraConfigurationWindow
{
    private InspectionFrame? _trialFrame;
    private InspectionFrame? _baseFrame;
    private InspectionFrame? _observedFrame;
    private InspectionFrame? _focusedBinary;
    private bool _preferMask;
    internal LocVision.Imaging.VisionObject? FocusedMask => _preferMask ? _focusedBinary?.Original : null;
    private static bool PreferMask(VisionToolConfig t)=>t.Family=="BlobArea" || VisionToolCatalog.IsDefectTool(t.Type);
    private VisionToolConfig? _focusedTool;
    private int _trialVersion;
    private bool _selecting;
    private bool _loadingTrial;
    private string _trialError="";
    private readonly HashSet<string> _changedTools=new(StringComparer.Ordinal);
    internal string? FocusedToolId=>_focusedTool?.Id;
    internal int FocusedMarkCount=>(_trialFrame ?? _baseFrame)?.Overlays.Count(o=>o.ToolId==FocusedToolId) ?? 0;

    private void ClearToolFocus()
    {
        _trialVersion++;
        _focusedBinary?.Dispose(); _focusedBinary=null;
        _preferMask=false;
        _focusedTool=null;
        _baseFrame=null;
        _trialFrame?.Dispose(); _trialFrame=null;
        _loadingTrial=false; _trialError="";
    }

    private static bool IsCaliper(VisionToolConfig? t)=>CaliperPlan.For(t?.Type)!=null || t?.Type=="FindCircle";

    private void SelectCaliper_Click(object sender,MouseButtonEventArgs args)
    {
        var origin=args.OriginalSource as DependencyObject;
        if(FindParent<System.Windows.Controls.Primitives.ButtonBase>(origin)!=null) return;
        if(FindParent<ListBoxItem>(origin)?.DataContext is not VisionToolConfig tool) return;
        if(_focusedTool!=tool) FocusCameraTool(tool);
    }

    private void ToolSelection_Changed(object sender,SelectionChangedEventArgs e)
    {
        if(_selecting || _viewModel==null || !IsLoaded || !ReferenceEquals(e.OriginalSource,ToolList)) return;
        FocusCameraTool(ToolList.SelectedItem as VisionToolConfig);
    }

    private void ResultTool_Click(object sender,MouseButtonEventArgs args)
    {
        if(FindParent<DataGridRow>(args.OriginalSource as DependencyObject)?.Item is not ToolRunResult r) return;
        var item=_viewModel.CurrentCamera.Tools.FirstOrDefault(t=>t.Id==r.ToolId);
        _selecting=true;
        try
        {
            if(item!=null) { ToolList.SelectedItem=item; ToolList.ScrollIntoView(item); }
        }
        finally { _selecting=false; }
        FocusCameraTool(item ?? new VisionToolConfig{Id=r.ToolId,Name=r.ToolName,Type=r.ToolType},record:true);
    }

    private void ReturnAll_Click(object sender,RoutedEventArgs e)
    {
        ClearToolFocus();
        DisplayRight(_viewModel.CurrentFrame);
    }

    private void EditFocused_Click(object sender,MouseButtonEventArgs e)
    {
        if(e.ClickCount!=2 || !_viewModel.CanChangeProductRecipe || _focusedTool is not { } selected ||
            !_viewModel.CurrentCamera.Tools.Contains(selected)) return;
        e.Handled=true;
        OpenToolEditor(selected);
    }

    internal async void FocusCameraTool(VisionToolConfig? selected,bool record=false)
    {
        ClearToolFocus();
        var image=_viewModel.CurrentFrame;
        if(selected==null || image?.Original==null || image.CameraId!=_viewModel.CurrentCamera.Id)
        {
            DisplayRight(image);
            return;
        }
        int version=_trialVersion;
        _baseFrame=image;_focusedTool=selected;
        var output=image.Result?.ToolResults.FirstOrDefault(t=>t.ToolId==selected.Id);
        var template=image.Result?.ToolResults.FirstOrDefault(t=>t.ToolType=="ShapeMatch");
        bool original=output!=null && (record || !_changedTools.Contains(selected.Id));
        _preferMask=PreferMask(selected);
        if(!IsCaliper(selected))
        {
            if(SelectedChannel!=null) ChannelPreviewBox.SelectedValue=ChannelPreviewChoice.ResultId;
            if(output==null) _trialError=template is { IsOk:false } ? "模板定位失败，本帧未检。" : "本帧未执行此工具。";
            else if(!original) _trialError="参数已更改，请重新运行相机检测。";
            DisplayRight(image);
            return;
        }
        _loadingTrial=!original;
        if(SelectedChannel!=null) ChannelPreviewBox.SelectedValue=ChannelPreviewChoice.ResultId;
        if(original || record || !_viewModel.CanChangeProductRecipe || template is { IsOk:false })
        {
            _loadingTrial=false;
            if(output==null) _trialError=template is { IsOk:false } ? "模板定位失败，本帧未检。" : "本帧未执行此工具。";
            else if(output.IsOk && !image.Overlays.Any(o=>o.ToolId==selected.Id)) _trialError="本记录未保留完整标记，点击工具链试测。";
            if(_trialError!="" && original && !record && _viewModel.CanChangeProductRecipe)
            { _trialError=""; _loadingTrial=true; }
            else { DisplayRight(image);return; }
        }
        DisplayRight(image);
        // 调参后或只有底图时，仅试测被点选的卡尺。以请求编号和图像引用拒绝迟到的结果。
        InspectionFrame? trial=null;
        try
        {
            using var preview=image.Original.CopyObj(1,1);
            var camera=_viewModel.CreateCameraDraft();
            trial=await Task.Run(()=>
            {
                using var engine=new WorkflowInspectionEngine();
                return engine.Inspect(preview,"卡尺试测",camera,selected.Id,showToolRoi:true);
            });
            if(version!=_trialVersion || _viewModel.CurrentFrame!=image || !IsLoaded) return;
            if(trial.Result?.ToolResults.Any(r=>r.ToolType=="ShapeMatch" && !r.IsOk)==true)
                _trialError="模板定位失败，本帧未检。";
            else { _trialFrame=trial; trial=null; }
        }
        catch(Exception ex) { if(version==_trialVersion) _trialError="未检 · "+ex.Message; }
        finally
        {
            trial?.Dispose();
            if(version==_trialVersion && IsLoaded)
            {
                _loadingTrial=false;
                DisplayRight(_viewModel.CurrentFrame);
            }
        }
    }

    private bool DrawFocused(InspectionFrame? image)
    {
        if(_focusedTool is not { } tool || image?.Original==null || _baseFrame!=image || SelectedChannel!=null)
        {
            AllMarks.Visibility=Visibility.Collapsed;
            return false;
        }
        var frame=_trialFrame ?? image;
        var result=frame.Result?.ToolResults.FirstOrDefault(t=>t.ToolId==tool.Id);
        bool ready=!_loadingTrial && _trialError=="" && result!=null;
        bool hasMask=ready && frame.ToolRegions?.ContainsKey(tool.Id)==true;
        if(hasMask && _preferMask && _focusedBinary==null)
        {
            try
            {
                if(frame.MakeToolMask(tool.Id) is { } mask)
                    _focusedBinary=new InspectionFrame { Original=mask,Width=frame.Width,Height=frame.Height };
            }
            catch(LocVision.Imaging.VisionException ex)
            {
                _preferMask=false;
                AppLog.Warning("区域图显示失败。"+ex.Message);
            }
        }
        bool maskVisible=hasMask && FocusedMask!=null;
        string label=_loadingTrial ? "试测中" : _trialError!="" ? "未检" : result?.Status ?? "未检";
        if(_trialFrame!=null) label="试测 "+label;
        string warning=_trialFrame==null ? "" : !tool.Enabled ? "当前工具未启用。" :
            !_viewModel.CurrentCamera.RunVisionTools ? "当前仅试测。请勾选「固定位置检测」或启用模板以参加单检。" : "";
        DetectionResultHeading.Visibility=Visibility.Collapsed;
        BinaryButton.Visibility=hasMask ? Visibility.Visible : Visibility.Collapsed;
        BinaryButton.IsEnabled=hasMask;
        BinaryButton.Content=maskVisible ? "看标记" : "区域图";
        ChannelPreviewHeading.Visibility=AllMarks.Visibility=Visibility.Visible;
        var mode=maskVisible ? " · 区域图" : "";
        ChannelPreviewHeading.Text=label+" · "+tool.Name+mode+(warning=="" ? "" : "（仅试测）");
        ChannelPreviewHeading.ToolTip=_trialError!="" ? _trialError : (result?.Detail ?? tool.Name)+"\n"+warning+(_viewModel.CurrentCamera.Tools.Contains(tool) ? "双击结果图可调参。" : "")+"点「全部」回到检测结果。";
        ChannelPreviewHeading.SetResourceReference(TextBlock.ForegroundProperty,ready && result!.IsOk || _loadingTrial ? "AccentBrush" : "DangerBrush");
        if(_resultWindow!=null)
        {
            if(maskVisible) ImageDisplayHelper.Display(_resultWindow,_focusedBinary,cleanOriginal:true);
            else ImageDisplayHelper.Display(_resultWindow,frame,cleanOriginal:!ready,hideJudgement:true,onlyToolId:tool.Id);
        }
        return true;
    }
}
