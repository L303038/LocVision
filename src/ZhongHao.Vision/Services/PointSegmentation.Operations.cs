using System.Globalization;
using LocVision.Imaging;

namespace ZhongHao.Vision.Services;

internal sealed partial class PointSegmentation
{
    private int[]? _selection;
    private string? _overlapPoint;
    private sealed record TargetCrop(int Index, VisionObject Image, int Left, int Top, int Right, int Bottom)
    {
        internal string Box => $"{Left},{Top},{Right-Left+1},{Bottom-Top+1}";
    }
    private readonly List<TargetCrop> _crops = [];
    internal bool Classified { get; private set; }
    private bool _cropped;
    internal IReadOnlyList<int> Selected => _selection ??= Enumerable.Range(0,Features.Length).ToArray();

    private void ClearCrops()
    {
        foreach (var crop in _crops) crop.Image.Dispose();
        _crops.Clear();
        _cropped = false;
    }

    private void InvalidateReview()
    {
        Classified = false;
        ReviewedPoint = null;
        Decision = null;
        for (int i=0; i<Features.Length; i++)
            if (Features[i].Label != null) Features[i] = Features[i] with { Label = null };
    }

    internal void SelectOverlap(PointRegionSet roi, string point, CancellationToken token)
    {
        ClearCrops();
        InvalidateReview();
        var keep = new List<int>();
        var next = new InspectionFeature[Features.Length];
        for (int i=0;i<Features.Length;i++)
        {
            token.ThrowIfCancellationRequested();
            using var target = Regions.CopyObj(i+1,1);
            next[i] = Features[i] with
            {
                InDetection = PointRegionSet.Overlaps(roi.Detection,target),
                InIgnore = PointRegionSet.Overlaps(roi.Ignore,target)
            };
        }
        foreach (int i in Selected)
            if (next[i].InDetection == true && next[i].InIgnore == false) keep.Add(i);
        Features = next;
        _selection = keep.ToArray();
        _overlapPoint = point;
    }

    internal void SelectArea(double min,double max)
    {
        ClearCrops();
        InvalidateReview();
        _selection = Selected.Where(i => Features[i].Area >= min && Features[i].Area <= max).ToArray();
    }

    internal void SelectionValues(Dictionary<string,string> values, bool measurements = false)
    {
        values["count"] = Selected.Count.ToString(CultureInfo.InvariantCulture);
        values["indices"] = string.Join(",",Selected.Select(i=>i+1));
        if (!measurements) return;
        string Format(double x) => x.ToString("0.####",CultureInfo.InvariantCulture);
        string Series(Func<InspectionFeature,double> value) => string.Join(",",Selected.Select(i=>Format(value(Features[i]))));
        values["areas"] = Series(f=>f.Area); values["lengths"] = Series(f=>f.Length); values["widths"] = Series(f=>f.Width);
        double sum = Selected.Sum(i => Features[i].Area);
        values["totalArea"] = Format(sum);
        values["maxArea"] = Selected.Count > 0 ? Format(Selected.Max(i=>Features[i].Area)) : "0";
        values["meanArea"] = Selected.Count > 0 ? Format(sum/Selected.Count) : "";
        double y = sum>0 ? Selected.Sum(i=>Features[i].Y*Features[i].Area)/sum : 0;
        double x = sum>0 ? Selected.Sum(i=>Features[i].X*Features[i].Area)/sum : 0;
        values["row"] = sum>0 ? Format(y) : "";
        values["column"] = sum>0 ? Format(x) : "";
        // Convert reference coordinates into the current image before sharing geometry.
        values["pointXY"] = sum>0 ? new MeasurementGeometry.Point((x+.5)/_xScale-.5,(y+.5)/_yScale-.5).Coordinates : "";
    }

    internal void CropTargets(VisionObject image, int padding, int half, InspectionPointRules? rules,
        Dictionary<string,string> values, CancellationToken token)
    {
        ClearCrops();
        InvalidateReview();
        if (padding is <0 or >32768 || half is <0 or >32768) throw new ArgumentException("裁切参数超出范围。");
        if (rules != null && _overlapPoint == null) throw new InvalidOperationException("按点位规则裁切前，请先执行区域相交筛选。");
        if (rules != null) rules.ForPoint(_overlapPoint!);
        long pixels = 0;
        try
        {
            foreach (int i in Selected)
            {
                token.ThrowIfCancellationRequested();
                var f = Features[i];
                if (rules != null && !rules.RequiresClassification(_overlapPoint!,f)) continue;
                int extent = rules?.CropHalfSize(f.Length,f.Width) ?? half;
                int top,left,bottom,right;
                if (extent > 0)
                {
                    double scaleX = rules == null ? 1 : _xScale, scaleY = rules == null ? 1 : _yScale;
                    double x = rules == null ? (f.X+.5)/_xScale-.5 : f.X, y = rules == null ? (f.Y+.5)/_yScale-.5 : f.Y;
                    left = (int)Math.Floor((x-extent)/scaleX); top = (int)Math.Floor((y-extent)/scaleY);
                    right = (int)Math.Ceiling((x+extent)/scaleX); bottom = (int)Math.Ceiling((y+extent)/scaleY);
                }
                else
                {
                    using var target = Regions.CopyObj(i+1,1);
                    VisionOps.SmallestRectangle1(target,out var y1,out var x1,out var y2,out var x2);
                    using (y1) using (x1) using (y2) using (x2)
                    {
                        top = y1.I-padding; bottom = y2.I+padding;
                        left = x1.I-padding; right = x2.I+padding;
                    }
                }
                top = Math.Max(0,top); left = Math.Max(0,left);
                bottom = Math.Min(_height-1,bottom); right = Math.Min(_width-1,right);
                pixels += (long)(bottom-top+1)*(right-left+1);
                if (pixels > 64_000_000 || _crops.Count>=4096) throw new InvalidOperationException("裁切总量过大，请先筛选目标。");
                VisionOps.CropRectangle1(image,out var crop,top,left,bottom,right);
                _crops.Add(new(i,crop,left,top,right,bottom));
            }
            _cropped = true;
            _selection = _crops.Select(c=>c.Index).ToArray();
            SelectionValues(values);
            values["boxes"] = string.Join(" | ",_crops.Select(c=>c.Box));
        }
        catch { ClearCrops(); throw; }
    }

    internal void ClassifyTargets(Func<VisionObject,string> classify,Dictionary<string,string> values,CancellationToken token)
    {
        InvalidateReview();
        if (!_cropped) throw new InvalidOperationException("请先对当前目标执行区域裁切。");
        var next = Features.ToArray();
        foreach (var crop in _crops)
        {
            token.ThrowIfCancellationRequested();
            string label = classify(crop.Image);
            if (string.IsNullOrWhiteSpace(label)) throw new InvalidOperationException("分类模型返回空类别。");
            next[crop.Index] = next[crop.Index] with { Label = label };
        }
        Features = next;
        Classified = true;
        ReviewedPoint = _overlapPoint;
        SelectionValues(values);
        values["labels"] = string.Join(",",Selected.Select(i=>Features[i].Label));
    }

    internal VisionObject CropMask()
    {
        if (_crops.Count == 0) return SelectedMask();
        using var y1 = new VisionValues(_crops.Select(c => c.Top).ToArray());
        using var x1 = new VisionValues(_crops.Select(c => c.Left).ToArray());
        using var y2 = new VisionValues(_crops.Select(c => c.Bottom).ToArray());
        using var x2 = new VisionValues(_crops.Select(c => c.Right).ToArray());
        VisionOps.GenRectangle1(out var boxes, y1, x1, y2, x2);
        using var areas = boxes;
        VisionOps.Boundary(boxes, out var borders, "inner");
        using var edges = borders;
        VisionOps.Union1(borders, out var union);
        using var outline = union;
        VisionOps.RegionToBin(union, out var mask, 255, 0, _width, _height);
        return mask;
    }

    internal VisionObject SelectedMask()
    {
        if (Selected.Count == Features.Length) return Mask();
        if (Selected.Count == 0)
        {
            VisionOps.GenImageConst(out var empty,"byte",_width,_height);
            return empty;
        }
        using var ids = new VisionValues(Selected.Select(i=>i+1).ToArray());
        VisionOps.SelectObj(Regions,out var targets,ids);
        using var selected = targets;
        VisionOps.Union1(targets,out var combined);
        using var area = combined;
        VisionOps.RegionToBin(combined,out var mask,255,0,_width,_height);
        return mask;
    }
}
