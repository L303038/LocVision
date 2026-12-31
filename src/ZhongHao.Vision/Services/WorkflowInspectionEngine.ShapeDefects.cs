using LocVision.Imaging;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

public sealed partial class WorkflowInspectionEngine
{
    private static VisionObject SegmentHoles(VisionToolConfig tool, ToolContext context, VisionObject roi, VisionObject channel)
    {
        var (subjects, foreground, domain) = SelectShapeSubjects(tool, context, roi, channel);
        VisionOps.FillUp(subjects, out VisionObject filled);
        using var filledOwner = filled;
        VisionOps.Union1(filled, out VisionObject filledUnion);
        using var unionOwner = filledUnion;
        VisionOps.Difference(filledUnion, foreground, out VisionObject holes);
        using var holesOwner = holes;
        VisionOps.Intersection(holes, domain, out VisionObject inspectedHoles);
        return inspectedHoles;
    }

    private static VisionObject SegmentContourNotches(VisionToolConfig tool, ToolContext context, VisionObject roi, VisionObject channel)
    {
        double depth = tool.GetDouble("MinNotchDepth", 2);
        if (!double.IsFinite(depth) || depth < 0 || depth > 255 || depth != Math.Truncate(depth))
            throw new ArgumentException("最小凹缺深度应为 0～255 的整数像素。");

        var (subjects, foreground, domain) = SelectShapeSubjects(tool, context, roi, channel);
        VisionOps.FillUp(subjects, out VisionObject filled);
        using var filledOwner = filled;
        // 已封闭的孔洞和其他主体像素不属于外轮廓缺口。
        VisionOps.Union2(foreground, filled, out VisionObject occupied);
        using var occupiedOwner = occupied;
        VisionOps.ShapeTrans(filled, out VisionObject hulls, "convex");
        using var hullsOwner = hulls;
        VisionOps.CountObj(hulls, out VisionValues hullCount);
        using var countOwner = hullCount;
        int count = hullCount.I;
        double maxArea = (double)context.Width * context.Height;
        VisionOps.GenEmptyRegion(out VisionObject result);
        try
        {
            for (int index = 1; index <= count; index++)
            {
                VisionOps.SelectObj(hulls, out VisionObject hull, index);
                using var hullOwner = hull;
                VisionOps.Difference(hull, occupied, out VisionObject notch);
                using var notchOwner = notch;
                VisionOps.Intersection(notch, domain, out VisionObject visible);
                using var visibleOwner = visible;
                if (RegionArea(visible, context) == 0) continue;

                using var deepNotches = depth > 0 ? FilterNotchDepth(hull, visible, depth, maxArea) : null;
                if (depth > 0 && deepNotches is null) continue;
                VisionOps.Union2(result, deepNotches ?? visible, out VisionObject combined);
                result.Dispose();
                result = combined;
            }
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    private static VisionObject? FilterNotchDepth(VisionObject hull, VisionObject visible, double depth, double maxArea)
    {
        VisionOps.Connection(visible, out VisionObject connected);
        using var components = connected;
        // A component reaching the hull interior keeps its entire visible contour.
        VisionOps.ErosionCircle(hull, out VisionObject inner, depth - 0.5);
        using var innerOwner = inner;
        VisionOps.SelectShapeProto(connected, inner, out VisionObject selected, "overlaps_abs", 1, maxArea);
        VisionOps.CountObj(selected, out VisionValues selectedCount);
        using var selectedCountOwner = selectedCount;
        if (selectedCount.I > 0) return selected;
        selected.Dispose();
        return null;
    }

    private static (VisionObject Subjects, VisionObject Foreground, VisionObject Domain) SelectShapeSubjects(
        VisionToolConfig tool, ToolContext context, VisionObject roi, VisionObject channel)
    {
        double min = tool.GetDouble("SubjectMinGray", 140);
        double max = tool.GetDouble("SubjectMaxGray", 255);
        double minArea = tool.GetDouble("MinSubjectArea", 40);
        if (!double.IsFinite(min) || !double.IsFinite(max) || min < 0 || max > 255 || min > max)
            throw new ArgumentException("主体灰度范围应在 0～255 之间，且下限不能大于上限。");
        if (!double.IsFinite(minArea) || minArea < 1)
            throw new ArgumentException("主体最小面积至少为 1 px²。");

        double maxArea = (double)context.Width * context.Height;
        if (minArea > maxArea) throw new ArgumentException("主体最小面积超过图像面积。");
        VisionOps.ReduceDomain(channel, roi, out VisionObject reduced);
        using var reducedOwner = reduced;
        VisionOps.GetDomain(reduced, out VisionObject domain);
        context.Temps.Add(domain);
        VisionOps.Threshold(reduced, out VisionObject foreground, min, max);
        context.Temps.Add(foreground);
        VisionOps.Connection(foreground, out VisionObject connected);
        using var connectedOwner = connected;
        VisionOps.SelectShape(connected, out VisionObject subjects, "area", "and", minArea, maxArea);
        context.Temps.Add(subjects);
        VisionOps.CountObj(subjects, out VisionValues count);
        using var countOwner = count;
        if (count.I == 0)
            throw new InvalidOperationException("检测区内未找到符合条件的主体。请调整 ROI、主体灰度范围或主体最小面积。");
        return (subjects, foreground, domain);
    }
}
