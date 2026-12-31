using System.Globalization;
using LocVision.Imaging;
using K = ZhongHao.Vision.Models.FlowNodeKind;

namespace ZhongHao.Vision.Services;

internal sealed partial class PrecisionInspection
{
    internal static CircleReference? ReferenceFor(K kind, IReadOnlyDictionary<string,string> fields)
    {
        if (!ReferenceTool(kind) || fields.GetValueOrDefault("code") == "INVALID") return null;
        double Get(string key) => double.Parse(fields[key], CultureInfo.InvariantCulture);
        return new(Get("column"),Get("row"),Get("radiusPx"),
            kind == K.AnnularBand ? Get("innerRadiusPx") : null,
            kind == K.AnnularBand ? Get("outerRadiusPx") : null);
    }

    private Ring? LocateCircle()
    {
        double min = Num("minDiameter",4,20000), max = Num("maxDiameter",0,20000);
        if (max == 0) max = Math.Min(w,h);
        if (min > max) throw new ArgumentException("最小直径不能超过最大直径或画面短边。");
        bool light = Choice("polarity","亮目标","暗目标") == "亮目标";
        using var solid = Components(Int("threshold",1,254),light,Math.Max(3,min),true);
        VisionOps.SelectShape(solid,out var round,"circularity","and",Num("circularity",0,1),1);
        using var candidates = round;
        VisionOps.CountObj(round,out var number);
        using var count = number;
        if (number.I == 0) return null;
        VisionOps.SmallestCircle(round,out var yy,out var xx,out var rr);
        using var rows = yy; using var cols = xx; using var radii = rr;
        Ring? match = null;
        for (int i=0;i<rr.Length;i++)
        {
            double diameter = rr[i].D*2;
            if (diameter < min || diameter > max) continue;
            if (match != null) return null;
            match = new(xx[i].D, yy[i].D, rr[i].D);
        }
        return match;
    }

    private void CircleFields(Ring c)
    {
        Value("row",c.Y); Value("column",c.X); Value("radiusPx",c.R);
        output["pointXY"] = new MeasurementGeometry.Point(c.X,c.Y).Coordinates;
        output["circleXY"] = output["pointXY"] + "," + MeasurementGeometry.N(c.R);
    }

    private Result MeasureCircle()
    {
        Ring ReadReference()
        {
            var c = MeasurementGeometry.ReadCircle(Read("circleXY"),"参考圆");
            if (c.Center.X<0 || c.Center.X>w-1 || c.Center.Y<0 || c.Center.Y>h-1 || c.R<2 || c.R>Math.Max(w,h))
                throw new MeasurementUnavailable("请选择图内圆心，参考半径应介于 2 px 与画面长边之间。");
            return new(c.Center.X,c.Center.Y,c.R);
        }
        bool locate = node.Kind is K.LocateBore or K.LocateOuterCircle;
        bool diameter = node.Kind is K.InnerDiameter or K.OuterDiameter;
        string mode = locate ? "自动定位" : Read("centerMode");
        Ring? candidate = mode switch
        {
            "自动定位" => LocateCircle(),
            "选择圆结果" => ReadReference(),
            "指定圆心" => new Ring(Num("centerX",0,w-1),Num("centerY",0,h-1),Num("referenceRadius",2,Math.Max(w,h))),
            "上游圆定位" or "上游环带" => reference is { } r ? new Ring(r.X,r.Y,r.Radius) : null,
            _ => throw new ArgumentException("圆心来源无效。")
        };
        if (candidate is not { } c) return Invalid(mode == "自动定位" ?
            "未找到唯一完整圆形目标，请核对明暗、直径和圆度，或先限定 ROI。" : "当前图像还没有有效的上游圆定位。");
        if (mode == "上游环带" && (node.Kind == K.AnnularBand || diameter || reference?.Inner == null || reference.Outer == null))
            return Invalid("请先在当前图像上提取环带。");
        if (diameter) return MeasureDiameter(c,node.Kind == K.InnerDiameter);
        CircleFields(c);
        if (locate)
        {
            Circle(c.X,c.Y,c.R,"cyan");
            double d = Math.Clamp(.1*c.R,3,15);
            Segment(c.X-d,c.Y,c.X+d,c.Y,"yellow",2);
            Segment(c.X,c.Y-d,c.X,c.Y+d,"yellow",2);
            return Decision(false,"",$"圆心 ({c.X:F2}, {c.Y:F2}) · 半径 {c.R:F2} px");
        }

        double inner,outer;
        if (mode == "上游环带") { inner = reference!.Inner!.Value; outer = reference.Outer!.Value; }
        else
        {
            var band = Range("bandStart","bandEnd",0,100);
            inner = c.R*band.min; outer = c.R*band.max;
        }
        if (outer-inner < 1 || c.X-outer < 0 || c.Y-outer < 0 || c.X+outer >= w-1 || c.Y+outer >= h-1)
            return Invalid("环带不足一个像素或超出画面，请调整圆心、参考半径与检测范围。");
        Value("innerRadiusPx",inner); Value("outerRadiusPx",outer);
        if (inner > 0) Circle(c.X,c.Y,inner,"cyan");
        Circle(c.X,c.Y,outer,"cyan");
        VisionOps.GenCircle(out var disk,c.Y,c.X,outer);
        using var owned = disk;
        VisionObject annulus;
        if (inner > 0)
        {
            VisionOps.GenCircle(out var core,c.Y,c.X,inner);
            using var cut = core;
            VisionOps.Difference(disk,core,out annulus);
        }
        else VisionOps.CopyObj(disk,out annulus,1,1);
        using var zone = annulus;
        if (domainPixels != null)
        {
            VisionOps.GetDomain(image,out var active);
            using var valid = active;
            VisionOps.Difference(zone,active,out var missing);
            using var unused = missing;
            if (RegionArea(unused) > 0) return Invalid("检测环带超出上游有效区域，请调整 ROI 或半径。");
        }
        switch (node.Kind)
        {
            case K.AnnularBand:
                VisionOps.RegionToBin(zone,out selectionMask,255,0,w,h);
                Value("area",RegionArea(zone));
                return Decision(false,"",$"环带半径 {inner:F1}～{outer:F1} px · 面积 {output["area"]} px²");
            case K.RingSaturation:
            {
                VisionOps.ReduceDomain(image,zone,out var view);
                using var gray = view;
                VisionOps.Threshold(view,out var bright,Int("satLevel",1),255);
                using var high = bright;
                double area = RegionArea(zone), saturated = RegionArea(bright);
                if (area <= 0) return Invalid("环带为空。");
                double ratio = 100*saturated/area;
                bool ng = ratio > Num("satMax",0,100);
                Value("area",area); Value("saturatedPixels",saturated); Value("saturation",ratio);
                Value("saturationNg",ng ? 1 : 0);
                VisionOps.RegionToBin(bright,out selectionMask,255,0,w,h);
                return Decision(ng,"SATURATION",$"饱和像素 {saturated:G} · {ratio:F2}%");
            }
            case K.FaceScratch or K.BevelScratch: return InspectStreaks(c,zone);
            case K.BrightParticle or K.Fibre: return InspectParticles(zone);
            case K.RingDarkSpot or K.RidgeBreak or K.RidgeDisplacement:
                var result = InspectPolar(c,inner/c.R,outer/c.R,true,null);
                if (result.Poor) return Invalid($"亮带可见度 {output["visible"]}% 不足，无法判定。");
                return CandidateResult();
            case K.GrindingArc or K.BevelWidth or K.RimNotch: return MeasureRadialBand(c,inner,outer);
            default: throw new InvalidOperationException("没有匹配的环形工具。");
        }
    }

    private static double RegionArea(VisionObject region)
    {
        VisionOps.AreaCenter(region,out var area,out var y,out var x);
        using (area) using (y) using (x) return area.Length == 0 ? 0 : area.D;
    }

    // 端线与直径的坐标都从工件中心向外递增。取边次序和手动黑白极性以操作者所选箭头为准。
    private readonly record struct EdgeRule(bool Inward,string Transition,string Select)
    {
        internal bool Accept(bool brighterOutward,bool lightObject)=>Transition switch
        {
            "按目标明暗"=>brighterOutward!=lightObject,
            "暗到亮"=>brighterOutward!=Inward,
            "亮到暗"=>brighterOutward==Inward,
            _=>true
        };
        internal double Rank(double radius,double nominal,double contrast)=>Select switch
        {
            "最强边"=>-Math.Abs(contrast),"第一条"=>Inward ? -radius : radius,
            "最后一条"=>Inward ? radius : -radius, _=>Math.Abs(radius-nominal)
        };
    }
    private EdgeRule ReadEdgeRule()=>new(Choice("direction","从内向外","从外向内")=="从外向内",
        Choice("transition","按目标明暗","不限","暗到亮","亮到暗"),Choice("select","第一条","最后一条","最近边","最强边"));

    private Result MeasureDiameter(Ring seed, bool hole)
    {
        int n = Int("rays",24,720);
        if (n%2 != 0) throw new ArgumentException("对向卡尺数量须为偶数。");
        double span = seed.R * Num("search",1,95)/100, residual = Num("reject",.3,200);
        int gray = Int("threshold",1,254);
        bool light = Choice("polarity","亮目标","暗目标") == "亮目标";
        var pick=ReadEdgeRule();
        int sampleWidth=Int("sampleWidth",1,31);
        var rays = new Point?[n];
        var contrasts = new double[n];
        for (int i=0;i<n;i++)
        {
            token.ThrowIfCancellationRequested();
            double a = i*Math.Tau/n, dx = Math.Cos(a), dy = Math.Sin(a);
            double Sample(double r)
            {
                double x=seed.X+dx*r, y=seed.Y+dy*r;
                if(sampleWidth==1) return Pixel(x,y);
                double sum=0;
                for(int j=0;j<sampleWidth;j++)
                {
                    double offset=j-(sampleWidth-1)*.5;
                    sum+=Pixel(x-dy*offset,y+dx*offset);
                }
                return sum/sampleWidth;
            }
            double from = Math.Max(2,seed.R-span-2), to = seed.R+span+2;
            double previous = Sample(from), nearest = double.PositiveInfinity;
            for (double r = from+1; r <= to; r++)
            {
                double current = Sample(r);
                bool rising=previous<gray && current>=gray;
                if ((rising || previous>gray && current<=gray) && pick.Accept(rising,light))
                {
                    double edge = r-1+(gray-previous)/(current-previous);
                    double difference = (Sample(edge+2)-Sample(edge-2))*(rising ? 1 : -1);
                    double rank=pick.Rank(edge,seed.R,difference);
                    if (difference>0 && rank<nearest && Math.Abs(edge-seed.R)<=span)
                    {
                        nearest = rank;
                        rays[i] = new(seed.X+edge*dx,seed.Y+edge*dy);
                        contrasts[i] = difference;
                    }
                }
                previous=current;
            }
        }
        var fit = Fit(rays.OfType<Point>().ToArray(),residual);
        if (fit is not { } c) return Invalid("有效边缘点不足，无法拟合圆。");
        var bad = rays.Select(p => p == null || c.Residual(p.Value) > residual).ToArray();
        int valid = bad.Count(b => !b);
        double coverage = 100.0*valid/n, gap = 360.0*LongestArc(bad).Count/n;
        Value("coverage",coverage); Value("gapDeg",gap); Value("radialPoints",valid);
        double contrast = Median(contrasts.Where((_,i)=>!bad[i]));
        Value("edgeContrast",contrast);
        if (coverage < Num("coverage",1,100) || gap > Num("gap",0,360)) return Invalid($"轮廓不足 · 有效 {valid}/{n} · 缺弧 {gap:F1}°");
        if (!double.IsFinite(contrast) || contrast < Int("edgeMinimum")) return Invalid("圆边灰度差不足。");
        var chords = new List<double>();
        for (int i=0;i<n/2;i++)
        {
            int j=i+n/2;
            if (!bad[i] && !bad[j] && rays[i] is { } p && rays[j] is { } q)
                chords.Add(Hypot(p.X-q.X,p.Y-q.Y));
        }
        double chord = chords.Count < 3 ? double.NaN : hole ? chords.Min() : chords.Max();
        bool useFit = Choice("diameterMode","拟合直径",hole ? "对向最小直径" : "对向最大直径") == "拟合直径";
        if (!useFit && !double.IsFinite(chord)) return Invalid("有效对向卡尺不足。");
        double diameter = useFit ? 2*c.R : chord;
        string prefix = hole ? "inner" : "outer";
        bool fail = limits && !Within(diameter*pitch,prefix+"Min",prefix+"Max");
        CircleFields(c);
        var hits=rays.Where((v,i)=>!bad[i] && v!=null).Select(p=>p!.Value).ToArray();
        if(hits.Length>0)
        {
            using var ys=new VisionValues(hits.Select(p=>p.Y).ToArray());
            using var xs=new VisionValues(hits.Select(p=>p.X).ToArray());
            VisionOps.GenCrossContourXld(out var crosses,ys,xs,Math.Clamp(c.R*.04,2,6),Math.PI/4);
            Overlay(crosses,"yellow",1);
        }
        Circle(c.X,c.Y,c.R,fail ? "red" : hole ? "cyan" : "green");
        Value(hole ? "minChordPx" : "maxChordPx",chord);
        Value(prefix+"Px",diameter); Value(prefix+"Mm",diameter*pitch); Value(prefix+"Ng",fail?1:0);
        return Decision(fail,"DIAMETER",$"{(hole ? "内径" : "外径")} {Size(diameter)} · 有效 {valid}/{n}");
    }
}
