using ZhongHao.Vision.Models;
using K = ZhongHao.Vision.Models.FlowNodeKind;
using static ZhongHao.Vision.Services.MeasurementGeometry;

namespace ZhongHao.Vision.Services;

internal static partial class MeasurementTools
{
    internal static FlowStepResult Execute(FlowNode node,FlowRunContext context)
    {
        var definition = ProjectFlowToolCatalog.Find(node.Kind)!;
        var values = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        string Label(string key) => definition.Parameters.First(p=>p.Key==key).Label;
        string Read(string key) => ProjectFlowToolCatalog.Read(node,context,key);
        double Number(string key) => Parse(Read(key),Label(key));
        double Positive(string key)
        {
            double value = Number(key);
            return value>0 ? value : throw new MeasurementUnavailable($"「{Label(key)}」必须大于 0。");
        }
        var drawing = context.DrawMeasurement!=null ? new MeasurementDrawing() : null;
        Point P(string key)
        {
            var p=ReadPoint(Read(key),Label(key));
            drawing?.Mark(p,"cyan");
            return p;
        }
        Segment L(string key)
        {
            var l=ReadLine(Read(key),Label(key));
            drawing?.Line(l.A,l.B,key=="lineB" ? "magenta" : "cyan");
            return l;
        }
        Circle C(string key)
        {
            var c=ReadCircle(Read(key),Label(key));
            drawing?.Ring(c,key=="circleB" ? "magenta" : "cyan");
            return c;
        }
        void Scalar(double result) => values["value"] = N(result);
        void Gap(double distance)
        {
            values["distancePx"] = N(distance);
            values["distance"] = values["value"] = N(distance*Positive("scale"));
        }
        void Between(Point a, Point b)
        {
            values["pointA"]=a.Coordinates;
            values["pointB"]=b.Coordinates;
            drawing?.ShowSpan(a,b);
            Gap((b-a).Length);
        }
        switch (node.Kind)
        {
            case K.Formula:
                Scalar(MeasurementFormula.Calculate(Read("formula"), Number));
                break;
            case K.AbsoluteValue: Scalar(Math.Abs(Number("value"))); break;
            case K.SquareRoot:
            {
                double input = Number("value");
                if (input<0) throw new MeasurementUnavailable("平方根的输入不能小于 0。");
                Scalar(Math.Sqrt(input));
                break;
            }
            case K.SumValues or K.AverageValues or K.StandardDeviation or K.MedianValues or K.ValueSpan or K.ArrayElement:
            {
                var list = Read("series").Split([',','，',';','；',' ','\n','\t','\r'],StringSplitOptions.RemoveEmptyEntries)
                    .Select(item=>Parse(item,"数值列表")).ToArray();
                if (list.Length==0) throw new MeasurementUnavailable("没有参与计算的数值。");
                switch (node.Kind)
                {
                    case K.SumValues: Scalar(list.Sum()); break;
                    case K.AverageValues: Scalar(list.Average()); break;
                    case K.StandardDeviation:
                        double mean = list.Average();
                        Scalar(Math.Sqrt(list.Average(v=>(v-mean)*(v-mean))));
                        break;
                    case K.ValueSpan: Scalar(list.Max()-list.Min()); break;
                    case K.MedianValues:
                        Array.Sort(list);
                        Scalar(list[(list.Length-1)/2]*.5+list[list.Length/2]*.5);
                        break;
                    default:
                        double position = Number("index");
                        if (position!=Math.Truncate(position) || position<1 || position>list.Length)
                            throw new MeasurementUnavailable($"当前数列的序号范围是 1～{list.Length}。");
                        Scalar(list[(int)position-1]);
                        break;
                }
                break;
            }
            case K.ScaleLength: Scalar(Number("value")*Positive("pitch")); break;
            case K.ScaleArea:
            {
                double pitch = Positive("pitch");
                Scalar(Number("value")*pitch*pitch); break;
            }
            case K.AngleDifference:
            {
                double degrees = Math.IEEERemainder(Number("a")-Number("b"),360);
                Scalar(degrees>=180 ? degrees-360 : degrees);
                break;
            }
            case K.MakePoint: PutPoint(values,new(Number("x"),Number("y"))); break;
            case K.PointMidpoint: PutPoint(values,(P("pointA")+P("pointB"))*.5); break;
            case K.LineThroughPoints: PutLine(values,new(P("pointA"),P("pointB"))); break;
            case K.CircleByCenter: PutCircle(values,new(P("pointXY"),Positive("radius"))); break;
            case K.CircleThroughPoints: PutCircle(values,Through(P("pointA"),P("pointB"),P("pointC"))); break;
            case K.PointLineDistance or K.PointSegmentDistance or K.PointProjection:
            {
                Point p = P("pointXY");
                Point foot = L("lineXY").Project(p,node.Kind==K.PointSegmentDistance);
                PutPoint(values,foot);
                drawing?.ShowSpan(p,foot);
                if (node.Kind!=K.PointProjection) Gap((p-foot).Length);
                break;
            }
            case K.PointCircleDistance:
            {
                Circle c = C("circleXY");
                var p=P("pointXY");
                var delta=p-c.Center;
                Gap(Math.Abs(delta.Length-c.R));
                drawing?.ShowSpan(p,c.Center+(delta.Length>1e-12 ? delta*(c.R/delta.Length) : new Point(c.R,0)));
                break;
            }
            case K.LineMeanGap or K.LineMinGap or K.LineMaxGap:
            {
                Segment lineA=L("lineA"),lineB=L("lineB");
                var gaps = Gaps(lineA,lineB);
                context.Results?.UseCurrentImage();
                if (node.Kind==K.LineMeanGap && context.Results is { Frame: { } f } results)
                    results.Seed=new(f.Camera.Id,f.Width,f.Height,f.Acquisition,lineA,lineB);
                values["overlapPx"]=N(gaps.Overlap);
                if (node.Kind==K.LineMinGap) Between(gaps.MinA,gaps.MinB);
                else if (node.Kind==K.LineMaxGap) Between(gaps.MaxA,gaps.MaxB);
                else { Gap(gaps.Mean); drawing?.ParallelGaps(lineA,lineB); }
                break;
            }
            case K.SegmentMinDistance or K.SegmentMaxDistance:
            {
                var (a,b)=Extreme(L("lineA"),L("lineB"),node.Kind==K.SegmentMinDistance);
                Between(a,b);
                break;
            }
            case K.LineAngle or K.PerpendicularError:
            {
                Point u=L("lineA").Unit, v=L("lineB").Unit;
                double angle = Math.Atan2(Math.Abs(u.Cross(v)),Math.Abs(u.Dot(v)))*180/Math.PI;
                values["angle"]=values["value"]=N(node.Kind==K.LineAngle ? angle : 90-angle);
                break;
            }
            case K.LineIntersection:
            {
                if (!TryIntersect(L("lineA"),L("lineB"),out var point,false))
                    throw new MeasurementUnavailable("两线平行或重合，无法定位唯一交点。");
                PutPoint(values,point);
                break;
            }
            case K.LineCircleDistance:
            {
                var circle=C("circleXY");
                Point foot=L("lineXY").Project(circle.Center,false);
                double length=(foot-circle.Center).Length;
                Gap(Math.Max(0,length-circle.R));
                if (length>circle.R) drawing?.ShowSpan(foot,circle.Center+(foot-circle.Center)*(circle.R/length));
                break;
            }
            case K.CircleEdgeDistance or K.CircleFarthestDistance or K.WallMinimum or K.WallMaximum or K.WallMean:
            {
                var a=C("circleA"); var b=C("circleB");
                double d=(a.Center-b.Center).Length, r=Math.Min(a.R,b.R), outer=Math.Max(a.R,b.R), width=outer-r;
                if (node.Kind==K.CircleEdgeDistance) Gap(Math.Max(0,Math.Max(d-r-outer,width-d)));
                else if (node.Kind==K.CircleFarthestDistance) Gap(d+outer+r);
                else
                {
                    if (d>width+Math.Max(1e-9,outer*1e-12))
                        throw new MeasurementUnavailable("两圆未构成内含圆环。相交或外离时可用两圆边缘最短距离。");
                    Gap(node.Kind switch
                    {
                        K.WallMinimum=>Math.Max(0,width-d),
                        K.WallMaximum=>width+d,
                        _=>MeanWall(outer,r,Math.Min(d,width))
                    });
                }
                drawing?.Circles(a,b,node.Kind);
                break;
            }
            default: throw new InvalidOperationException("未定义的测量工具。");
        }
        if (values.ContainsKey("pointXY") || values.ContainsKey("distancePx")) context.Results?.UseCurrentImage();
        if (drawing!=null && (drawing.Any || node.Kind==K.MakePoint))
        {
            if (values.TryGetValue("lineXY",out string? lineText))
            {
                var line=ReadLine(lineText,"输出直线");
                drawing.Line(line.A,line.B);
            }
            else if (values.TryGetValue("circleXY",out string? circleText)) drawing.Ring(ReadCircle(circleText,"输出圆"),"green");
            if (values.TryGetValue("pointXY",out string? pointText)) drawing.Mark(ReadPoint(pointText,"输出坐标"));
            context.DrawMeasurement?.Invoke(node,drawing);
        }
        foreach (var field in values) context.Values[field.Key] = field.Value;
        context.Text = values.GetValueOrDefault("value") ?? values.GetValueOrDefault("lineXY")
            ?? values.GetValueOrDefault("circleXY") ?? values["pointXY"];
        string unit = values.ContainsKey("distancePx") && values["distancePx"] == values["distance"] && Number("scale")==1 ? " px"
            : node.Kind switch { K.ScaleLength=>" mm", K.ScaleArea=>" mm²", K.LineAngle or K.PerpendicularError or K.AngleDifference=>"°", _=>"" };
        var detail = definition.Title + " · " + context.Text + unit;
        return new(FlowJudgement.Ok, AffectsResult:false, Detail:detail, DisplayOutput:detail);
    }
}
