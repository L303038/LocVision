using LocVision.Imaging;
using K = ZhongHao.Vision.Models.FlowNodeKind;

namespace ZhongHao.Vision.Services;

internal sealed partial class PrecisionInspection
{
    // The ROI is the search area. A component cut open by the image or ROI border is
    // not a measured edge, even if the remaining pixels form a plausible contour.
    private VisionObject Components(int threshold, bool light, double minArea, bool fill)
    {
        VisionOps.Threshold(image, out var target, light ? threshold : 0, light ? 255 : threshold);
        using var raw = target;
        VisionOps.Connection(target, out var connected);
        using var groups = connected;
        VisionOps.SelectShape(connected, out var selected, "area", "and", minArea, Math.Max(minArea, (double)w*h));
        using var larger = selected;
        VisionOps.GetDomain(image, out var domain);
        using var roi = domain;
        VisionOps.Boundary(domain, out var boundary, "inner");
        using var edges = boundary;
        VisionOps.SelectShape(selected, out var inside, "row1", "and", 1, h-2);
        using var interior = inside;
        VisionOps.SelectShape(inside, out var bottom, "row2", "and", 1, h-2);
        using var withinY = bottom;
        VisionOps.SelectShape(bottom, out var left, "column1", "and", 1, w-2);
        using var withinLeft = left;
        VisionOps.SelectShape(left, out var right, "column2", "and", 1, w-2);
        using var within = right;
        VisionOps.CountObj(right, out var number);
        using var count = number;
        if (number.I > 4096) throw new ArgumentException("候选过多，请提高最小尺寸或缩小 ROI。");
        VisionObject objects;
        if (domainPixels == null || number.I == 0) VisionOps.CopyObj(right, out objects, 1, -1);
        else
        {
            var good = new List<int>();
            for (int i = 1; i <= number.I; i++)
            {
                token.ThrowIfCancellationRequested();
                using var item = right.CopyObj(i,1);
                if (!PointRegionSet.Overlaps(item,boundary)) good.Add(i);
            }
            if (good.Count == 0) VisionOps.GenEmptyObj(out objects);
            else
            {
                using var indices = new VisionValues(good.ToArray());
                VisionOps.SelectObj(right, out objects, indices);
            }
        }
        if (!fill) return objects;
        using (objects)
        {
            VisionOps.FillUp(objects, out var solid);
            return solid;
        }
    }

    private string Size(double value) => double.IsFinite(pitch)
        ? $"{value:F2} px · {value * pitch:F3} mm" : $"{value:F2} px";

    private Result MeasureProfile()
    {
        int threshold = Int("threshold", 1, 254);
        bool light = Choice("polarity", "亮目标", "暗目标") == "亮目标";
        using var main = Components(threshold, light, Num("minArea",1,64_000_000), false);
        VisionOps.CountObj(main, out var n);
        using var count = n;
        if (n.I != 1) return Invalid($"找到 {n.I} 个完整主体。请调整目标明暗、面积或限定 ROI。");
        VisionOps.SmallestRectangle2(main, out var cy, out var cx, out var phi, out var lu, out var lv);
        using var yy = cy; using var xx = cx; using var orientation = phi; using var first = lu; using var second = lv;
        double u = lu.D, v = lv.D, a = -phi.D;
        if (u < v) { (u,v) = (v,u); a += Math.PI / 2; }
        a = Math.IEEERemainder(a, Math.PI);
        double dx = Math.Cos(a), dy = Math.Sin(a), x0 = cx.D, y0 = cy.D;
        Value("column",x0); Value("row",y0); Value("axisAngle",Degrees(a));
        Point World(double s, double t) => new(x0 + s * dx - t * dy, y0 + s * dy + t * dx);
        string Text(Point point) => new MeasurementGeometry.Point(point.X,point.Y).Coordinates;
        output["pointXY"] = Text(new(x0,y0));
        output["axisLine"] = Text(World(-u,0))+","+Text(World(u,0));
        double At(double s, double t)
        {
            var p = World(s,t);
            var value = Pixel(p.X,p.Y);
            return light ? 255 - value : value;
        }
        void Draw(double s, double t, double end, double b, string color)
        {
            var p = World(s,t); var q = World(end,b);
            Segment(p.X,p.Y,q.X,q.Y,color,3);
        }
        if (node.Kind == K.ProfileAxis)
        {
            output["lineXY"] = output["axisLine"];
            output["startXY"] = Text(World(-u,0)); output["endXY"] = Text(World(u,0));
            Value("lengthPx",2*u);
            Draw(-u,0,u,0,"cyan"); Draw(0,-v,0,v,"yellow");
            return Decision(false,"",$"中心 ({x0:F1}, {y0:F1}) · 长轴 {Degrees(a):F2}°");
        }
        if (v < 5 || u < 8) return Invalid("轮廓尺寸不足，无法提取端线。");
        int gray = light ? 255-threshold : threshold;
        double search = Num("scan",0,20000);
        if (search == 0) search = Math.Clamp(.4 * v,6,120);
        var contrasts = new List<double>();
        int endCount=Int("endProfiles",6,128);
        var pick=ReadEdgeRule();
        // 在同一条采样线上比较候选点。不因灰度反相改变操作者所选的黑到白/白到黑。
        double? PickEdge(Func<double,double> sample,double nominal,double lower)
        {
            double? hit=null;
            double best=double.PositiveInfinity;
            double high=nominal+search;
            double prev=sample(high);
            for(double s=high-1;s>=lower;s--)
            {
                double current=sample(s);
                bool normal=prev>gray && current<=gray;
                if((normal || prev<gray && current>=gray) && pick.Accept(normal!=light,light))
                {
                    double inner=sample(s-2);
                    if(normal ? inner<gray : inner>gray)
                    {
                        double at=s+1-(prev-gray)/(prev-current);
                        double contrast=pick.Select=="最强边" ? sample(at+2)-sample(at-2) : 0;
                        double rank=pick.Rank(at,nominal,contrast);
                        if(rank<best) { best=rank; hit=at; }
                        if(pick.Select=="第一条" && pick.Inward || pick.Select=="最后一条" && !pick.Inward) break;
                    }
                }
                prev=current;
            }
            return hit;
        }
        Line? EndLine(int sign)
        {
            var points = new List<Point>();
            for (int i=0;i<endCount;i++)
            {
                token.ThrowIfCancellationRequested();
                double t=v*(40.0*i/(endCount-1)-20)/31;
                if(PickEdge(s=>At(sign*s,t),u,Math.Max(0,u-search)) is double hit) points.Add(new(t,sign*hit));
            }
            var line = FitEdge(points,Math.Clamp(v*.025,1.5,8));
            if (line is not { } l || l.Samples < Math.Max(6,endCount/2)) return null;
            contrasts.Add(Median(points.Select(p => Math.Abs(At(p.Y+sign*2,p.X)-At(p.Y-sign*2,p.X))).Where(double.IsFinite)));
            output[node.Kind == K.ChamferAngle ? "lineXY" : sign < 0 ? "lineA" : "lineB"] =
                Text(World(l.At(-.72*v),-.72*v))+","+Text(World(l.At(.72*v),.72*v));
            Draw(l.At(-.72*v),-.72*v,l.At(.72*v),.72*v,"cyan");
            return l;
        }

        bool angleOnly = node.Kind == K.ChamferAngle;
        int end = angleOnly && Choice("end","A 端","B 端") == "B 端" ? 1 : -1;
        if (EndLine(end) is not { } e1) return Invalid("所选端线的有效卡尺点不足。");
        var opposite = angleOnly ? null : EndLine(1);
        if (!angleOnly && opposite == null) return Invalid("另一端的有效卡尺点不足。");
        Value("coverage",100.0*(e1.Samples+(opposite?.Samples ?? 0))/(angleOnly ? endCount : 2*endCount));
        double contrast = contrasts.Min();
        Value("edgeContrast",contrast);
        if (!double.IsFinite(contrast) || contrast < Int("edgeMinimum")) return Invalid("端线灰度差不足。");
        if (node.Kind == K.ProfileLength)
        {
            var e2 = opposite!.Value;
            double length = (e2.Intercept-e1.Intercept)/Hypot(1,(e1.Slope+e2.Slope)*.5);
            if (length <= 0) return Invalid("未找到有效长度。");
            bool ng = limits && !Within(length*pitch,"lengthMin","lengthMax");
            Value("lengthPx",length); Value("lengthMm",length*pitch); Value("lengthNg",ng?1:0);
            Draw(e1.Intercept,0,e2.Intercept,0,ng ? "red" : "green");
            return Decision(ng,"LENGTH","长度 " + Size(length));
        }
        if (node.Kind == K.EndParallelism)
        {
            double error = Degrees(Math.Abs(Math.IEEERemainder(Math.Atan(e1.Slope)-Math.Atan(opposite!.Value.Slope),Math.PI)));
            bool ng = limits && error > Num("parallel",0,90);
            Value("parallelError",error); Value("parallelNg",ng?1:0);
            return Decision(ng,"PARALLEL",$"端线角差 {error:F3}°");
        }

        string side = Choice("corner","自动","上侧","下侧");
        double start = Num("startPx",0,u), stop = Num("stopPx",0,u);
        if (stop == 0) stop = Math.Min(u*.75, Math.Max(10,v*.16));
        if (stop-start < 5) throw new ArgumentException("倒角的结束内缩量须比起始内缩量至少大 5 px。");
        int bevelCount=Int("bevelProfiles",6,128);
        var found = new List<(int Side,Line Fit,double From,double To)>();
        foreach (int corner in new[] {-1,1})
        {
            if (corner < 0 && side == "下侧" || corner > 0 && side == "上侧") continue;
            var samples = new List<Point>();
            double from = e1.At(corner*v) - end*start, to = e1.At(corner*v) - end*stop;
            for (int i=0;i<bevelCount;i++)
            {
                token.ThrowIfCancellationRequested();
                double s=from+(to-from)*i/(bevelCount-1);
                if(PickEdge(t=>At(s,corner*t),v,1e-9) is double hit) samples.Add(new(s,corner*hit));
            }
            if (FitEdge(samples,1.6) is { } fit && fit.Samples >= Math.Max(6,(int)Math.Ceiling(.6*bevelCount)) && fit.Error < 1.5 &&
                fit.Slope * corner * end < -.04) found.Add((corner,fit,from,to));
        }
        if (found.Count != 1) return Invalid(found.Count == 0 ? "该端未找到有效斜边，请检查测量侧和内缩量。" : "上下两侧都有斜边，请指定测量侧。");
        var bevel = found[0];
        double angle = Degrees(Math.Abs(Math.IEEERemainder(Math.Atan2(1,e1.Slope)-Math.Atan(bevel.Fit.Slope),Math.PI)));
        bool bad = limits && !Within(angle,"angleMin","angleMax");
        output["end"] = end < 0 ? "A" : "B"; output["side"] = bevel.Side < 0 ? "上" : "下";
        Value("angle",angle); Value("angleNg",bad ? 1 : 0);
        output["bevelLine"] = Text(World(bevel.From,bevel.Fit.At(bevel.From)))+","+Text(World(bevel.To,bevel.Fit.At(bevel.To)));
        Draw(bevel.From,bevel.Fit.At(bevel.From),bevel.To,bevel.Fit.At(bevel.To),bad ? "red" : "yellow");
        return Decision(bad,"ANGLE",$"{output["end"]} 端{output["side"]}侧倒角 {angle:F2}°");
    }
}
