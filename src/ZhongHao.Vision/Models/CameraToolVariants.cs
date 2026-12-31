namespace ZhongHao.Vision.Models;

internal static class CameraToolVariants
{
    private sealed record Entry(string Type, string Family, string Title, string Description,
        string[] Omit, string? Mode = null, string? Value = null);

    private static readonly Entry[] Entries =
    [
        new("EdgeChip", "StraightEdgeDefect", "直边崩口", "沿直边检测向工件内部凹进的缺口。箭头从背景指向工件。", []),
        new("EdgeBurr", "StraightEdgeDefect", "直边毛刺", "沿直边检测向背景突出的毛刺。箭头从背景指向工件。", []),
        new("StripGap", "StripDefect", "条带断点", "检查胶路、密封条或印刷带完全断开的区段。", ["StripMinWidth", "StripMaxWidth"]),
        new("StripNarrow", "StripDefect", "条带过窄", "检查胶路等连续条带低于最小宽度的区段。断开另用条带断点。", ["StripMaxWidth"]),
        new("StripWide", "StripDefect", "条带过宽", "检查胶路等连续条带超过最大宽度的区段。框内两侧都要留背景。", ["StripMinWidth"]),
        new("TextureRough", "TextureDefect", "纹理粗糙", "提取局部灰度标准差超过上限的区域。", ["MinTextureDeviation"], "TextureMode", "Rough"),
        new("TextureSmooth", "TextureDefect", "纹理缺失", "提取磨平、漏印等局部波动低于下限的平滑区。", ["MaxTextureDeviation"], "TextureMode", "Smooth"),
        new("BlobCount", "BlobArea", "目标计数", "分割并按单个面积筛选，检查目标数量。", ["MinTotalArea", "MaxTotalArea"]),
        new("BlobSum", "BlobArea", "目标总面积", "检查符合筛选条件的连通域面积之和。", ["ExpectedCount"]),
        new("BlobPresence", "BlobArea", "目标有无", "框内存在至少一个符合筛选条件的目标即合格。", ["ExpectedCount", "MinTotalArea", "MaxTotalArea"]),
        new("MeanValue", "GrayValue", "平均灰度", "检查区域平均亮度是否在设定范围内。", ["MaxDeviation"]),
        new("DeviationValue", "GrayValue", "灰度标准差", "用区域内的灰度标准差检查均匀性。", ["MinMean", "MaxMean"]),
        new("QrReader", "DataCode", "QR 码识别", "读取 QR 二维码，可核对码值。", [], "CodeType", "QR Code"),
        new("MatrixReader", "DataCode", "Data Matrix 识别", "读取 Data Matrix ECC 200 二维码，可核对码值。", [], "CodeType", "Data Matrix ECC 200"),
        new("BarcodeReader", "DataCode", "一维条码识别", "自动识别一维条码，可核对码值。", [], "CodeType", "BarCode"),
        new("FeatureDistance", "Distance", "两点距离", "测量两个上游特征中心的直线距离。", [], "DistanceMode", "PointPoint"),
        new("FeatureLineDistance", "Distance", "点到直线距离", "测量上游特征中心到拟合直线的垂直距离。", [], "DistanceMode", "PointLine")
    ];

    private static readonly Dictionary<string, Entry> ByType = Entries.ToDictionary(entry => entry.Type);
    internal static string Family(string type) => ByType.TryGetValue(type, out var entry) ? entry.Family : type;
    internal static string? Fixed(string type, string key) =>
        ByType.TryGetValue(type, out var entry) && entry.Mode == key ? entry.Value : null;

    internal static IReadOnlyList<ToolCatalogItem> Expand(ToolCatalogItem[] definitions)
    {
        List<ToolCatalogItem> catalog = [];
        foreach (var original in definitions)
        {
            if (Entries.All(entry => entry.Family != original.Type)) catalog.Add(original);
            foreach (var entry in Entries.Where(e => e.Family == original.Type))
            {
                bool Use(ToolParameterDefinition parameter) =>
                    parameter.Key != entry.Mode && !entry.Omit.Contains(parameter.Key);
                catalog.Add(new ToolCatalogItem
                {
                    Type = entry.Type, Name = entry.Title, Description = entry.Description, Icon = original.Icon,
                    DefectMethodParameters = original.DefectMethodParameters.Where(Use).ToArray(),
                    Parameters = original.Parameters.Where(Use).Select(p => p.Key switch
                    {
                        "FeatureTool1" => p with { Label = "上游特征 1" },
                        "FeatureTool2" => p with { Label = entry.Type == "FeatureLineDistance" ? "上游直线" : "上游特征 2" },
                        "StripMinWidth" => p with { Description = "有材料且宽度低于此值的区段。" },
                        _ => p
                    }).ToArray()
                });
            }
        }
        return catalog;
    }
}
