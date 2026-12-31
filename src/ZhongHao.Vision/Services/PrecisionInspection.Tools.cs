using K = ZhongHao.Vision.Models.FlowNodeKind;

namespace ZhongHao.Vision.Services;

internal sealed partial class PrecisionInspection
{
    // The original four recipes retain their own calibration, results and acceptance logic.
    // Each new tool declares its own inputs, measurements and defect classification.
    private static IEnumerable<FlowToolDefinition> IndividualTools()
    {
        const string profile = "轮廓测量", circles = "圆形测量", rings = "环带检测";
        FlowToolDefinition Tool(K kind, string title, string detail, string category, string icon,
            FlowToolParameter[] parameters, string[] fields, string? fault = null)
        {
            string[] keys = ["value", "code", ..fields, "evidence"];
            IndependentFields.Add(kind, keys);
            if (fault != null) IndependentFaults.Add(kind, fault);
            return new(kind, title, detail, category, icon, parameters, string.Join("、", keys));
        }

        FlowToolParameter threshold = new("threshold", "分割灰度", "127", "按目标与背景之间的灰度设置，范围 1～254。");
        FlowToolParameter polarity = new("polarity", "目标明暗", "暗目标", Options: ["暗目标","亮目标"]);
        FlowToolParameter edge = new("edgeMinimum", "边缘灰度差下限", "20", "边缘两侧各取 2 px，0 关闭清晰度检查。");
        FlowToolParameter[] silhouette =
        [
            polarity, threshold, new("minArea", "主体最小面积（px²）", "100", "选择符合面积且未触边的主体。可在上游先框选矩形 ROI。")
        ];
        FlowToolParameter[] picking = [
            new("direction","搜索方向","从内向外","沿每把卡尺的箭头依次搜索。",CaliperPlan.RingDirections),
            new("transition","边缘极性","按目标明暗","按目标明暗时自动识别目标的外缘。手动极性沿搜索箭头判断。",
                ["按目标明暗","不限","暗到亮","亮到暗"]),
            new("select","取哪条边","最近边","先筛选极性，再按搜索方向选择边。",["最近边","最强边","第一条","最后一条"])];
        FlowToolParameter[] ends = [..silhouette, new("scan", "端线搜索深度（px）", "0", "0 按主体尺寸估计。"),
            new("endProfiles","每端卡尺数量","41","6～128，沿自动定位的端面均匀分布。"),
            picking[0] with {DefaultValue="从外向内",Hint="相对于主体中心。两端需分别设方向时，可各画一组卡尺。"},
            picking[1],picking[2] with {DefaultValue="第一条"},edge];
        FlowToolParameter angleLimit = new("angleMin", "角度下限（°）", "0");
        FlowToolParameter[] calibration = [Scale,Limits];
        string[] axis = ["row","column","axisAngle","pointXY","axisLine"];
        string[] samples = [..axis, "edgeContrast","coverage","calibratedLimits"];
        yield return Tool(K.ProfileAxis,"主体轴线定位","按轮廓长轴定位主体中心和方向。",profile,"⌖",
            silhouette,[..axis,"lineXY","startXY","endXY","lengthPx"]);
        yield return Tool(K.ProfileLength,"轮廓测长","沿主体长轴用端线卡尺量长，支持任意摆放方向。",profile,"↔",
            [..ends,..calibration,new("lengthMin","长度下限（mm）",""),new("lengthMax","长度上限（mm）","")],
            [..samples,"lineA","lineB","lengthPx","lengthMm","lengthNg"],"高度超差");
        yield return Tool(K.EndParallelism,"端线平行度","仅测两条端线的夹角偏差。",profile,"∥",
            [..ends, Limits,new("parallel","最大角差（°）","3")],
            [..samples,"lineA","lineB","parallelError","parallelNg"],"平行度超差");
        yield return Tool(K.ChamferAngle,"倒角角度","选取一端的斜边，计算它与端线的夹角。可重复添加以测不同端。",profile,"∠",
            [..ends, new("bevelProfiles","斜边卡尺数量","31","6～128，沿起止内缩量均匀分布。"),new("end","测量端","A 端","沿长轴从负向 A 到正向 B，水平时 A 在左侧。",["A 端","B 端"]),
             new("corner","测量侧","自动","有两个斜边时指定一侧。",["自动","上侧","下侧"]),
             new("startPx","起始内缩（px）","2"),new("stopPx","结束内缩（px）","0","距端线的取样范围，0 按短边估计。"),
             Limits,angleLimit,new("angleMax","角度上限（°）","90")],
            [..samples,"angle","end","side","angleNg","lineXY","bevelLine"],"角度超差");

        FlowToolParameter[] Locate(bool hole) =>
        [
            polarity with { DefaultValue = hole ? "亮目标" : "暗目标" }, threshold,
            new("minDiameter","定位最小直径（px）","10"),
            new("maxDiameter","定位最大直径（px）","0","0 按当前图像尺寸确定。多目标时请缩小范围或先框选 ROI。"),
            new("circularity","最低圆度","0.65","按填孔后轮廓计算，取值 0～1。")
        ];
        FlowToolParameter[] Center(bool hole, bool useBand = false) =>
        [
            new("centerMode","圆心来源","自动定位","可直接定位、复用同一张图的圆定位，或用固定值及上游变量指定。",
                useBand ? ["自动定位","选择圆结果","上游圆定位","指定圆心","上游环带"] : ["自动定位","选择圆结果","上游圆定位","指定圆心"]),
            MeasurementTools.CircleParam("circleXY","参考圆"),
            ..Locate(hole),
            new("centerX","圆心 X（px）",""), new("centerY","圆心 Y（px）",""),
            new("referenceRadius","参考半径 R（px）","","可将上游 radiusPx 输出绑定到此处。")
        ];
        string[] center = ["row","column","radiusPx","pointXY","circleXY"];
        yield return Tool(K.LocateBore,"内孔定位","定位独立的圆孔，输出圆心与参考半径。",circles,"⊙",Locate(true),center);
        yield return Tool(K.LocateOuterCircle,"外圆定位","在轮廓填孔后找外圆，适用于圆片和圆环。",circles,"○",Locate(false),center);
        foreach (bool inner in new[] { true, false })
        {
            string label = inner ? "内径" : "外径", prefix = inner ? "inner" : "outer";
            string chord = inner ? "对向最小直径" : "对向最大直径";
            yield return Tool(inner ? K.InnerDiameter : K.OuterDiameter,label+"测量",
                inner ? "径向卡尺只找孔边，外轮廓可以不在画面中。" : "径向卡尺只找外缘，可测无孔实心圆。",circles,inner ? "⊚" : "◯",
                [..Center(inner), Samples with {Hint="24～720 把，须为偶数。"},new("search","径向搜索范围（±%）","20","相对参考半径。"),
                 ..picking,new("sampleWidth","采样宽度（px）","1","每把径向卡尺横向取灰度均值，支持 1～31 px。"),
                 new("reject","拟合残差上限（px）","3"),edge,Coverage,new("gap","最长无效弧（°）","90"),
                 new("diameterMode","直径口径","拟合直径",Options:["拟合直径",chord]),
                 ..calibration,new(prefix+"Min",label+"下限（mm）",""),new(prefix+"Max",label+"上限（mm）","")],
                [..center,prefix+"Px",prefix+"Mm",inner ? "minChordPx" : "maxChordPx","radialPoints","coverage","gapDeg",
                 "edgeContrast","calibratedLimits",prefix+"Ng"],label+"超差");
        }

        FlowToolParameter[] Band(bool hole, string lo, string hi, bool consume = true) =>
        [
            ..Center(hole, consume),
            new("bandStart","内半径 / R",lo,"以参考半径为 1，可小于或大于 1。"),
            new("bandEnd","外半径 / R",hi)
        ];
        string[] band = [..center,"innerRadiusPx","outerRadiusPx"];
        string[] candidates = [..band,"count","boxes"];
        yield return Tool(K.AnnularBand,"环带提取","按内外半径生成环带掩膜。下游选择「上游环带」即可沿用范围。",rings,"◎",
            Band(false,"0.7","0.95",false),[..band,"area"]);
        foreach (bool bevel in new[] { false, true })
        {
            yield return Tool(bevel ? K.BevelScratch : K.FaceScratch,bevel ? "倒角亮纹检测" : "端面亮纹检测",
                bevel ? "在选定环带内筛选径向划痕，排除沿圆周方向的亮边。" : "只在所选环带内筛选细长的亮划痕。",rings,"╱",
                [..(bevel ? Band(false,"0.9","1") : Band(false,"0.7","0.9")),
                 new("contrast","最小局部对比度","40"),new("minLength","最短长度（px）","12"),
                 new("maxWidth","最大宽度（px）","8"),new("minRatio","最小长宽比","3"),Allow],
                [..candidates,bevel ? "chamferCount" : "faceCount"],bevel ? "倒角亮纹" : "磨面亮纹");
        }
        yield return Tool(K.RimNotch,"圆周缺口检测","沿外缘比较相邻半径，筛选局部凹缺或崩边。",rings,"◔",
            [..Band(false,"0.8","1.05"),Samples with { DefaultValue = "360" },new("edgeLevel","外缘灰度阈值","127"),
             new("edgePolarity","外部背景","亮背景",Options:["亮背景","暗背景"]),
             new("notch","最小凹入深度（px）","4"),new("notchSpan","最小弧长（°）","2"),Coverage,Allow],
            [..candidates,"notches","coverage","radialPoints"],"端面缺口");
        yield return Tool(K.BevelWidth,"倒角宽度","沿半径测量内侧亮纹中心到外缘的距离，输出最小、中位和最大宽度。",rings,"↔",
            [..Band(false,"0.8","1.05"), Samples, new("edgeLevel","外缘背景灰度下限","175"),
             new("ridge","内侧亮纹灰度下限","155"),new("separation","边缘间隔下限（px）","3"),Coverage,
             ..calibration,new("widthMin","宽度下限（mm）",""),new("widthMax","宽度上限（mm）","")],
            [..band,"widthMinPx","widthMedianPx","widthMaxPx","widthMinMm","widthMedianMm","widthMaxMm","radialPoints",
             "coverage","calibratedLimits","widthNg"],"倒角超差");
        yield return Tool(K.GrindingArc,"磨削覆盖角","由环带内连续亮弧的补角估算覆盖角。没有明确端头时输出未检。",rings,"◴",
            [..Band(false,"0.7","0.87"),Samples with { DefaultValue = "360" },new("endLight","亮弧灰度下限","155"),
             new("endRatio","亮区占径向比例（%）","10"),Limits,new("grindMin","覆盖角下限（°）","0"),new("grindMax","覆盖角上限（°）","360")],
            [..band,"endSpanDeg","grindDeg","startDeg","endDeg","calibratedLimits","grindNg"],"覆盖角超差");

        var wall = Band(true,"1.1","1.9");
        foreach (bool dot in new[] { true, false })
        {
            yield return Tool(dot ? K.BrightParticle : K.Fibre,dot ? "点状异物检测" : "丝状异物检测",
                dot ? "按亮度和尺寸筛选环带内的点状亮斑。" : "按长度、宽度和长宽比筛选环带内任意方向的丝状物。",rings,dot ? "•" : "∿",
                [..wall, new("level","目标灰度下限","160"),new("peak","峰值下限","210"),
                 new("areaMin","面积下限（px²）","8"),new("areaMax","面积上限（px²）","1000"),
                 ..(dot ? new FlowToolParameter[] { new("dot","最大长度（px）","17"),new("round","最低圆度","0.35") }
                     : [new("wireMin","最短长度（px）","18"),new("wireMax","最长长度（px）","120"),
                        new("maxWidth","最大宽度（px）","12"),new("minRatio","最小长宽比","2.5")]), Allow],
                [..candidates,dot ? "particles" : "fibres"],dot ? "内壁亮点" : "丝状物");
        }
        yield return Tool(K.RingDarkSpot,"环带暗斑检测","比较同半径两侧灰度，只标出暗斑。可用于内壁或端面。",rings,"◉",
            [..wall,..ShadowChecks.Skip(1),Allow],[..candidates,"darkSpots"],"暗斑");
        foreach (bool shift in new[] { false, true })
        {
            yield return Tool(shift ? K.RidgeDisplacement : K.RidgeBreak,shift ? "亮带偏移检测" : "亮带中断检测",
                shift ? "标出亮带径向错位的候选位置，可用于压痕复核。" : "只标出亮带断带处，附近有错位亮纹时排除。",rings,"⌁",
                [..wall,new("reach","两侧参照距离（px）","20"),new("ridgeLevel","亮带灰度下限","135"),
                 new("ridgeLoss","最小灰度差","85"),new("ridgeArea","最小异常面积（px²）","18"),
                 new("ridgeShift","区分错位的偏移量（px）","5"),new("visible","最低可见比例（%）","55"),Allow],
                [..candidates,"visible",shift ? "indentations" : "interruptions"],shift ? "内壁偏移" : "亮带中断");
        }
        yield return Tool(K.RingSaturation,"环带饱和度","统计环带中过曝像素的占比。",rings,"☼",
            [..wall,new("satLevel","饱和灰度下限","254"),new("satMax","最大允许比例（%）","35")],
            [..band,"saturation","area","saturatedPixels","saturationNg"],"过曝");
    }
}
