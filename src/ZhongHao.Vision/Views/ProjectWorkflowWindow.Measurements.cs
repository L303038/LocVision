using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;
using K = ZhongHao.Vision.Models.FlowNodeKind;

namespace ZhongHao.Vision.Views;

public partial class ProjectWorkflowWindow
{
    private void AddCalibrationButton(FlowNode node)
    {
        var button=new Button
        {
            Content="用本次两线间距标定相机…",Style=(Style)FindResource("SmallButton"),Margin=new Thickness(0,6,0,3),
            ToolTip="试跑本节点后，使用该帧的两条拟合线和已知实际间距标定相机。"
        };
        AutomationProperties.SetAutomationId(button,"CalibrateFromLineGap");
        button.Click+=(_,_) =>
        {
            if (!CanEdit || _selection!=node || _currentFlow==null) return;
            var seed=_events.GetValueOrDefault((_currentFlow.Id,node.Id))?.Calibration;
            var camera=seed==null ? null : _viewModel.Cameras.FirstOrDefault(c=>c.Id==seed.CameraId);
            if (seed==null || camera==null)
            {
                MessageBox.Show(this,"请在同一帧上找两条平行边，试跑两线平均距离后再标定。","两线标定",MessageBoxButton.OK,MessageBoxImage.Information);
                return;
            }
            try
            {
                using var image=RunImagePanel.CalibrationFrame(_currentFlow.Id,node.Id,seed.Acquisition,out var source);
                if (image==null) throw new InvalidOperationException("该帧已更新，请重新试跑两线平均距离。");
                if (new PixelCalibrationWindow(_viewModel,camera,image,source,seed) { Owner=this }.ShowDialog()==true)
                {
                    RunStatus.Text=camera.Name+" · "+camera.CalibrationSummary+" · 请重新试跑";
                    AppendLog(RunStatus.Text);
                }
            }
            catch (Exception ex) { MessageBox.Show(this,ex.Message,"标定未完成",MessageBoxButton.OK,MessageBoxImage.Warning); }
        };
        CatalogParameterFields.Children.Add(button);
    }

    private static string ResultLabel(K kind,string field)
    {
        if (field=="region") return "区域轮廓";
        var converter=new WorkflowChoiceLabel();
        converter.Describe(kind,[field],false);
        return converter.Labels.GetValueOrDefault(field,field).Split("  ·  ")[0];
    }

    private string SourceCaption(MeasurementLink link)
    {
        var source=_currentFlow?.Nodes.FirstOrDefault(n=>n.Id==link.NodeId);
        if (source==null) return "来源已移除，请重新选择";
        return $"{_currentFlow!.Nodes.IndexOf(source)+1} · {NodeTitle(source)}  ›  {ResultLabel(source.Kind,link.Field)}";
    }

    internal IReadOnlyList<MeasurementChoice> MeasurementChoices(FlowNode target,MeasurementInput type)
    {
        if (_currentFlow is not { } flow) return [];
        var from=flow.Links.ToLookup(l=>l.ToNodeId,l=>l.FromNodeId);
        var upstream=new HashSet<string>(StringComparer.Ordinal) { target.Id };
        var queue=new Queue<string>();
        queue.Enqueue(target.Id);
        while (queue.TryDequeue(out string? id))
            foreach (var source in from[id]) if (upstream.Add(source)) queue.Enqueue(source);
        var downstream=flow.Links.ToLookup(l=>l.FromNodeId,l=>l.ToNodeId);
        var later=new HashSet<string>(StringComparer.Ordinal) { target.Id };
        queue.Enqueue(target.Id);
        while (queue.TryDequeue(out string? id))
            foreach (var child in downstream[id]) if (later.Add(child)) queue.Enqueue(child);

        // A geometry result follows its original image even after another camera has run.
        // Before a trial run, follow the selected geometry or the nearest upstream camera.
        var nodes=flow.Nodes.ToDictionary(n=>n.Id);
        var calibrated=_viewModel.Cameras.Where(c=>c.Calibration!=null).Select(c=>c.Id).ToHashSet();
        bool HasScale(FlowNode start)
        {
            if (calibrated.Count==0) return false;
            var pending=new Queue<FlowNode>();
            var seen=new HashSet<string>();
            bool known=false;
            pending.Enqueue(start);
            while (pending.TryDequeue(out var n))
            {
                if (!seen.Add(n.Id)) continue;
                var cameraId=FlowNode.UsesCamera(n.Kind) && !ProjectWorkflowRunner.HasInput(n,"cameraId")
                    ? n.CameraId : _events.GetValueOrDefault((flow.Id,n.Id))?.MeasurementCameraId;
                if (!string.IsNullOrWhiteSpace(cameraId))
                {
                    if (!calibrated.Contains(cameraId)) return false;
                    known=true;
                    continue;
                }
                bool linked=false;
                foreach (var (key,value) in n.ToolSettings)
                    if (MeasurementLink.TryParse(value,out var refLink) && refLink.SuppliesCoordinates(n.Kind)
                        && !ProjectWorkflowRunner.HasInput(n,key))
                    {
                        if (!nodes.TryGetValue(refLink.NodeId,out var parent)) return false;
                        linked=true;
                        pending.Enqueue(parent);
                    }
                if (!linked)
                    foreach (string previous in from[n.Id])
                        if (nodes.TryGetValue(previous,out var parent)) pending.Enqueue(parent);
            }
            return known;
        }
        var rows=new List<MeasurementChoice>();
        for (int index=0;index<flow.Nodes.Count;index++)
        {
            var source=flow.Nodes[index];
            if (source.Id==target.Id || later.Contains(source.Id) && !upstream.Contains(source.Id)) continue;
            bool connected=upstream.Contains(source.Id);
            string? cameraTool=source.Kind==K.InspectionTool && !ProjectWorkflowRunner.HasInput(source,"toolId")
                ? _viewModel.Cameras.FirstOrDefault(c=>c.Id==source.CameraId)?.Tools.FirstOrDefault(t=>t.Id==source.ToolId)?.Type : null;
            _events.TryGetValue((flow.Id,source.Id),out var update);
            bool metric=(type is MeasurementInput.Number or MeasurementInput.Series)
                && CalibratedMeasurements.MetricNames(WorkflowNodeOutputs.For(source.Kind)).Any() && HasScale(source);
            foreach (string key in MeasurementPorts.Fields(source,type,cameraTool,metric))
            {
                string? preview=update?.Fields?.FirstOrDefault(p=>p.Key==key).Value;
                if (key=="region" && update?.Fields?.FirstOrDefault(p=>p.Key=="areaMm2").Value is { Length:>0 } physical)
                    preview=physical+" mm²";
                else if (key=="region" && update?.Fields?.FirstOrDefault(p=>p.Key=="area").Value is { Length:>0 } area)
                    preview=area+" px²";
                string status=update?.Judgement==FlowJudgement.Undetected ? "未检" :
                    !string.IsNullOrWhiteSpace(preview) ? ProjectWorkflowRunner.Preview(preview) : connected ? "—" : "尚未连线";
                rows.Add(new(new(source.Id,key),$"{index+1} · {NodeTitle(source)}",ResultLabel(source.Kind,key),status,connected));
            }
        }
        return rows.OrderByDescending(row=>row.Connected).ToArray();
    }

    private bool AddMeasurementPicker(FlowNode node, FlowToolParameter parameter, TextBox input, string raw)
    {
        var kind=MeasurementPorts.Input(node.Kind,parameter);
        if (kind==MeasurementInput.None) return false;
        bool linked=MeasurementLink.TryParse(raw,out var link);
        bool region=kind==MeasurementInput.Region;
        string key=parameter.Key;
        string type=kind switch
        {
            MeasurementInput.Point=>"点",MeasurementInput.Circle=>"圆",MeasurementInput.Line=>"直线",
            MeasurementInput.Region=>"区域",MeasurementInput.Series=>"数列",_=>"数值"
        };
        var head=new DockPanel { Margin=new Thickness(0,7,0,3) };
        var pick=new Button
        {
            Content=linked ? "重选" : "选结果…",Style=(Style)FindResource("SmallButton"),
            Padding=new Thickness(7,2,7,2),ToolTip="从当前流程选择上游"+type,MinHeight=24
        };
        AutomationProperties.SetAutomationId(pick,"ChooseMeasurement_"+key);
        AutomationProperties.SetName(pick,"选择"+parameter.Label+"的上游结果");
        DockPanel.SetDock(pick,Dock.Right);
        head.Children.Add(pick);
        if(!linked && key!="guide" && kind is MeasurementInput.Point or MeasurementInput.Line or MeasurementInput.Circle && !LinkedSetting(node,key))
        {
            var draw=new Button { Content=kind==MeasurementInput.Point ? "选点…" : kind==MeasurementInput.Circle ? "画圆…" : "画线…",
                Style=(Style)FindResource("SmallButton"),Padding=new Thickness(5,2,5,2),Margin=new Thickness(0,0,5,0),
                ToolTip="在图上选择基准坐标。需要每帧自动找边时，请选择上游卡尺结果。" };
            AutomationProperties.SetAutomationId(draw,"DrawGeometry_"+key);
            draw.Click+=(_,_)=>DrawGeometry(node,kind switch { MeasurementInput.Point=>CaliperKind.Point,
                MeasurementInput.Circle=>CaliperKind.Circle,_=>CaliperKind.Line },key,parameter.Label);
            DockPanel.SetDock(draw,Dock.Right);
            head.Children.Add(draw);
        }
        if (linked)
        {
            var clear=new Button { Content=region ? "清除" : "手填",Style=(Style)FindResource("SmallButton"),
                Margin=new Thickness(0,0,5,0),Padding=new Thickness(6,2,6,2),MinHeight=24 };
            AutomationProperties.SetAutomationId(clear,"ClearMeasurement_"+key);
            clear.Click+=(_,_)=>Set(null);
            DockPanel.SetDock(clear,Dock.Right);
            head.Children.Add(clear);
        }
        head.Children.Add(new TextBlock { Text=parameter.Label,TextWrapping=TextWrapping.Wrap,
            VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(0,0,5,0) });
        CatalogParameterFields.Children.Add(head);
        if (linked || region)
        {
            string text=linked ? SourceCaption(link) : "选择上游区域…";
            var selected=new Button
            {
                Content=new TextBlock { Text=text,TextWrapping=TextWrapping.Wrap },
                HorizontalContentAlignment=HorizontalAlignment.Left,Padding=new Thickness(7,5,7,5),
                Style=(Style)FindResource("SmallButton"),ToolTip=text
            };
            selected.SetResourceReference(Control.ForegroundProperty,linked ? "AccentBrush" : "MutedBrush");
            AutomationProperties.SetName(selected,text);
            AutomationProperties.SetAutomationId(selected,"FlowSetting_"+key);
            selected.Click+=(_,_)=>Choose();
            CatalogParameterFields.Children.Add(selected);
        }
        else CatalogParameterFields.Children.Add(input);
        pick.Click+=(_,_)=>Choose();
        return true;

        void Choose()
        {
            if (!CanEdit || _selection!=node) return;
            var dialog=new MeasurementSourceWindow($"{NodeTitle(node)} · {parameter.Label}（{type}）",
                kind,MeasurementChoices(node,kind),linked ? link : null) { Owner=this };
            if (dialog.ShowDialog()==true && dialog.Choice is { } choice) Set(choice.Link);
        }
        void Set(MeasurementLink? source)
        {
            if (!CanEdit || _selection!=node) return;
            if (source is { } result) node.ToolSettings[key]=result.ToString();
            else node.ToolSettings.Remove(key);
            Edited();
            RefreshCatalogFields(node);
            UpdateCards();
        }
    }
}
