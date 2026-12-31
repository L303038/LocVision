using ZhongHao.Vision.Models;
using K = ZhongHao.Vision.Models.FlowNodeKind;

namespace ZhongHao.Vision.Services;

internal static class MeasurementPorts
{
    private static readonly HashSet<string> NumericFields = new(
        ("column row x y x1 y1 x2 y2 deltaX deltaY referenceX referenceY referenceAngle offsetX offsetY rotation area count score angle lengthPx widthPx heightPx diameterPx radiusPx " +
         "width height roiArea roiTop roiLeft roiWidth roiHeight resultWidth resultHeight boxWidth boxHeight maxArea totalArea meanArea " +
         "requestedExposureUs exposureUs gray mean meanGray deviation minGray maxGray coverage lengthMm angleA angleB axisAngle " +
         "innerMm outerMm widthMm heightMm parallelError innerPx outerPx minChordPx maxChordPx eccentricityPx gapDeg edgeContrast " +
         "frameMarginPx radialPoints widthMinMm widthMaxMm widthMedianMm widthMinPx widthMaxPx widthMedianPx bandCoverage grindDeg " +
         "endSpanDeg startDeg endDeg faceCount chamferCount notches rawCount particles fibres saturation darkSpots interruptions " +
         "indentations visible innerRadiusPx outerRadiusPx saturatedPixels distance pixelDistance distancePx distanceMm overlapPx " +
         "minimum maximum edgePoints cycleMs index okCount ngCount undetectedCount intersectionArea unionArea perimeterPx " +
         "rectangularity circularity expectedHoles areaLimit excludedCount defects capturedDefects durationMs seen stationCount fitErrorPx").Split(' '));

    internal static MeasurementInput Input(K kind, FlowToolParameter parameter)
    {
        if (parameter.Input != MeasurementInput.None) return parameter.Input;
        if (parameter.Options != null || parameter.Multiline) return MeasurementInput.None;
        var family = SplitFlowTools.Family(kind);
        if (family is K.NumberCalculate or K.LimitCheck or K.PointDistance or K.CircleOffset or K.AffineCoordinates or K.GridPosition
            || family is K.ImageCrop or K.ImageFilter or K.ImageThreshold or K.ImageMorphology
            || family is K.ConnectedRegions or K.RegionAreaFilter or K.RegionAreaCheck or K.RegionCountCheck
            || PrecisionInspection.Handles(kind) || parameter.Key is "step" or "reset" or "padding" or "half")
            return MeasurementInput.Number;
        return MeasurementInput.None;
    }

    internal static IEnumerable<string> Fields(FlowNode node, MeasurementInput input, string? cameraTool,bool metric=false)
    {
        var k = node.Kind;
        if (input==MeasurementInput.Region)
        {
            if (HasRegion(k,cameraTool)) yield return "region";
            yield break;
        }
        IEnumerable<string> fields = k == K.InspectionTool && cameraTool != null
            ? Inspection(cameraTool) : WorkflowNodeOutputs.For(k);
        if (metric) fields=CalibratedMeasurements.WithUnits(fields).OrderByDescending(CalibratedMeasurements.IsMetric);
        foreach (var field in fields.Distinct())
        {
            if (MeasurementLink.KindOf(field)!=input) continue;
            if (input==MeasurementInput.Number)
            {
                if (field=="value")
                {
                    if (!MeasurementTools.Handles(k) && !RegionMeasurements.Handles(k) && SplitFlowTools.Family(k)
                        is not (K.NumberCalculate or K.LimitCheck or K.PointDistance or K.CircleOffset or K.SetVariable or K.ProductionCounter))
                        continue;
                }
                else if (!NumericFields.Contains(field) && !CalibratedMeasurements.IsMetric(field)
                    && !(k==K.RegionBounds && field is "left" or "right" or "top" or "bottom")) continue;
                if (field=="row" && k is K.CsvLog or K.ExcelLog or K.AppendText) continue;
            }
            yield return field;
        }
    }

    internal static bool HasRegion(K kind,string? tool) =>
        RegionMeasurements.ProvidesRegion(kind) && (kind!=K.InspectionTool || tool==null
            || CameraToolVariants.Family(tool) is "FindCircle" or "BlobArea" || VisionToolCatalog.IsDefectTool(tool));

    internal static bool NeedsLocation(string field) => field is "row" or "column" or "x1" or "x2" or "y1" or "y2"
        or "lengthPx" or "lengthMm" or "radiusPx" or "radiusMm" or "diameterPx" or "diameterMm"
        or "resultWidth" or "resultHeight" or "widthMm" or "heightMm" or "boxWidth" or "boxHeight" or "boxWidthMm" or "boxHeightMm";

    internal static string[] Inspection(string tool) => CameraToolVariants.Family(tool) switch
    {
        "FindLine" => ["lineXY","startXY","endXY","pointXY","angle","lengthPx","x1","y1","x2","y2","row","column","edgePoints","fitErrorPx"],
        "CircleCaliper" => ["circleXY","pointXY","radiusPx","diameterPx","row","column","count","area","edgePoints","fitErrorPx"],
        "EdgePointCaliper" => ["pointXY","row","column","edgePoints","edgeContrast"],
        "FindCircle" => ["circleXY","pointXY","radiusPx","diameterPx","row","column","count","area"],
        "FindAngle" => ["angle"],
        "Distance" => ["distancePx","distanceMm"],
        "BlobArea" => ["pointXY","row","column","area","count","resultWidth","resultHeight","widthMm","heightMm"],
        "GrayValue" when tool=="MeanValue" => ["meanGray"],
        "GrayValue" when tool=="DeviationValue" => ["deviation"],
        "FindCharacters" => ["score","count"],
        _ when VisionToolCatalog.IsDefectTool(tool) => ["pointXY","row","column","area","maxArea","count","boxWidth","boxHeight",
            "resultWidth","resultHeight","widthMm","heightMm","excludedCount"],
        _ => []
    };
}
