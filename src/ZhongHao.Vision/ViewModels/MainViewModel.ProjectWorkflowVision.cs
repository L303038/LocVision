using System.Globalization;
using System.IO;
using System.Windows;
using LocVision.Imaging;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.ViewModels;

public sealed partial class MainViewModel
{
    internal event Action<ProjectImageUpdate>? ProjectImageUpdated;

    private async Task<FlowVisionResult> RunProjectVisionNodeAsync(FlowNode node, CameraProfile camera,
        ProjectVisionState root, FlowRunContext inputs, TemporaryWorkflowImage? overrideInput, CancellationToken token,
        ReplayVisionScheduler? worker,LiveFrame? received)
    {
        token.ThrowIfCancellationRequested();
        var state=root;
        var positions=inputs.Results!.Positions;
        CurrentCamera = Cameras.First(item => item.Id == camera.Id);
        InspectionFrame? frame = null;
        string attemptedSource = node.Name;
        int? attemptedIndex = null;
        InspectionSourceFile? attemptedFile = null;
        try
        {
            var result = worker == null
                ? await Task.Run(ProcessNode, token)
                : await worker.ExecuteAsync(ProcessNode, token);
            token.ThrowIfCancellationRequested();
            if (node.Kind == FlowNodeKind.ImageSource && result.Judgement == FlowJudgement.Undetected)
                return FailedSource(result.Detail);
            if (result.Judgement == FlowJudgement.Undetected)
            {
                state.ClearMarks();
                positions.LastMarks=null;
                if(inputs.Results.Position?.NeedsReference!=true) inputs.Results.Position=null;
                if(frame==null) PublishMissingPosition(result.Detail);
            }
            if (frame is { } completedFrame)
            {
                if (result.Judgement != FlowJudgement.Undetected && inputs.Results is { } results)
                {
                    results.SetFrame(camera,completedFrame.Width,completedFrame.Height,state.SpaceId,state.AcquisitionId);
                    if (state.Segmentation is { } targets && ProjectWorkflowPointTools.IsVision(node.Kind))
                        results.ReferenceScale=(targets.ReferenceX,targets.ReferenceY);
                    results.CaptureMask(node,completedFrame);
                }
                if (result.Judgement != FlowJudgement.Undetected)
                {
                    state.Remember(node,completedFrame);
                    if (node.Kind!=FlowNodeKind.SaveInspectionView) positions.LastMarks=state;
                }
                SetDisplayedSource(camera, state.SourceName, state.FileIndex, state.IsTemporary);
                var overlay = SplitFlowTools.Family(node.Kind) is FlowNodeKind.ImageCrop or FlowNodeKind.ImageThreshold or FlowNodeKind.ImageMorphology
                    ? state.OverlayBase : null;
                bool rendered=node.Kind==FlowNodeKind.SaveInspectionView && state.Named;
                PublishProjectImage(inputs, node, state.SourceName, completedFrame, state.RawImage, state.AcquisitionId,
                    overlay, rendered ? null : state.ToRawTransform,rendered ? "" : state.PositionId,result.Judgement,result.Detail);
                frame = null;
                PublishFrame(completedFrame);
            }
            return result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (MeasurementUnavailable ex)
        {
            state.ClearMarks();
            positions.LastMarks=null;
            inputs.Results.Position=null;
            PublishMissingPosition(ex.Message);
            return Uninspected(ex.Message);
        }
        catch (Exception ex)
        {
            state.ClearMarks();
            positions.LastMarks=null;
            inputs.Results.Position=null;
            PublishMissingPosition(ex.Message);
            AppLog.Error($"{camera.Name} / {node.Name} 流程工具执行失败", ex);
            return node.Kind == FlowNodeKind.ImageSource ? FailedSource(ex.Message) : Uninspected(ex.Message);
        }
        finally { frame?.Dispose(); }

        void PublishMissingPosition(string reason)
        {
            if (ProjectImageUpdated==null || (state.Image ?? root.RawImage) is not { } current ||
                root.CameraId!=camera.Id || node.Kind==FlowNodeKind.ImageSource) return;
            // A pinned node in a continuous run must not retain a previous workpiece's overlay.
            try
            {
                var raw=root.RawImage ?? current;
                using var unlocated=_engine.CreatePreview(current,camera,false,false);
                PublishProjectImage(inputs,node,root.SourceName+" · 未检",unlocated,raw,root.AcquisitionId,
                    toRawTransform:state.ToRawTransform,positionId:state.PositionId,outcome:FlowJudgement.Undetected,detail:reason);
            }
            catch (VisionException ex) { AppLog.Warning("未检原图预览失败。"+ex.Message); }
        }

        FlowVisionResult FailedSource(string reason)
        {
            positions.Clear();
            state.Reset();
            var failure = FailedFrame(camera, attemptedSource, attemptedFile, true, reason);
            PublishFrameFailure(camera, failure, attemptedIndex, overrideInput != null);
            return new FlowVisionResult(FlowJudgement.Undetected, failure.Summary,
                new Dictionary<string, string> { ["source"] = attemptedSource });
        }

        FlowVisionResult ProcessNode()
        {
            if (node.Kind == FlowNodeKind.ImageSource)
            {
                string policy = ProjectFlowToolCatalog.Read(node, inputs, "sourcePolicy");
                if (policy is not ("工位配置" or "仅实时相机" or "优先复用本轮图像" or "仅离线图片"))
                    throw new ArgumentException("图像来源设置无效，请重新选择。");
                if (received==null && (camera.SourceMode!="实时相机" || overrideInput!=null) &&
                    policy == "优先复用本轮图像" && state.Image is { } existing && state.CameraId == camera.Id)
                {
                    frame = _engine.CreatePreview(existing, camera, false, false);
                    return FrameResult($"复用本轮图像 · {state.SourceName}", exposure: state.ExposureUs);
                }
                state.Reset();
                if (policy == "仅实时相机" && (overrideInput is not null || camera.SourceMode != "实时相机"))
                    return Uninspected("此节点只接受实时相机，请在相机配置中连接工位。");
                if (policy == "仅离线图片" && overrideInput is null && camera.SourceMode == "实时相机")
                    return Uninspected("试跑仅使用离线图片，请使用「选图并运行」选择样图。");
                double? exposure = received!=null ? received.Exposure : WorkflowExposure.Resolve(node, inputs, camera);
                var input = AcquireInput(camera, out attemptedSource, out attemptedIndex, out attemptedFile,
                    requireConfiguredSource: true, overrideInput: overrideInput, exposureUs: exposure, token:token,liveFrame:received);
                state.SetSource(input, camera.Id, attemptedSource, attemptedIndex, overrideInput is not null, exposure ?? camera.ExposureTime);
                positions.UseAcquisition(state);
                frame = _engine.CreatePreview(input, camera, templateOnly: false, showConfiguredRegions: false);
                return FrameResult($"已读取 {attemptedSource} · {frame.Width} × {frame.Height} px", exposure: exposure ?? camera.ExposureTime);
            }

            if (root.Image is null || root.CameraId != camera.Id)
                return Uninspected($"请先执行绑定「{camera.Name}」的图像采集或相机检测节点。");

            positions.UseAcquisition(root);
            state=positions.Select(node,root);
            var image=state.Image!;
            inputs.Results.Position=state.Location;
            if (node.Kind != FlowNodeKind.PositionCorrection) inputs.Results?.UseSpace(state.SpaceId);
            if (RegionMeasurements.Handles(node.Kind))
                return RunRegionMeasurement(node,inputs,camera,state,image,token,out frame);
            if (PrecisionInspection.Handles(node.Kind))
            {
                var previousCircle = state.Circle;
                if (PrecisionInspection.ReferenceTool(node.Kind)) state.Circle = null;
                var measured = PrecisionInspection.Run(_engine, node, inputs, camera, image, state.SourceName, token, previousCircle);
                frame = measured.Frame;
                if (PrecisionInspection.ReferenceTool(node.Kind))
                    state.Circle = PrecisionInspection.ReferenceFor(node.Kind, measured.Values);
                var record = frame.Result!;
                return new FlowVisionResult(record.IsUndetected ? FlowJudgement.Undetected
                    : record.IsOk ? FlowJudgement.Ok : FlowJudgement.Ng, record.Summary, measured.Values);
            }

            if (ProjectWorkflowPointTools.IsVision(node.Kind))
                return RunPointVision(node, inputs, camera, state, image, token, out frame);

            if (ProjectFlowToolCatalog.IsImageTool(node.Kind))
            {
                var source = SplitFlowTools.Family(node.Kind) != FlowNodeKind.SaveImage ? image
                    : ProjectFlowToolCatalog.Read(node, inputs, "imageSource") switch
                    {
                        "当前图像" => image,
                        "采集原图" => state.RawImage ?? throw new InvalidOperationException("本轮未保留采集原图，请先采集图像。"),
                        _ => throw new ArgumentException("请选择要保存的图像。")
                    };
                var operation = ProjectWorkflowImageTools.Run(node, inputs, source);
                if (operation.Image is { } processed)
                {
                    try { frame = _engine.CreatePreview(processed, camera, templateOnly: false, showConfiguredRegions: false); }
                    catch
                    {
                        processed.Dispose();
                        throw;
                    }
                    state.ReplacePreprocessed(processed, SplitFlowTools.Family(node.Kind));
                }
                operation.Values["source"] = state.SourceName;
                return new FlowVisionResult(FlowJudgement.Ok, operation.Detail, operation.Values);
            }

            switch (node.Kind)
            {
                case FlowNodeKind.TemplateMatch:
                    state.Pose = null;
                    state.MatchedLocation=null;
                    state.Features.Remove("TEMPLATE");
                    frame = _engine.LocateProjectTemplate(image, state.SourceName, camera,MatchSelection.Read(node),
                        PositionBinding.Stored<RoiSettings>(node,PositionBinding.Box));
                    var location = frame.Result!.ToolResults[0];
                    if (location.IsOk)
                    {
                        inputs.Results!.Position=state.MatchedLocation=positions.Match(node,root,camera,location,frame.Width,frame.Height);
                        state.Pose = location;
                        state.Features[location.ToolId] = location;
                    }
                    return FrameResult(location.IsOk ? $"{location.Detail} · {WorkPose.From(location)}" : location.Detail, location);

                case FlowNodeKind.PositionCorrection:
                    if (positions.Enabled)
                    {
                        var alignedState=positions.Correct(node,root,inputs.Results!);
                        if (alignedState==null)
                        {
                            frame=_engine.CreatePreview(root.RawImage!,camera,false,false);
                            return Uninspected("已测得定位特征，请在「位置修正」中点「以本次为基准」，保存后再试跑。");
                        }
                        state=alignedState;
                        inputs.Results!.Position=state.Location;
                        frame=_engine.CreatePreview(state.Image!,camera,false,false);
                        return FrameResult($"已对齐 · {state.Location!.Change}",state.Pose);
                    }
                    if (state.Pose is not { } pose)
                        return Uninspected("请先执行同一张图的模板匹配，并从匹配成功端口连入。");
                    if (!state.IsCorrected)
                    {
                        var corrected = WorkflowInspectionEngine.CorrectProjectImage(image, camera.Template, pose, out double[] toRawTransform);
                        state.Correct(corrected, toRawTransform);
                    }
                    frame = _engine.CreatePreview(state.Image!, camera, templateOnly: false, showConfiguredRegions: false);
                    inputs.Results!.Position=state.MatchedLocation ?? new(camera.Id,"",frame.Width,frame.Height,WorkPose.From(pose),
                        WorkPose.From(camera.Template),pose.Score);
                    return FrameResult("已对齐到模板的训练位置", pose);

                case FlowNodeKind.InspectionTool:
                    string toolId = ProjectWorkflowBindings.Input(inputs, "toolId", node.ToolId);
                    var tool = camera.Tools.FirstOrDefault(item => item.Id == toolId);
                    if (tool is null)
                        return Uninspected("绑定的相机工具不存在，请到节点属性中重新选择。");
                    if(PositionBinding.Stored<RoiSettings>(node,PositionBinding.Box) is { } box)
                    {
                        if (!PositionBinding.ValidBox(box,pointBand:tool.Type=="EdgePointCaliper"))
                            return Uninspected("节点搜索框无效，请在基准图上重新框选。");
                        tool=CaliperPlan.Override(tool,box,PositionBinding.Stored<Dictionary<string,string>>(node,CaliperPlan.NodeKey));
                    }
                    else if (state.Named && tool.UseTemplateAlignment)
                    {
                        // Map the drawing pose to the chosen reference image once.
                        if (tool.HasReferencePose && state.Location is { } aligned &&
                            aligned.Origin.Split('/').ElementAtOrDefault(1)==camera.Template.SourceImageId)
                        {
                            var p=aligned.Reference;
                            var rect=WorkflowInspectionEngine.GetRoiGeometry(tool,camera.Template,(p.Y,p.X,p.Angle*Math.PI/180));
                            var original=tool.Roi;
                            tool=tool.InFixedImage(new RoiSettings { Enabled=original.Enabled,
                                Row1=rect.CenterRow-original.Height/2,Row2=rect.CenterRow+original.Height/2,
                                Column1=rect.CenterColumn-original.Width/2,Column2=rect.CenterColumn+original.Width/2,
                                Angle=rect.AngleRad*180/Math.PI });
                        }
                        else tool=tool.InFixedImage();
                    }
                    if (tool.UseTemplateAlignment && (tool.Roi.Enabled || tool.Type == "ReferenceDefect") && state.Pose is null)
                        return Uninspected($"「{tool.Name}」启用了随模板对齐，请先运行模板匹配或关闭该工具的对齐选项。");
                    frame = _engine.InspectProjectTool(image, state.SourceName, camera, tool, state.Pose,
                        state.IsCorrected, state.Features);
                    var detected = frame.Result!.ToolResults[0];
                    if (frame.Result.IsUndetected) state.Features.Remove(tool.Id);
                    else state.Features[tool.Id] = detected;
                    return FrameResult(detected.Detail, detected);

                case FlowNodeKind.AiInspect:
                    frame = _engine.InspectProjectAi(image, state.SourceName, camera);
                    var ai = frame.Result!.ToolResults[0];
                    return FrameResult(ai.Detail, ai);

                default:
                    return Uninspected("无法执行此视觉节点。");
            }
        }

        FlowVisionResult FrameResult(string detail, ToolRunResult? result = null, double? exposure = null)
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["source"] = state.SourceName,
                ["width"] = Number(frame!.Width),
                ["height"] = Number(frame.Height)
            };
            if (exposure.HasValue) values["requestedExposureUs"] = exposure.Value.ToString("R", CultureInfo.InvariantCulture);
            if (PositionBinding.IsSource(node.Kind)) inputs.Results?.Position?.Write(values);
            if (result is not null)
            {
                values["toolId"] = result.ToolId;
                if (inputs.Results is { } output) output.ToolType=result.ToolType;
                values["score"] = Number(result.Score);
                values["area"] = Number(result.Area);
                values["count"] = Number(result.ContourCount);
                values["row"] = Number(result.CenterRow);
                values["column"] = Number(result.CenterColumn);
                values["angle"] = Number(result.Angle);
                values["resultWidth"] = Number(result.WidthPx);
                values["resultHeight"] = Number(result.HeightPx);
                values["widthMm"] = Number(result.WidthMm);
                values["heightMm"] = Number(result.HeightMm);
                values["maxArea"] = Number(result.MaxArea);
                values["edgePoints"] = Number(result.MeasuredEdgePoints);
                if(result.FitErrorPx is { } error) values["fitErrorPx"]=Number(error);
                if(result.EdgeContrast is { } strength) values["edgeContrast"]=Number(strength);
                values["radiusPx"] = Number(result.RadiusPx);
                values["distancePx"] = Number(result.DistancePx);
                values["distanceMm"] = Number(result.DistancePx * camera.PixelSizeUm / 1000);
                values["meanGray"] = Number(result.MeanGray);
                values["deviation"] = Number(result.GrayDeviation);
                values["boxWidth"] = Number(result.BoxWidthPx);
                values["boxHeight"] = Number(result.BoxHeightPx);
                values["excludedCount"] = Number(result.ExcludedCount);
                values["value"] = result.ValueText;
                if (result.ToolType=="FindLine" && result.FittedLine==null) values["angle"]="";
                if (result.FittedLine is { } fitted)
                {
                    MeasurementGeometry.PutLine(values,MeasurementGeometry.ReadLine(fitted,"拟合直线"));
                    values["angle"] = Number(result.Angle);
                }
                else if (result.ToolType is "FindCircle" or "CircleCaliper" && result.ContourCount > 0 && result.RadiusPx > 0)
                    MeasurementGeometry.PutCircle(values,new(new(result.CenterColumn,result.CenterRow),result.RadiusPx));
                else if ((result.ToolType == "ShapeMatch" && result.IsOk)
                    || result.ToolType=="PositionFeature"
                    || (VisionToolCatalog.ProvidesCenter(result.ToolType) && result.ContourCount > 0))
                    MeasurementGeometry.PutPoint(values,new(result.CenterColumn,result.CenterRow));
                if (result.ToolType=="PositionFeature") values["score"]="";
            }
            var judgement = frame.Result is { IsUndetected: true } ? FlowJudgement.Undetected
                : frame.Result is { IsOk: false } ? FlowJudgement.Ng : FlowJudgement.Ok;
            return new FlowVisionResult(judgement, detail, values);
        }
    }

    private FlowVisionResult RunRegionMeasurement(FlowNode node, FlowRunContext context, CameraProfile camera,
        ProjectVisionState state, VisionObject image, CancellationToken token, out InspectionFrame? frame)
    {
        var result = RegionMeasurements.Run(node,context,camera,image,_engine,state.SourceName,token);
        frame = result.Frame;
        if (node.Kind == FlowNodeKind.RegionToImage)
            state.ReplacePreprocessed(frame.Binary!.CopyObj(1,1),FlowNodeKind.ImageThreshold);
        if(frame.Result is { IsUndetected:true }) return new(FlowJudgement.Undetected,"未检 · "+result.Detail,result.Values);
        return new(frame.Result is { IsOk:false } ? FlowJudgement.Ng : FlowJudgement.Ok,result.Detail,result.Values);
    }

    private void PublishProjectImage(FlowRunContext context, FlowNode node, string source, InspectionFrame frame,
        VisionObject? rawImage, Guid acquisitionId, VisionObject? overlayImage = null, double[]? toRawTransform = null,
        string positionId = "",FlowJudgement? outcome=null,string detail="")
    {
        var listeners = ProjectImageUpdated;
        if (listeners is null || frame.Original is null) return;
        VisionObject? mask = null;
        try
        {
            VisionObject? extracted = frame.HasExtractedRegionMask ? frame.Binary : null;
            if (extracted is null)
            {
                if (SplitFlowTools.Family(node.Kind) is FlowNodeKind.ImageThreshold or FlowNodeKind.ImageMorphology) extracted = frame.Original;
                else
                {
                    try { extracted = mask = BuildProjectRegionMask(node.Kind, frame); }
                    catch (VisionException ex) { AppLog.Error($"{node.Name}提取区域预览失败", ex); }
                }
            }
            bool sharedChild = context.RootImageId.Length != 0 && context.ActiveFlowId != context.RootImageId;
            var update = new ProjectImageUpdate(
                sharedChild ? $"{context.RootImageId}/{context.ActiveFlowId}" : context.ActiveFlowId,
                sharedChild ? $"{context.RootImageName} → {context.ActiveFlowName}" : context.ActiveFlowName, node.Id,
                context.ActiveNodeName, source, frame, rawImage, extracted, overlayImage, acquisitionId, toRawTransform,
                context.Values.GetValueOrDefault("cameraId", node.CameraId),positionId,
                node.Kind==FlowNodeKind.IgnoreRegion || node.Kind==FlowNodeKind.PointRegion
                    && ProjectFlowToolCatalog.Read(node,context,"mode")=="屏蔽区",context.Results?.Position,
                node.Kind,context.ActiveStepId,outcome,detail);
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is { HasShutdownStarted: false } && !dispatcher.CheckAccess())
                dispatcher.Invoke(() => listeners(update));
            else if (dispatcher?.HasShutdownStarted != true)
                listeners(update);
        }
        catch (Exception ex) { AppLog.Error($"{node.Name}运行图像预览失败", ex); }
        finally { mask?.Dispose(); }
    }

    private static VisionObject? BuildProjectRegionMask(FlowNodeKind kind, InspectionFrame frame)
    {
        if (kind == FlowNodeKind.ImageCrop)
        {
            VisionOps.GetDomain(frame.Original!, out VisionObject roi);
            using var domain = roi;
            return ToMask(domain, frame.Width, frame.Height);
        }
        if (frame.Defects is not null || frame.MainRegion is not null)
            return ToMask((frame.Defects ?? frame.MainRegion)!, frame.Width, frame.Height);
        if (frame.Result is null) return null;
        var boxes = frame.Result.ToolResults.SelectMany(result => result.DefectBoxes).Where(box =>
            box.Top <= box.Bottom && box.Left <= box.Right && box.Bottom >= 0 && box.Right >= 0 &&
            box.Top < frame.Height && box.Left < frame.Width).ToArray();
        if (boxes.Length == 0) return null;
        using var top = new VisionValues(boxes.Select(box => Math.Max(0, box.Top)).ToArray());
        using var left = new VisionValues(boxes.Select(box => Math.Max(0, box.Left)).ToArray());
        using var bottom = new VisionValues(boxes.Select(box => Math.Min(frame.Height - 1, box.Bottom)).ToArray());
        using var right = new VisionValues(boxes.Select(box => Math.Min(frame.Width - 1, box.Right)).ToArray());
        VisionOps.GenRectangle1(out VisionObject rectangles, top, left, bottom, right);
        using var regions = rectangles;
        return ToMask(regions, frame.Width, frame.Height);

        static VisionObject ToMask(VisionObject region, int width, int height)
        {
            VisionOps.CountObj(region, out VisionValues objectCount);
            using var count = objectCount;
            if (count.I == 0)
            {
                VisionOps.GenImageConst(out VisionObject blank, "byte", width, height);
                return blank;
            }
            VisionOps.Union1(region, out VisionObject union);
            using var merged = union;
            VisionOps.RegionToBin(merged, out VisionObject result, 255, 0, width, height);
            return result;
        }
    }

    private static FlowVisionResult Uninspected(string detail) =>
        new(FlowJudgement.Undetected, detail, new Dictionary<string, string>());

    private static string Number(double value) => value.ToString("G", CultureInfo.InvariantCulture);

    private sealed record FlowVisionResult(FlowJudgement Judgement, string Detail, IReadOnlyDictionary<string, string> Values);

    private sealed class TemporaryWorkflowGroup(WorkflowImageGroup group) : IDisposable
    {
        private readonly Dictionary<string, TemporaryWorkflowImage> _images =
            group.Paths.ToDictionary(p => p.Key, p => new TemporaryWorkflowImage(p.Value), StringComparer.Ordinal);

        internal TemporaryWorkflowImage For(string cameraId) => _images.TryGetValue(cameraId, out var entry) ? entry :
            throw new InvalidOperationException("当前组没有对应的相机图片，已阻止使用默认图。");

        public void Dispose()
        {
            foreach (var image in _images.Values) image.Dispose();
            _images.Clear();
        }
    }

    private sealed class TemporaryWorkflowImage(string path) : IDisposable
    {
        private VisionObject? _image;
        private InspectionSourceFile? _sourceFile;

        public string Source { get; } = Path.GetFileName(path);

        public VisionObject CreateCopy(WorkflowInspectionEngine engine, out InspectionSourceFile? sourceFile)
        {
            if (_image is null)
            {
                _sourceFile = InspectionSourceFile.Capture(path);
                _image = engine.LoadImage(path);
            }
            sourceFile = _sourceFile;
            VisionOps.CopyObj(_image, out VisionObject copy, 1, 1);
            return copy;
        }

        public void Dispose() => _image?.Dispose();
    }
}
