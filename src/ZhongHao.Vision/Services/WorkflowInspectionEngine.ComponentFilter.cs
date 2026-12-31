using System.Globalization;
using LocVision.Imaging;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

public sealed partial class WorkflowInspectionEngine
{
    // Post-filter final components, after detail recovery and before both measurements
    // and rendering. A component that touches a forbidden edge is excluded as a whole.
    private static VisionObject FilterDefectShapes(VisionToolConfig tool, ToolContext context, VisionObject roi,
        VisionObject candidates, out int before)
    {
        before = -1;
        context.Temps.Add(candidates);
        int Read(string key)
        {
            string raw = tool.GetString(key, "0");
            if (raw == "0") return 0;
            if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= 0)
                return value;
            throw new ArgumentException("缺陷宽高和排除边缘宽度必须是非负整数。");
        }

        int w1 = Read("MinBoxWidth"), w2 = Read("MaxBoxWidth");
        int h1 = Read("MinBoxHeight"), h2 = Read("MaxBoxHeight"), edge = Read("ExcludeBorderPx");
        if ((w1 | w2 | h1 | h2 | edge) == 0) return candidates;
        if ((w2 > 0 && w1 > w2) || (h2 > 0 && h1 > h2))
            throw new ArgumentException("缺陷宽高的下限不能大于上限。上限填 0 表示不限制。");
        if (edge > 255) throw new ArgumentException("排除边缘宽度应为 0～255 像素。");
        VisionOps.CountObj(candidates, out var initialCount);
        using (initialCount) before = initialCount.I;
        var current = candidates;
        void Limit(string feature, int lower, int upper)
        {
            if (lower == 0 && upper == 0) return;
            VisionOps.SelectShape(current, out var kept, feature, "and", lower, upper == 0 ? int.MaxValue : upper);
            context.Temps.Add(kept);
            current = kept;
        }
        Limit("width", w1, w2);
        Limit("height", h1, h2);
        if (edge == 0) return current;

        VisionOps.GetDomain(context.Input, out var domain);
        using var inputDomain = domain;
        VisionOps.Intersection(roi, inputDomain, out var clipped);
        using var boundary = clipped;
        VisionOps.ErosionRectangle1(boundary, out var safe, 2 * edge + 1, 2 * edge + 1);
        using var interior = safe;
        VisionOps.AreaCenter(interior, out var area, out var row, out var col);
        using (area)
        using (row)
        using (col)
            if (area.Length == 0 || area[0].D <= 0)
                throw new ArgumentException("排除边缘后没有有效检测区，请减小边缘宽度或放大 ROI。");

        VisionOps.CountObj(current, out var count);
        using var regionCount = count;
        if (count.I == 0) return current;
        VisionOps.Difference(current, interior, out var touching);
        using var outside = touching;
        VisionOps.AreaCenter(outside, out var sizes, out var rows, out var columns);
        using var pixels = sizes;
        using var unusedRows = rows;
        using var unusedColumns = columns;
        if (pixels.Length != count.I)
            throw new InvalidOperationException("无法逐个核对缺陷与边界，请检查区域设置。");
        var indices = new List<int>(count.I);
        for (int i = 0; i < count.I; i++)
            if (pixels[i].D == 0) indices.Add(i + 1);
        if (indices.Count == count.I) return current;
        VisionObject selected;
        if (indices.Count == 0) VisionOps.GenEmptyObj(out selected);
        else
        {
            using var keep = new VisionValues(indices.ToArray());
            VisionOps.SelectObj(current, out selected, keep);
        }
        context.Temps.Add(selected);
        return selected;
    }
}
