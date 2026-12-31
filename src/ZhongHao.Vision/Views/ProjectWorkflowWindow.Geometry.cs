using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;
using K=ZhongHao.Vision.Models.FlowNodeKind;
using B=ZhongHao.Vision.Services.PositionBinding;
using static ZhongHao.Vision.Services.MeasurementGeometry;

namespace ZhongHao.Vision.Views;

public partial class ProjectWorkflowWindow
{
    private bool UsesReferenceImage(FlowNode node)=>B.Selected(node) is { Length:>0 } pose ? pose!=B.Fixed : DefaultCorrection(node)!=null;

    private void AddGeometryInput(FlowNode node,FlowToolDefinition definition)
    {
        bool circle=definition.Parameters.Any(p=>p.Key=="referenceRadius");
        bool pair=node.Kind==K.LineThroughPoints;
        bool radius=node.Kind==K.CircleByCenter;
        if(!circle && !radius && !pair && node.Kind!=K.MakePoint) return;
        string[] keys=circle ? ["centerMode","centerX","centerY","referenceRadius","circleXY"] :
            radius ? ["pointXY","radius"] : pair ? ["pointA","pointB"] : ["x","y"];
        if(keys.Any(k=>LinkedSetting(node,k))) return;
        var button=new Button
        {
            Content=circle ? "画参考圆并指定圆心…" : pair ? "在图上画线段…" : radius ? "在图上画圆…" : "在图上选点…",
            Style=(Style)FindResource("SmallButton"),Margin=new Thickness(0,6,0,3)
        };
        AutomationProperties.SetAutomationId(button,"DrawNodeGeometry");
        void Edit()=>DrawGeometry(node,circle || radius ? CaliperKind.Circle : pair ? CaliperKind.Line : CaliperKind.Point,
            null,definition.Title);
        button.Click+=(_,_)=>Edit();
        SetNodeShortcut(circle || radius ? "画圆…" : pair ? "画线…" : "选点…",Edit);
        CatalogParameterFields.Children.Add(button);
    }

    private void DrawGeometry(FlowNode node,CaliperKind kind,string? key,string title)
    {
        if(!CanEdit || _currentFlow==null || _selection!=node) return;
        bool cameraNode=FlowNode.UsesCamera(node.Kind);
        var camera=_viewModel.Cameras.FirstOrDefault(c=>c.Id==node.CameraId);
        if(camera==null && !cameraNode)
        {
            var ids=_currentFlow.Nodes.Where(n=>n.Kind==K.ImageSource && n.CameraId.Length!=0)
                .Select(n=>n.CameraId).Distinct().ToList();
            camera=ids.Count==1 ? _viewModel.Cameras.FirstOrDefault(c=>c.Id==ids[0]) : _viewModel.CurrentCamera;
        }
        if(camera==null) { ShowFeedback("请先选择相机。");return; }
        try
        {
            bool positioned=cameraNode && UsesReferenceImage(node);
            string source;
            using var image=cameraNode ? DrawingFrame(node,camera,out source) :
                RunImagePanel.DrawLineFrame(_currentFlow.Id,node.Id,camera.Id,out source) ?? _viewModel.MeasurementImage(camera,out source);
            if(image==null && positioned) { ShowFeedback("请先试跑并取得位置基准图。");return; }
            string Field(string name)=>node.ToolSettings.GetValueOrDefault(name,"");
            Segment? previous=null;
            try
            {
                if(kind==CaliperKind.Point)
                {
                    var point=ReadPoint(key==null ? Field("x")+","+Field("y") : Field(key),"点");
                    previous=new(point,point);
                }
                else if(kind==CaliperKind.Line)
                    previous=ReadLine(key==null ? Field("pointA")+","+Field("pointB") : Field(key),"直线");
                else
                {
                    string value=key!=null ? Field(key) : node.Kind==K.CircleByCenter
                        ? Field("pointXY")+","+Field("radius") : Field("centerX")+","+Field("centerY")+","+Field("referenceRadius");
                    var ring=ReadCircle(value,"圆");
                    previous=new(ring.Center,ring.Center+new MeasurementGeometry.Point(ring.R,0));
                }
            }
            catch(MeasurementUnavailable) { }
            var spec=ProjectFlowToolCatalog.Find(node.Kind)!;
            bool Has(string name)=>spec.Parameters.Any(p=>p.Key==name);
            double Number(string name)=>Parse(ProjectFlowToolCatalog.Configured(node,spec.Parameters.First(p=>p.Key==name)),name);
            (double Inner,double Outer,int Rays)? band=null;
            if(kind==CaliperKind.Circle)
            {
                if(Has("search") && Has("rays") && !LinkedSetting(node,"search") && !LinkedSetting(node,"rays"))
                {
                    double span=Number("search")/100;
                    double rays=Number("rays");
                    if(span is >=.01 and <=.95 && rays is >=24 and <=720 && rays%2==0) band=(1-span,1+span,(int)rays);
                }
                else if(Has("bandStart") && Has("bandEnd") && !LinkedSetting(node,"bandStart") && !LinkedSetting(node,"bandEnd"))
                {
                    double a=Number("bandStart"),b=Number("bandEnd");
                    if(a>=0 && b>a && b<=12) band=(a,b,0);
                }
            }
            var dialog=new GeometryInputWindow(camera,image,source,title,kind,previous,positioned,band) { Owner=this };
            if(key==null && node.Kind is K.InnerDiameter or K.OuterDiameter && band is {Rays:>0} &&
                !GeometryInputWindow.RadialFields.Any(k=>LinkedSetting(node,k)))
                dialog.ConfigureDiameter(node,_viewModel.Engine);
            if(cameraNode && key==null) dialog.ImageAccepted+=(input,name)=>RememberDrawing(node,input,name);
            if(dialog.ShowDialog()!=true || dialog.Selection is not { } line) return;
            foreach(var pair in dialog.RadialSettings) node.ToolSettings[pair.Key]=pair.Value;
            if(key!=null) node.ToolSettings[key]=kind switch
            {
                CaliperKind.Line=>LineText(line.A,line.B),
                CaliperKind.Circle=>line.A.Coordinates+","+N(line.Length),
                _=>line.A.Coordinates
            };
            else if(node.Kind==K.MakePoint) { node.ToolSettings["x"]=N(line.A.X); node.ToolSettings["y"]=N(line.A.Y); }
            else if(node.Kind==K.LineThroughPoints) { node.ToolSettings["pointA"]=line.A.Coordinates; node.ToolSettings["pointB"]=line.B.Coordinates; }
            else if(node.Kind==K.CircleByCenter) { node.ToolSettings["pointXY"]=line.A.Coordinates; node.ToolSettings["radius"]=N(line.Length); }
            else
            {
                node.ToolSettings["centerMode"]="指定圆心";
                node.ToolSettings["centerX"]=N(line.A.X);
                node.ToolSettings["centerY"]=N(line.A.Y);
                node.ToolSettings["referenceRadius"]=N(line.Length);
            }
            Edited("在图上选择坐标");
            RefreshCatalogFields(node);
            EditedMeasurement(node);
            UpdateCards();
            ShowFeedback("已按图像坐标更新「"+title+"」。");
        }
        catch(Exception ex) { ShowFeedback("图像坐标选择失败。"+ex.Message); }
    }
}
