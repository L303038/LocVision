using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ZhongHao.Vision.Services;

// Coordinates, dimensions and areas are expressed in the original image's pixel grid.
internal sealed record InspectionFeature(
    [property: JsonRequired] double X,
    [property: JsonRequired] double Y,
    [property: JsonRequired] double Area,
    double Length = 0,
    double Width = 0,
    bool? InDetection = null,
    bool? InIgnore = null,
    string? Label = null);

internal sealed record PointDecision(string Status, int Count, int[] RejectedIndices, string Detail);
internal sealed record InspectionSummary(string Status, string[] NgPoints, string[] MissingPoints, string Reply);

internal sealed record InspectionHoleBand(
    [property: JsonRequired] double MinArea,
    [property: JsonRequired] double MaxArea,
    double? MinX = null, double? MaxX = null, double? MinY = null, double? MaxY = null)
{
    // The exported rules use open coordinate bounds and closed area bounds.
    internal bool Includes(InspectionFeature feature) =>
        feature.Area >= MinArea && feature.Area <= MaxArea &&
        (MinX is null || feature.X > MinX) && (MaxX is null || feature.X < MaxX) &&
        (MinY is null || feature.Y > MinY) && (MaxY is null || feature.Y < MaxY);

    internal bool Valid => double.IsFinite(MinArea) && double.IsFinite(MaxArea) && MinArea >= 0 && MaxArea >= MinArea &&
        ValidBounds(MinX, MaxX) && ValidBounds(MinY, MaxY);

    private static bool ValidBounds(double? min, double? max) =>
        min is null && max is null ||
        min is double lower && max is double upper && double.IsFinite(lower) && double.IsFinite(upper) && lower < upper;
}

internal sealed record InspectionPointRule(
    string Name, double ExposureP1, double ExposureP2, double AreaLimit,
    [property: JsonRequired] int ExpectedHoles,
    InspectionHoleBand[] HoleBands, string AreaGroup = "");

internal sealed class InspectionPointRules
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public required InspectionPointRule[] Points { get; init; }
    public required double InitialAreaLimit { get; init; }
    public required int MaxBubbles { get; init; }
    public required double SmallLength { get; init; }
    public required double LargeLength { get; init; }
    public required int SmallHalfSize { get; init; }
    public required int MediumHalfSize { get; init; }
    public required int LargeHalfSize { get; init; }

    internal static InspectionPointRules Load(string path) => Parse(File.ReadAllText(path));

    internal static InspectionPointRules Parse(string json)
    {
        InspectionPointRules rules;
        try
        {
            rules = JsonSerializer.Deserialize<InspectionPointRules>(json, Options)
                ?? throw new InvalidDataException("点位规则为空。");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"点位规则格式错误，请检查 {ex.Path}。", ex);
        }
        if (rules.Points is not { Length: > 0 } || !double.IsFinite(rules.InitialAreaLimit) ||
            rules.InitialAreaLimit < 0 || rules.MaxBubbles < 0 || !double.IsFinite(rules.SmallLength) ||
            !double.IsFinite(rules.LargeLength) || rules.SmallLength <= 0 || rules.LargeLength < rules.SmallLength ||
            rules.SmallHalfSize <= 0 || rules.MediumHalfSize <= 0 || rules.LargeHalfSize <= 0)
            throw new InvalidDataException("请检查点位列表、面积、数量及裁切尺寸。");

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in rules.Points)
        {
            if (rule is null || string.IsNullOrWhiteSpace(rule.Name) || rule.Name != rule.Name.Trim() ||
                rule.Name.IndexOfAny([',', '\r', '\n']) >= 0 || !names.Add(rule.Name))
                throw new InvalidDataException("点位名称必须唯一，且不得为空或包含逗号、换行及首尾空格。");
            if (!double.IsFinite(rule.ExposureP1) || !double.IsFinite(rule.ExposureP2) || !double.IsFinite(rule.AreaLimit) ||
                rule.ExposureP1 <= 0 || rule.ExposureP2 <= 0 || rule.AreaLimit < rules.InitialAreaLimit ||
                rule.ExpectedHoles < 0 || rule.HoleBands is null ||
                (rule.ExpectedHoles == 0) != (rule.HoleBands.Length == 0) ||
                rule.HoleBands.Any(band => band is null || !band.Valid))
                throw new InvalidDataException($"请检查 {rule.Name} 的曝光、面积、孔数量及坐标区间。");
        }
        return rules;
    }

    internal InspectionPointRule ForPoint(string point) =>
        Points.FirstOrDefault(rule => string.Equals(rule.Name, point?.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException($"规则中没有点位「{point}」。", nameof(point));

    internal int CropHalfSize(double length, double width)
    {
        if (!double.IsFinite(length) || !double.IsFinite(width) || length < 0 || width < 0)
            throw new ArgumentException("裁切前请确认目标长度及宽度有效。");
        double side = Math.Max(length, width);
        if (side < SmallLength) return SmallHalfSize;
        return side <= LargeLength ? MediumHalfSize : LargeHalfSize;
    }

    internal bool RequiresClassification(string point, InspectionFeature feature)
    {
        ForPoint(point);
        return NeedsClassifier(feature);
    }

    private bool NeedsClassifier(InspectionFeature feature) =>
        feature.Area > InitialAreaLimit && feature.InDetection == true && feature.InIgnore == false;

    private static bool ValidMeasurement(InspectionFeature feature) =>
        feature is not null && double.IsFinite(feature.X) && double.IsFinite(feature.Y) &&
        double.IsFinite(feature.Area) && feature.Area > 0 && double.IsFinite(feature.Length) &&
        double.IsFinite(feature.Width) && feature.Length >= 0 && feature.Width >= 0;

    internal PointDecision EvaluateHoles(string point, IReadOnlyList<InspectionFeature>? holes)
    {
        var rule = ForPoint(point);
        if (rule.ExpectedHoles == 0)
            return new PointDecision("OK", 0, [], $"{rule.Name} 无注水孔检测要求。");
        if (holes is null || holes.Any(item => !ValidMeasurement(item)))
            return new PointDecision("未检", 0, [], $"{rule.Name} 缺少有效的孔分割结果。");

        // Count each instance at most once, even when two configured bands overlap.
        int accepted = holes.Count(item => rule.HoleBands.Any(band => band.Includes(item)));
        string status = accepted == rule.ExpectedHoles ? "OK" : "NG";
        return new PointDecision(status, accepted, [], $"{rule.Name} 有效孔 {accepted}，要求 {rule.ExpectedHoles}。");
    }

    internal PointDecision EvaluateBubbles(string point, IReadOnlyList<InspectionFeature>? bubbles)
    {
        var rule = ForPoint(point);
        if (bubbles is null || bubbles.Any(item => !ValidMeasurement(item)))
            return new PointDecision("未检", 0, [], $"{rule.Name} 缺少有效的分割结果。");

        var rejected = new List<int>();
        bool incomplete = false;
        for (int index = 0; index < bubbles.Count; index++)
        {
            var feature = bubbles[index];
            if (feature.Area <= InitialAreaLimit) continue;
            if (feature.InDetection is null || feature.InIgnore is null)
            {
                incomplete = true;
                continue;
            }
            if (!NeedsClassifier(feature)) continue;
            if (string.IsNullOrWhiteSpace(feature.Label))
                incomplete = true;
            else if (feature.Label != "OK" && feature.Area > rule.AreaLimit)
                rejected.Add(index + 1);
        }

        if (bubbles.Count > MaxBubbles)
            return new PointDecision("NG", bubbles.Count, [.. rejected], $"{rule.Name} 分割数量 {bubbles.Count} 超过上限 {MaxBubbles}。");
        if (incomplete)
            return new PointDecision("未检", bubbles.Count, [.. rejected], $"{rule.Name} 缺少区域相交结果或分类结果。");
        string status = rejected.Count == 0 ? "OK" : "NG";
        return new PointDecision(status, bubbles.Count, [.. rejected],
            $"{rule.Name} 候选 {bubbles.Count}，超限缺陷 {rejected.Count}，面积阈值 {rule.AreaLimit}。");
    }

    internal InspectionSummary Summarize(IReadOnlyDictionary<string, string> rgb, IReadOnlyDictionary<string, string> holes)
    {
        var ng = new List<string>();
        var missing = new List<string>();
        foreach (var point in Points)
        {
            string? surface = rgb.GetValueOrDefault(point.Name);
            string? hole = point.ExpectedHoles == 0 ? "OK" : holes.GetValueOrDefault(point.Name);
            if (surface is not ("OK" or "NG") || hole is not ("OK" or "NG"))
                missing.Add(point.Name);
            if (surface == "NG" || hole == "NG") ng.Add(point.Name);
        }
        if (missing.Count > 0) return new InspectionSummary("未检", [.. ng], [.. missing], "");

        // In this protocol totalResult ends in a comma, and the configured template adds ",end".
        string reply = string.Concat(ng.Select(name => name + ",")) + ",end";
        return new InspectionSummary(ng.Count == 0 ? "OK" : "NG", [.. ng], [], reply);
    }
}

