using System.Globalization;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

internal static class MeasurementGeometry
{
    internal readonly record struct Point(double X, double Y)
    {
        public static Point operator +(Point a,Point b) => new(a.X+b.X,a.Y+b.Y);
        public static Point operator -(Point a,Point b) => new(a.X-b.X,a.Y-b.Y);
        public static Point operator *(Point a,double scale) => new(a.X*scale,a.Y*scale);
        internal double Dot(Point other) => X*other.X+Y*other.Y;
        internal double Cross(Point other) => X*other.Y-Y*other.X;
        internal double Length => double.Hypot(X,Y);
        internal Point Left => new(-Y,X);
        internal string Coordinates => N(X)+","+N(Y);
    }

    internal readonly record struct Segment(Point A,Point B)
    {
        internal double Length => (B-A).Length;
        internal Point Unit => Length > 1e-9 ? (B-A)*(1/Length) : throw new MeasurementUnavailable("直线的两个端点重合。");
        internal Point Project(Point p, bool clamp)
        {
            var dir = Unit;
            double position = (p-A).Dot(dir);
            return A+dir*(clamp ? Math.Clamp(position,0,Length) : position);
        }
    }
    internal readonly record struct Circle(Point Center,double R);

    internal static string N(double value) => double.IsFinite(value)
        ? (value == 0 ? "0" : value.ToString("G15", CultureInfo.InvariantCulture))
        : throw new MeasurementUnavailable("数值超出可计算范围。");
    internal static double Parse(string text, string label)
    {
        if (!double.TryParse(text.Trim(),NumberStyles.Float,CultureInfo.InvariantCulture,out double value) || !double.IsFinite(value))
            throw new MeasurementUnavailable($"「{label}」需要有效数值，请手填或选择有测量结果的工具。");
        return value;
    }
    internal static double[] Coordinates(string text, int count, string label)
    {
        var pieces = text.Split([',','，',';','；',' ','\t','\n','\r'],StringSplitOptions.RemoveEmptyEntries);
        if (pieces.Length != count) throw new MeasurementUnavailable($"「{label}」需要 {count} 个坐标参数，请检查上游测量。");
        var numbers = pieces.Select(item=>Parse(item,label)).ToArray();
        if (numbers.Any(number => Math.Abs(number)>1e10)) throw new MeasurementUnavailable("坐标或半径超出范围。");
        return numbers;
    }
    internal static Point ReadPoint(string text,string label)
    {
        var a = Coordinates(text,2,label);
        return new(a[0],a[1]);
    }
    internal static Segment ReadLine(string text,string label)
    {
        var a = Coordinates(text,4,label);
        var line = new Segment(new(a[0],a[1]),new(a[2],a[3]));
        _ = line.Unit;
        return line;
    }
    internal static Circle ReadCircle(string text,string label)
    {
        var a = Coordinates(text,3,label);
        if (a[2] <= 0) throw new MeasurementUnavailable($"「{label}」的圆半径须大于 0。");
        return new(new(a[0],a[1]),a[2]);
    }
    internal static void PutPoint(IDictionary<string,string> fields,Point point)
    {
        if (Math.Abs(point.X)>1e10 || Math.Abs(point.Y)>1e10) throw new MeasurementUnavailable("坐标超出范围。");
        fields["pointXY"] = point.Coordinates;
        fields["column"] = N(point.X);
        fields["row"] = N(point.Y);
    }
    internal static void PutCircle(IDictionary<string,string> fields,Circle circle)
    {
        if (circle.R<=0 || circle.R>1e10) throw new MeasurementUnavailable("圆半径须为正数且不超过 1e10。");
        PutPoint(fields,circle.Center);
        fields["circleXY"] = circle.Center.Coordinates+","+N(circle.R);
        fields["radiusPx"] = N(circle.R);
        fields["diameterPx"] = N(2*circle.R);
    }
    internal static string LineText(Point a, Point b) => a.Coordinates+","+b.Coordinates;
    internal static void PutLine(IDictionary<string,string> fields,Segment line)
    {
        Point a = line.A, b = line.B, unit = line.Unit;
        fields["lineXY"] = LineText(a,b);
        fields["startXY"] = a.Coordinates;
        fields["endXY"] = b.Coordinates;
        fields["x1"] = N(a.X); fields["y1"] = N(a.Y);
        fields["x2"] = N(b.X); fields["y2"] = N(b.Y);
        fields["lengthPx"] = N(line.Length);
        fields["angle"] = N(Math.Atan2(unit.Y,unit.X)*180/Math.PI);
        PutPoint(fields,(a+b)*.5);
    }

    internal static Circle Through(Point a, Point b, Point c)
    {
        var p = b-a; var q = c-a;
        double d = 2*p.Cross(q);
        if (Math.Abs(d) <= 1e-10*Math.Max(1,p.Length*q.Length))
            throw new MeasurementUnavailable("三点重合或近似共线，不能确定唯一圆。");
        var relative = (p.Left*q.Dot(q)-q.Left*p.Dot(p))*(1/d);
        return new(a+relative,relative.Length);
    }

    internal static bool TryIntersect(Segment a,Segment b,out Point point,bool finite)
    {
        var u = a.Unit; var v = b.Unit;
        double cross = u.Cross(v);
        point = default;
        if (Math.Abs(cross) <= 1e-12) return false;
        double s = (b.A-a.A).Cross(v)/cross, t = (b.A-a.A).Cross(u)/cross;
        point = a.A+u*s;
        return !finite || (s >= -1e-9 && s <= a.Length+1e-9 && t >= -1e-9 && t <= b.Length+1e-9);
    }

    internal static (Point A,Point B) Extreme(Segment a,Segment b,bool nearest)
    {
        if (nearest && TryIntersect(a,b,out var hit,true)) return (hit,hit);
        (Point P,Point Q)[] pairs = nearest
            ? [(a.A,b.Project(a.A,true)),(a.B,b.Project(a.B,true)),(a.Project(b.A,true),b.A),(a.Project(b.B,true),b.B)]
            : [(a.A,b.A),(a.A,b.B),(a.B,b.A),(a.B,b.B)];
        return nearest ? pairs.MinBy(pair=>(pair.P-pair.Q).Length) : pairs.MaxBy(pair=>(pair.P-pair.Q).Length);
    }

    // Perpendicular gap g(s) is affine over the common projection on A. Integrate |g|
    // exactly, splitting at its zero when the two lines cross inside that interval.
    internal static (double Mean,double Overlap,Point MinA,Point MinB,Point MaxA,Point MaxB) Gaps(Segment a,Segment b)
    {
        Point u = a.Unit, n = u.Left;
        double s0 = (b.A-a.A).Dot(u), s1 = (b.B-a.A).Dot(u);
        double from = Math.Max(0,Math.Min(s0,s1)), to = Math.Min(a.Length,Math.Max(s0,s1));
        if (to-from <= Math.Max(1e-9,b.Length*1e-12))
            throw new MeasurementUnavailable("沿基准线 A 没有共同投影长度。垂直或错开的线段可用「线段最近点距离」。");
        double g0 = (b.A-a.A).Dot(n), g1 = (b.B-a.A).Dot(n);
        double Gap(double s) => g0+(g1-g0)*((s-s0)/(s1-s0));
        double p = Gap(from), q = Gap(to), x = Math.Abs(p), y = Math.Abs(q);
        bool cross = p*q < 0;
        double mean = cross ? (x*x+y*y)/(2*(x+y)) : (x+y)*.5;
        double min = cross ? from+(to-from)*x/(x+y) : x<=y ? from : to;
        double max = x>=y ? from : to;
        var first = a.A+u*min; var last = a.A+u*max;
        return (mean,to-from,first,cross ? first : first+n*Gap(min),last,last+n*Gap(max));
    }

    internal static double MeanWall(double outer,double inner,double offset)
    {
        if (offset == 0) return outer-inner;
        double total = 0;
        // Rays originate at the inner center. Opposite rays cancel the signed offset term.
        for (int i=0;i<720;i++)
        {
            double perpendicular = offset * Math.Sin(i*Math.Tau/720);
            total += Math.Sqrt(Math.Max(0,(outer-perpendicular)*(outer+perpendicular))) - inner;
        }
        return Math.Max(0,total/720);
    }
}
