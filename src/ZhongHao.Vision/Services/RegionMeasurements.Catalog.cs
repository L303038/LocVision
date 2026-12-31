using K = ZhongHao.Vision.Models.FlowNodeKind;
using static ZhongHao.Vision.Services.MeasurementTools;

namespace ZhongHao.Vision.Services;

internal static partial class RegionMeasurements
{
    internal static readonly Dictionary<K,string[]> Output = [];
    private static readonly HashSet<K> Shapes =
    [
        K.ExtractGrayRegion,K.SelectComponent,K.RegionUnion,K.RegionIntersection,K.RegionDifference,
        K.RegionXor,K.RegionConvexHull,K.RegionHoles,K.RegionToImage
    ];
    internal static bool ProvidesRegion(K kind) => Shapes.Contains(kind) || SplitFlowTools.Family(kind) is
        K.ImageCrop or K.ImageThreshold or K.ImageMorphology or K.PointRegion or K.RegionInference
        or K.ConnectedRegions or K.RegionOverlap or K.RegionAreaFilter or K.AnnularBand or K.InspectionTool;
    internal static bool Handles(K kind) => Output.ContainsKey(kind);
    internal static readonly FlowToolDefinition[] Definitions = Define().ToArray();

    private static IEnumerable<FlowToolDefinition> Define()
    {
        const string region = "区域运算", feature = "区域测量";
        FlowToolDefinition Tool(K kind, string title, string description, string category, string icon,
            FlowToolParameter[] parameters, string[] fields)
        {
            Output.Add(kind,fields);
            return new(kind,title,description,category,icon,parameters,
                (Shapes.Contains(kind) ? "区域（可供下游选择）、" : "")+string.Join("、",fields));
        }
        FlowToolParameter Source(string key,string label) =>
            new(key,label,"","选择同一帧图像的上游区域，保留原图坐标。",Input:MeasurementInput.Region);
        FlowToolParameter[] one = [Source("region","输入区域")];
        FlowToolParameter[] two = [Source("regionA","区域 A"),Source("regionB","区域 B")];
        string[] location = ["pointXY","row","column"];
        string[] circle = ["circleXY","radiusPx","diameterPx",..location];
        string[] line = ["lineXY","startXY","endXY","x1","y1","x2","y2","angle","lengthPx","edgePoints",..location];
        FlowToolParameter[] roi =
        [
            Numeric("left","左边 X","0"),Numeric("top","顶边 Y","0"),
            Numeric("width","窗口宽度（px）","0","0 延伸到图像右边。"),
            Numeric("height","窗口高度（px）","0","0 延伸到图像底边。")
        ];
        FlowToolParameter[] edge =
        [
            new("direction","搜索方向","正向","按图上箭头取边。正反向随卡尺旋转，横纵向按绘图基准。",Options:CaliperPlan.LineDirections),
            new("transition","边缘极性","不限","沿箭头选择黑到白或白到黑。",Options:["不限","暗到亮","亮到暗"]),
            new("select","取哪条边","最近边","先过滤极性，再按扫描顺序选边。",Options:["最近边","最强边","第一条","最后一条"]),
            Numeric("threshold","边缘强度下限","15"),Numeric("sigma","平滑 σ","1"),
            Numeric("sampleWidth","采样宽度（px）","6","每个采样框内沿轮廓平均的宽度。")
        ];
        FlowToolParameter range=Numeric("range","搜索半宽（px）","12","沿标线两侧各搜索 4～1024 px。");
        yield return Tool(K.LineCaliper,"直线卡尺","沿目标边缘拖一条线。调整蓝色采样框，观察取边方向、有效点与拟合直线。","轮廓测量","╱",
            [new("guide","直线基准","","点击画卡尺，或使用上游直线。",Input:MeasurementInput.Line),
             range,..edge.Select(p=>p.Key switch { "select"=>p with { DefaultValue="第一条" },
                 "threshold"=>p with { DefaultValue="20" },_=>p }),
             Numeric("profiles","卡尺数量","15","3～128"),Numeric("minPoints","最少有效点","5","至少 2，不大于卡尺数量。")],[..line,"fitErrorPx"]);
        yield return Tool(K.CircleCaliper,"圆卡尺","从圆心拖到边缘，或在圆周点三下。沿径向找边，可测整圆或一段圆弧。","轮廓测量","◎",
            [new("guide","基准圆","","点击画卡尺，或选择上游圆。",Input:MeasurementInput.Circle),
             range,..edge.Select(p=>p.Key=="direction" ? p with { DefaultValue="从内向外",Options=CaliperPlan.RingDirections,Hint="沿半径方向选边。" } : p),Numeric("profiles","卡尺数量","32","3～128"),Numeric("minPoints","最少有效点","8","至少 3。"),
             Numeric("start","起点角度（°）","0","从右侧起顺时针。"),Numeric("sweep","圆弧角度（°）","360","15～360°。")],
             [..circle,"edgePoints","fitErrorPx","area"]);
        yield return Tool(K.EdgePointCaliper,"卡尺找点","横跨边缘拖一支箭头，沿箭头选择第一条、最后一条、最强或最近边，得到亚像素位置。","轮廓测量","↦",
            [new("guide","扫描线","","点击画卡尺，或选择上游线段。",Input:MeasurementInput.Line),..edge,
             Numeric("profiles","卡尺数量","1","1～128 把并排扫描，输出最接近中位位置的一个实际边缘点。"),
             Numeric("minPoints","最少有效点","1","至少 1，不大于卡尺数量。")],
            [..location,"edgePoints","edgeContrast"]);
        yield return Tool(K.GuidedLine,"沿边找线","沿轮廓拖线，按箭头选择边缘。卡尺可移动、旋转和缩放，数量与取边条件可调。","轮廓测量","╱",
            [new("guide","指引线","","在图上画线，或选择上游直线。也可填写 X1,Y1,X2,Y2。",Input:MeasurementInput.Line),
             range,..edge,Numeric("profiles","卡尺数量","25","3～128"),Numeric("minPoints","最少有效点","10","至少 2，不大于卡尺数量。")],
            [..line,"fitErrorPx"]);
        yield return Tool(K.ExtractGrayRegion,"灰度提取区域","在矩形窗口内提取灰度范围，保留当前图像，可重复提取多份区域。",region,"▧",
            [Numeric("minGray","灰度下限","128"),Numeric("maxGray","灰度上限","255"),..roi],["area","count"]);
        yield return Tool(K.SelectComponent,"选取连通目标","将输入区域分成连通目标，按指定顺序选取一个。",region,"▣",
            [..one,new("sort","排序","面积从大到小",Options:["面积从大到小","从左到右","从上到下"]),
             Numeric("index","目标序号（从 1 开始）","1")],["area","index","count",..location]);
        foreach (var (kind,title,description,icon) in new[]
        {
            (K.RegionUnion,"区域并集","合并两个区域，重叠部分只计一次。","∪"),
            (K.RegionIntersection,"区域交集","只保留两个区域共同覆盖的部分。","∩"),
            (K.RegionDifference,"区域差集","从区域 A 扣除区域 B 覆盖的部分。","−"),
            (K.RegionXor,"区域异或","只保留恰好被一个区域覆盖的部分。","⊕")
        }) yield return Tool(kind,title,description,region,icon,two,["area","count"]);
        yield return Tool(K.RegionOverlapRatio,"区域交并比","交集面积除以并集面积，结果 0～1。可衡量轮廓重合程度。",region,"∩",two,["value","intersectionArea","unionArea"]);
        yield return Tool(K.RegionDistance,"区域最短距离","测两区域最近像素中心的距离。重叠为 0，分离时用欧氏距离变换估算，计入孔洞。",region,"↔",two,["value","distancePx"]);
        yield return Tool(K.RegionConvexHull,"区域凸包","生成覆盖全部输入区域的凸包，接差集可提取凹缺。",region,"⬡",one,["area","count"]);
        yield return Tool(K.RegionHoles,"提取内部孔洞","提取区域内部封闭的背景，输出孔洞总面积及个数。",region,"⊙",one,["area","count"]);
        yield return Tool(K.RegionToImage,"区域转二值图","把选中的区域作为当前图像的白色前景，供后续形态学等处理。",region,"▨",one,["area","count"]);
        yield return Tool(K.RegionCentroid,"区域重心","按所有前景像素计算重心。",feature,"⌖",one,location);
        yield return Tool(K.RegionBounds,"区域外接框","测与图像坐标轴平行的外接框宽高，含边界像素。",feature,"□",one,
            ["widthPx","heightPx","left","top","right","bottom",..location]);
        yield return Tool(K.RegionRotatedBox,"最小旋转外接框","按最小外接框方向量长短边，含边缘像素的投影宽度。角度正向为图像顺时针。",feature,"◇",one,
            ["lengthPx","widthPx","angle","axisLine",..location]);
        yield return Tool(K.RegionArea,"区域面积","统计区域中前景像素数，空区域为 0。",feature,"▤",one,["area","value"]);
        yield return Tool(K.RegionPerimeter,"区域周长","沿区域边界像素累计轮廓长度，单位 px。",feature,"◯",one,["perimeterPx","value"]);
        yield return Tool(K.RegionCircularity,"区域圆度","用外接圆面积比评价单个目标，接近 1 表示形状接近圆。",feature,"○",one,["circularity","value"]);
        yield return Tool(K.RegionRectangularity,"区域矩形度","衡量区域与等效矩形的相似程度。",feature,"▭",one,["rectangularity","value"]);
        yield return Tool(K.RegionOuterCircle,"最小外接圆","对输入区域求最小包围圆，可直接接圆间测量。",feature,"⊚",one,circle);
        yield return Tool(K.RegionInnerCircle,"最大内切圆","求完全落在区域内的最大圆，输出圆心和半径。",feature,"⊙",one,circle);
    }
}
