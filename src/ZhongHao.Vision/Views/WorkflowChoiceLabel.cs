using System.Globalization;
using System.Windows.Data;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Views;

// The ComboBox items remain raw strings so free text, named captures, and older
// recipes keep working. Only the list and its tooltip use these captions.
public sealed class WorkflowChoiceLabel : IValueConverter
{
    internal Dictionary<string, string> Labels { get; } = new(StringComparer.OrdinalIgnoreCase);

    internal void Describe(FlowNodeKind kind, IEnumerable<string> keys, bool input)
    {
        var parameters = ProjectFlowToolCatalog.Find(kind)?.Parameters;
        foreach (var key in keys)
        {
            string? title = input ? parameters?.FirstOrDefault(p => p.Key == key)?.Label : null;
            if (!input && (PartTracking.Handles(kind) || PrecisionInspection.Handles(kind) || kind == FlowNodeKind.ImageSource))
                title = key switch
                {
                    "frameId" => "本次采图号", "deviceFrame" => "相机设备帧号", "eventTime" => "记录时间",
                    "batchId" => "批次号", "partId" => "工件号", "station" => "工位", "trigger" => "触发序号",
                    "slot" => "格位", "action" => "操作", "seen" => "已登记工位数", "stationCount" => "应检工位数",
                    "stationResult" => "本工位判定", "detail" => "工位详情", "imagePath" => "存图位置",
                    "missing" => "缺失工位", "invalid" => "未检工位", "ngStations" => "NG 工位",
                    "codes" => "逐站异常码", "snapshot" => "整件记录 JSON", "durationMs" => "在途时间 ms",
                    "evidence" => "测量与候选明细", "code" => "判定代码", "coverage" => "有效卡尺比例 %",
                    "calibratedLimits" => "已启用尺寸判定", "lengthPx" => "长度 px", "lengthMm" => "长度 mm",
                    "parallelNg" => "平行度超差", "widthNg" => "倒角宽度超差", "grindNg" => "覆盖角超差",
                    "saturationNg" => "过曝超限", "lengthNg" => "长度超差", "angleNg" => "角度超差",
                    "innerNg" => "内径超差", "outerNg" => "外径超差", "radiusPx" => "参考半径 px",
                    "innerRadiusPx" => "内半径 px", "outerRadiusPx" => "外半径 px", "saturatedPixels" => "过曝像素数",
                    "end" => "测量端", "side" => "测量侧", "widthMinPx" => "最小宽度 px",
                    "widthMedianPx" => "宽度中位值 px", "widthMaxPx" => "最大宽度 px",
                    "angleA" => "A 端投影角 °", "angleB" => "B 端投影角 °", "sideA" => "A 端选边", "sideB" => "B 端选边",
                    "parallelError" => "端线角差 °", "axisAngle" => "轴线方向 °", "innerPx" => "内径 px", "outerPx" => "外径 px",
                    "innerMm" => "内径 mm", "outerMm" => "外径 mm", "minChordPx" => "对向最小内径 px",
                    "maxChordPx" => "对向最大外径 px", "eccentricityPx" => "内外圆心距 px", "gapDeg" => "最长无效弧 °",
                    "boxes" => "前 48 个候选框 x,y,宽,高", "edgeContrast" => "边缘灰度差", "frameMarginPx" => "最短画面留边 px", "radialPoints" => "有效径向卡尺数",
                    "widthMinMm" => "最小倒角宽度 mm", "widthMaxMm" => "最大倒角宽度 mm", "widthMedianMm" => "倒角宽度中位 mm",
                    "bandCoverage" => "磨削弧有效比例 %", "grindDeg" => "磨削覆盖角估值 °", "endSpanDeg" => "端头亮弧 °",
                    "startDeg" => "起始角 °", "endDeg" => "终止角 °", "faceCount" => "磨削面亮纹", "chamferCount" => "倒角面亮纹",
                    "notches" => "崩边候选", "rawCount" => "初筛数量", "particles" => "点状亮目标", "fibres" => "丝状目标",
                    "saturation" => "饱和比例 %", "darkSpots" => "暗斑候选", "interruptions" => "中断候选",
                    "indentations" => "压痕偏移候选", "visible" => "亮带可见比例 %",
                    _ => null
                };
            title ??= key switch
            {
                "cameraId" => "相机工位 ID", "toolId" => "工位工具 ID", "exposureUs" => "曝光时间 μs",
                "source" => "图像来源", "summary" => "本次处理说明", "valid" => "本次执行有效，含 OK 和 NG",
                "requestedExposureUs" => "请求曝光 μs", "width" => "图像宽度 px", "height" => "图像高度 px",
                "channels" => "通道数", "roiTop" => "区域起始行", "roiLeft" => "区域起始列",
                "roiWidth" => "区域宽度 px", "roiHeight" => "区域高度 px", "roiArea" => "区域面积 px²",
                "resultWidth" => "目标宽度跨度 px", "resultHeight" => "目标高度跨度 px",
                "widthMm" => "目标宽度 mm", "heightMm" => "目标高度 mm",
                "boxWidth" => "最大缺陷框宽 px", "boxHeight" => "最大缺陷框高 px",
                "maxArea" => "最大缺陷面积 px²", "excludedCount" => "宽高或触边剔除数",
                "defects" => "NG 项缺陷数", "capturedDefects" => "实际抓取缺陷数",
                "count" when input => "循环次数或上限", "count" => "数量",
                "pointXY" when kind is FlowNodeKind.PointLineDistance or FlowNodeKind.PointProjection => "垂足坐标",
                "pointXY" when kind==FlowNodeKind.PointSegmentDistance => "最近点坐标",
                "pointXY" => "点坐标 X,Y", "startXY" => "起点坐标", "endXY" => "终点坐标",
                "pointA" => "A 侧测量点", "pointB" => "B 侧测量点",
                "lineXY" when kind==FlowNodeKind.ChamferAngle => "端线",
                "lineXY" => "直线两端点", "axisLine" => "长轴线", "lineA" => "A 端线", "lineB" => "B 端线",
                "bevelLine" => "倒角斜边", "circleXY" => "圆心与半径",
                "diameterPx" => "直径 px", "lengthPx" => "长度 px","widthPx"=>"宽度 px","heightPx"=>"高度 px",
                "x1" => "起点 X", "y1" => "起点 Y", "x2" => "终点 X", "y2" => "终点 Y",
                "top" => "上边界 Y", "bottom" => "下边界 Y",
                "left" when kind==FlowNodeKind.RegionBounds => "左边界 X", "right" when kind==FlowNodeKind.RegionBounds => "右边界 X",
                "perimeterPx" => "周长 px","circularity" => "圆度","rectangularity" => "矩形度",
                "intersectionArea" => "交集面积 px²","unionArea" => "并集面积 px²","overlapPx" => "共同投影长度 px",
                "area" => "面积 px²", "score" => "得分", "angle" => "角度 °",
                "edgePoints" => "边缘点数", "radiusPx" => "首个圆半径 px", "distancePx" => "特征间距 px",
                "distanceMm" => "特征间距 mm", "meanGray" or "mean" => "平均灰度", "deviation" => "灰度标准差",
                "minGray" => input ? "灰度下限" : "最小灰度", "maxGray" => input ? "灰度上限" : "最大灰度",
                "minArea" => "最小面积", "expectedCount" => "期望数量", "coverage" => "前景比例 0～1",
                "code" => "码内容", "found" when kind == FlowNodeKind.JsonExtract => "找到字段", "found" => "已读到码",
                "path" => "存图路径", "filePath" => "文件路径", "regionPath" => "本点位区域文件",
                "row" when kind is FlowNodeKind.CsvLog or FlowNodeKind.ExcelLog or FlowNodeKind.AppendText => "已写入的内容",
                "row" => "行坐标 Y", "column" => "列坐标 X", "index" => "位置序号",
                "indices" => "目标原始序号",
                "meanArea" => "平均面积 px²", "totalArea" => "总面积 px²",
                "left" => "比较值 A", "right" => "比较值 B", "milliseconds" => "等待毫秒数", "timeoutMs" => "脚本时限 ms",
                "endpoint" => "对端地址和端口", "filter" => "匹配条件", "peerIp" => "对端 IP", "peerPort" => "对端端口",
                "rawText" => "接收原文", "processed" => "处理后的报文", "bytes" => "字节数",
                "sentTo" => "实际发送对端", "sentBytes" => "每个对端发送字节数（含结束符）", "sendEnding" => "发送结束符",
                "sentCount" => "成功发送的连接数", "payload" => kind == FlowNodeKind.FormatText ? "文本模板" : "发送内容",
                "text" => "当前文本", "result" => "流程判定", "camera" => "当前相机名称",
                "node" => "节点名称", "elapsedMs" => "节点耗时 ms", "branch" => "实际输出分支",
                "value" => "输出值", "loopIndex" => "循环序号", "loopCount" => "实际循环次数",
                "x" => "横坐标 X", "y" => "纵坐标 Y", "deltaX" => "横向差值", "deltaY" => "纵向差值",
                "referenceX" => "基准 X（px）", "referenceY" => "基准 Y（px）","referenceAngle" => "基准角度（°）",
                "offsetX" => "定位偏移 X（px）","offsetY" => "定位偏移 Y（px）","rotation" => "相对旋转（°）",
                "distance" => "换算后距离", "pixelDistance" => "原始距离 px",
                "minimum" => "下限", "maximum" => "上限", "passed" => "在上下限内", "checkResult" => "判定结果",
                "matched" => "匹配成功", "type" => "字段类型", "error" => "失败原因", "success" => "操作成功",
                "okCount" => "合格数", "ngCount" => "不合格数", "undetectedCount" => "未检数",
                "timestamp" => "当前时间", "unixMs" => "Unix 毫秒数", "timer" => "计时器", "cycleMs" => "节拍 ms",
                "point" => "点位名称", "areaLimit" => "面积限值", "expectedHoles" => "要求孔数", "inspectHoles" => "是否检查孔位",
                "areas" => "区域面积列表", "lengths" => "长度列表", "widths" => "宽度列表", "labels" => "分类标签",
                "reviewed" => "复核数量", "rejected" => "不合格区域序号", "status" => "状态",
                "ngPoints" => "不合格点位", "missing" => "缺失点位", "reply" => "回复内容",
                _ when key.StartsWith("field") => $"第 {key[5..]} 个字段",
                _ when key.StartsWith("regex.") => "正则捕获组",
                _ => null
            };
            if (!input && key=="fitErrorPx") title="拟合误差 px";
            if (!input && CalibratedMeasurements.Title(key) is { } metric)
                title=metric+(CalibratedMeasurements.PixelSource(kind,key)!=null && !WorkflowNodeOutputs.For(kind).Contains(key) ? "（需标定）" : "");
            if (!string.IsNullOrEmpty(title)) Labels[key] = $"{title}  ·  {key}";
        }
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string key ? Labels.GetValueOrDefault(key, key) : "";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
