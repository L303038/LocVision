using K = ZhongHao.Vision.Models.FlowNodeKind;

namespace ZhongHao.Vision.Services;

internal enum MeasurementInput { None, Number, Series, Point, Line, Circle, Region }

internal static partial class MeasurementTools
{
    private const string MathGroup = "数值运算", PointGroup = "点与线", LineGroup = "两线测量", CircleGroup = "圆间测量";
    internal static FlowToolParameter Numeric(string key, string label, string value = "", string hint = "") =>
        new(key, label, value, hint, Input: MeasurementInput.Number);
    internal static FlowToolParameter PointParam(string key, string label) =>
        new(key, label, "", "选择上游坐标，或填 X,Y。X 向右，Y 向下。", Input: MeasurementInput.Point);
    internal static FlowToolParameter CircleParam(string key, string label) =>
        new(key, label, "", "选择上游圆，或填 圆心X,圆心Y,半径。", Input: MeasurementInput.Circle);
    private static FlowToolParameter LineParam(string key, string label) =>
        new(key, label, "", "选择上游线，或填 X1,Y1,X2,Y2。", Input: MeasurementInput.Line);
    private static readonly FlowToolParameter Scale = Numeric("scale","自定义倍率","1","标定后自动显示毫米并输出 distanceMm。倍率只影响 value 与 distance，默认 1 保留像素。");
    private static readonly FlowToolParameter[] Pair = [PointParam("pointA","点 A"),PointParam("pointB","点 B")];
    private static readonly FlowToolParameter[] ToLine = [PointParam("pointXY","测量点"),LineParam("lineXY","基准线")];
    private static readonly FlowToolParameter[] Lines = [LineParam("lineA","基准线 A"),LineParam("lineB","测量线 B")];
    private static readonly FlowToolParameter[] Circles = [CircleParam("circleA","圆 A"),CircleParam("circleB","圆 B")];
    private static readonly FlowToolParameter Series = new("series","数值列表","","选择上游数列，或填写用逗号分隔的数值。多个节点可用多值公式。",Input:MeasurementInput.Series);
    private static readonly FlowToolParameter Unary = Numeric("value","输入数值");
    private static readonly string[] Distance = ["value","distance","distancePx"];
    private static readonly string[] PointFields = ["pointXY","column","row"];
    private static readonly string[] SegmentFields = ["lineXY","startXY","endXY","x1","y1","x2","y2","angle","lengthPx",..PointFields];
    private static readonly string[] CircleFields = ["circleXY","radiusPx","diameterPx",..PointFields];
    internal static readonly Dictionary<K,string[]> Output = [];
    internal static readonly FlowToolDefinition[] Definitions = Define().ToArray();
    internal static bool Handles(K kind) => Output.ContainsKey(kind);

    private static IEnumerable<FlowToolDefinition> Define()
    {
        FlowToolDefinition Tool(K kind, string title, string summary, string category, string icon,
            FlowToolParameter[] settings, string[] fields)
        {
            Output.Add(kind,fields);
            return new(kind,title,summary,category,icon,settings,string.Join("、",fields));
        }
        FlowToolDefinition MathTool(K kind,string title,string detail,params FlowToolParameter[] fields) =>
            Tool(kind,title,detail,MathGroup,"ƒ",fields,["value"]);
        yield return MathTool(K.Formula,"多值公式",
            "A～H 可分别引用工具结果或填常量。支持 + − × ÷ % ^、括号及 abs、sqrt、min、max、avg、sum、round、sin、cos、tan、atan2。角度用度。",
            [new("formula","公式","(A + B) / 2","例如 abs(A - B) / C，或 sqrt(A^2 + B^2)。未使用的输入留空。"),
                .. "ABCDEFGH".Select(c => Numeric(c.ToString(), "数值 " + c))]);
        yield return MathTool(K.AbsoluteValue,"绝对值","取偏差或差值的绝对值。",Unary);
        yield return MathTool(K.SquareRoot,"平方根","对非负数开平方。",Unary);
        yield return MathTool(K.SumValues,"列表求和","累计多个区域的面积或其他数列。",Series);
        yield return MathTool(K.AverageValues,"列表平均值","计算区域或测量数列的算术平均值。",Series);
        yield return MathTool(K.MedianValues,"列表中位数","按数值排序后取中位数。",Series);
        yield return MathTool(K.ValueSpan,"列表极差","取数列最大值与最小值之差。",Series);
        yield return MathTool(K.StandardDeviation,"列表标准差","按总体标准差衡量尺寸波动，分母为元素个数。",Series);
        yield return MathTool(K.ArrayElement,"按序号取数","从长度、宽度、面积等数列里取一个数。",Series,Numeric("index","序号（从 1 开始）","1"));
        yield return MathTool(K.ScaleLength,"长度换算","像素长度乘以像素当量，得到毫米。",Numeric("value","长度（px）"),Numeric("pitch","像素当量（mm/px）"));
        yield return MathTool(K.ScaleArea,"面积换算","像素面积乘以像素当量的平方，得到平方毫米。",Numeric("value","面积（px²）"),Numeric("pitch","像素当量（mm/px）"));
        yield return MathTool(K.AngleDifference,"角度差","A 减 B，按 360° 取最短有向差，范围 [−180°,180°)。",Numeric("a","角度 A（°）"),Numeric("b","角度 B（°）"));

        yield return Tool(K.MakePoint,"坐标构点","将两个坐标合成一个点，供测距和几何构造使用。",PointGroup,"•",
            [Numeric("x","X（列）"),Numeric("y","Y（行）")],PointFields);
        yield return Tool(K.PointMidpoint,"两点中点","计算两个点的中点坐标。",PointGroup,"·",Pair,PointFields);
        yield return Tool(K.LineThroughPoints,"两点构线","按两点生成有方向的线段，输出中点、角度和长度。",PointGroup,"╱",Pair,SegmentFields);
        yield return Tool(K.CircleByCenter,"圆心半径构圆","按圆心坐标和像素半径生成圆。",CircleGroup,"○",
            [PointParam("pointXY","圆心"),Numeric("radius","半径（px）")],CircleFields);
        yield return Tool(K.CircleThroughPoints,"三点构圆","由三个不共线的点计算外接圆。",CircleGroup,"⊙",
            [..Pair,PointParam("pointC","点 C")],CircleFields);
        yield return Tool(K.PointProjection,"点在直线上的投影","向无限直线作垂线，输出垂足。",PointGroup,"⊥",ToLine,PointFields);
        yield return Tool(K.PointLineDistance,"点到直线距离","计算到无限延长线的垂距，同时输出垂足。",PointGroup,"⊥",
            [..ToLine,Scale],[..Distance,..PointFields]);
        yield return Tool(K.PointSegmentDistance,"点到线段距离","求点到有限线段的最近距离，垂足在外时取最近端点。",PointGroup,"⊥",
            [..ToLine,Scale],[..Distance,..PointFields]);
        yield return Tool(K.PointCircleDistance,"点到圆周距离","取点到圆心的距离与半径之差的绝对值。",PointGroup,"⊙",
            [PointParam("pointXY","测量点"),CircleParam("circleXY","圆"),Scale],Distance);
        const string overlap = "只测两段沿 A 方向的共同投影范围，沿 A 的法向量间距。无共同长度时未检。";
        yield return Tool(K.LineMeanGap,"两线平均距离","对垂直间距取绝对值后按长度求平均。" + overlap,LineGroup,"∥",
            [..Lines,Scale],[..Distance,"overlapPx"]);
        yield return Tool(K.LineMinGap,"两线最短距离","取最窄处，范围内相交为 0。" + overlap,LineGroup,"∥",
            [..Lines,Scale],[..Distance,"overlapPx","pointA","pointB"]);
        yield return Tool(K.LineMaxGap,"两线最远距离","取最宽处。" + overlap,LineGroup,"∥",
            [..Lines,Scale],[..Distance,"overlapPx","pointA","pointB"]);
        yield return Tool(K.SegmentMinDistance,"线段最近点距离","两条有限线段上任意点之间的最短直线距离，允许无共同投影。",LineGroup,"↔",
            [..Lines,Scale],[..Distance,"pointA","pointB"]);
        yield return Tool(K.SegmentMaxDistance,"线段最远点距离","比较两条有限线段的四对端点，取最长距离。",LineGroup,"↔",
            [..Lines,Scale],[..Distance,"pointA","pointB"]);
        yield return Tool(K.LineAngle,"两线夹角","两条直线的锐角或直角，范围 0～90°。平行时为 0°。",LineGroup,"∠",Lines,["value","angle"]);
        yield return Tool(K.PerpendicularError,"两线垂直度角差","计算两线与 90° 的偏差，完全垂直时为 0°。",LineGroup,"⊥",Lines,["value","angle"]);
        yield return Tool(K.LineIntersection,"两线交点","延长两线求交点。平行或重合时未检。",LineGroup,"×",Lines,PointFields);
        yield return Tool(K.LineCircleDistance,"直线到圆周距离","取无限直线与圆周的最短间隙，相交或相切为 0。",CircleGroup,"⊙",
            [LineParam("lineXY","直线"),CircleParam("circleXY","圆"),Scale],Distance);

        FlowToolDefinition CircleMeasure(K kind,string title,string detail) =>
            Tool(kind,title,detail,CircleGroup,"◎",[..Circles,Scale],Distance);
        yield return CircleMeasure(K.CircleEdgeDistance,"两圆边缘最短距离","圆外分离和内含均可测量，相交或相切时为 0。");
        yield return CircleMeasure(K.CircleFarthestDistance,"两圆边缘最远距离","两圆周上最远的一对点的距离。");
        yield return CircleMeasure(K.WallMean,"圆环平均壁厚","同心圆的平均距离等于半径差。偏心内含时从内圆心每 0.5° 沿射线量一次，取 720 次均值。");
        yield return CircleMeasure(K.WallMinimum,"圆环最小壁厚","内含双圆的最薄处，等于半径差减圆心距。");
        yield return CircleMeasure(K.WallMaximum,"圆环最大壁厚","内含双圆的最厚处，等于半径差加圆心距。");
    }
}
