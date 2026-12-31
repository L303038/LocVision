using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

internal static class ProjectWorkflowPointTools
{
    private const string Category = "多点位检测";
    private static readonly FlowToolParameter Point = new("point", "点位编号", "a1", "可输入固定编号或引用 {点位}。");
    private static readonly FlowToolParameter Rules = new("rules", "点位规则文件", "PointInspection/point-rules.json", "JSON 文件，支持绝对路径或相对数据目录。");
    private static readonly FlowToolParameter Regions = new("regions", "点位区域目录", PointRegionStore.DefaultFolder,
        "每个点位独立保存为「编号.roi.json」。检测区、屏蔽区和分类复判请使用同一目录。");
    private static readonly FlowToolParameter Fit = new("fit", "尺寸处理", "原始尺寸", Options: ["原始尺寸", "按图像缩放"]);
    private static readonly FlowToolParameter Branch = new("task", "检测类型", "表面缺陷", Options: ["表面缺陷", "孔位计数"]);

    internal static IReadOnlyList<FlowToolDefinition> Definitions { get; } =
    [
        new(FlowNodeKind.PointSettings, "点位参数表", "按点位读取曝光、面积限值和要求孔数。", Category, "P",
            [Point, Rules, new("stage", "曝光方案", "P1", "支持 P1、P2 或变量。")],
            "point、exposureUs、areaLimit、expectedHoles、inspectHoles"),
        new(FlowNodeKind.PointRegion, "点位区域", "在图像上绘制当前点位的检测区和屏蔽区。有效区为检测区扣除屏蔽区后的范围。", Category, "▧",
            [Point, Regions, new("mode", "区域", "有效区", Options: ["检测区", "屏蔽区", "有效区"]),
             new("apply", "下游图像", "保持输入", Options: ["保持输入", "限定处理区域"]), Fit], "point、area、source、regionPath"),
        new(FlowNodeKind.Read2DCode, "二维码读取", "读取上游图像或矩形 ROI 内的一个二维码。", "采集与视觉", "码",
            [new("type", "码制", "自动", Options: ["自动", "QR Code", "Data Matrix ECC 200"]),
             new("timeout", "查找时限（毫秒）", "1000")], "code、value、text 为码内容，found 表示是否读到，source 为图像来源。未读到时清空码内容并走 NG。"),
        new(FlowNodeKind.RegionInference, "AI 区域分割", "用分割网络提取目标，向区域复判和特征判定传递轮廓。", Category, "AI",
            [new("model", "分割模型", "", "转换后的 ONNX 路径，可相对数据目录。"),
             new("label", "目标类别", "气泡"), new("threshold", "置信度下限", "0.5", "0 到 1 之间。"),
             new("refWidth", "标定宽度", "0", "测量值按该基准尺寸换算。两项填 0 则按实际像素。"),
             new("refHeight", "标定高度", "0")], "count、areas、lengths、widths、source"),
        new(FlowNodeKind.ConnectedRegions, "提取连通区域", "从当前灰度图或二值图提取连通目标，后续可独立筛选、裁切或测量。", "区域处理", "▧",
            [new("minGray","灰度下限","128"),new("maxGray","灰度上限","255")],
            "count、areas、lengths、widths、totalArea、maxArea、meanArea、row、column"),
        new(FlowNodeKind.RegionOverlap, "区域相交筛选", "保留与检测区相交且不接触屏蔽区的目标。可接连通区域或 AI 分割。", "区域处理","◍",
            [Point, Regions, Fit], "point、count、indices、areas、lengths、widths、regionPath"),
        new(FlowNodeKind.RegionAreaFilter, "区域面积筛选", "按面积保留目标，供下游使用。筛选本身不作合格判定。", "区域处理","▤",
            [new("areaMin","最小面积（px²）","0"),new("areaMax","最大面积（px²）","100000000")],
            "count、indices、areas、lengths、widths、totalArea、maxArea、meanArea"),
        new(FlowNodeKind.RegionCrop, "区域裁切", "逐个裁出选中的目标，保留原图和坐标。可接独立的区域分类节点。", "区域处理", "◫",
            [new("cropMode","裁切方式","目标外接框",Options:["目标外接框","固定半边长","点位规则"]),
             new("padding","外扩（px）","0"),new("half","半边长（px）","48"),Rules],
            "count、indices、boxes、source"),
        new(FlowNodeKind.RegionClassify, "区域分类", "用分类模型处理上游裁切的目标，输出每个目标的类别。", "区域处理","AI",
            [new("model","分类模型","","分类网络的 ONNX 文件路径。")],"count、indices、labels、source"),
        new(FlowNodeKind.RegionAreaCheck, "区域面积判定", "独立核对每个目标的面积，返回超限序号。", "区域处理","≤",
            [new("areaMin","最小面积（px²）","0"),new("areaMax","最大面积（px²）","10000")],"status、count、areas、rejected"),
        new(FlowNodeKind.RegionCountCheck, "区域数量判定", "核对已选目标数。上下限相同即指定数量。", "区域处理","#",
            [new("minCount","最少数量","1"),new("maxCount","最多数量","1")],"status、count"),
        new(FlowNodeKind.RegionLabelCheck, "类别判定", "对已分类的目标逐个核对合格类别。", "区域处理","✓",
            [new("expected","合格类别","OK","多个可接受的类别用逗号分隔。")],"status、count、labels、rejected"),
        new(FlowNodeKind.FeatureCheck, "区域特征判定", "按点位核对面积、分类或多区间孔数，输出 OK、NG、未检。", Category, "判",
            [Point, Rules, Branch], "status、count、rejected、areas、lengths、widths、source"),
        new(FlowNodeKind.PointResults, "点位结果汇总", "按点位记录两路判定。复检覆盖该点，缺少必检数据时输出未检。", Category, "∑",
            [new("operation", "操作", "记录", Options: ["新工件", "待检", "记录", "汇总"]),
             new("store", "记录用全局变量", "点位记录", "先创建同名全局变量，初值留空。"),
             Rules, Point, new("surface", "表面结果", "{表面结果}"), new("holes", "孔位结果", "{孔位结果}")],
            "count、status。汇总时另输出 ngPoints、missing、reply。"),
        new(FlowNodeKind.SaveInspectionView, "检测效果图存档", "保存当前帧最近一次区域、轮廓、找线或几何测量标记。可自定义保存目录。", "生产与追溯", "图",
            [WorkflowOutputPath.ImageDirectory, WorkflowOutputPath.ImageName], "path、source"),
        new(FlowNodeKind.AppendText, "追加文本记录", "按行写入 UTF-8 文本，支持变量和自定义分隔符。", "生产与追溯", "文",
            [WorkflowOutputPath.RecordDirectory, new("file", "文件名", "检测明细", "自动补全 .txt，可使用变量。"),
            WorkflowOutputPath.Group, WorkflowOutputPath.Condition,
            new("line", "记录模板", "{text}", Multiline: true)], "filePath、row")
    ];

    internal static bool IsVision(FlowNodeKind kind) => SplitFlowTools.Family(kind) is FlowNodeKind.PointRegion
        or FlowNodeKind.ConnectedRegions or FlowNodeKind.RegionOverlap or FlowNodeKind.RegionAreaFilter
        or FlowNodeKind.RegionCrop or FlowNodeKind.RegionClassify or FlowNodeKind.RegionAreaCheck
        or FlowNodeKind.RegionCountCheck or FlowNodeKind.RegionLabelCheck or FlowNodeKind.Read2DCode
        or FlowNodeKind.RegionInference or FlowNodeKind.FeatureCheck or FlowNodeKind.SaveInspectionView;

    internal static string FilePath(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) throw new ArgumentException("请填写资源文件路径。");
        string path = Path.GetFullPath(input.Trim(), App.DataRoot);
        if (!File.Exists(path)) throw new FileNotFoundException($"找不到资源文件「{path}」。", path);
        return path;
    }

    private sealed record Measurement(string Surface, string Holes);

    internal static async Task<FlowStepResult> ExecuteAsync(FlowNode node, FlowRunContext context, CancellationToken token)
    {
        string Read(string key) => ProjectFlowToolCatalog.Read(node, context, key);
        if (node.Kind == FlowNodeKind.AppendText)
        {
            string condition = Read("saveWhen").Trim();
            if (!bool.TryParse(condition, out bool save)) throw new InvalidOperationException("写入条件必须是 true 或 false。");
            if (!save) { context.Values["filePath"] = ""; context.Values["row"] = ""; return new FlowStepResult(Detail: "写入条件为 false，已跳过"); }
            string row = Read("line");
            // Previous text nodes did not group by recipe. Preserve that default.
            string path = WorkflowOutputPath.Record(Read("file"), ".txt", Read("directory"),
                WorkflowOutputPath.Dated(Read("directoryMode")), null);
            WorkflowOutputPath.Prepare(path);
            using var lease = await ProjectWorkflowProductionTools.LockOutputAsync(path, token);
            await File.AppendAllTextAsync(path, row + Environment.NewLine, Encoding.UTF8, token);
            context.Values["filePath"] = path;
            context.Values["row"] = row;
            return new(Detail: $"已写入 {Path.GetFileName(path)}",
                Artifact: new FlowRunArtifact(FlowRunArtifactKind.Text, path, [new("文本", row)]));
        }

        if (node.Kind == FlowNodeKind.PointReset)
            return ProjectWorkflowBindings.UpdateGlobals(context, () =>
            {
                string store = Read("store").Trim();
                if (!context.GlobalVariableNames.Contains(store)) throw new ArgumentException($"请先定义全局变量「{store}」。");
                ProjectWorkflowBindings.SetVariable(context, store, "{}");
                context.Values["status"] = "OK";
                context.Values["count"] = "0";
                return new FlowStepResult(FlowJudgement.Ok, AffectsResult: false, Detail: "已清空点位记录");
            });
        var rules = InspectionPointRules.Load(FilePath(Read("rules")));
        if (node.Kind == FlowNodeKind.PointSettings)
        {
            var point = rules.ForPoint(Read("point"));
            double exposure = Read("stage").Trim().ToUpperInvariant() switch
            {
                "P1" => point.ExposureP1, "P2" => point.ExposureP2,
                _ => throw new ArgumentException("曝光方案应为 P1 或 P2。")
            };
            context.Values["point"] = point.Name;
            context.Values["exposureUs"] = exposure.ToString(CultureInfo.InvariantCulture);
            context.Values["areaLimit"] = point.AreaLimit.ToString(CultureInfo.InvariantCulture);
            context.Values["expectedHoles"] = point.ExpectedHoles.ToString(CultureInfo.InvariantCulture);
            context.Values["inspectHoles"] = point.ExpectedHoles > 0 ? "true" : "false";
            return new(Branch: FlowPort.Ok, Detail: $"{point.Name} · 曝光 {exposure} μs · 面积阈值 {point.AreaLimit} · 孔 {point.ExpectedHoles}");
        }

        return ProjectWorkflowBindings.UpdateGlobals(context, () => UpdatePoints(node, context, rules));
    }

    private static FlowStepResult UpdatePoints(FlowNode node, FlowRunContext context, InspectionPointRules rules)
    {
        string Read(string key) => ProjectFlowToolCatalog.Read(node, context, key);
        string store = Read("store").Trim();
        if (!context.GlobalVariableNames.Contains(store)) throw new ArgumentException($"请先定义全局变量「{store}」。");
        string operation = Read("operation");
        string saved = context.Variables.GetValueOrDefault(store, "");
        var values = operation == "新工件" || string.IsNullOrWhiteSpace(saved)
            ? new Dictionary<string, Measurement>()
            : JsonSerializer.Deserialize<Dictionary<string, Measurement>>(saved) ?? throw new InvalidDataException("点位记录格式无效。");
        if (operation == "汇总")
        {
            var summary = rules.Summarize(values.ToDictionary(x => x.Key, x => x.Value.Surface),
                values.ToDictionary(x => x.Key, x => x.Value.Holes));
            context.Values["count"] = values.Count.ToString(CultureInfo.InvariantCulture);
            context.Values["ngPoints"] = string.Join(",", summary.NgPoints);
            context.Values["missing"] = string.Join(",", summary.MissingPoints);
            context.Values["reply"] = summary.Reply;
            context.Values["status"] = summary.Status;
            context.Text = summary.Reply;
            return new(Judge(summary.Status), Detail: $"已记录 {values.Count}/{rules.Points.Length} · NG {summary.NgPoints.Length} · 缺检 {summary.MissingPoints.Length}");
        }
        string status = "OK";
        if (operation == "待检")
        {
            var point = rules.ForPoint(Read("point"));
            values.Remove(point.Name);
        }
        else if (operation == "记录")
        {
            var point = rules.ForPoint(Read("point"));
            string surface = Read("surface"), holes = point.ExpectedHoles == 0 ? "OK" : Read("holes");
            if (surface is not ("OK" or "NG")) surface = "未检";
            if (holes is not ("OK" or "NG")) holes = "未检";
            values[point.Name] = new Measurement(surface, holes);
            status = surface == "未检" || holes == "未检" ? "未检" : surface == "NG" || holes == "NG" ? "NG" : "OK";
        }
        else if (operation != "新工件") throw new ArgumentException("请选择点位汇总操作。");
        ProjectWorkflowBindings.SetVariable(context, store, JsonSerializer.Serialize(values));
        context.Values["ngPoints"] = context.Values["missing"] = context.Values["reply"] = "";
        context.Values["count"] = values.Count.ToString(CultureInfo.InvariantCulture);
        context.Values["status"] = status;
        return new(Judge(status), AffectsResult: operation == "记录", Detail: $"{operation} · 已记录 {values.Count}/{rules.Points.Length} · {status}");
    }

    internal static FlowJudgement Judge(string status) => status switch
    {
        "OK" => FlowJudgement.Ok, "NG" => FlowJudgement.Ng, _ => FlowJudgement.Undetected
    };
}
