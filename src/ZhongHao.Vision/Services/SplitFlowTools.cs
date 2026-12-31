using K = ZhongHao.Vision.Models.FlowNodeKind;

namespace ZhongHao.Vision.Services;

// A fixed operation is part of the saved node type, not an editable "mode" preset.
// Family keys share implementations and parameter definitions. Only individual operations are runnable.
internal static class SplitFlowTools
{
    private sealed record Operation(K Kind, K Family, string Selector, string Value, string Title,
        string Description, string[]? Parameters = null, string[]? Outputs = null);

    private static readonly Operation[] Operations =
    [
        new(K.ReadQr, K.Read2DCode, "type", "QR Code", "QR 码读取", "从当前图像或 ROI 中读取一个 QR 二维码。"),
        new(K.ReadMatrix, K.Read2DCode, "type", "Data Matrix ECC 200", "Data Matrix 读取", "从当前图像或 ROI 中读取一个 Data Matrix ECC 200 二维码。"),
        new(K.ReadBarcode, K.Read2DCode, "type", "BarCode", "一维条码读取", "在当前图像或 ROI 中读取一维码。"),
        new(K.GrayChannel, K.ImageChannel, "channel", "灰度", "转灰度图", "将 RGB 图转换为单通道亮度图。"),
        new(K.RedChannel, K.ImageChannel, "channel", "红色 R", "提取红通道", "从 RGB 图单独提取 R 通道。"),
        new(K.GreenChannel, K.ImageChannel, "channel", "绿色 G", "提取绿通道", "从 RGB 图单独提取 G 通道。"),
        new(K.BlueChannel, K.ImageChannel, "channel", "蓝色 B", "提取蓝通道", "从 RGB 图单独提取 B 通道。"),
        new(K.MeanFilter, K.ImageFilter, "mode", "均值", "均值滤波", "按邻域平均灰度平滑图像。"),
        new(K.MedianFilter, K.ImageFilter, "mode", "中值", "中值滤波", "按邻域中值去掉孤立亮点或暗点。"),
        new(K.GaussianFilter, K.ImageFilter, "mode", "高斯", "高斯滤波", "按高斯权重平滑图像。"),
        new(K.BinaryOpening, K.ImageMorphology, "mode", "开运算", "开运算", "二值形态学，去除白色前景中的小杂点。"),
        new(K.BinaryClosing, K.ImageMorphology, "mode", "闭运算", "闭运算", "二值形态学，连接白色前景中的细小断缝。"),
        new(K.BinaryDilation, K.ImageMorphology, "mode", "膨胀", "膨胀", "二值形态学，向外扩张白色前景。"),
        new(K.BinaryErosion, K.ImageMorphology, "mode", "腐蚀", "腐蚀", "二值形态学，向内收缩白色前景。"),
        new(K.BinaryFill, K.ImageMorphology, "mode", "填孔", "填孔", "二值形态学，填满白色前景包围的孔洞。", []),
        Statistic(K.GrayMinimum, "minGray", "最小灰度"),
        Statistic(K.GrayMaximum, "maxGray", "最大灰度"),
        Statistic(K.GrayMean, "mean", "平均灰度"),
        Statistic(K.GrayDeviation, "deviation", "灰度标准差"),
        new(K.SaveOriginal, K.SaveImage, "imageSource", "采集原图", "保存原图", "将本次采集原图保存到指定目录，不受中间图像处理影响。"),
        new(K.SaveCurrent, K.SaveImage, "imageSource", "当前图像", "保存当前图像", "将流程当前位置的图像保存到指定目录。"),
        MathOp(K.AddNumbers, "加法", "A + B"), MathOp(K.SubtractNumbers, "减法", "A − B"),
        MathOp(K.MultiplyNumbers, "乘法", "A × B"), MathOp(K.DivideNumbers, "除法", "A ÷ B"),
        MathOp(K.Remainder, "余数", "A 除以 B 的余数"), MathOp(K.Minimum, "较小值", "A、B 中的较小值"),
        MathOp(K.Maximum, "较大值", "A、B 中的较大值"),
        new(K.CounterAdd, K.ProductionCounter, "operation", "累加", "计数累加", "按步长更新指定的配方计数。", ["name","step"]),
        new(K.CounterRead, K.ProductionCounter, "operation", "读取", "读取计数", "读取指定的配方计数，保留原值。", ["name"]),
        new(K.CounterReset, K.ProductionCounter, "operation", "重置", "重置计数", "将计数设置为指定值。", ["name","reset"]),
        new(K.QueuePush, K.DataQueue, "operation", "入队", "数据入队", "向 FIFO 队尾加入一条数据。"),
        new(K.QueuePop, K.DataQueue, "operation", "出队", "数据出队", "取出 FIFO 队首一条数据，空队列走否分支。", ["name"]),
        new(K.QueueLength, K.DataQueue, "operation", "查看长度", "读取队列长度", "统计 FIFO 队列中剩余的条数。", ["name"], ["count","success"]),
        new(K.QueueClear, K.DataQueue, "operation", "清空", "清空队列", "清空指定的 FIFO 队列。", ["name"], ["count","success"]),
        new(K.TimerStart, K.CycleTimer, "action", "开始计时", "开始计时", "为节拍计时器记录起点。"),
        new(K.TimerRead, K.CycleTimer, "action", "读取耗时", "读取耗时", "返回同名节拍计时器的毫秒数。"),
        Region(K.DetectionRegion, "检测区", "绘制或读取当前点位的检测范围。"),
        Region(K.IgnoreRegion, "屏蔽区", "绘制或读取当前点位的屏蔽范围。"),
        Region(K.EffectiveRegion, "有效区", "显示检测区扣除屏蔽区后实际参与检测的范围。"),
        new(K.SurfaceRuleCheck, K.FeatureCheck, "task", "表面缺陷", "点位表面判定", "用点位规则核对已分类候选，输出超限目标的序号。"),
        new(K.HoleRuleCheck, K.FeatureCheck, "task", "孔位计数", "点位孔数判定", "按点位表的坐标和面积范围核对孔数。"),
        new(K.PointReset, K.PointResults, "operation", "新工件", "清空点位记录", "开始新工件时清空选定的记录变量。", ["store"], ["count","status"]),
        new(K.PointPending, K.PointResults, "operation", "待检", "标记点位待检", "复检前移除该点位的上次结果。", ["store","rules","point"], ["count","status"]),
        new(K.PointRecord, K.PointResults, "operation", "记录", "记录点位结果", "按点位编号登记检测结果，复检时替换该点位记录。", Outputs: ["count","status"]),
        new(K.PointSummary, K.PointResults, "operation", "汇总", "汇总点位结果", "按必检点位核对记录，返回缺失点和 NG 点。", ["store","rules"])
    ];

    private static Operation MathOp(K kind, string operation, string formula) =>
        new(kind, K.NumberCalculate, "operation", operation, operation, "数值运算，输出 " + formula + "。");
    private static Operation Statistic(K kind, string field, string title) =>
        new(kind, K.ImageStatistics, "statistic", field, title, "灰度统计，计算有效区域的" + title + "。",
            Outputs: ["width","height","channels","area",field]);
    private static Operation Region(K kind, string mode, string hint) =>
        new(kind, K.PointRegion, "mode", mode, mode, "点位区域。" + hint);

    private static readonly Dictionary<K, Operation> ByKind = Operations.ToDictionary(o => o.Kind);
    private static readonly HashSet<K> Families = Operations.Select(o => o.Family).ToHashSet();
    internal static bool IsOperation(K kind) => Enum.IsDefined(kind) && !Families.Contains(kind);
    internal static K Family(K kind) => ByKind.TryGetValue(kind, out var op) ? op.Family : kind;
    internal static string[]? Outputs(K kind) => ByKind.GetValueOrDefault(kind)?.Outputs;
    internal static string? FixedValue(K kind, string key) =>
        ByKind.TryGetValue(kind, out var op) && key == op.Selector ? op.Value : null;

    internal static IEnumerable<FlowToolDefinition> Expand(IEnumerable<FlowToolDefinition> original)
    {
        foreach (var spec in original)
        {
            if (IsOperation(spec.Kind)) yield return spec;
            foreach (var op in Operations.Where(o => o.Family == spec.Kind))
            {
                var parameters = spec.Parameters.Where(p => p.Key != op.Selector &&
                    (op.Parameters is null || op.Parameters.Contains(p.Key))).Select(p => op.Family switch
                {
                    K.ImageFilter => p with { Hint = op.Kind == K.GaussianFilter ? "奇数窗口 1～11。" : "奇数窗口 1～31。" },
                    K.ImageMorphology => p with { Hint = "圆形结构元半径，0.5～64 px。" },
                    _ => p
                }).ToArray();
                yield return spec with { Kind = op.Kind, Title = op.Title, Description = op.Description,
                    Parameters = parameters, Outputs = op.Outputs == null ? spec.Outputs : string.Join("、", op.Outputs) };
            }
        }
    }
}
