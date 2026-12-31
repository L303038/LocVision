using System.Globalization;
using ZhongHao.Vision.Models;
using K=ZhongHao.Vision.Models.FlowNodeKind;
using static ZhongHao.Vision.Services.MeasurementGeometry;

namespace ZhongHao.Vision.Services;

internal enum ScanAxis { Local, Horizontal, Vertical }

internal sealed partial record CaliperPlan
{
    // 方向属于绘图基准坐标。相机工具跟随模板时，连同横向、纵向扫描框一起旋转。
    internal ScanAxis Axis { get; init; }
    internal double BasisAngle { get; init; }
    internal static readonly string[] LineDirections=["正向","反向","从左到右","从右到左","从上到下","从下到上"];
    internal static readonly string[] RingDirections=["从内向外","从外向内"];
    internal static string[] Directions(CaliperKind kind)=>kind==CaliperKind.Circle ? RingDirections : LineDirections;
    internal string Direction=>Kind==CaliperKind.Circle ? RingDirections[Reverse ? 1 : 0] :
        LineDirections[(int)Axis*2+(Reverse ? 1 : 0)];
    internal CaliperPlan Directed(string? setting)
    {
        int index=Array.IndexOf(Directions(Kind),setting);
        if(index<0) throw new MeasurementUnavailable("请选择搜索方向。");
        var next=this with { Axis=(ScanAxis)(index/2), Reverse=index%2!=0 };
        if(Kind!=CaliperKind.Point || next.Axis==ScanAxis.Local || Stroke.Length<1e-8) return next;
        // 用真实扫描线作为找点手柄的基准，保证从参数面板改方向和从图上改方向一致。
        var half=next.ScanUnit*(Stroke.Length*.5);
        return next with { Stroke=new(Pivot-half,Pivot+half) };
    }
    internal const string NodeKey="drawnCaliper";
    internal static CaliperKind? For(string? type)=>type switch
    {
        "FindLine"=>CaliperKind.Line,"CircleCaliper"=>CaliperKind.Circle,"EdgePointCaliper"=>CaliperKind.Point,_=>null
    };
    internal static CaliperKind? For(K kind)=>kind switch
    {
        K.LineCaliper or K.GuidedLine=>CaliperKind.Line,K.CircleCaliper=>CaliperKind.Circle,K.EdgePointCaliper=>CaliperKind.Point,_=>null
    };
    internal static string Title(CaliperKind kind)=>kind switch
    {
        CaliperKind.Circle=>"圆卡尺",CaliperKind.Line=>"直线卡尺",_=>"找点卡尺"
    };
    internal static CaliperPlan FromFlow(K kind,Func<string,string> read)
    {
        var mode=For(kind)!.Value;
        double Value(string key)=>Parse(read(key),ProjectFlowToolCatalog.Find(kind)!.Parameters.First(p=>p.Key==key).Label);
        int Int(string key)=>Value(key) is var n && n==Math.Truncate(n) && n is >=1 and <=128 ? (int)n
            : throw new MeasurementUnavailable("卡尺数量和有效点数需要正整数，最多 128。");
        var hint=read("guide");
        if(string.IsNullOrWhiteSpace(hint)) throw new MeasurementUnavailable("请先在基准图上画"+Title(mode)+"。");
        bool circle=mode==CaliperKind.Circle,point=mode==CaliperKind.Point;
        Segment stroke;
        if(circle)
        {
            var g=ReadCircle(hint,"基准圆");
            stroke=new(g.Center,g.Center+UnitAt(Value("start")*Math.PI/180)*g.R);
        }
        else stroke=ReadLine(hint,"扫描线");
        return new CaliperPlan(mode,stroke)
        {
            Threshold=Value("threshold"), Sigma=Value("sigma"), Transition=read("transition"),Select=read("select"),
            HalfWidth=Value("sampleWidth")/2, HalfRange=point ? 12 : Value("range"), Sweep=circle ? Value("sweep") : 360,
            Count=Int("profiles"), Minimum=Int("minPoints")
        }.Directed(read("direction"));
    }

    internal void WriteFlow(IDictionary<string,string> items)
    {
        items["guide"]=Kind==CaliperKind.Circle ? Stroke.A.Coordinates+","+N(Stroke.Length) : LineText(Stroke.A,Stroke.B);
        items["threshold"]=N(Threshold);
        items["sigma"]=N(Sigma);
        items["sampleWidth"]=N(HalfWidth*2);
        items["direction"]=Direction;
        items["transition"]=Transition;
        items["select"]=Select;
        items["profiles"]=N(Count);
        items["minPoints"]=N(Minimum);
        if(Kind!=CaliperKind.Point) items["range"]=N(HalfRange);
        if(Kind==CaliperKind.Circle)
        {
            items["start"]=N(Angle*180/Math.PI);
            items["sweep"]=N(Sweep);
        }
    }

    internal static CaliperPlan FromTool(VisionToolConfig tool,WorkflowInspectionEngine.RoiGeometry? pose=null)
    {
        var mode=For(tool.Type)!.Value;
        var box=tool.Roi;
        Point center=new(pose?.CenterColumn ?? box.CenterColumn,pose?.CenterRow ?? box.CenterRow);
        double phi=-(pose?.AngleRad ?? box.Angle*Math.PI/180);
        bool circle=mode==CaliperKind.Circle,point=mode==CaliperKind.Point;
        double half=(circle ? Math.Min(box.Width,box.Height) : box.Width)*.5;
        Point delta=UnitAt(phi)*half;
        Segment stroke=new(circle ? center : center-delta,center+delta);
        var result=new CaliperPlan(mode,stroke)
        {
            BasisAngle=Math.IEEERemainder(phi+(box.Angle+tool.GetDouble("ScanOffsetDeg",0))*Math.PI/180,Math.Tau),
            HalfWidth=point ? box.Height/2 : tool.GetDouble("SampleWidth",6)/2,
            HalfRange=circle ? tool.GetDouble("SearchRange",12) : box.Height/2,
            Count=tool.GetInt("Profiles",point ? 1 : circle ? 32 : 15),
            Minimum=tool.GetInt("MinEdgePoints",point ? 1 : circle ? 8 : 5),
            Threshold=tool.GetDouble("EdgeThreshold",15),Sigma=tool.GetDouble("Sigma",1),
            Sweep=tool.GetDouble("Sweep",360),
            Transition=tool.GetString("Transition") switch { "positive"=>"暗到亮","negative"=>"亮到暗",_=>"不限" },
            Select=tool.GetString("Select") switch { "last"=>"最后一条","first" or "all"=>"第一条","strongest"=>"最强边",_=>"最近边" }
        };
        var selected=tool.GetString("ScanDirection");
        return string.IsNullOrEmpty(selected) ? result : result.Directed(selected);
    }

    internal RoiSettings ToRoi()
    {
        var center=Kind==CaliperKind.Circle ? Stroke.A : (Stroke.A+Stroke.B)*.5;
        double x=Kind==CaliperKind.Circle ? Stroke.Length : Stroke.Length/2;
        double y=Kind switch { CaliperKind.Circle=>Stroke.Length,CaliperKind.Point=>HalfWidth,_=>HalfRange };
        return new() { Enabled=true,Column1=center.X-x,Column2=center.X+x,Row1=center.Y-y,Row2=center.Y+y,
            Angle=-Angle*180/Math.PI };
    }
    internal Dictionary<string,string> Parameters()
    {
        var p=new Dictionary<string,string>
        {
            ["DrawnCaliper"]="true",
            ["ScanDirection"]=Direction,["ScanOffsetDeg"]=N(BasisAngle*180/Math.PI),["Profiles"]=N(Count),["MinEdgePoints"]=N(Minimum),
            ["EdgeThreshold"]=N(Threshold),["Sigma"]=N(Sigma),
            ["Transition"]=Transition switch { "暗到亮"=>"positive","亮到暗"=>"negative",_=>"all" },
            ["Select"]=Select switch { "最后一条"=>"last","第一条"=>"first","最强边"=>"strongest",_=>"nearest" }
        };
        if(Kind!=CaliperKind.Point) p["SampleWidth"]=N(HalfWidth*2);
        if(Kind==CaliperKind.Circle) { p["Sweep"]=N(Sweep); p["SearchRange"]=N(HalfRange); }
        return p;
    }
    internal static VisionToolConfig Override(VisionToolConfig original,RoiSettings box,Dictionary<string,string>? parameters)
    {
        var current=original.InFixedImage(box);
        if(parameters==null) return current;
        if(!parameters.TryGetValue("Type",out var type) || type!=original.Type || For(type)==null)
            throw new MeasurementUnavailable("绑定的工具与已画卡尺类型不同，请重新绘制。");
        current.Parameters=new(original.Parameters);
        foreach(var key in FromTool(current).Parameters().Keys)
            if(parameters.TryGetValue(key,out var value)) current.Parameters[key]=value;
        return current;
    }
}
