using LocVision.Imaging;
using ZhongHao.Vision.Models;
using K = ZhongHao.Vision.Models.FlowNodeKind;
using static ZhongHao.Vision.Services.MeasurementGeometry;

namespace ZhongHao.Vision.Services;

internal static partial class RegionMeasurements
{
    internal sealed record Result(InspectionFrame Frame, Dictionary<string,string> Values, string Detail);
    internal static Result Run(FlowNode node,FlowRunContext context,CameraProfile camera,VisionObject image,
        WorkflowInspectionEngine engine,string source,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var values = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase) { ["source"] = source };
        var spec = ProjectFlowToolCatalog.Find(node.Kind)!;
        string Read(string key) => ProjectFlowToolCatalog.Read(node,context,key);
        double Number(string key,double min,double max)
        {
            var label=spec.Parameters.First(p=>p.Key==key).Label;
            double value=Parse(Read(key),label);
            if (value<min || value>max) throw new MeasurementUnavailable($"{label} 应在 {min}～{max} 范围内。");
            return value;
        }
        int Integer(string key,int min,int max)
        {
            double value=Number(key,min,max);
            if (value!=Math.Truncate(value)) throw new MeasurementUnavailable($"{key} 需要整数。");
            return (int)value;
        }
        VisionOps.GetImageSize(image,out var w,out var h);
        using var width=w; using var height=h;
        int cols=w.I, rows=h.I;
        VisionObject Input(string key) => context.Results?.Region(Read(key))
            ?? throw new MeasurementUnavailable("请先选择本帧的上游区域。");
        Result Display(VisionObject region,string text,VisionObject? outline=null,VisionObject? cross=null)
        {
            token.ThrowIfCancellationRequested();
            var overlays=new List<DisplayOverlay>();
            VisionObject? mask=null, original=null;
            try
            {
                VisionOps.RegionToBin(region,out mask,255,0,cols,rows);
                original=image.CopyObj(1,1);
                if (outline!=null) overlays.Add(new() { Object=outline.CopyObj(1,-1), Color="yellow",LineWidth=3 });
                if (cross!=null) overlays.Add(new() { Object=cross.CopyObj(1,-1), Color="cyan",LineWidth=3 });
                if (Shapes.Contains(node.Kind)) context.Results?.Keep(node,region);
                return new(new InspectionFrame
                {
                    Original=original, Binary=mask, HasExtractedRegionMask=true, Width=cols,Height=rows,
                    CameraId=camera.Id, CameraName=camera.Name,Overlays=overlays
                },values,spec.Title + " · " + text);
            }
            catch
            {
                original?.Dispose(); mask?.Dispose();
                foreach (var overlay in overlays) overlay.Dispose();
                throw;
            }
        }
        Result Shape(VisionObject region)
        {
            double area=Area(region);
            values["area"]=N(area);
            if (node.Kind!=K.SelectComponent)
            {
                VisionOps.Connection(region,out var objects);
                using var pieces=objects;
                VisionOps.CountObj(objects,out var count);
                using (count) values["count"]=area==0 ? "0" : N(count.I);
            }
            return Display(region,$"{values["count"]} 个连通目标 · {area:G} px²");
        }
        if (CaliperPlan.For(node.Kind) != null)
        {
            var plan=CaliperPlan.FromFlow(node.Kind,Read);
            plan.Validate(cols,rows);
            var type=plan.Kind switch { CaliperKind.Line=>"FindLine", CaliperKind.Circle=>"CircleCaliper",_=>"EdgePointCaliper" };
            var caliper=new VisionToolConfig { Id=node.Id, Name=node.Name, Type=type, UseTemplateAlignment=false,
                Roi=plan.ToRoi(), Parameters=plan.Parameters(),ShowRoi=true };
            var frame=engine.InspectProjectTool(image,source,camera,caliper,null,false,new Dictionary<string,ToolRunResult>());
            try
            {
                token.ThrowIfCancellationRequested();
                var result=frame.Result!.ToolResults[0];
                if(!result.IsOk) return new(frame,values,result.Detail);
                if(result.FittedLine is { } line) PutLine(values,ReadLine(line,"拟合直线"));
                else if(result.RadiusPx>0)
                {
                    PutCircle(values,new(new(result.CenterColumn,result.CenterRow),result.RadiusPx));
                    values["area"]=N(result.Area);
                }
                else PutPoint(values,new(result.CenterColumn,result.CenterRow));
                if(result.FitErrorPx is { } rms) values["fitErrorPx"]=N(rms);
                if(result.EdgeContrast is { } strength) values["edgeContrast"]=N(strength);
                values["edgePoints"]=N(result.MeasuredEdgePoints);
                return new(frame,values,result.Detail);
            }
            catch { frame.Dispose(); throw; }
        }
        if (node.Kind==K.ExtractGrayRegion)
        {
            int x=Integer("left",0,cols-1), y=Integer("top",0,rows-1);
            int sx=Integer("width",0,cols-x), sy=Integer("height",0,rows-y);
            if (sx==0) sx=cols-x;
            if (sy==0) sy=rows-y;
            double min=Number("minGray",0,65535), max=Number("maxGray",min,65535);
            VisionOps.CountChannels(image,out var nc);
            using var channels=nc;
            VisionObject gray;
            if (nc.I==3) VisionOps.Rgb1ToGray(image,out gray);
            else if (nc.I==1) gray=image.CopyObj(1,1);
            else throw new MeasurementUnavailable("灰度提取需要单通道或 RGB 图像。");
            using var mono=gray;
            VisionOps.GenRectangle1(out var roi,y,x,y+sy-1,x+sx-1);
            using var requested=roi;
            VisionOps.ReduceDomain(gray,roi,out var reduced);
            using var masked=reduced;
            VisionOps.Threshold(reduced,out var threshold,min,max);
            using var foreground=threshold;
            return Shape(threshold);
        }
        if (node.Kind is K.RegionUnion or K.RegionIntersection or K.RegionDifference or K.RegionXor or K.RegionOverlapRatio or K.RegionDistance)
        {
            var a=Input("regionA"); var b=Input("regionB");
            VisionObject result;
            switch (node.Kind)
            {
                case K.RegionUnion: VisionOps.Union2(a,b,out result); break;
                case K.RegionIntersection: VisionOps.Intersection(a,b,out result); break;
                case K.RegionDifference: VisionOps.Difference(a,b,out result); break;
                case K.RegionXor:
                {
                    VisionOps.Difference(a,b,out var ab);
                    using var diffA=ab;
                    VisionOps.Difference(b,a,out var ba);
                    using var diffB=ba;
                    VisionOps.Union2(ab,ba,out result);
                    break;
                }
                default:
                {
                    VisionOps.Intersection(a,b,out var overlap);
                    using var common=overlap;
                    VisionOps.Union2(a,b,out var union);
                    using var both=union;
                    double area=Area(overlap), size=Area(union);
                    if (node.Kind==K.RegionOverlapRatio)
                    {
                        if (size==0) throw new MeasurementUnavailable("两个区域均为空，交并比没有定义。");
                        values["intersectionArea"]=N(area); values["unionArea"]=N(size);
                        values["value"]=N(area/size);
                        return Display(overlap,$"IoU {area/size:F4}");
                    }
                    if (Area(a)==0 || Area(b)==0) throw new MeasurementUnavailable("空区域不能测距。");
                    double distance=0;
                    if (area==0)
                    {
                        VisionOps.DistanceTransform(a,out var distances,"euclidean","false",cols,rows);
                        using var transform=distances;
                        VisionOps.MinMaxGray(b,distances,0,out var low,out var high,out var range);
                        using (low) using (high) using (range) distance=low.D;
                    }
                    values["distancePx"]=values["value"]=N(distance);
                    return Display(union,$"{distance:F3} px");
                }
            }
            using (result) return Shape(result);
        }
        var input=Input("region");
        double pixels=Area(input);
        if (node.Kind==K.RegionArea)
        {
            values["value"]=values["area"]=N(pixels);
            return Display(input,$"{pixels:G} px²");
        }
        if (node.Kind==K.RegionToImage) return Shape(input);
        if (pixels<=0) throw new MeasurementUnavailable("所选区域为空，无法提取形状特征。");
        if (node.Kind==K.SelectComponent)
        {
            VisionOps.Connection(input,out var split);
            using var connected=split;
            VisionOps.AreaCenter(split,out var areas,out var cy,out var cx);
            using var sizes=areas; using var yy=cy; using var xx=cx;
            int position=Integer("index",1,areas.Length);
            var indices=Enumerable.Range(0,areas.Length);
            int index=(Read("sort") switch
            {
                "面积从大到小"=>indices.OrderByDescending(i=>areas[i].D).ThenBy(i=>cx[i].D),
                "从左到右"=>indices.OrderBy(i=>cx[i].D).ThenBy(i=>cy[i].D),
                "从上到下"=>indices.OrderBy(i=>cy[i].D).ThenBy(i=>cx[i].D),
                _=>throw new MeasurementUnavailable("请选择有效的排序方式。")
            }).ElementAt(position-1);
            values["count"]=N(areas.Length); values["index"]=N(position);
            PutPoint(values,new(cx[index].D,cy[index].D));
            using var target=split.CopyObj(index+1,1);
            values["area"]=N(areas[index].D);
            return Display(target,$"第 {position}/{areas.Length} 个 · {areas[index].D:G} px²");
        }
        if (node.Kind==K.RegionConvexHull)
        {
            VisionOps.ShapeTrans(input,out var hull,"convex");
            using (hull) return Shape(hull);
        }
        if (node.Kind==K.RegionHoles)
        {
            VisionOps.FillUp(input,out var solid);
            using var filled=solid;
            VisionOps.Difference(solid,input,out var holes);
            using (holes) return Shape(holes);
        }
        VisionObject? shape=null, mark=null;
        try
        {
            void Center(double x,double y)
            {
                PutPoint(values,new(x,y));
                VisionOps.GenCrossContourXld(out mark,y,x,Math.Clamp(Math.Min(rows,cols)*.03,5,40),0);
            }
            string summary;
            switch (node.Kind)
            {
                case K.RegionCentroid:
                {
                    VisionOps.AreaCenter(input,out var area,out var y,out var x);
                    using (area) using (y) using (x)
                    {
                        Center(x.D,y.D);
                        summary=$"X {x.D:F2} · Y {y.D:F2}";
                    }
                    break;
                }
                case K.RegionBounds:
                {
                    VisionOps.SmallestRectangle1(input,out var y1,out var x1,out var y2,out var x2);
                    using (y1) using (x1) using (y2) using (x2)
                    {
                        values["left"]=N(x1.D); values["top"]=N(y1.D);
                        values["right"]=N(x2.D); values["bottom"]=N(y2.D);
                        values["widthPx"]=N(x2.D-x1.D+1); values["heightPx"]=N(y2.D-y1.D+1);
                        Center((x1.D+x2.D)*.5,(y1.D+y2.D)*.5);
                        VisionOps.GenRectangle1(out shape,y1,x1,y2,x2);
                        summary=$"{values["widthPx"]} × {values["heightPx"]} px";
                    }
                    break;
                }
                case K.RegionRotatedBox:
                {
                    VisionOps.SmallestRectangle2(input,out var y,out var x,out var phi,out var a,out var b);
                    using (y) using (x) using (phi) using (a) using (b)
                    {
                        double u=a.D,v=b.D,t=-phi.D;
                        if (v>u) { (u,v)=(v,u); t+=Math.PI/2; }
                        t=Math.IEEERemainder(t,Math.PI);
                        // Rectangle2 encloses pixel centers. Project half of a square pixel
                        // onto each rotated axis so a full 100 x 60 block remains 100 x 60.
                        double margin=.5*(Math.Abs(Math.Cos(t))+Math.Abs(Math.Sin(t)));
                        u+=margin; v+=margin;
                        values["lengthPx"]=N(2*u); values["widthPx"]=N(2*v); values["angle"]=N(t*180/Math.PI);
                        Point center=new(x.D,y.D), axis=new(u*Math.Cos(t),u*Math.Sin(t));
                        if (u>0) values["axisLine"]=LineText(center-axis,center+axis);
                        Center(x.D,y.D);
                        VisionOps.GenRectangle2(out shape,y,x,-t,u,v);
                        summary=$"{2*u:F2} × {2*v:F2} px · {t*180/Math.PI:F2}°";
                    }
                    break;
                }
                case K.RegionInnerCircle or K.RegionOuterCircle:
                {
                    VisionValues y,x,r;
                    if (node.Kind==K.RegionInnerCircle) VisionOps.InnerCircle(input,out y,out x,out r);
                    else VisionOps.SmallestCircle(input,out y,out x,out r);
                    using (y) using (x) using (r)
                    {
                        Center(x.D,y.D);
                        PutCircle(values,new(new(x.D,y.D),r.D));
                        VisionOps.GenCircle(out shape,y,x,r);
                        summary=$"圆心 ({x.D:F2}, {y.D:F2}) · R {r.D:F2} px";
                    }
                    break;
                }
                default:
                {
                    VisionValues result;
                    string key;
                    if (node.Kind==K.RegionPerimeter) { VisionOps.Contlength(input,out result); key="perimeterPx"; }
                    else if (node.Kind==K.RegionCircularity) { VisionOps.Circularity(input,out result); key="circularity"; }
                    else if (node.Kind==K.RegionRectangularity) { VisionOps.Rectangularity(input,out result); key="rectangularity"; }
                    else throw new InvalidOperationException("未定义的区域工具。");
                    using (result)
                    {
                        values[key]=values["value"]=N(result.D);
                        summary=$"{result.D:G7}" + (node.Kind==K.RegionPerimeter ? " px" : "");
                    }
                    break;
                }
            }
            return Display(input,summary,shape,mark);
        }
        finally { shape?.Dispose(); mark?.Dispose(); }
    }

    private static double Area(VisionObject region)
    {
        VisionOps.AreaCenter(region,out var area,out var y,out var x);
        using (area) using (y) using (x) return area.Length==0 ? 0 : area.D;
    }
}
