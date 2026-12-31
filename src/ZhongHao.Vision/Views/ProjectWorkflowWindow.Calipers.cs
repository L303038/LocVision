using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using LocVision.Imaging;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;
using K=ZhongHao.Vision.Models.FlowNodeKind;
using B=ZhongHao.Vision.Services.PositionBinding;

namespace ZhongHao.Vision.Views;

public partial class ProjectWorkflowWindow
{
    private static bool LinkedSetting(FlowNode node,string key)
    {
        string? value=node.ToolSettings.GetValueOrDefault(key);
        return ProjectWorkflowRunner.HasInput(node,key) || MeasurementLink.TryParse(value,out _) || value?.Contains('{')==true;
    }

    private void AddCaliperDrawing(FlowNode node,FlowToolDefinition definition)
    {
        if(ProfileCalipers.Supported(node.Kind))
        {
            AddProfileDrawing(node,definition);
            return;
        }
        var kind=CaliperPlan.For(node.Kind);
        bool area=node.Kind is K.ImageCrop or K.ExtractGrayRegion;
        if(kind==null && !area) return;
        var button=new Button { Content=area ? "在图上画矩形区域…" : "在图上画"+CaliperPlan.Title(kind!.Value)+"…",
            Style=(Style)FindResource("PrimaryButton"),Margin=new Thickness(0,6,0,5),Padding=new Thickness(5,5,5,5) };
        AutomationProperties.SetAutomationId(button,area ? "DrawArea" : node.Kind==K.GuidedLine ? "DrawGuidedLine" : "DrawCaliper");
        CatalogParameterFields.Children.Add(button);
        bool drawn=!area && !string.IsNullOrWhiteSpace(node.ToolSettings.GetValueOrDefault("guide"));
        if(drawn) button.Content="调整"+CaliperPlan.Title(kind!.Value)+"…";
        SetNodeShortcut(area ? "画框…" : drawn ? "调卡尺…" : "画卡尺…",Edit);
        button.Click+=(_,_)=>Edit();

        void Edit()
        {
            if(!CanEdit || _selection!=node || _currentFlow==null) return;
            var camera=_viewModel.Cameras.FirstOrDefault(c=>c.Id==node.CameraId);
            if(camera==null) { ShowFeedback("请先选择要绘制的相机。"); return; }
            string[] boxKeys=["left","top","width","height"];
            var controlled=definition.Parameters.Where(p=>!area || boxKeys.Contains(p.Key))
                .FirstOrDefault(p=>LinkedSetting(node,p.Key));
            if(controlled!=null)
            {
                ShowFeedback($"「{controlled.Label}」使用上游测量或变量。切回手填即可绘制。"); return;
            }
            try
            {
                using var image=DrawingFrame(node,camera,out string source);
                bool positioned=UsesReferenceImage(node);
                if(image==null && (area || positioned))
                {
                    ShowFeedback("请先试跑此节点获取相机底图。跟随定位时需先取得基准图。"); return;
                }
                string Value(string key)=>ProjectFlowToolCatalog.Configured(node,definition.Parameters.First(p=>p.Key==key));
                if(area)
                {
                    int Read(string key)=>int.TryParse(Value(key),out var n) ? n : 0;
                    int left=Read("left"),top=Read("top"),w=Read("width"),h=Read("height");
                    var roi=new RoiSettings{Enabled=w>0 && h>0,Column1=left,Row1=top,Column2=left+w-1,Row2=top+h-1};
                    var dialog=new NodeSearchWindow(image!,source,NodeTitle(node),roi,true) { Owner=this };
                    if(dialog.ShowDialog()!=true) return;
                    VisionOps.GetImageSize(image!,out var cols,out var rows);
                    using(cols) using(rows)
                    {
                        int X(double n)=>(int)Math.Clamp(Math.Round(n),0,cols.I-1);
                        int Y(double n)=>(int)Math.Clamp(Math.Round(n),0,rows.I-1);
                        var r=dialog.Box;
                        node.ToolSettings["left"]=Math.Min(X(r.Column1),X(r.Column2)).ToString();
                        node.ToolSettings["top"]=Math.Min(Y(r.Row1),Y(r.Row2)).ToString();
                        node.ToolSettings["width"]=(Math.Abs(X(r.Column2)-X(r.Column1))+1).ToString();
                        node.ToolSettings["height"]=(Math.Abs(Y(r.Row2)-Y(r.Row1))+1).ToString();
                    }
                }
                else
                {
                    CaliperPlan? previous=null;
                    try
                    {
                        if(!string.IsNullOrWhiteSpace(Value("guide"))) previous=CaliperPlan.FromFlow(node.Kind,Value);
                    }
                    catch(MeasurementUnavailable) { /* 不完整的手填值可以在图上重画。 */ }
                    // 先在节点面板调整、随后第一次画图时也要带上已选条件。
                    if(previous==null)
                    {
                        try
                        {
                            previous=CaliperPlan.FromFlow(node.Kind,k=>k=="guide" ?
                                kind==CaliperKind.Circle ? "0,0,12" : "0,0,12,0" : Value(k)) with { Stroke=default };
                        }
                        catch(MeasurementUnavailable) { }
                    }
                    var dialog=new CaliperWindow(camera,image,source,kind!.Value,previous,positioned) { Owner=this };
                    dialog.Heading.Text=dialog.Title=camera.Name+" · "+NodeTitle(node);
                    dialog.ImageAccepted+=(input,name)=>RememberDrawing(node,input,name);
                    if(dialog.ShowDialog()!=true || dialog.Result is not { } plan) return;
                    plan.WriteFlow(node.ToolSettings);
                }
                Edited(area ? "画矩形区域" : "画卡尺");
                RefreshCatalogFields(node);
                if(!area) EditedMeasurement(node);
                UpdateCards();
                ShowFeedback("已更新本节点。保存流程后，可用其他图像复核。");
            }
            catch(Exception ex) { ShowFeedback("无法绘制。"+ex.Message); }
        }
    }

    private void AddProfileDrawing(FlowNode node,FlowToolDefinition definition)
    {
        bool angle=node.Kind==K.ChamferAngle;
        bool hasA=ProfileCalipers.Has(node,false),hasB=ProfileCalipers.Has(node,true);
        string nameA=angle ? "端线" : "端线 A",nameB=angle ? "斜边" : "端线 B";
        CatalogParameterFields.Children.Add(new TextBlock
        {
            Text=hasA && hasB ? (angle ? "手绘卡尺 · 测两条边的锐角" : node.Kind==K.ProfileLength ?
                "手绘卡尺 · 测两段重叠处中点的法向距离" : "手绘卡尺 · 测两端线的角差") :
                hasA || hasB ? "还需画"+(hasA ? nameB : nameA)+"，画完两组后才能测量。" : "当前自动找边。也可在图上分别绘制两组卡尺。",
            TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,6,0,3)
        });
        void Add(string label,string id,Action action,bool primary)
        {
            var b=new Button { Content=label,Style=(Style)FindResource(primary ? "PrimaryButton" : "SmallButton"),
                Padding=new Thickness(5,5,5,5),Margin=new Thickness(0,2,0,3) };
            AutomationProperties.SetAutomationId(b,id);
            b.Click+=(_,_)=>action();
            CatalogParameterFields.Children.Add(b);
        }
        Add((hasA ? "编辑" : "画")+nameA+"卡尺…","DrawProfileA",()=>Edit(false),!hasA);
        Add((hasB ? "编辑" : "画")+nameB+"卡尺…","DrawProfileB",()=>Edit(true),hasA && !hasB);
        SetNodeShortcut("画"+(hasA && !hasB ? nameB : nameA)+"…",()=>Edit(hasA && !hasB));
        if(hasA || hasB) Add("清除两组卡尺，恢复自动找边","ClearProfile",()=>
        {
            if(!CanEdit || _selection!=node) return;
            ProfileCalipers.Reset(node);
            Save("已恢复自动找边。");
        },false);

        void Save(string text)
        {
            Edited("调整两组卡尺");
            RefreshCatalogFields(node);
            UpdateCards();
            EditedMeasurement(node);
            ShowFeedback(text);
        }

        void Edit(bool second)
        {
            if(!CanEdit || _selection!=node || _currentFlow==null) return;
            var camera=_viewModel.Cameras.FirstOrDefault(c=>c.Id==node.CameraId);
            if(camera==null) { ShowFeedback("请先选择要绘制的相机。"); return; }
            var linked=definition.Parameters.FirstOrDefault(p=>ProfileCalipers.AutoOnly(p.Key) && LinkedSetting(node,p.Key));
            if(linked!=null) { ShowFeedback($"自动找边的「{linked.Label}」已绑定上游输入，切回手填后才能改用两组卡尺。"); return; }
            try
            {
                using var image=DrawingFrame(node,camera,out string source);
                bool positioned=UsesReferenceImage(node);
                if(image==null && positioned) { ShowFeedback("请先试跑并取得位置基准图。");return; }
                var other=ProfileCalipers.Get(node,!second);
                var dialog=new CaliperWindow(camera,image,source,CaliperKind.Line,ProfileCalipers.Get(node,second),positioned){ Owner=this };
                dialog.Heading.Text=definition.Title+" · "+(second ? nameB : nameA)+"卡尺"+(other==null ? "" : "    金色虚线为"+(second ? nameA : nameB));
                dialog.Title=dialog.Heading.Text;
                dialog.Surface.OtherLine=other?.Stroke;
                dialog.ImageAccepted+=(input,name)=>RememberDrawing(node,input,name);
                if(dialog.ShowDialog()!=true || dialog.Result is not { } plan) return;
                ProfileCalipers.Store(node,second,plan);
                Save(other==null ? "已画好一组。请接着画"+(second ? nameA : nameB)+"卡尺。" : "已更新两组卡尺，可试跑本节点。");
            }
            catch(Exception ex) { ShowFeedback("无法绘制。"+ex.Message); }
        }
    }

    private void DrawBoundCaliper(FlowNode node,VisionToolConfig tool,CameraProfile camera,VisionObject image,string source)
    {
        var kind=CaliperPlan.For(tool.Type)!.Value;
        var box=B.Stored<RoiSettings>(node,B.Box);
        var local=box==null ? tool : CaliperPlan.Override(tool,box,B.Stored<Dictionary<string,string>>(node,CaliperPlan.NodeKey));
        CaliperPlan? previous=local.Roi.Enabled ? CaliperPlan.FromTool(local) : null;
        var dialog=new CaliperWindow(camera,image,source,kind,previous,true){ Owner=this };
        if(dialog.ShowDialog()!=true || dialog.Result is not { } plan) return;
        RememberDrawing(node,image,source);
        var parameters=plan.Parameters();
        parameters["Type"]=tool.Type;
        node.ToolSettings[B.Box]=JsonSerializer.Serialize(plan.ToRoi());
        node.ToolSettings[CaliperPlan.NodeKey]=JsonSerializer.Serialize(parameters);
        RefreshSearchBox(node);
        PositionChanged(node,"画本节点卡尺");
        ShowFeedback("已更新本节点的采样框和取边参数，相机原工具设置保留。");
    }
}
