using System.Globalization;
using LocVision.Imaging;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.ViewModels;

public sealed partial class MainViewModel
{
    private FlowVisionResult RunPointVision(FlowNode node, FlowRunContext inputs, CameraProfile camera,
        ProjectVisionState state, VisionObject image, CancellationToken token, out InspectionFrame? frame)
    {
        frame = null;
        string Read(string key) => ProjectFlowToolCatalog.Read(node, inputs, key);
        string PathFor(string key) => ProjectWorkflowPointTools.FilePath(Read(key));
        int Integer(string key) => int.Parse(Read(key), CultureInfo.InvariantCulture);
        PointSegmentation Current() => state.Segmentation
            ?? throw new InvalidOperationException("请先对当前图像执行「提取连通区域」或「AI 区域分割」。");
        (double Min, double Max) Range(string low, string high)
        {
            var min = double.Parse(Read(low),CultureInfo.InvariantCulture);
            var max = double.Parse(Read(high),CultureInfo.InvariantCulture);
            if (!double.IsFinite(min) || !double.IsFinite(max) || min < 0 || min > max)
                throw new ArgumentException("范围须为非负有限值，且下限不能大于上限。");
            return (min,max);
        }

        VisionOps.GetImageSize(image, out VisionValues w, out VisionValues h);
        using var width = w;
        using var height = h;
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["source"] = state.SourceName, ["width"] = Number(w.I), ["height"] = Number(h.I)
        };
        var judgement = FlowJudgement.Ok;
        PointRegionSet LoadRegion(string point)
        {
            var store = new PointRegionStore(Read("regions"));
            var file = store.Read(point);
            values["point"] = point;
            values["regionPath"] = store.PathFor(point);
            return PointRegionSet.FromDocument(file, image, Read("fit") == "按图像缩放");
        }
        string detail;
        switch (SplitFlowTools.Family(node.Kind))
        {
            case FlowNodeKind.ConnectedRegions:
            {
                state.ClearSegmentation();
                var range = Range("minGray","maxGray");
                VisionOps.CountChannels(image,out var cc);
                using var channels = cc;
                VisionObject gray;
                if (cc.I == 1) VisionOps.CopyObj(image,out gray,1,1);
                else if (cc.I == 3) VisionOps.Rgb1ToGray(image,out gray);
                else throw new ArgumentException("需要灰度或 RGB 图像。");
                using var mono = gray;
                VisionOps.Threshold(gray,out var selected,range.Min,range.Max);
                using var binary = selected;
                VisionOps.Connection(selected,out var regions);
                using var connected = regions;
                VisionOps.CountObj(regions,out var n);
                using var count = n;
                if (n.I > 65536) throw new InvalidOperationException("目标数量超过 65536，请先去噪或限定 ROI。");
                var set = state.Segmentation = new PointSegmentation(regions,w.I,h.I,0,0);
                set.SelectionValues(values,true);
                using var mask = set.SelectedMask();
                frame = Preview(image,mask);
                detail = $"连通目标 {n.I} 个 · 总面积 {values["totalArea"]} px²";
                break;
            }
            case FlowNodeKind.RegionAreaFilter or FlowNodeKind.RegionOverlap or FlowNodeKind.RegionCrop or FlowNodeKind.RegionClassify:
            {
                var set = Current();
                try
                {
                    switch (node.Kind)
                    {
                        case FlowNodeKind.RegionOverlap:
                            string point = Read("point");
                            using (var roi = LoadRegion(point)) set.SelectOverlap(roi,point,token);
                            set.SelectionValues(values,true);
                            break;
                        case FlowNodeKind.RegionAreaFilter:
                            var range = Range("areaMin","areaMax");
                            set.SelectArea(range.Min,range.Max);
                            set.SelectionValues(values,true);
                            break;
                        case FlowNodeKind.RegionCrop:
                            string mode = Read("cropMode");
                            if (mode is not ("目标外接框" or "固定半边长" or "点位规则")) throw new ArgumentException("请选择裁切方式。");
                            int half = mode == "固定半边长" ? Integer("half") : 0;
                            if (mode == "固定半边长" && half <= 0) throw new ArgumentException("半边长须为正数。");
                            set.CropTargets(image,mode == "目标外接框" ? Integer("padding") : 0,half,
                                mode == "点位规则" ? InspectionPointRules.Load(PathFor("rules")) : null,values,token);
                            break;
                        default:
                            using (var classifier = new VisionFlowInference.Classifier(PathFor("model")))
                                set.ClassifyTargets(classifier.Classify,values,token);
                            break;
                    }
                    using var mask = node.Kind == FlowNodeKind.RegionCrop ? set.CropMask() : set.SelectedMask();
                    frame = Preview(image,mask);
                    detail = $"{ProjectFlowToolCatalog.Find(node.Kind)!.Title} · {values["count"]} 个目标";
                }
                catch { state.ClearSegmentation(); throw; }
                break;
            }
            case FlowNodeKind.RegionAreaCheck or FlowNodeKind.RegionCountCheck or FlowNodeKind.RegionLabelCheck:
            {
                var set = Current();
                set.Decision = null;
                var ids = set.Selected;
                var rejected = new List<int>();
                bool good;
                if (node.Kind == FlowNodeKind.RegionCountCheck)
                {
                    int min = Integer("minCount"),max = Integer("maxCount");
                    if (min < 0 || min > max) throw new ArgumentException("目标数量下限须非负，且不能大于上限。");
                    good = ids.Count >= min && ids.Count <= max;
                }
                else if (node.Kind == FlowNodeKind.RegionAreaCheck)
                {
                    var range = Range("areaMin","areaMax");
                    foreach (int i in ids)
                        if (set.Features[i].Area < range.Min || set.Features[i].Area > range.Max) rejected.Add(i+1);
                    values["areas"] = string.Join(",",ids.Select(i=>Number(set.Features[i].Area)));
                    good = rejected.Count == 0;
                }
                else
                {
                    var expected = Read("expected").Split([',','，'],StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (expected.Length == 0) throw new ArgumentException("请填写合格类别。");
                    if (!set.Classified || ids.Any(i=>string.IsNullOrEmpty(set.Features[i].Label))) throw new InvalidOperationException("请先执行区域分类。");
                    foreach (int i in ids)
                        if (!expected.Contains(set.Features[i].Label,StringComparer.Ordinal)) rejected.Add(i+1);
                    values["labels"] = string.Join(",",ids.Select(i=>set.Features[i].Label));
                    good = rejected.Count == 0;
                }
                values["count"] = Number(ids.Count);
                values["status"] = good ? "OK" : "NG";
                if (node.Kind != FlowNodeKind.RegionCountCheck) values["rejected"] = string.Join(",",rejected);
                judgement = good ? FlowJudgement.Ok : FlowJudgement.Ng;
                detail = $"{values["status"]} · {ids.Count} 个目标";
                set.Decision = new(values["status"],ids.Count,rejected.ToArray(),detail);
                using var mask = rejected.Count == 0 ? set.SelectedMask() : set.Mask(true);
                frame = Preview(image,mask);
                break;
            }
            case FlowNodeKind.Read2DCode:
                string code = WorkflowCodeReader.Read(image, Read("type"), Integer("timeout"));
                values["value"] = code;
                judgement = code.Length == 0 ? FlowJudgement.Ng : FlowJudgement.Ok;
                detail = code.Length == 0 ? node.Kind == FlowNodeKind.ReadBarcode ? "未读到一维码" : "未读到二维码" : $"扫码 · {ProjectWorkflowRunner.Preview(code)}";
                frame = _engine.CreatePreview(image, camera, false, false);
                break;
            case FlowNodeKind.PointRegion:
            {
                string point = Read("point");
                string mode = Read("mode");
                using var roi = LoadRegion(point);
                using var mask = roi.Mask(mode);
                values["area"] = Number(roi.Area(mode));
                if (Read("apply") == "限定处理区域")
                    state.ReplacePreprocessed(roi.Reduce(image, mode), node.Kind);
                frame = Preview(state.Image!, mask);
                detail = $"{point} · {mode} · {values["area"]} px²";
                break;
            }
            case FlowNodeKind.RegionInference:
            {
                state.ClearSegmentation();
                double threshold = double.Parse(Read("threshold"), CultureInfo.InvariantCulture);
                if (!double.IsFinite(threshold) || threshold is < 0 or > 1)
                    throw new ArgumentException("分割置信度须在 0 到 1 之间。");
                string label = Read("label");
                using var regions = VisionFlowInference.Segment(PathFor("model"), image, label, threshold, token);
                var segmentation = state.Segmentation = new PointSegmentation(regions, w.I, h.I, Integer("refWidth"), Integer("refHeight"));
                segmentation.Measurements(values);
                using var mask = segmentation.Mask();
                frame = Preview(image, mask);
                detail = $"{label} · {values["count"]} 个区域";
                break;
            }
            case FlowNodeKind.FeatureCheck:
            {
                var segmentation = Current();
                var rules = InspectionPointRules.Load(PathFor("rules"));
                string point = Read("point");
                bool isHole = Read("task") == "孔位计数";
                if (!isHole && !string.Equals(point, segmentation.ReviewedPoint, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("请先对同一点位执行区域相交筛选、区域裁切和区域分类。");
                var decision = segmentation.Decision = isHole ? rules.EvaluateHoles(point, segmentation.Features)
                    : rules.EvaluateBubbles(point, segmentation.Features);
                segmentation.Measurements(values);
                values["count"] = Number(decision.Count);
                values["status"] = decision.Status;
                values["rejected"] = string.Join(",", decision.RejectedIndices);
                judgement = ProjectWorkflowPointTools.Judge(decision.Status);
                using var mask = segmentation.Mask(!isHole && decision.Count <= rules.MaxBubbles);
                frame = Preview(image, mask);
                detail = $"{decision.Status} · {decision.Detail}";
                break;
            }
            case FlowNodeKind.SaveInspectionView:
            {
                using var rendered = state.RenderMarks(image);
                values["path"] = ProjectWorkflowImageTools.Save(rendered, Read("path"), recipe: inputs.OutputRecipe,
                    outputDirectory: Read("directory"));
                frame = _engine.CreatePreview(rendered, camera, false, false);
                detail = $"效果图已保存 · {System.IO.Path.GetFileName(values["path"])}";
                break;
            }
            default: throw new InvalidOperationException("未知点位视觉工具。");
        }
        return new FlowVisionResult(judgement, detail, values);

        InspectionFrame Preview(VisionObject source, VisionObject mask) => new()
        {
            Original = source.CopyObj(1, 1), Binary = mask.CopyObj(1, 1), HasExtractedRegionMask = true,
            Width = w.I, Height = h.I, CameraId = camera.Id, CameraName = camera.Name
        };
    }
}
