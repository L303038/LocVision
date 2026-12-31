using System.Diagnostics;
using System.Globalization;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

internal static class ProjectWorkflowMotionTools
{
    internal static IReadOnlyList<FlowToolDefinition> Definitions { get; } =
    [
        new(FlowNodeKind.GridPosition, "阵列点位", "将托盘穴位或芯片序号换算为行列和设备坐标。", "测量与坐标", "▦",
        [
            new("index", "点位序号", "1", "从 1 开始，可绑定计数器或循环索引。"),
            new("rows", "行数", "4"), new("columns", "列数", "6"),
            new("order", "扫描顺序", "逐行", "蛇形扫描在偶数行反向取列。", ["逐行", "蛇形"]),
            new("originX", "首个点 X", "0"), new("originY", "首个点 Y", "0"),
            new("pitchX", "列间距 X", "1", "使用与设备坐标相同的单位，可填负值。"), new("pitchY", "行间距 Y", "1")
        ], "index、row、column、x、y，行列从 1 开始。"),
        new(FlowNodeKind.CycleTimer, "节拍计时", "在两个流程节点之间记录耗时，可覆盖采集、检测或通信等待。", "生产与追溯", "◴",
        [
            new("timer", "计时器名称", "cycle", "开始和读取节点使用相同的名称。"),
            new("action", "操作", "开始计时", "重新开始会重置起点。读取结果以毫秒为单位。", ["开始计时", "读取耗时"])
        ], "timer、cycleMs。")
    ];

    internal static FlowStepResult GridPosition(FlowNode node, FlowRunContext context)
    {
        int rows = PositiveInteger("rows", "行数", 1_000_000);
        int columns = PositiveInteger("columns", "列数", 1_000_000);
        int index = PositiveInteger("index", "点位序号", (int)Math.Min(int.MaxValue, (long)rows * columns));
        int row = (index - 1) / columns;
        int column = (index - 1) % columns;
        switch (Read("order"))
        {
            case "蛇形" when row % 2 == 1: column = columns - 1 - column; break;
            case "蛇形" or "逐行": break;
            default: throw new InvalidOperationException("请选择逐行或蛇形扫描。");
        }
        double x = Coordinate("originX", "首个点 X") + column * Coordinate("pitchX", "列间距 X");
        double y = Coordinate("originY", "首个点 Y") + row * Coordinate("pitchY", "行间距 Y");
        if (!double.IsFinite(x) || !double.IsFinite(y)) throw new InvalidOperationException("阵列坐标超出数值范围。");
        context.Values["index"] = index.ToString(CultureInfo.InvariantCulture);
        context.Values["row"] = (row + 1).ToString(CultureInfo.InvariantCulture);
        context.Values["column"] = (column + 1).ToString(CultureInfo.InvariantCulture);
        context.Values["x"] = x.ToString(CultureInfo.InvariantCulture);
        context.Values["y"] = y.ToString(CultureInfo.InvariantCulture);
        return new FlowStepResult(Detail: $"第 {row + 1} 行第 {column + 1} 列 · X={x:G}，Y={y:G}");

        string Read(string key) => ProjectFlowToolCatalog.Read(node, context, key).Trim();

        int PositiveInteger(string key, string label, int maximum) =>
            int.TryParse(Read(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) && value >= 1 && value <= maximum
                ? value : throw new InvalidOperationException($"「{label}」须为 1 至 {maximum} 的整数。");

        double Coordinate(string key, string label) =>
            double.TryParse(Read(key), NumberStyles.Float, CultureInfo.InvariantCulture, out double value) && double.IsFinite(value)
                ? value : throw new InvalidOperationException($"「{label}」须为有限数值。");
    }

    internal static FlowStepResult CycleTimer(FlowNode node, FlowRunContext context)
    {
        string timer = ProjectFlowToolCatalog.Read(node, context, "timer").Trim();
        if (!ProjectWorkflowBindings.IsName(timer)) throw new InvalidOperationException("请填写有效的计时器名称。");
        string action = ProjectFlowToolCatalog.Read(node, context, "action");
        string milliseconds;
        switch (action)
        {
            case "开始计时":
                if (context.CycleTimers.Count >= 512 && !context.CycleTimers.ContainsKey(timer))
                    throw new InvalidOperationException("单次流程最多可使用 512 个计时器。");
                context.CycleTimers[timer] = Stopwatch.GetTimestamp();
                milliseconds = "0";
                break;
            case "读取耗时":
                if (!context.CycleTimers.TryGetValue(timer, out long started))
                    throw new InvalidOperationException($"计时器「{timer}」尚未启动。");
                milliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds.ToString("F3", CultureInfo.InvariantCulture);
                break;
            default:
                throw new InvalidOperationException("请选择开始计时或读取耗时。");
        }
        context.Values["timer"] = timer;
        context.Values["cycleMs"] = milliseconds;
        return new FlowStepResult(Detail: action == "开始计时" ? $"已开始计时 · {timer}" : $"{timer} · {milliseconds} ms");
    }
}
