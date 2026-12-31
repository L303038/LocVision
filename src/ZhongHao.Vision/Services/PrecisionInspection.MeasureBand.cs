using LocVision.Imaging;
using K = ZhongHao.Vision.Models.FlowNodeKind;

namespace ZhongHao.Vision.Services;

internal sealed partial class PrecisionInspection
{
    private Result CandidateResult()
    {
        bool ng = boxes.Count > Int("allow",0,1000);
        string code = node.Kind is K.FaceScratch or K.BevelScratch or K.RimNotch ? "FACE_CANDIDATE" : "BORE_CANDIDATE";
        return Decision(ng,code,$"{ProjectFlowToolCatalog.Find(node.Kind)!.Title} · 候选 {boxes.Count}");
    }

    private Result InspectParticles(VisionObject zone)
    {
        var (min,max) = Range("areaMin","areaMax",1,64_000_000);
        VisionOps.ReduceDomain(image,zone,out var selected);
        using var constrained = selected;
        VisionOps.Threshold(selected,out var blobs,Int("level",1),255);
        using var lights = blobs;
        VisionOps.Connection(blobs,out var connected);
        using var groups = connected;
        VisionOps.SelectShape(connected,out var sized,"area","and",min,max);
        using var filtered = sized;
        int peak = Int("peak");
        bool dot = node.Kind == K.BrightParticle;
        double longest = dot ? Num("dot",1,10000) : 0;
        double roundness = dot ? Num("round",0,1) : 0;
        var lengths = dot ? (0d,0d) : Range("wireMin","wireMax",1,20000);
        double maxWidth = dot ? 0 : Num("maxWidth",1,10000);
        double minRatio = dot ? 0 : Num("minRatio",1,10000);
        InspectBoxes(sized, (_,_,length,width,_,region) =>
        {
            if (dot)
            {
                if (length > longest) return false;
                VisionOps.Circularity(region,out var score);
                using (score) if (score.D < roundness) return false;
            }
            else if (length < lengths.Item1 || length > lengths.Item2 || width > maxWidth || length < minRatio*width) return false;
            VisionOps.MinMaxGray(region,image,0,out var low,out var high,out var range);
            using (low) using (high) using (range) return high.D >= peak;
        });
        Value(dot ? "particles" : "fibres",boxes.Count);
        return CandidateResult();
    }

    private Result InspectStreaks(Ring c,VisionObject zone)
    {
        double minLength = Num("minLength",2,20000), maxWidth = Num("maxWidth",1,10000), minRatio = Num("minRatio",1,1000);
        VisionOps.MeanImage(image,out var local,17,17);
        using var background = local;
        VisionOps.DynThreshold(image,local,out var bright,Int("contrast",1),"light");
        using var candidates = bright;
        VisionOps.Intersection(bright,zone,out var clipped);
        using var inside = clipped;
        VisionOps.Connection(clipped,out var regions);
        using var groups = regions;
        VisionOps.SelectShape(regions,out var sized,"area","and",minLength*.5,64_000_000);
        using var filtered = sized;
        bool bevel = node.Kind == K.BevelScratch;
        InspectBoxes(sized,(x,y,length,width,phi,_) =>
        {
            if (length < minLength || width > maxWidth || length < width*minRatio) return false;
            if (!bevel) return true;
            double dx = x-c.X, dy = y-c.Y;
            return Math.Abs(dx*Math.Cos(phi)-dy*Math.Sin(phi)) > .5*Hypot(dx,dy);
        });
        Value(bevel ? "chamferCount" : "faceCount",boxes.Count);
        return CandidateResult();
    }

    private void InspectBoxes(VisionObject objects,Func<double,double,double,double,double,VisionObject,bool> keep)
    {
        VisionOps.CountObj(objects,out var amount);
        using var count = amount;
        if (amount.I == 0) return;
        if (amount.I > 10000) throw new ArgumentException("候选过多，请调整灰度或尺寸参数。");
        VisionOps.SmallestRectangle2(objects,out var row,out var column,out var phi,out var a,out var b);
        using var rr = row; using var cc = column; using var pp = phi; using var aa = a; using var bb = b;
        for (int i=0;i<amount.I;i++)
        {
            token.ThrowIfCancellationRequested();
            using var item = objects.CopyObj(i+1,1);
            double length = 2*Math.Max(a[i].D,b[i].D)+1, width = 2*Math.Min(a[i].D,b[i].D)+1;
            double angle = phi[i].D + (a[i].D < b[i].D ? Math.PI/2 : 0);
            if (!keep(column[i].D,row[i].D,length,width,angle,item)) continue;
            VisionOps.SmallestRectangle1(item,out var y1,out var x1,out var y2,out var x2);
            using (y1) using (x1) using (y2) using (x2) Mark(new(y1.I,x1.I,y2.I,x2.I),"red");
        }
    }

    private Result MeasureRadialBand(Ring c,double inner,double outer)
    {
        int start = (int)Math.Ceiling(inner), end = (int)Math.Floor(outer), n = Int("rays",24,720);
        if (end-start < 4) return Invalid("环带过窄，无法取得有效径向样本。");
        bool arc = node.Kind == K.GrindingArc, bevel = node.Kind == K.BevelWidth;
        int level = Int(arc ? "endLight" : "edgeLevel",1,254);
        double ratio = arc ? Num("endRatio",.01,100)/100 : 0;
        bool lightBackground = arc || bevel || Choice("edgePolarity","亮背景","暗背景") == "亮背景";
        int ridge = bevel ? Int("ridge",1,254) : 0;
        int separation = bevel ? Int("separation",1,end-start-1) : 0;
        var flags = new bool[n];
        var radii = new double[n];
        var widths = new List<double>();
        var line = new double[end-start+1];
        int valid = 0;
        for (int i=0;i<n;i++)
        {
            token.ThrowIfCancellationRequested();
            double a = Math.Tau*i/n, dx = Math.Cos(a), dy = Math.Sin(a);
            int bright = 0;
            bool complete = true;
            for (int j=0;j<line.Length;j++)
            {
                var shade = line[j] = Pixel(c.X+(start+j)*dx,c.Y+(start+j)*dy);
                if (!double.IsFinite(shade)) { complete = false; break; }
                if (shade >= level) bright++;
            }
            if (!complete) continue;
            if (arc)
            {
                flags[i] = bright >= ratio*line.Length;
                valid++;
                continue;
            }
            int k = line.Length-1;
            while (k>=0 && (lightBackground ? line[k] >= level : line[k] <= level)) k--;
            if (k < 0 || k == line.Length-1) continue;
            double edge = k+(level-line[k])/(line[k+1]-line[k]);
            radii[i] = start+edge;
            if (!bevel) { valid++; continue; }
            int last = k-separation+1;
            while (last >= 0 && line[last] < ridge) last--;
            if (last < 0) continue;
            int first = last;
            while (first > 0 && line[first-1] >= ridge) first--;
            if (first == 0) continue;
            double middle = (first+last)*.5;
            widths.Add(edge-middle);
            valid++;
            if (i % Math.Max(n/90,1) == 0)
                Segment(c.X+(start+middle)*dx,c.Y+(start+middle)*dy,c.X+radii[i]*dx,c.Y+radii[i]*dy,"green",2);
        }
        if (arc)
        {
            if (valid != n) return Invalid("部分取样超出有效区域，无法估计覆盖角。");
            var (first,span) = LongestArc(flags);
            if (span < 2 || span == n) return Invalid("没有可辨认的独立亮弧。");
            for (int i=0;i<span;i++) flags[(first+i)%n] = false;
            if (LongestArc(flags).Count >= span*.6) return Invalid("存在多段相近亮弧，无法确定端头。");
            double grind = 360d*(n-span)/n;
            Value("grindDeg",grind); Value("endSpanDeg",360-grind);
            Value("startDeg",360.0*((first+span)%n)/n); Value("endDeg",360.0*first/n);
            bool fail = limits && !Within(grind,"grindMin","grindMax");
            Value("grindNg",fail?1:0);
            foreach (int r in new[] {first,first+span})
            {
                double dx = Math.Cos(Math.Tau*r/n), dy = Math.Sin(Math.Tau*r/n);
                Segment(c.X+inner*dx,c.Y+inner*dy,c.X+outer*dx,c.Y+outer*dy,"yellow");
            }
            return Decision(fail,"GRIND_ANGLE",$"覆盖角 {grind:F2}°");
        }

        double coverage = 100d*valid/n;
        Value("radialPoints",valid); Value("coverage",coverage);
        if (valid < 3 || coverage < Num("coverage",1,100)) return Invalid($"有效径向样本 {valid}/{n}，请检查环带与灰度阈值。");
        if (bevel)
        {
            double minimum = widths.Min(),median = Median(widths),maximum = widths.Max();
            foreach (var (key,value) in new[] {("Min",minimum),("Median",median),("Max",maximum)})
            {
                Value("width"+key+"Px",value); Value("width"+key+"Mm",value*pitch);
            }
            bool bad = limits && (!Within(minimum*pitch,"widthMin","widthMax") || !Within(maximum*pitch,"widthMin","widthMax"));
            Value("widthNg",bad?1:0);
            return Decision(bad,"BEVEL_LIMIT","倒角宽度中位值 " + Size(median));
        }
        double depth = Num("notch",.1,10000), minSpan = Num("notchSpan",.1,180);
        int side = Math.Clamp((int)Math.Ceiling(n/40.0),2,n/4);
        for (int i=0;i<n;i++)
            flags[i] = radii[i]>0 && Math.Min(radii[(i+n-side)%n],radii[(i+side)%n])-radii[i] >= depth;
        for (int i=0;i<n;i++)
        {
            if (!flags[i] || flags[(i+n-1)%n]) continue;
            int width = 1;
            while (width<n && flags[(i+width)%n]) width++;
            if (360d*width/n < minSpan) continue;
            var points = Enumerable.Range(i,width).Select(j =>
            {
                double a = Math.Tau*j/n, r = radii[j%n];
                return new Point(c.X+r*Math.Cos(a),c.Y+r*Math.Sin(a));
            }).ToArray();
            Mark(new(Math.Max(0,(int)points.Min(p=>p.Y)-3),Math.Max(0,(int)points.Min(p=>p.X)-3),
                Math.Min(h-1,(int)points.Max(p=>p.Y)+3),Math.Min(w-1,(int)points.Max(p=>p.X)+3)),"red");
        }
        Value("notches",boxes.Count);
        return CandidateResult();
    }
}
