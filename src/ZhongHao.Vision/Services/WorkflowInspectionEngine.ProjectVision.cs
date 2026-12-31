using System.Diagnostics;
using LocVision.Imaging;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

public sealed partial class WorkflowInspectionEngine
{
    internal InspectionFrame LocateProjectTemplate(VisionObject input, string source, CameraProfile camera,
        MatchSelection? selection=null,RoiSettings? searchBox=null) =>
        AnalyzeProjectImage(input, source, camera, context => RunTemplate(context, markUndetected: true, selection,searchBox));

    // 比较窗口只测当前图和临时相机副本，不触发取像、后续工具、存图或写记录。
    internal InspectionFrame PreviewTemplateMatch(VisionObject input,string source,CameraProfile draft) =>
        AnalyzeProjectImage(input,source,draft,context=>RunTemplate(context,markUndetected:true,previewCandidate:true));

    internal static VisionObject CorrectProjectImage(VisionObject input, TemplateConfig template, ToolRunResult pose) =>
        CorrectProjectImage(input, template, pose, out _);

    internal static VisionObject CorrectProjectImage(VisionObject input, TemplateConfig template, ToolRunResult pose,
        out double[] toRawTransform) =>
        CorrectProjectImage(input,WorkPose.From(template),WorkPose.From(pose),out toRawTransform);

    internal static VisionObject CorrectProjectImage(VisionObject input,WorkPose reference,WorkPose pose,out double[] toRawTransform,
        bool pixelCenters=false)
    {
        if (!reference.Valid || !pose.Valid) throw new ArgumentException("位置修正需要有效的中心和角度。");
        // Shape matching already returns the transform origin. Measured points refer to pixel centers.
        double shift=pixelCenters ? .5 : 0;
        VisionOps.VectorAngleToRigid(pose.Y+shift, pose.X+shift, pose.Angle * Math.PI / 180,
            reference.Y+shift, reference.X+shift, reference.Angle * Math.PI / 180, out VisionValues transformation);
        using var matrix = transformation;
        VisionOps.HomMat2dInvert(matrix, out VisionValues inverse);
        using (inverse) toRawTransform = inverse.DArr;
        VisionOps.GetDomain(input, out VisionObject domain);
        using var sourceDomain = domain;
        VisionOps.AffineTransImage(input, out VisionObject aligned, matrix, "bilinear", "false");
        using var alignedImage = aligned;
        VisionOps.AffineTransRegion(sourceDomain, out VisionObject valid, matrix, "nearest_neighbor");
        using var validDomain = valid;
        VisionOps.ReduceDomain(alignedImage, validDomain, out VisionObject corrected);
        return corrected;
    }

    internal InspectionFrame InspectProjectTool(VisionObject input, string source, CameraProfile camera, VisionToolConfig tool,
        ToolRunResult? pose, bool corrected, IReadOnlyDictionary<string, ToolRunResult> previousResults) =>
        AnalyzeProjectImage(input, source, camera, context =>
        {
            if (pose is { IsOk: true })
            {
                context.Match = new TemplateMatch
                {
                    Found = true,
                    Row = corrected ? camera.Template.ReferenceRow : pose.CenterRow,
                    Column = corrected ? camera.Template.ReferenceColumn : pose.CenterColumn,
                    Angle = corrected ? 0 : pose.Angle * Math.PI / 180,
                    Score = pose.Score
                };
            }
            foreach (var (id, result) in previousResults)
            {
                if (id == tool.Id) continue;
                context.Results.Add(result);
            }
            return ExecuteTool(tool, context, showToolRoi: true);
        });

    internal InspectionFrame InspectProjectAi(VisionObject input, string source, CameraProfile camera) =>
        AnalyzeProjectImage(input, source, camera, context =>
        {
            var ai = _ai.Infer(input, camera, requireResult: true);
            context.Overlays.AddRange(ai.Overlays);
            return ai.Result;
        }, prepareGray: false);

    private static InspectionFrame AnalyzeProjectImage(VisionObject input, string source, CameraProfile camera,
        Func<ToolContext, ToolRunResult> evaluate, bool prepareGray = true)
    {
        var watch = Stopwatch.StartNew();
        var temps = new List<VisionObject>();
        var overlays = new List<DisplayOverlay>();
        VisionObject? original = null;
        VisionObject? mask = null;
        VisionObject? toolInput = null;
        try
        {
            VisionOps.GetImageSize(input, out VisionValues width, out VisionValues height);
            using var imageWidth = width;
            using var imageHeight = height;
            var context = new ToolContext
            {
                Camera = camera, Input = input, Gray = prepareGray ? PrepareImage(input, camera, temps) : input,
                Width = imageWidth.I, Height = imageHeight.I, Temps = temps, Overlays = overlays, Results = []
            };
            var value = evaluate(context);
            value.AttachUnits(camera,context.Width,context.Height);
            double elapsed = watch.Elapsed.TotalMilliseconds;
            value.ElapsedMs = elapsed;
            bool undetected = value.IsUndetected || value.ExecutionFailed || value.MissingPrerequisites;
            VisionOps.CopyObj(input, out original, 1, -1);
            var working = context.DefectInput ?? context.Gray;
            if (!ReferenceEquals(working, input)) VisionOps.CopyObj(working, out toolInput, 1, 1);
            if (context.Binary is { } regions)
            {
                VisionOps.CountObj(regions, out VisionValues count);
                using var objectCount = count;
                if (objectCount.I == 0)
                    VisionOps.GenImageConst(out mask, "byte", imageWidth, imageHeight);
                else
                {
                    VisionOps.Union1(regions, out VisionObject union);
                    using var area = union;
                    VisionOps.RegionToBin(area, out mask, 255, 0, imageWidth, imageHeight);
                }
            }

            return new InspectionFrame
            {
                CameraId = camera.Id, CameraName = camera.Name, Width = context.Width, Height = context.Height,
                Original = original, ToolInput = toolInput, Binary = mask, HasExtractedRegionMask = mask is not null, Overlays = overlays,
                Result = new InspectionResult
                {
                    CameraId = camera.Id, CameraName = camera.Name, SourceName = source,
                    IsOk = value.IsOk, IsUndetected = undetected, CycleMs = elapsed,
                    Summary = value.Detail, ToolResults = [value], Score = value.Score, AreaPx = value.Area,
                    ComponentCount = value.ContourCount, WidthPx = value.WidthPx, HeightPx = value.HeightPx,
                    WidthMm = value.WidthMm, HeightMm = value.HeightMm,
                    DecodedText = value.HasDecodedText ? value.ValueText : string.Empty
                }
            };
        }
        catch
        {
            original?.Dispose();
            mask?.Dispose();
            toolInput?.Dispose();
            foreach (var overlay in overlays) overlay.Dispose();
            throw;
        }
        finally
        {
            foreach (var temp in temps) temp.Dispose();
        }
    }
}
