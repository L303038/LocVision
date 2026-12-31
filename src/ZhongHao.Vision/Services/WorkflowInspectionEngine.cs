using System.Diagnostics;
using System.IO;
using System.Text;
using LocVision.Imaging;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

public sealed partial class WorkflowInspectionEngine : IDisposable
{
    private readonly AiInferenceService _ai = new();
    private readonly BuiltInOcr _ocr = new();
    private readonly Dictionary<string, LoadedShape> _shapeModels = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<ReferenceCacheEntry> _referenceImages = new();

    public VisionObject LoadImage(string path)
    {
        VisionOps.ReadImage(out VisionObject image, path);
        return image;
    }

    public VisionObject CreateDemoImage()
    {
        VisionOps.GenImageConst(out VisionObject image, "byte", 1200, 850);
        VisionOps.GenRectangle1(out VisionObject background, 0, 0, 849, 1199);
        VisionOps.PaintRegion(background, image, out VisionObject painted, 30, "fill");
        image.Dispose();
        image = painted;

        VisionOps.GenRectangle2(out VisionObject part, 425, 600, 0, 220, 330);
        VisionOps.PaintRegion(part, image, out painted, 198, "fill");
        image.Dispose();
        image = painted;

        VisionOps.GenRectangle2(out VisionObject label, 425, 600, 0, 45, 190);
        VisionOps.PaintRegion(label, image, out painted, 178, "fill");
        image.Dispose();
        image = painted;

        VisionOps.AddNoiseWhite(image, out painted, 3.5);
        image.Dispose();
        image = painted;

        background.Dispose();
        part.Dispose();
        label.Dispose();
        return image;
    }

    public (VisionObject Image, TemplateConfig Template) ImportTemplateImage(string path, CameraProfile camera)
    {
        if (Path.GetExtension(path).ToLowerInvariant() is ".tif" or ".tiff" or ".gif")
        {
            using var stream=File.OpenRead(path);
            var decoder=System.Windows.Media.Imaging.BitmapDecoder.Create(stream,
                System.Windows.Media.Imaging.BitmapCreateOptions.DelayCreation,
                System.Windows.Media.Imaging.BitmapCacheOption.None);
            if(decoder.Frames.Count!=1)
                throw new InvalidOperationException("模板只能导入一张图片，请选择单帧图像文件。");
        }
        var input = LoadImage(path);
        try
        {
            VisionOps.CountObj(input, out VisionValues count);
            if (count.I != 1) throw new InvalidOperationException("模板只能导入一张图片，请选择单帧图像文件。");
            var template = new TemplateConfig
            {
                SourceImageId = Guid.NewGuid().ToString("N"),
                SourceImageName = Path.GetFileName(path),
                Roi = new RoiSettings { Enabled = false, Row1 = 0, Column1 = 0, Row2 = 0, Column2 = 0 }
            };
            Directory.CreateDirectory(camera.ModelDirectory);
            // 导入的底图使用独立文件，取消编辑时不影响已保存的模板。
            string imagePath = Path.Combine(camera.ModelDirectory, $"template_{template.SourceImageId}.png");
            VisionOps.WriteImage(input, "png 1", 0, imagePath);
            return (input, template);
        }
        catch
        {
            input.Dispose();
            throw;
        }
    }

    public VisionObject? LoadTemplateImage(CameraProfile camera)
    {
        if (!camera.Template.HasSourceImage) return null;
        VisionOps.ReadImage(out VisionObject image, camera.TemplateImagePath);
        return image;
    }

    public InspectionFrame CreatePreview(VisionObject input, CameraProfile camera, bool templateOnly = false)
        => CreatePreview(input, camera, templateOnly, showConfiguredRegions: true);

    internal InspectionFrame CreatePreview(VisionObject input, CameraProfile camera, bool templateOnly, bool showConfiguredRegions)
    {
        var temps = new List<VisionObject>();
        try
        {
            VisionOps.GetImageSize(input, out VisionValues width, out VisionValues height);
            VisionOps.CopyObj(input, out VisionObject original, 1, -1);
            VisionObject? binary = null;
            var overlays = new List<DisplayOverlay>();
            if (showConfiguredRegions) AddTemplateRegionOverlays(overlays, camera, width.I, height.I, temps);
            if (showConfiguredRegions && !templateOnly)
            {
                var gray = PrepareImage(input, camera, temps);
                VisionOps.CopyObj(gray, out binary, 1, 1);
                foreach (var tool in camera.Tools.Where(t => t.Enabled && t.ShowRoi && VisionToolCatalog.UsesRoi(t.Type)))
                    AddOverlay(overlays, CreateFixedRoi(tool.Roi, width.I, height.I, temps), "yellow", 1);
            }
            return new InspectionFrame { Original = original, Binary = binary, Width = width.I, Height = height.I, Overlays = overlays, CameraId = camera.Id, CameraName = camera.Name };
        }
        finally { foreach (var item in temps) item.Dispose(); }
    }

    public InspectionFrame CreateDefectToolPreview(VisionObject input, CameraProfile camera, VisionToolConfig tool)
    {
        var temps = new List<VisionObject>();
        VisionObject? original = null;
        VisionObject? processed = null;
        try
        {
            VisionOps.GetImageSize(input, out VisionValues width, out VisionValues height);
            var gray = PrepareImage(input, camera, temps, tool);
            VisionOps.CopyObj(input, out original, 1, -1);
            VisionOps.CopyObj(gray, out processed, 1, 1);
            return new InspectionFrame
            {
                Original = original, ToolInput = processed, Width = width.I, Height = height.I,
                CameraId = camera.Id, CameraName = camera.Name
            };
        }
        catch
        {
            original?.Dispose();
            processed?.Dispose();
            throw;
        }
        finally { foreach (var item in temps) item.Dispose(); }
    }

    /// <summary>
    /// 显示原始分辨率下，当前训练参数从模板区域提取的边缘。
    /// </summary>
    public (InspectionFrame Frame, int EdgePixelCount, bool HasTrainingRegion) CreateTemplateContourPreview(VisionObject input, CameraProfile camera)
    {
        var temps = new List<VisionObject>();
        VisionObject? display = null;
        VisionObject? binary = null;
        var overlays = new List<DisplayOverlay>();
        try
        {
            VisionOps.GetImageSize(input, out VisionValues width, out VisionValues height);
            var gray = PrepareImage(input, camera, temps);
            VisionOps.CopyObj(gray, out display, 1, -1);
            AddTemplateRegionOverlays(overlays, camera, width.I, height.I, temps);
            var reduced = ReduceTemplateImage(gray, camera, temps, out _, out _);
            int edgePixels = 0;
            if (reduced is not null)
            {
                VisionOps.InspectShapeModel(reduced, out VisionObject modelImages, out VisionObject edges, 1, BuildTrainingContrast(camera.Template));
                temps.Add(modelImages);
                temps.Add(edges);
                VisionOps.AreaCenter(edges, out VisionValues area, out _, out _);
                edgePixels = area.Length > 0 ? area[0].I : 0;
                VisionOps.RegionToBin(edges, out binary, 255, 0, width, height);
                if (edgePixels > 0) AddOverlay(overlays, edges, "green", 1, drawMode: "fill");
            }
            else VisionOps.GenImageConst(out binary, "byte", width, height);
            return (new InspectionFrame
            {
                Original = display, Binary = binary, Width = width.I, Height = height.I,
                Overlays = overlays, CameraId = camera.Id, CameraName = camera.Name
            }, edgePixels, reduced is not null);
        }
        catch
        {
            display?.Dispose();
            binary?.Dispose();
            foreach (var overlay in overlays) overlay.Dispose();
            throw;
        }
        finally { foreach (var item in temps) item.Dispose(); }
    }

    public (int Weak, int Strong, int MinSize) EstimateTemplateEdgeSettings(VisionObject input, CameraProfile camera)
    {
        var temps = new List<VisionObject>();
        try
        {
            var gray = PrepareImage(input, camera, temps);
            var reduced = ReduceTemplateImage(gray, camera, temps, out _, out _)
                ?? throw new InvalidOperationException("请先框选有效模板区域，再估算边缘阈值。");
            VisionOps.DetermineShapeModelParams(reduced, 1, 0, 0, 1, 1, "none", camera.Template.Polarity,
                "auto", Math.Max(1, camera.Template.MinContrast), new VisionValues(new[] { "contrast_hyst", "min_size" }),
                out VisionValues names, out VisionValues values);
            var settings = Enumerable.Range(0, names.Length).ToDictionary(i => names[i].S, i => values[i].I);
            return (settings["contrast_low"], settings["contrast_high"], settings["min_size"]);
        }
        finally { foreach (var item in temps) item.Dispose(); }
    }

    private static VisionValues BuildTrainingContrast(TemplateConfig config)
    {
        int strong = config.Contrast;
        int weak = config.WeakEdgeThreshold;
        if (weak > strong)
            throw new InvalidOperationException("弱边阈值不能大于强边阈值。");
        if (config.MinContourSize > 0)
            return new VisionValues(new[] { weak > 0 ? weak : strong, strong, config.MinContourSize });
        return weak > 0 ? new VisionValues(new[] { weak, strong }) : new VisionValues(strong);
    }

    private static VisionObject? ReduceTemplateImage(VisionObject gray, CameraProfile camera, List<VisionObject> temps,
        out double referenceRow, out double referenceColumn)
    {
        referenceRow = referenceColumn = 0;
        var roi = BuildTemplateDomain(gray, camera, temps);
        if (roi is null) return null;
        VisionOps.ReduceDomain(gray, roi, out VisionObject reduced);
        temps.Add(reduced);
        VisionOps.GetDomain(reduced, out VisionObject domain);
        temps.Add(domain);
        VisionOps.AreaCenter(domain, out VisionValues area, out VisionValues row, out VisionValues column);
        if (area.Length == 0 || area.D <= 0) return null;
        referenceRow = row.D;
        referenceColumn = column.D;
        return reduced;
    }

    private static void AddTemplateRegionOverlays(List<DisplayOverlay> overlays, CameraProfile camera, int width, int height, List<VisionObject> temps)
    {
        foreach (var region in camera.Template.Regions.Where(r => r.Enabled))
            AddOverlay(overlays, CreateFixedRoi(region.Roi, width, height, temps), region.IsMask ? "red" : "cyan", 2);
    }

    /// <summary>
    /// 将所有普通区域取并集，再减去所有掩膜区域，得到最终用于训练的形状模板域。
    /// </summary>
    private static VisionObject? BuildTemplateDomain(VisionObject gray, CameraProfile camera, List<VisionObject> temps)
    {
        VisionOps.GetImageSize(gray, out VisionValues width, out VisionValues height);
        var enabled = camera.Template.Regions.Where(r => r.Enabled).ToList();

        VisionObject? domain = null;
        foreach (var region in enabled.Where(r => !r.IsMask))
        {
            var rect = CreateFixedRoi(region.Roi, width.I, height.I, temps);
            if (domain is null)
            {
                VisionOps.CopyObj(rect, out domain, 1, -1);
                temps.Add(domain);
            }
            else
            {
                VisionOps.Union2(domain, rect, out VisionObject union);
                temps.Add(union);
                domain = union;
            }
        }
        if (domain is null) return null;
        foreach (var region in enabled.Where(r => r.IsMask))
        {
            var rect = CreateFixedRoi(region.Roi, width.I, height.I, temps);
            VisionOps.Difference(domain, rect, out VisionObject cut);
            temps.Add(cut);
            domain = cut;
        }
        return domain;
    }

    public void TrainTemplate(VisionObject input, CameraProfile camera)
    {
        var temps = new List<VisionObject>();
        VisionValues? model = null;
        try
        {
            var gray = PrepareImage(input, camera, temps);
            var reduced = ReduceTemplateImage(gray, camera, temps, out double referenceRow, out double referenceColumn)
                ?? throw new InvalidOperationException("请先框选有效模板区域，并检查掩膜是否遮住了整个区域。");
            // 模型始终按全角度范围训练，保证任意旋转的产品都可被搜索到；
            // 用户配置的角度范围仅作为优先搜索范围（更快），未命中时由 RunTemplate 自动放宽重试。
            VisionOps.CreateShapeModel(reduced, camera.Template.NumLevels == 0 ? "auto" : camera.Template.NumLevels,
                new VisionValues(-180.0).TupleRad(), new VisionValues(360.0).TupleRad(), "auto", "auto",
                camera.Template.Polarity, BuildTrainingContrast(camera.Template), camera.Template.MinContrast, out model);
            Directory.CreateDirectory(camera.ModelDirectory);
            lock (_shapeModels)
            {
                string destination = camera.ShapeModelPath;
                string pending = Path.Combine(camera.ModelDirectory, $"pending_{Guid.NewGuid():N}.ocvmodel");
                try
                {
                    VisionOps.WriteShapeModel(model, pending);
                    File.Move(pending, destination, overwrite: true);
                }
                finally
                {
                    try { File.Delete(pending); }
                    catch (Exception ex) { AppLog.Warning($"未能清理模板临时文件：{ex.Message}"); }
                }
                if (_shapeModels.Remove(destination, out var old))
                {
                    try { old.Dispose(); } catch { }
                }
                _shapeModels[destination] = new LoadedShape(model);
                model = null;
            }
            camera.Template.ModelPath = camera.ShapeModelPath;
            camera.Template.IsTrained = true;
            camera.Template.Enabled = true;
            camera.Template.ReferenceRow = referenceRow;
            camera.Template.ReferenceColumn = referenceColumn;
            camera.Template.TrainingId=Guid.NewGuid().ToString("N");
            VisionOps.GetImageSize(input,out var trainedWidth,out var trainedHeight);
            using(trainedWidth) using(trainedHeight)
            {
                camera.Template.TrainingWidth=trainedWidth.I;
                camera.Template.TrainingHeight=trainedHeight.I;
            }
            camera.Template.LastScore = 1;
            camera.NotifySummaryChanged();
            AppLog.Info($"{camera.Name} 模板训练成功：{camera.ShapeModelPath}");
        }
        finally
        {
            if (model is not null) { try { VisionOps.ClearShapeModel(model); } catch { } }
            foreach (var item in temps) item.Dispose();
        }
    }

    public InspectionFrame Inspect(VisionObject input, string sourceName, CameraProfile camera, string? onlyToolId = null)
        => Inspect(input, sourceName, camera, onlyToolId, showToolRoi: true);

    internal InspectionFrame Inspect(VisionObject input, string sourceName, CameraProfile camera, string? onlyToolId, bool showToolRoi)
    {
        bool production = onlyToolId is null;
        bool templateEnabled = camera.Template.Enabled;
        bool runTools=camera.RunVisionTools || !production;
        var watch = Stopwatch.StartNew();
        var temps = new List<VisionObject>();
        VisionObject? original = null;
        VisionObject? binary = null;
        VisionObject? toolInput = null;
        var overlays = new List<DisplayOverlay>();
        var toolResults = new List<ToolRunResult>();
        var toolRegions = new Dictionary<string,VisionObject>(StringComparer.Ordinal);
        try
        {
            VisionOps.GetImageSize(input, out VisionValues widthTuple, out VisionValues heightTuple);
            int width = widthTuple.I, height = heightTuple.I;
            VisionOps.CopyObj(input, out original, 1, -1);
            var context = new ToolContext
            {
                Camera = camera, Input = input, Gray = input, Width = width, Height = height,
                Temps = temps, Overlays = overlays, Results = toolResults
            };
            bool undetected = false;
            if (templateEnabled)
            {
                long started = Stopwatch.GetTimestamp();
                ToolRunResult templateResult;
                try
                {
                    context.Gray = PrepareImage(input, camera, temps);
                    templateResult = RunTemplate(context, production);
                }
                catch (Exception ex) when (production)
                {
                    AppLog.Error($"{camera.Name} 模板定位失败", ex);
                    templateResult = new ToolRunResult
                    {
                        ToolId = "TEMPLATE", ToolName = "产品模板定位", ToolType = "ShapeMatch",
                        IsOk = false, IsUndetected = true, ValueText = "模板未找到", Detail = ex.Message
                    };
                }
                templateResult.ElapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                toolResults.Add(templateResult);
                foreach(var overlay in overlays) overlay.ToolId=templateResult.ToolId;
                undetected = production && !templateResult.IsOk;
            }
            else if (runTools)
            {
                context.Gray = PrepareImage(input, camera, temps);
            }
            if (!undetected && runTools)
            {
                foreach (var tool in InspectionTools(camera, onlyToolId))
                {
                    long started = Stopwatch.GetTimestamp();
                    ToolRunResult toolResult;
                    int firstMark=overlays.Count;
                    var previousRegion=context.Binary;
                    try { toolResult = ExecuteTool(tool, context, showToolRoi); }
                    catch (Exception ex)
                    {
                        AppLog.Error($"{camera.Name} / {tool.Name} 工具执行失败", ex);
                        toolResult = new ToolRunResult { ToolId = tool.Id, ToolName = tool.Name, ToolType = tool.Type, IsOk = false, ExecutionFailed = true,
                            IsUndetected = CaliperPlan.For(tool.Type)!=null, Detail = ex.Message,
                            ValueText = CaliperPlan.For(tool.Type)!=null ? "未检" : "ERROR" };
                    }
                    for(int index=firstMark;index<overlays.Count;index++) overlays[index].ToolId=tool.Id;
                    if(production && !toolResult.ExecutionFailed && !toolResult.IsUndetected &&
                        context.Binary is { } area && !ReferenceEquals(previousRegion,area))
                    {
                        try
                        {
                            var copy=area.CopyObj(1,-1);
                            if(toolRegions.Remove(tool.Id,out var old)) old.Dispose();
                            toolRegions[tool.Id]=copy;
                        }
                        catch(VisionException ex){ AppLog.Warning($"保存「{tool.Name}」预览区域失败。"+ex.Message); }
                    }
                    toolResult.ElapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    toolResults.Add(toolResult);
                }
            }
            if (!undetected && production && (!runTools || camera.Ai.Enabled))
            {
                long started = Stopwatch.GetTimestamp();
                var ai = _ai.Infer(input, camera, requireResult: !runTools);
                ai.Result.ElapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                toolResults.Add(ai.Result);
                foreach(var overlay in ai.Overlays) overlay.ToolId=ai.Result.ToolId;
                overlays.AddRange(ai.Overlays);
            }
            if (toolResults.Count == 0)
                toolResults.Add(new ToolRunResult
                {
                    ToolId = "SYSTEM", ToolName = "检测配置", ToolType = "System", IsOk = false,
                    IsUndetected = production && !templateEnabled && runTools,
                    Detail = production ? "请在检测流程中添加并启用工具。" : "当前预览项未配置。", ValueText = "NO_TOOL"
                });
            var missed=toolResults.FirstOrDefault(r=>r.IsUndetected);
            undetected|=missed!=null;
            bool isOk = !undetected && toolResults.All(r => r.IsOk);
            var failures = toolResults.Where(r => !r.IsOk && !r.IsUndetected).Select(r => $"{r.ToolName}：{r.Detail}").ToArray();
            var summary = undetected
                ? missed is { ToolType:not "ShapeMatch" } ? $"「{missed.ToolName}」未检 · {missed.Detail}"
                    : "模板定位失败，本次未检：" + toolResults.First(r => r.ToolType == "ShapeMatch").Detail
                : failures.Length == 0 ? "全部检测项通过" : string.Join("；", failures);
            if (context.Binary is null)
            {
                if (runTools) VisionOps.CopyObj(context.Gray, out binary, 1, 1);
            }
            else
            {
                VisionOps.CountObj(context.Binary, out VisionValues n);
                if (n.I == 0) VisionOps.GenImageConst(out binary, "byte", width, height);
                else
                {
                    VisionOps.Union1(context.Binary, out VisionObject areas);
                    temps.Add(areas);
                    VisionOps.RegionToBin(areas, out binary, 255, 0, width, height);
                }
            }
            if (onlyToolId is not null && context.DefectInput is not null)
                VisionOps.CopyObj(context.DefectInput, out toolInput, 1, 1);
            watch.Stop();
            var primary = toolResults.FirstOrDefault(r => r.Area > 0 && r.WidthPx > 0);
            foreach (var toolResult in toolResults) toolResult.AttachUnits(camera,width,height);
            var result = new InspectionResult
            {
                CameraId = camera.Id, CameraName = camera.Name, SourceName = sourceName, IsOk = isOk,
                IsUndetected = undetected, Summary = summary,
                CycleMs = watch.Elapsed.TotalMilliseconds,
                AreaPx = toolResults.Sum(r => r.Area), WidthPx = primary?.WidthPx ?? 0, HeightPx = primary?.HeightPx ?? 0,
                WidthMm = primary?.WidthMm ?? 0, HeightMm = primary?.HeightMm ?? 0,
                ComponentCount = toolResults.Sum(r => Math.Max(0, r.ContourCount)),
                DefectCount = toolResults.Where(r => !r.IsOk && (VisionToolCatalog.IsDefectTool(r.ToolType) || r.ToolType is "AI" or "System")).Sum(r => r.ContourCount),
                Score = toolResults.FirstOrDefault(r => r.ToolType == "ShapeMatch")?.Score ?? 0,
                DecodedText = string.Join(" | ", toolResults.Where(r => r.HasDecodedText).Select(r => r.ValueText)),
                ToolResults = toolResults
            };
            return new InspectionFrame
            {
                Original = original, ToolInput = toolInput, HasToolMask = toolInput is not null && context.Binary is not null,
                HasExtractedRegionMask = context.Binary is not null, ToolRegions=toolRegions,
                Binary = binary, Width = width, Height = height,
                Overlays = overlays, Result = result, CameraId = camera.Id, CameraName = camera.Name
            };
        }
        catch
        {
            original?.Dispose();
            binary?.Dispose();
            toolInput?.Dispose();
            foreach(var area in toolRegions.Values) area.Dispose();
            foreach (var overlay in overlays) overlay.Dispose();
            throw;
        }
        finally { foreach (var item in temps) item.Dispose(); }
    }

    private ToolRunResult RunTemplate(ToolContext context, bool markUndetected = false,
        MatchSelection? selection=null,RoiSettings? searchBox=null,bool previewCandidate=false)
    {
        var camera = context.Camera;
        if (!File.Exists(camera.ShapeModelPath))
            return new ToolRunResult { ToolId = "TEMPLATE", ToolName = "产品模板定位", ToolType = "ShapeMatch", IsOk = false, IsUndetected = markUndetected, Detail = "找不到 OpenCV 模板，请先在「模板与通道」中训练并保存", ValueText = markUndetected ? "模板未找到" : "NO_MODEL" };
        var cfg = camera.Template;
        // 每次匹配都读取本相机当前的角度、分数、匹配数等参数；参数随相机配置独立保存，改完立即生效
        var angleStartDeg = Math.Clamp(cfg.AngleStart, -180, 180);
        var angleExtentDeg = Math.Clamp(cfg.AngleExtent, 0, 360);
        var search = context.Gray;
        if (searchBox!=null)
        {
            if (!PositionBinding.ValidBox(searchBox)) throw new MeasurementUnavailable("请重新绘制模板搜索框。");
            VisionOps.GenRectangle2(out var roi,searchBox.CenterRow,searchBox.CenterColumn,searchBox.Angle*Math.PI/180,
                searchBox.Width/2,searchBox.Height/2);
            context.Temps.Add(roi);
            AddOverlay(context.Overlays,roi,"orange",2);
            VisionOps.ReduceDomain(search,roi,out var local);
            context.Temps.Add(local);
            search=local;
        }
        else if (cfg.SearchMargin > 0)
        {
            var reference = new RoiSettings
            {
                Row1 = cfg.ReferenceRow - cfg.SearchMargin, Row2 = cfg.ReferenceRow + cfg.SearchMargin,
                Column1 = cfg.ReferenceColumn - cfg.SearchMargin, Column2 = cfg.ReferenceColumn + cfg.SearchMargin
            };
            var searchRoi = CreateFixedRoi(reference, context.Width, context.Height, context.Temps);
            VisionOps.ReduceDomain(search, searchRoi, out VisionObject limited);
            context.Temps.Add(limited);
            search = limited;
        }
        LoadedShape shape;
        lock (_shapeModels)
        {
            if (!_shapeModels.TryGetValue(camera.ShapeModelPath,out shape!))
            {
                VisionOps.ReadShapeModel(camera.ShapeModelPath,out var handle);
                try { shape = new LoadedShape(handle); }
                catch { VisionOps.ClearShapeModel(handle); handle.Dispose(); throw; }
                _shapeModels.Add(camera.ShapeModelPath,shape);
            }
            Monitor.Enter(shape);
        }
        MatchAttempts attempts;
        bool nearlyCircular;
        MatchDrawing? projection=null;
        VisionObject? contours=null;
        try
        {
            nearlyCircular=VisionOps.NearlyCircular(shape.Model);
            attempts=MatchShape(search,shape,cfg,selection,angleStartDeg,angleExtentDeg);
            if(attempts.Result.Found || previewCandidate && attempts.Result.Score>0 && !attempts.TimedOut)
            {
                contours=shape.Contours(attempts.Result,out projection);
                context.Temps.Add(contours);
            }
        }
        finally { Monitor.Exit(shape); }
        var (match,refined,relaxed,timedOut)=attempts;
        context.Match = match;
        cfg.LastScore = match.Score;
        if(contours!=null)
        {
            VisionOps.VectorAngleToRigid(0,0,0,match.Row,match.Column,match.Angle,out var matrix);
            using var transform=matrix;
            VisionOps.AffineTransContourXld(contours,out var transformed,transform);
            context.Temps.Add(transformed);
            AddOverlay(context.Overlays,transformed,match.Found ? "green" : "orange",3,projection:projection);
        }
        if (!match.Found)
        {
            string retryNote = refined ? "（已精细重试）" : "";
            retryNote += relaxed ? "（已尝试放宽到全角度）" : "（严格使用本相机角度范围）";
            string marginNote = searchBox!=null ? "，限定节点搜索框" : cfg.SearchMargin > 0 ? $"，位置限制 ±{cfg.SearchMargin} px" : "";
            string scoreInfo = match.Score>0 ? $"候选分数 {match.Score:F4}，" : "";
            return new ToolRunResult
            {
                ToolId = "TEMPLATE", ToolName = "产品模板定位", ToolType = "ShapeMatch",
                IsOk = false, IsUndetected = markUndetected, Score = match.Score,
                CenterRow = previewCandidate ? match.Row : 0, CenterColumn = previewCandidate ? match.Column : 0,
                Angle = previewCandidate ? match.Angle*180/Math.PI : 0,
                Detail = timedOut ? $"模板匹配超时（上限 {cfg.MatchBudgetMs} ms）。可缩小搜索范围或调整耗时上限。"
                    : selection is { Multiple:true }
                    ? $"预期 {selection.Count} 个目标，实际找到 {match.Count} 个，无法可靠选择第 {selection.Index} 个。{retryNote}"
                    : $"未找到符合分数要求的产品模板（{scoreInfo}最低分数 {cfg.MinScore:F3}，角度范围 {angleStartDeg:F1}°~{angleStartDeg + angleExtentDeg:F1}°{marginNote}）{retryNote}",
                ValueText = timedOut ? "匹配超时" : match.Score>0 ? $"候选 {match.Score:F4}" : markUndetected ? "模板未找到" : "NOT_FOUND"
            };
        }
        double degrees = match.Angle * 180 / Math.PI;
        return new ToolRunResult
        {
            ToolId = "TEMPLATE", ToolName = "产品模板定位", ToolType = "ShapeMatch", IsOk = true,
            Score = match.Score, CenterRow = match.Row, CenterColumn = match.Column, Angle = degrees,
            ValueText = $"分数 {match.Score:F3}",
            ContourCount = selection is null ? 0 : match.Count,
            Detail = nearlyCircular ? $"模板定位成功（{degrees:F2}°）。轮廓近似圆形，仅凭圆边不能唯一确定转角，跟随角度前请确认有稳定的方向特征。"
                : selection is { Multiple:true } ? $"模板定位成功 · {selection.Order}第 {selection.Index}/{match.Count} 个"
                : relaxed ? $"模板定位成功（已自动放宽角度范围匹配，{degrees:F1}°）"
                : refined ? "模板定位成功（原范围内精细重试）" : "模板定位成功"
        };
    }

    private ToolRunResult ExecuteTool(VisionToolConfig tool, ToolContext context, bool showToolRoi)
    {
        if (CaliperPlan.For(tool.Type) != null)
            return ExecuteCaliper(tool,context,showToolRoi && tool.ShowRoi);
        if (tool.Type == "FindAngle") return ExecuteAngle(tool, context);
        if (tool.Family == "Distance") return ExecuteDistance(tool, context);
        var roi = CreateToolRoi(tool, context);
        context.Temps.Add(roi);
        if (showToolRoi && tool.ShowRoi) AddOverlay(context.Overlays, roi, "yellow", 1);
        if (VisionToolCatalog.IsDefectTool(tool.Type)) return ExecuteDefectTool(tool, context, roi);
        return tool.Family switch
        {
            "BlobArea" => ExecuteBlob(tool, context, roi),
            "FindCircle" => ExecuteCircle(tool, context, roi),
            "FindCharacters" => ExecuteCharacters(tool, context, roi),
            "GrayValue" => ExecuteGray(tool, context, roi),
            "DataCode" => ExecuteDataCode(tool, context, roi),
            _ => new ToolRunResult { ToolId = tool.Id, ToolName = tool.Name, ToolType = tool.Type, IsOk = false, Detail = $"未知工具类型 {tool.Type}", ValueText = "UNKNOWN" }
        };
    }

    private ToolRunResult ExecuteDefectTool(VisionToolConfig tool, ToolContext context, VisionObject roi)
    {
        context.SampleInfo = "";
        VisionObject channel = tool.Type == "ColorRangeDefect" ? context.Input
            : tool.GetString("DefectChannel", "Camera") == "Camera" && tool.GetBool("DefectUseCameraPreprocess", true) ? context.Gray
            : PrepareImage(context.Input, context.Camera, context.Temps, tool);
        context.DefectInput = channel;
        var defects = tool.Type switch
        {
            "ThresholdDefect" => Segment(tool, context, roi, channel),
            "ReferenceDefect" => SegmentReferenceDifferences(tool, context, roi, channel),
            _ => SegmentAdditionalDefects(tool, context, roi, channel)
        };
        var filtered = FilterDefectShapes(tool, context, roi, defects, out int before);
        return DescribeDefects(tool, context, filtered, before);
    }

    private VisionObject SegmentAdditionalDefects(VisionToolConfig tool, ToolContext context, VisionObject roi, VisionObject channel)
    {
        VisionOps.GetDomain(channel, out VisionObject domain);
        using var imageDomain = domain;
        VisionOps.Intersection(roi, domain, out VisionObject clipped);
        using var inspectionArea = clipped;
        VisionOps.AreaCenter(inspectionArea, out VisionValues area, out VisionValues row, out VisionValues column);
        using (area)
        using (row)
        using (column)
        {
            if (area.Length == 0 || area[0].D <= 0)
                throw new InvalidOperationException("检测区域不在图像内，请重新框选 ROI。");
        }
        using var candidates = tool.Family switch
        {
            "LocalContrastDefect" => SegmentLocalContrast(tool, context, inspectionArea, channel),
            "GoodSampleDefect" => SegmentGoodSamples(tool, context, inspectionArea, channel),
            "ScratchDefect" => SegmentScratches(tool, context, inspectionArea, channel),
            "TextureDefect" => SegmentTexture(tool, context, inspectionArea, channel),
            "HoleDefect" => SegmentHoles(tool, context, inspectionArea, channel),
            "ContourNotchDefect" => SegmentContourNotches(tool, context, inspectionArea, channel),
            "StraightEdgeDefect" => SegmentStraightEdge(tool, context, roi, channel),
            "StripDefect" => SegmentStrip(tool, context, roi, channel),
            "ColorRangeDefect" => SegmentColorRange(tool, inspectionArea, channel),
            _ => throw new InvalidOperationException($"未知缺陷工具 {tool.Type}。")
        };
        return FilterComponents(candidates, tool, context, inspectionArea);
    }

    private ToolRunResult DescribeDefects(VisionToolConfig tool, ToolContext context, VisionObject selected, int before)
    {
        context.Binary = selected;
        VisionOps.CountObj(selected, out VisionValues countTuple);
        using var detected = countTuple;
        int count = countTuple.I;
        int allowed = tool.GetInt("MaxAllowedDefects", 0);
        double totalArea = 0, maxArea = 0, centerRow = 0, centerColumn = 0;
        int biggest = 0;
        if (count > 0)
        {
            VisionOps.AreaCenter(selected, out var areas, out var rows, out var cols);
            using (areas)
            using (rows)
            using (cols)
            {
                for (int i = 0; i < count; i++)
                {
                    double area = areas[i].D;
                    totalArea += area;
                    if (area <= maxArea) continue;
                    maxArea = area;
                    biggest = i;
                }
                centerRow = rows[biggest].D;
                centerColumn = cols[biggest].D;
            }
        }
        var detail = count <= allowed ? $"缺陷数 {count}，未超过 {allowed}" : $"缺陷数 {count}，允许 {allowed}";
        string filterNote = before >= 0 ? $" · 宽高和触边筛选剔除 {before - count}/{before} 处" : "";
        detail += filterNote;
        if (context.SampleInfo.Length != 0) detail += " · " + context.SampleInfo;
        bool areaOk = true;
        if (tool.GetBool("UseTotalArea", false))
        {
            var (min, max) = ReadAreaRange(tool, "MinTotalArea", "MaxTotalArea", "累计面积", 0, 100000000);
            bool inside = totalArea >= min && totalArea <= max;
            bool rejectInside = tool.GetString("TotalAreaMode", "OutsideNg") == "InsideNg";
            areaOk = rejectInside ? !inside : inside;
            detail += $" · 累计面积 {totalArea:F0} px²{(inside ? "落在" : "超出")} {min:G}～{max:G} px²（{(rejectInside ? "范围内" : "范围外")}判 NG）";
        }
        bool ok = count <= allowed && areaOk;
        bool referenceDefect = tool.Type == "ReferenceDefect";
        int margin = referenceDefect ? tool.GetInt("BoxMargin", 0) : 0;
        if (margin is < 0 or > 64) throw new ArgumentException("缺陷框留边应为 0～64 像素。");
        var boxes = new DefectBox[count];
        // 统计最大缺陷的宽高与中心，供调参窗口实时查看抓取结果
        double widthPx = 0, heightPx = 0;
        int boxWidth = 0, boxHeight = 0;
        if (count > 0)
        {
            VisionOps.SmallestRectangle1(selected, out VisionValues top, out VisionValues left, out VisionValues bottom, out VisionValues right);
            using var topRows = top;
            using var bottomRows = bottom;
            using var leftColumns = left;
            using var rightColumns = right;
            boxWidth = right[biggest].I - left[biggest].I + 1;
            boxHeight = bottom[biggest].I - top[biggest].I + 1;
            for (int i = 0; i < count; i++)
            {
                var box = new DefectBox(
                    Math.Max(0, top[i].I - margin), Math.Max(0, left[i].I - margin),
                    Math.Min(context.Height - 1, bottom[i].I + margin), Math.Min(context.Width - 1, right[i].I + margin));
                boxes[i] = box;
            }
            VisionOps.SelectObj(selected, out VisionObject largest, biggest + 1);
            context.Temps.Add(largest);
            VisionOps.SmallestRectangle2(largest, out VisionValues row, out VisionValues col, out VisionValues phi, out VisionValues len1, out VisionValues len2);
            using var boxRow = row;
            using var boxColumn = col;
            using var orientation = phi;
            using var halfWidth = len1;
            using var halfHeight = len2;
            widthPx = 2 * (Math.Abs(len1.D * Math.Cos(phi.D)) + Math.Abs(len2.D * Math.Sin(phi.D)));
            heightPx = 2 * (Math.Abs(len1.D * Math.Sin(phi.D)) + Math.Abs(len2.D * Math.Cos(phi.D)));
        }
        AddOverlay(context.Overlays, selected, ok ? "green" : "red", 3);
        if (tool.Type != "ThresholdDefect" && boxes.Length > 0)
        {
            VisionOps.GenRectangle1(out VisionObject outline,
                new VisionValues(boxes.Select(b => b.Top).ToArray()), new VisionValues(boxes.Select(b => b.Left).ToArray()),
                new VisionValues(boxes.Select(b => b.Bottom).ToArray()), new VisionValues(boxes.Select(b => b.Right).ToArray()));
            context.Overlays.Add(new DisplayOverlay { Object = outline, Color = "orange", LineWidth = 1, OriginalOnly = true });
        }
        return new ToolRunResult
        {
            ToolId = tool.Id, ToolName = tool.Name, ToolType = tool.Type, IsOk = ok,
            Area = totalArea, MaxArea = maxArea, ContourCount = count, DefectBoxes = boxes,
            BoxWidthPx = boxWidth, BoxHeightPx = boxHeight, ExcludedCount = before < 0 ? 0 : before - count,
            WidthPx = widthPx, HeightPx = heightPx,
            WidthMm = widthPx * context.Camera.PixelSizeUm / 1000,
            HeightMm = heightPx * context.Camera.PixelSizeUm / 1000,
            CenterRow = centerRow, CenterColumn = centerColumn,
            ValueText = (count > 0 ? $"{count} 处 / {totalArea:F0}px² / 最大 {maxArea:F0}px² / 框 {boxWidth}×{boxHeight}px" : $"{count} 处 / {totalArea:F0}px²") + filterNote,
            Detail = detail
        };
    }

    private ToolRunResult ExecuteBlob(VisionToolConfig tool, ToolContext context, VisionObject roi)
    {
        var selected = Segment(tool, context, roi);
        context.Binary = selected;
        context.Temps.Add(selected);
        VisionOps.CountObj(selected, out VisionValues countTuple);
        int count = countTuple.I;
        int expected = tool.GetInt("ExpectedCount", 1);
        double totalArea = RegionArea(selected, context);
        double minTotal = tool.GetDouble("MinTotalArea", 0), maxTotal = tool.GetDouble("MaxTotalArea", 100000000);
        bool countOk = count == expected, areaOk = totalArea >= minTotal && totalArea <= maxTotal;
        bool ok = tool.Type switch
        {
            "BlobCount" => countOk, "BlobSum" => areaOk, "BlobPresence" => count > 0,
            _ => throw new ArgumentException("请选择目标计数、目标总面积或目标有无。")
        };
        double widthPx = 0, heightPx = 0, centerRow = 0, centerColumn = 0;
        if (count > 0)
        {
            VisionOps.SelectShapeStd(selected, out VisionObject main, "max_area", 70);
            context.Temps.Add(main);
            VisionOps.SmallestRectangle2(main, out VisionValues row, out VisionValues col, out VisionValues phi, out VisionValues length1, out VisionValues length2);
            widthPx = 2 * (Math.Abs(length1.D * Math.Cos(phi.D)) + Math.Abs(length2.D * Math.Sin(phi.D)));
            heightPx = 2 * (Math.Abs(length1.D * Math.Sin(phi.D)) + Math.Abs(length2.D * Math.Cos(phi.D)));
            centerRow = row.D;
            centerColumn = col.D;
        }
        AddOverlay(context.Overlays, selected, ok ? "green" : "red", 3);
        return new ToolRunResult
        {
            ToolId = tool.Id, ToolName = tool.Name, ToolType = tool.Type, IsOk = ok, Area = totalArea, ContourCount = count,
            WidthPx = widthPx, HeightPx = heightPx, WidthMm = widthPx * context.Camera.PixelSizeUm / 1000,
            HeightMm = heightPx * context.Camera.PixelSizeUm / 1000, CenterRow = centerRow, CenterColumn = centerColumn,
            ValueText = tool.Type switch
            {
                "BlobCount" => $"{count} 个", "BlobSum" => $"{totalArea:F0} px²", "BlobPresence" => ok ? "有" : "无",
                _ => throw new ArgumentException("无效的目标分析工具。")
            },
            Detail = tool.Type switch
            {
                "BlobPresence" => ok ? "已找到目标" : "未找到目标",
                "BlobCount" => $"目标数 {count}，期望 {expected}",
                "BlobSum" => ok ? "总面积合格" : "总面积超限",
                _ => throw new ArgumentException("无效的目标分析工具。")
            }
        };
    }

    private VisionObject Segment(VisionToolConfig tool, ToolContext context, VisionObject roi, VisionObject? channel = null)
    {
        VisionOps.ReduceDomain(channel ?? context.Gray, roi, out VisionObject reduced);
        context.Temps.Add(reduced);
        VisionObject threshold;
        string mode = tool.GetThresholdMode();
        if (mode is "AutoDark" or "AutoLight")
        {
            VisionOps.BinaryThreshold(reduced, out VisionObject auto, "max_separability", mode == "AutoDark" ? "dark" : "light", out _);
            threshold = auto;
        }
        else
        {
            double min = tool.GetDouble("MinGray", 0), max = tool.GetDouble("MaxGray", 255);
            if (tool.Type == "ThresholdDefect" && (!double.IsFinite(min) || !double.IsFinite(max) || min > max))
                throw new ArgumentException("灰度下限不能大于上限。");
            VisionOps.Threshold(reduced, out VisionObject fixedRegion, min, max);
            threshold = fixedRegion;
        }
        context.Temps.Add(threshold);
        return FilterComponents(threshold, tool, context);
    }

    private VisionObject SegmentReferenceDifferences(VisionToolConfig tool, ToolContext context, VisionObject roi, VisionObject channel)
    {
        string path = tool.GetString("ReferenceImagePath", "");
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidOperationException("请在良品对比缺陷工具中选择训练模板时使用的良品图。");
        path = Path.GetFullPath(Path.Combine(App.DataRoot, path));
        int tolerance = tool.GetInt("EdgeTolerance", 2);
        double detailRadius = tool.GetDouble("DetailRadius", 0);
        double threshold = tool.GetDouble("Threshold", 45);
        bool normalizeLight = tool.GetBool("ReferenceNormalizeLight", false);
        if (tolerance < 0 || tolerance > 16 || !double.IsFinite(threshold) || threshold < 1 || threshold > 255)
            throw new ArgumentException("边缘容差应为 0～16 像素，最小灰度差应为 1～255。");
        if (!double.IsFinite(detailRadius) || detailRadius is < 0 or > 8)
            throw new ArgumentException("边界细化半径应为 0～8 像素。");
        int mask = 2 * tolerance + 1;
        bool canReuseLevels = !tool.UseTemplateAlignment && !normalizeLight;
        var (reference, cachedLow, cachedHigh) = GetReferenceImages(path, tool, context, canReuseLevels ? mask : 1);
        VisionOps.GetImageSize(reference, out VisionValues referenceWidth, out VisionValues referenceHeight);
        bool differentSize;
        using (referenceWidth)
        using (referenceHeight)
            differentSize = referenceWidth.I != context.Width || referenceHeight.I != context.Height;
        if (differentSize && !tool.UseTemplateAlignment)
            throw new InvalidOperationException("良品图和待检图尺寸不同。请启用随模板对齐，或使用同尺寸良品图。");
        VisionOps.GetDomain(reference, out VisionObject coverage);
        context.Temps.Add(coverage);
        int exposureBorder = 0;
        if (tool.UseTemplateAlignment)
        {
            if (context.Match is not { Found: true } match)
                throw new InvalidOperationException("请启用并匹配产品模板，或对已对齐的图片关闭跟随模板。");
            var model = context.Camera.Template;
            VisionOps.VectorAngleToRigid(model.ReferenceRow, model.ReferenceColumn, 0,
                match.Row, match.Column, match.Angle, out VisionValues pose);
            exposureBorder = (int)Math.Ceiling(Math.Max(Math.Abs(match.Row - model.ReferenceRow),
                Math.Abs(match.Column - model.ReferenceColumn)) + Math.Abs(match.Angle) * Math.Max(context.Width, context.Height));
            using (pose)
            {
                VisionObject aligned;
                if (differentSize)
                    VisionOps.AffineTransImageSize(reference, out aligned, pose, "bilinear", context.Width, context.Height);
                else
                    VisionOps.AffineTransImage(reference, out aligned, pose, "bilinear", "false");
                context.Temps.Add(aligned);
                reference = aligned;
                VisionOps.AffineTransRegion(coverage, out VisionObject transformed, pose, "nearest_neighbor");
                context.Temps.Add(transformed);
                coverage = transformed;
            }
        }

        // 避开配准后没有参考像素的图像边缘，包括插值和局部极值所用的邻域。
        VisionOps.ErosionRectangle1(coverage, out VisionObject interior, mask + 2, mask + 2);
        context.Temps.Add(interior);
        VisionOps.Intersection(interior, roi, out VisionObject common);
        context.Temps.Add(common);
        VisionOps.ReduceDomain(channel, common, out VisionObject tested);
        context.Temps.Add(tested);
        VisionOps.GetDomain(tested, out VisionObject valid);
        context.Temps.Add(valid);
        if (RegionArea(valid, context) == 0) throw new InvalidOperationException("良品图与检测区域没有可比对的重叠区域。");
        if (differentSize)
        {
            VisionOps.GetDomain(channel, out VisionObject channelDomain);
            using var imageDomain = channelDomain;
            VisionOps.Intersection(imageDomain, roi, out VisionObject requested);
            using var requestedArea = requested;
            VisionOps.Difference(requestedArea, valid, out VisionObject missing);
            using var missingArea = missing;
            if (RegionArea(missingArea, context) != 0)
                throw new InvalidOperationException("对齐后的良品图未完整覆盖检测 ROI。请缩小 ROI 或选用覆盖范围更大的良品图。");
        }

        if (normalizeLight)
        {
            var (gain, offset) = ReferenceExposure.Estimate(reference, channel, context.Width, context.Height, exposureBorder,
                differentSize ? valid : null);
            if (gain != 1 || offset != 0)
            {
                VisionOps.ScaleImage(reference, out VisionObject normalized, gain, offset);
                context.Temps.Add(normalized);
                reference = normalized;
                // 用户设置的灰度差以良品的曝光为基准。
                threshold = Math.Clamp(threshold * gain, 1, 255);
            }
        }

        var low = cachedLow ?? reference;
        var high = cachedHigh ?? reference;
        if (tolerance > 0 && cachedLow is null)
        {
            VisionOps.GrayErosionRect(reference, out low, mask, mask);
            context.Temps.Add(low);
            VisionOps.GrayDilationRect(reference, out high, mask, mask);
            context.Temps.Add(high);
        }
        VisionOps.DynThreshold(tested, low, out VisionObject darker, threshold, "dark");
        context.Temps.Add(darker);
        VisionOps.DynThreshold(tested, high, out VisionObject lighter, threshold, "light");
        context.Temps.Add(lighter);
        if (detailRadius > 0)
        {
            using var recoveredDark = RefineDifferenceComponents(darker, "dark");
            using var recoveredLight = RefineDifferenceComponents(lighter, "light");
            VisionOps.ConcatObj(recoveredDark, recoveredLight, out VisionObject refined);
            return refined;
        }
        VisionOps.Union2(darker, lighter, out VisionObject changed);
        context.Temps.Add(changed);
        return FilterComponents(changed, tool, context);

        VisionObject RefineDifferenceComponents(VisionObject strict, string polarity)
        {
            using var seeds = FilterComponents(strict, tool, context);
            VisionOps.CountObj(seeds, out VisionValues count);
            if (count.I == 0)
            {
                VisionOps.GenEmptyObj(out VisionObject empty);
                return empty;
            }
            VisionOps.DynThreshold(tested, reference, out VisionObject difference, threshold, polarity);
            using var rawDifference = difference;
            VisionOps.DilationCircle(seeds, out VisionObject expanded, detailRadius);
            using var neighborhoods = expanded;
            // 每个已确认的缺陷只在自己的邻域找回同方向差异。
            VisionOps.Intersection(neighborhoods, rawDifference, out VisionObject recovered);
            using (recovered)
                return SelectComponentAreas(recovered, tool);
        }
    }

    private (VisionObject Reference, VisionObject? Low, VisionObject? High) GetReferenceImages(
        string path, VisionToolConfig tool, ToolContext context, int mask)
    {
        var file = new FileInfo(path);
        if (!file.Exists) throw new FileNotFoundException($"找不到良品参考图：{path}", path);
        var p = context.Camera.Preprocess;
        string channel = tool.GetString("DefectChannel", "Camera");
        var key = new ReferenceCacheKey(path, mask, channel == "Camera" ? p.Channel : channel,
            channel is "Custom" or "SignedCustom"
                ? (tool.GetDouble("DefectRedWeight", .299), tool.GetDouble("DefectGreenWeight", .587), tool.GetDouble("DefectBlueWeight", .114))
                : (p.RedWeight, p.GreenWeight, p.BlueWeight),
            (p.UseMedian, p.MedianRadius, p.GaussSize, p.UseMean, p.MeanMask, p.UseEmphasize, p.EmphasizeMask,
                p.EmphasizeFactor, p.Contrast, p.Brightness));
        var stamp = (file.LastWriteTimeUtc, file.CreationTimeUtc, file.Length);
        lock (_referenceImages)
        {
            for (var node = _referenceImages.First; node is not null; node = node.Next)
            {
                var entry = node.Value;
                if (entry.Key != key || entry.Stamp != stamp) continue;
                _referenceImages.Remove(node);
                _referenceImages.AddFirst(node);
                return (Copy(entry.Reference, context.Temps)!, Copy(entry.Low, context.Temps), Copy(entry.High, context.Temps));
            }

            var temps = new List<VisionObject>();
            try
            {
                using var input = LoadImage(path);
                var reference = PrepareImage(input, context.Camera, temps, tool);
                VisionObject? low = null, high = null;
                if (mask > 1)
                {
                    VisionOps.GrayErosionRect(reference, out low, mask, mask);
                    temps.Add(low);
                    VisionOps.GrayDilationRect(reference, out high, mask, mask);
                    temps.Add(high);
                }
                context.Temps.AddRange(temps);
                temps.Clear();
                // 以图像引用计数共享数据，各轮检测独立持有句柄。
                var owned = new List<VisionObject>();
                try
                {
                    _referenceImages.AddFirst(new ReferenceCacheEntry(key, stamp,
                        Copy(reference, owned)!, Copy(low, owned), Copy(high, owned)));
                }
                catch
                {
                    foreach (var image in owned) image.Dispose();
                    throw;
                }
                const int capacity = 6;
                if (_referenceImages.Count > capacity)
                {
                    _referenceImages.Last!.Value.Dispose();
                    _referenceImages.RemoveLast();
                }
                return (reference, low, high);
            }
            finally { foreach (var image in temps) image.Dispose(); }
        }

        static VisionObject? Copy(VisionObject? image, List<VisionObject> owner)
        {
            if (image is null) return null;
            VisionOps.CopyObj(image, out VisionObject copy, 1, 1);
            owner.Add(copy);
            return copy;
        }
    }

    private static VisionObject FilterComponents(VisionObject threshold, VisionToolConfig tool, ToolContext context, VisionObject? roi = null)
    {
        VisionObject current = threshold;
        double opening = tool.GetDouble("OpeningRadius", 0), closing = tool.GetDouble("ClosingRadius", 0);
        bool rectangle = VisionToolCatalog.IsDefectTool(tool.Type) && tool.GetString("MorphologyShape", "Circle") == "Rectangle";
        if (opening > 0)
        {
            VisionObject opened;
            if (rectangle)
            {
                int side = RectangleSide(opening);
                VisionOps.OpeningRectangle1(current, out opened, side, side);
            }
            else VisionOps.OpeningCircle(current, out opened, opening);
            context.Temps.Add(opened);
            current = opened;
        }
        if (closing > 0)
        {
            VisionObject closed;
            if (rectangle)
            {
                int side = RectangleSide(closing);
                VisionOps.ClosingRectangle1(current, out closed, side, side);
            }
            else VisionOps.ClosingCircle(current, out closed, closing);
            context.Temps.Add(closed);
            current = closed;
        }
        if (roi is not null)
        {
            VisionOps.Intersection(current, roi, out VisionObject clipped);
            context.Temps.Add(clipped);
            current = clipped;
        }
        VisionOps.Connection(current, out VisionObject connected);
        context.Temps.Add(connected);
        return SelectComponentAreas(connected, tool);
    }

    private static int RectangleSide(double radius)
    {
        if (!double.IsFinite(radius) || radius > 255)
            throw new ArgumentException("矩形结构元半径应在 0～255 像素。");
        return 2 * (int)Math.Floor(radius) + 1;
    }

    private static VisionObject SelectComponentAreas(VisionObject regions, VisionToolConfig tool)
    {
        bool defectTool = VisionToolCatalog.IsDefectTool(tool.Type);
        var (min, max) = defectTool
            ? ReadAreaRange(tool, "MinArea", "MaxArea", "单个面积", 0, 100000000)
            : (tool.GetDouble("MinArea", 0), tool.GetDouble("MaxArea", 100000000));
        if (defectTool)
        {
            if (max < 1)
            {
                VisionOps.GenEmptyObj(out VisionObject empty);
                return empty;
            }
            min = Math.Max(1, min);
        }
        VisionOps.SelectShape(regions, out VisionObject selected, "area", "and", min, max);
        return selected;
    }

    private static (double Min, double Max) ReadAreaRange(VisionToolConfig tool, string minKey, string maxKey,
        string label, double minDefault, double maxDefault)
    {
        double min = tool.GetDouble(minKey, minDefault), max = tool.GetDouble(maxKey, maxDefault);
        if (!double.IsFinite(min) || !double.IsFinite(max) || min < 0 || max < min)
            throw new ArgumentException($"{label}须非负，且下限不能大于上限。");
        return (min, max);
    }

    private ToolRunResult ExecuteCircle(VisionToolConfig tool, ToolContext context, VisionObject roi)
    {
        var selected = Segment(tool, context, roi);
        context.Temps.Add(selected);
        VisionOps.SelectShape(selected, out VisionObject circles, "circularity", "and", tool.GetDouble("MinCircularity", 0.45), 1);
        context.Temps.Add(circles);
        context.Binary = circles;
        VisionOps.CountObj(circles, out VisionValues countTuple);
        int count = countTuple.I;
        double area = RegionArea(circles, context);
        if (count == 0)
        {
            AddOverlay(context.Overlays, roi, "red", 2);
            return new ToolRunResult { ToolId = tool.Id, ToolName = tool.Name, ToolType = tool.Type, IsOk = false, Area = area, ValueText = "0 圆", Detail = "未找到符合圆度的目标" };
        }
        VisionOps.SmallestCircle(circles, out VisionValues rows, out VisionValues columns, out VisionValues radii);
        VisionOps.GenCircle(out VisionObject contours, rows, columns, radii);
        context.Temps.Add(contours);
        double minRadius = tool.GetDouble("MinRadius", 0), maxRadius = tool.GetDouble("MaxRadius", 100000);
        int expected = tool.GetInt("ExpectedCount", 1);
        bool ok = count == expected && radii.DArr.All(r => r >= minRadius && r <= maxRadius);
        AddOverlay(context.Overlays, contours, ok ? "cyan" : "red", 4);
        return new ToolRunResult { ToolId = tool.Id, ToolName = tool.Name, ToolType = tool.Type, IsOk = ok, Area = area, ContourCount = count, CenterRow = rows[0].D, CenterColumn = columns[0].D, RadiusPx = radii[0].D, ValueText = $"{count} 圆 / R={radii[0].D:F2}px", Detail = ok ? "圆特征合格" : $"数量 {count}/{expected} 或半径超出 [{minRadius},{maxRadius}]" };
    }

    private ToolRunResult ExecuteAngle(VisionToolConfig tool, ToolContext context)
    {
        var (line1, line2, error) = FindMeasurements(tool, context.Results);
        if (line1 is null || line2 is null)
            return new ToolRunResult { ToolId = tool.Id, ToolName = tool.Name, ToolType = tool.Type, IsOk = false, MissingPrerequisites = true, Detail = error!, ValueText = "NO_LINES" };
        double delta = Math.Abs(line1.Angle - line2.Angle) % 180;
        double expected = tool.GetDouble("ExpectedAngle", 90), tolerance = tool.GetDouble("AngleTolerance", 5);
        delta = expected <= 90 ? Math.Min(delta, 180 - delta) : Math.Max(delta, 180 - delta);
        bool ok = Math.Abs(delta - expected) <= tolerance;
        return new ToolRunResult { ToolId = tool.Id, ToolName = tool.Name, ToolType = tool.Type, IsOk = ok, Angle = delta, ValueText = $"{delta:F2}°", Detail = ok ? "两线夹角合格" : $"夹角 {delta:F2}°，期望 {expected}±{tolerance}" };
    }

    private ToolRunResult ExecuteCharacters(VisionToolConfig tool, ToolContext context, VisionObject roi)
    {
        double minimum = tool.GetDouble("OcrMinConfidence", 0.75);
        if (!double.IsFinite(minimum) || minimum < 0 || minimum > 1)
            throw new ArgumentException("字符最低置信度应在 0～1 之间。");
        string processing = tool.GetString("OcrProcessing", "Gray");
        int threshold = tool.GetInt("OcrThreshold", 128);
        if (processing == "FixedBinary" && threshold is < 0 or > 255)
            throw new ArgumentException("字符固定阈值应在 0～255 之间。");
        string layout = tool.GetString("OcrLayout", "Line");
        using var crop = CropCharacters(tool, context, roi);
        var prepared = new OcrImage(crop, tool.GetString("OcrPolarity", "Auto"), processing, threshold);
        var recognized = _ocr.Read(prepared, layout);
        int count = recognized.Text.EnumerateRunes().Count(r => !Rune.IsWhiteSpace(r));
        int expectedCount = tool.GetInt("ExpectedCount", 0);
        string expectedText = tool.GetString("ExpectedText");
        bool ignoreWhitespace = tool.GetBool("OcrIgnoreWhitespace", true);
        var comparison = tool.GetBool("OcrIgnoreCase", false) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        bool matches = string.IsNullOrWhiteSpace(expectedText)
            || string.Equals(Normalize(recognized.Text), Normalize(expectedText), comparison);
        var issues = new List<string>();
        if (count == 0) issues.Add("未识别到字符，请核对 ROI 与文字颜色");
        else
        {
            if (recognized.Ambiguous) issues.Add("单字与其他字形过于相似");
            if (!double.IsFinite(recognized.Confidence)) issues.Add("OCR 置信度无效");
            else if (recognized.Confidence < minimum) issues.Add($"置信度 {recognized.Confidence:P1} 低于 {minimum:P0}");
            if (!matches) issues.Add($"字符与期望「{expectedText}」不一致");
            if (expectedCount > 0 && count != expectedCount) issues.Add($"识别 {count} 字，期望 {expectedCount} 字");
        }
        bool ok = issues.Count == 0;
        AddOverlay(context.Overlays, roi, ok ? "cyan" : "red", 2);
        return new ToolRunResult
        {
            ToolId = tool.Id, ToolName = tool.Name, ToolType = tool.Type, IsOk = ok,
            ContourCount = count, Score = recognized.Confidence, ValueText = recognized.Text,
            Detail = ok ? $"识别 {count} 字，置信度 {recognized.Confidence:P1}"
                + (string.IsNullOrWhiteSpace(expectedText) ? "" : "，字符与期望一致") : string.Join("；", issues)
        };

        string Normalize(string value)
        {
            value = value.Normalize(NormalizationForm.FormC).Replace("\r\n", "\n").Replace('\r', '\n');
            return ignoreWhitespace ? string.Concat(value.Where(c => !char.IsWhiteSpace(c))) : value;
        }
    }

    private static VisionObject CropCharacters(VisionToolConfig tool, ToolContext context, VisionObject roi)
    {
        // 小号文字的细笔画容易在相机默认中值滤波中消失。
        using var gray = tool.GetBool("OcrUseCameraPreprocess", false) ? null : CopyRawOcrChannel(context.Input);
        var source = gray ?? context.Gray;
        if (!tool.Roi.Enabled)
        {
            VisionOps.CopyObj(source, out VisionObject image, 1, 1);
            return image;
        }
        var geometry = GetRoiGeometry(tool, context);
        if (Math.Abs(geometry.AngleRad) < 0.001)
        {
            VisionOps.SmallestRectangle1(roi, out VisionValues top, out VisionValues left, out VisionValues bottom, out VisionValues right);
            using (top)
            using (left)
            using (bottom)
            using (right)
            {
                int row1 = Math.Max(0, top.I), col1 = Math.Max(0, left.I);
                int row2 = Math.Min(context.Height - 1, bottom.I), col2 = Math.Min(context.Width - 1, right.I);
                if (row2 - row1 < 3 || col2 - col1 < 3) throw new ArgumentException("请在图像内重新框选字符 ROI。");
                VisionOps.CropRectangle1(source, out VisionObject clipped, row1, col1, row2, col2);
                return clipped;
            }
        }

        double halfWidth = Math.Max(1, tool.Roi.Width / 2), halfHeight = Math.Max(1, tool.Roi.Height / 2);
        double c = Math.Abs(Math.Cos(geometry.AngleRad)), s = Math.Abs(Math.Sin(geometry.AngleRad));
        double colExtent = c * halfWidth + s * halfHeight, rowExtent = s * halfWidth + c * halfHeight;
        if (geometry.CenterRow < rowExtent || geometry.CenterRow + rowExtent >= context.Height
            || geometry.CenterColumn < colExtent || geometry.CenterColumn + colExtent >= context.Width)
            throw new ArgumentException("旋转后的字符 ROI 超出图像，请缩小框选范围。");
        VisionOps.CropRectangle2(source, out VisionObject rotated, geometry.CenterRow, geometry.CenterColumn,
            geometry.AngleRad, halfWidth, halfHeight, "true", "bilinear");
        return rotated;
    }

    private static VisionObject CopyRawOcrChannel(VisionObject input)
    {
        VisionOps.CountChannels(input, out VisionValues channels);
        using (channels)
        {
            if (channels.I == 3)
            {
                VisionOps.Rgb1ToGray(input, out VisionObject gray);
                return gray;
            }
            VisionOps.AccessChannel(input, out VisionObject mono, 1);
            return mono;
        }
    }

    private ToolRunResult ExecuteGray(VisionToolConfig tool, ToolContext context, VisionObject roi)
    {
        VisionOps.Intensity(roi, context.Gray, out VisionValues mean, out VisionValues deviation);
        double value = mean.Length > 0 ? mean.D : 0, dev = deviation.Length > 0 ? deviation.D : 0;
        bool meanOk = value >= tool.GetDouble("MinMean", 0) && value <= tool.GetDouble("MaxMean", 255);
        bool deviationOk = dev <= tool.GetDouble("MaxDeviation", 255);
        bool average = tool.Type == "MeanValue";
        bool valid = mean.Length > 0 && deviation.Length > 0;
        bool passed = valid && (average ? meanOk : deviationOk);
        return new ToolRunResult
        {
            ToolId = tool.Id, ToolName = tool.Name, ToolType = tool.Type, IsOk = passed, IsUndetected = !valid,
            Score = average ? value : dev, MeanGray = average ? value : 0, GrayDeviation = average ? 0 : dev,
            ValueText = !valid ? "未检" : average ? $"均值 {value:F2}" : $"σ {dev:F2}",
            Detail = !valid ? "区域内没有有效像素" : passed ? "灰度合格" : average ? "平均灰度超限" : "标准差超限"
        };
    }

    private ToolRunResult ExecuteDataCode(VisionToolConfig tool, ToolContext context, VisionObject roi)
    {
        VisionOps.ReduceDomain(context.Gray, roi, out VisionObject reduced);
        context.Temps.Add(reduced);
        string text = WorkflowCodeReader.ReadSymbols(reduced, tool.GetString("CodeType", "QR Code"), "", out var symbols);
        using (symbols)
        {
            string expected = tool.GetString("ExpectedCode");
            bool found = !string.IsNullOrWhiteSpace(text);
            bool ok = found && (string.IsNullOrWhiteSpace(expected) || text == expected);
            if (found) AddOverlay(context.Overlays, symbols, ok ? "cyan" : "red", 4);
            return new ToolRunResult
            {
                ToolId = tool.Id, ToolName = tool.Name, ToolType = tool.Type, IsOk = ok,
                ValueText = text, Detail = ok ? "识码成功" : !found ? "未识别到码" : "码值不一致"
            };
        }
    }

    private ToolRunResult ExecuteDistance(VisionToolConfig tool, ToolContext context)
    {
        var (p1, p2, error) = FindMeasurements(tool, context.Results);
        if (p1 is null || p2 is null)
            return new ToolRunResult { ToolId = tool.Id, ToolName = tool.Name, ToolType = tool.Type, IsOk = false, MissingPrerequisites = true, Detail = error!, ValueText = "NO_FEATURE" };
        string mode = tool.GetString("DistanceMode", "PointPoint").Trim();
        bool pointLine = string.Equals(mode, "PointLine", StringComparison.OrdinalIgnoreCase);
        if (!pointLine && !string.Equals(mode, "PointPoint", StringComparison.OrdinalIgnoreCase)) return new ToolRunResult { ToolId = tool.Id, ToolName = tool.Name, ToolType = tool.Type, IsOk = false, MissingPrerequisites = true, Detail = "测量模式必须为 PointPoint 或 PointLine" };
        if (pointLine && p2.ToolType != "FindLine") return new ToolRunResult { ToolId = tool.Id, ToolName = tool.Name, ToolType = tool.Type, IsOk = false, MissingPrerequisites = true, Detail = "点线测量的特征工具2必须是找线工具" };
        double radians = pointLine ? p2.Angle * Math.PI / 180 : 0;
        double along = pointLine ? (p1.CenterRow - p2.CenterRow) * Math.Sin(radians) + (p1.CenterColumn - p2.CenterColumn) * Math.Cos(radians) : 0;
        double endRow = pointLine ? p2.CenterRow + along * Math.Sin(radians) : p2.CenterRow;
        double endColumn = pointLine ? p2.CenterColumn + along * Math.Cos(radians) : p2.CenterColumn;
        double distance = Math.Sqrt(Math.Pow(p1.CenterRow - endRow, 2) + Math.Pow(p1.CenterColumn - endColumn, 2));
        double min = tool.GetDouble("MinDistance", 0), max = tool.GetDouble("MaxDistance", 100000);
        bool ok = distance >= min && distance <= max;
        VisionOps.GenContourPolygonXld(out VisionObject line, new VisionValues(p1.CenterRow, endRow), new VisionValues(p1.CenterColumn, endColumn));
        context.Temps.Add(line);
        AddOverlay(context.Overlays, line, ok ? "cyan" : "red", 2);
        return new ToolRunResult { ToolId = tool.Id, ToolName = tool.Name, ToolType = tool.Type, IsOk = ok, DistancePx = distance, ValueText = $"{distance:F2}px", Detail = ok ? "特征间距合格" : $"间距 {distance:F2} 超限" };
    }

    private static VisionObject CreateFixedRoi(RoiSettings roi, int width, int height, List<VisionObject> temps)
    {
        if (!roi.Enabled)
        {
            VisionOps.GenRectangle1(out VisionObject full, 0, 0, height - 1, width - 1);
            temps.Add(full);
            return full;
        }
        double r1 = Math.Clamp(Math.Min(roi.Row1, roi.Row2), 0, height - 1);
        double r2 = Math.Clamp(Math.Max(roi.Row1, roi.Row2), r1, height - 1);
        double c1 = Math.Clamp(Math.Min(roi.Column1, roi.Column2), 0, width - 1);
        double c2 = Math.Clamp(Math.Max(roi.Column1, roi.Column2), c1, width - 1);
        VisionOps.GenRectangle1(out VisionObject region, r1, c1, r2, c2);
        temps.Add(region);
        return region;
    }

    private static VisionObject CreateToolRoi(VisionToolConfig tool, ToolContext context)
    {
        if (!tool.Roi.Enabled)
        {
            VisionOps.GetDomain(context.Gray, out VisionObject domain);
            return domain;
        }
        var geometry = GetRoiGeometry(tool, context);
        VisionOps.GenRectangle2(out VisionObject region, geometry.CenterRow, geometry.CenterColumn, geometry.AngleRad,
            Math.Max(1, tool.Roi.Width / 2), Math.Max(1, tool.Roi.Height / 2));
        return region;
    }

    private static RoiGeometry GetRoiGeometry(VisionToolConfig tool, ToolContext context) =>
        GetRoiGeometry(tool, context.Camera.Template, context.Match is { Found: true } match ? (match.Row, match.Column, match.Angle) : null);

    internal static RoiGeometry GetRoiGeometry(VisionToolConfig tool, TemplateConfig template,
        (double Row, double Column, double AngleRad)? pose)
    {
        double row = tool.Roi.CenterRow, column = tool.Roi.CenterColumn;
        double angle = tool.Roi.Angle;
        if (tool.UseTemplateAlignment && pose is { } match)
        {
            // 优先使用绘制 ROI 时的位姿，直接在训练图上画框时以模板原点为基准。
            double referenceRow, referenceColumn, referenceAngle;
            if (tool.HasReferencePose)
            {
                referenceRow = tool.ReferencePoseRow;
                referenceColumn = tool.ReferencePoseColumn;
                referenceAngle = tool.ReferencePoseAngle;
            }
            else
            {
                referenceRow = template.ReferenceRow;
                referenceColumn = template.ReferenceColumn;
                referenceAngle = 0;
            }
            VisionOps.VectorAngleToRigid(referenceRow, referenceColumn, referenceAngle,
                match.Row, match.Column, match.AngleRad, out VisionValues matrix);
            using (matrix)
            {
                VisionOps.AffineTransPixel(matrix, row, column, out VisionValues transformedRow, out VisionValues transformedColumn);
                using (transformedRow)
                using (transformedColumn)
                {
                    row = transformedRow.D;
                    column = transformedColumn.D;
                }
            }
            angle += (match.AngleRad - referenceAngle) * 180 / Math.PI;
        }
        return new RoiGeometry(row, column, angle * Math.PI / 180);
    }

    internal static VisionObject CreateDisplayChannel(VisionObject input, ChannelPreviewChoice choice)
    {
        var temps = new List<VisionObject>();
        try
        {
            var channel = ExtractChannel(input, choice.Channel, choice.Red, choice.Green, choice.Blue, true, temps);
            VisionOps.CopyObj(channel, out VisionObject display, 1, 1);
            return display;
        }
        finally { foreach (var item in temps) item.Dispose(); }
    }

    private static VisionObject ExtractChannel(VisionObject input, string channel, double weightR, double weightG, double weightB,
        bool validateUnsigned, List<VisionObject> temps)
    {
        VisionOps.CountChannels(input, out VisionValues channels);
        using (channels)
        {
            VisionObject current;
            if (channels.I < 3)
                VisionOps.CopyObj(input, out current, 1, 1);
            else if (channel is "R" or "G" or "B")
                VisionOps.AccessChannel(input, out current, channel == "R" ? 1 : channel == "G" ? 2 : 3);
            else if (channel is "Custom" or "SignedCustom")
                current = MixRgb(input, channel == "SignedCustom", weightR, weightG, weightB, validateUnsigned, temps);
            else
                VisionOps.Rgb1ToGray(input, out current);
            temps.Add(current);
            return current;
        }
    }

    private static VisionObject MixRgb(VisionObject input, bool signed, double weightR, double weightG, double weightB,
        bool validateUnsigned, List<VisionObject> temps)
    {
        double sum = signed ? Math.Abs(weightR) + Math.Abs(weightG) + Math.Abs(weightB) : weightR + weightG + weightB;
        if (!signed && validateUnsigned && (weightR < 0 || weightG < 0 || weightB < 0 || !double.IsFinite(sum) || sum == 0))
            throw new ArgumentException("自定义 RGB 权重须非负且至少一项大于 0。");
        if (signed && (!double.IsFinite(sum) || sum == 0))
            throw new ArgumentException("RGB 差分权重须为有限数值，且不能全为 0。");
        if (sum <= 0) sum = 1;
        // 将正负权重可能产生的最低值映射到 0，最高值映射到 255。
        double bias = signed ? -255 * ((Math.Min(0, weightR) + Math.Min(0, weightG) + Math.Min(0, weightB)) / sum) : 0;
        VisionOps.Decompose3(input, out VisionObject red, out VisionObject green, out VisionObject blue);
        temps.Add(red); temps.Add(green); temps.Add(blue);
        var scaledRed = ScaleChannel(red, weightR / sum, bias);
        var scaledGreen = ScaleChannel(green, weightG / sum, 0);
        var scaledBlue = ScaleChannel(blue, weightB / sum, 0);
        VisionOps.AddImage(scaledRed, scaledGreen, out VisionObject rg, 1, 0);
        temps.Add(rg);
        VisionOps.AddImage(rg, scaledBlue, out VisionObject weighted, 1, 0);
        temps.Add(weighted);
        VisionOps.ConvertImageType(weighted, out VisionObject byteWeighted, "byte");
        return byteWeighted;

        VisionObject ScaleChannel(VisionObject source, double factor, double offset)
        {
            VisionOps.ConvertImageType(source, out VisionObject real, "real");
            using (real)
            {
                VisionOps.ScaleImage(real, out VisionObject scaled, factor, offset);
                temps.Add(scaled);
                return scaled;
            }
        }
    }

    private static VisionObject PrepareImage(VisionObject input, CameraProfile camera, List<VisionObject> temps, VisionToolConfig? defectTool = null)
    {
        var settings = camera.Preprocess;
        string requested = defectTool?.GetString("DefectChannel", "Camera") ?? "Camera";
        string channel = requested == "Camera" ? settings.Channel : requested;
        bool customTool = requested is "Custom" or "SignedCustom" && defectTool is not null;
        var (red, green, blue) = customTool
            ? (defectTool!.GetDouble("DefectRedWeight", .299), defectTool.GetDouble("DefectGreenWeight", .587), defectTool.GetDouble("DefectBlueWeight", .114))
            : (settings.RedWeight, settings.GreenWeight, settings.BlueWeight);
        var current = ExtractChannel(input, channel, red, green, blue, customTool, temps);
        if (defectTool is not null && !defectTool.GetBool("DefectUseCameraPreprocess", true)) return current;
        if (camera.Preprocess.UseMedian)
        {
            VisionOps.MedianImage(current, out VisionObject median, "circle", camera.Preprocess.MedianRadius, "mirrored");
            temps.Add(median);
            current = median;
        }
        int gauss = camera.Preprocess.GaussSize;
        if (gauss >= 3)
        {
            VisionOps.GaussFilter(current, out VisionObject filtered, gauss % 2 == 0 ? gauss + 1 : gauss);
            temps.Add(filtered);
            current = filtered;
        }
        if (camera.Preprocess.UseMean)
        {
            VisionOps.MeanImage(current, out VisionObject mean, camera.Preprocess.MeanMask, camera.Preprocess.MeanMask);
            temps.Add(mean);
            current = mean;
        }
        if (camera.Preprocess.UseEmphasize)
        {
            VisionOps.Emphasize(current, out VisionObject emphasized, camera.Preprocess.EmphasizeMask, camera.Preprocess.EmphasizeMask, camera.Preprocess.EmphasizeFactor);
            temps.Add(emphasized);
            current = emphasized;
        }
        if (Math.Abs(camera.Preprocess.Contrast - 1) > 0.001 || Math.Abs(camera.Preprocess.Brightness) > 0.001)
        {
            VisionOps.ScaleImage(current, out VisionObject scaled, camera.Preprocess.Contrast, camera.Preprocess.Brightness);
            temps.Add(scaled);
            current = scaled;
        }
        return current;
    }

    private static void AddOverlay(List<DisplayOverlay> overlays, VisionObject obj, string color, int width, string drawMode = "margin",
        MatchDrawing? projection=null)
    {
        VisionOps.CopyObj(obj, out VisionObject copy, 1, -1);
        overlays.Add(new DisplayOverlay { Object = copy, Color = color, LineWidth = width, DrawMode = drawMode, Projection=projection });
    }

    private static double RegionArea(VisionObject region, ToolContext context)
    {
        VisionOps.CountObj(region, out VisionValues count);
        if (count.I == 0) return 0;
        VisionOps.AreaCenter(region, out VisionValues area, out _, out _);
        return area.Length > 0 ? area.TupleSum().D : 0;
    }

    public void Dispose()
    {
        lock (_sampleModels) _sampleModels.Clear();
        _ai.Dispose();
        _ocr.Dispose();
        lock (_shapeModels)
        {
            foreach (var model in _shapeModels.Values) { try { model.Dispose(); } catch { } }
            _shapeModels.Clear();
        }
        lock (_referenceImages)
        {
            foreach (var entry in _referenceImages) entry.Dispose();
            _referenceImages.Clear();
        }
    }

    private readonly record struct ReferenceCacheKey(string Path, int Mask, string Channel,
        (double Red, double Green, double Blue) Weights,
        (bool Median, int MedianRadius, int Gauss, bool Mean, int MeanMask, bool Emphasize,
            int EmphasizeMask, double Factor, double Contrast, double Brightness) Preprocess);

    private sealed record ReferenceCacheEntry(ReferenceCacheKey Key, (DateTime Modified, DateTime Created, long Size) Stamp,
        VisionObject Reference, VisionObject? Low, VisionObject? High) : IDisposable
    {
        public void Dispose()
        {
            Reference.Dispose();
            Low?.Dispose();
            High?.Dispose();
        }
    }

    private sealed class ToolContext
    {
        public required CameraProfile Camera { get; init; }
        public required VisionObject Input { get; init; }
        public required VisionObject Gray { get; set; }
        public required int Width { get; init; }
        public required int Height { get; init; }
        public required List<VisionObject> Temps { get; init; }
        public required List<DisplayOverlay> Overlays { get; init; }
        public required List<ToolRunResult> Results { get; init; }
        public TemplateMatch? Match { get; set; }
        public VisionObject? Binary { get; set; }
        public VisionObject? DefectInput { get; set; }
        public string SampleInfo { get; set; } = "";
    }

    private sealed class TemplateMatch
    {
        public bool Found { get; init; }
        public int Count { get; init; }
        public double Row { get; init; }
        public double Column { get; init; }
        public double Angle { get; init; }
        public double Score { get; init; }
    }

    internal sealed record RoiGeometry(double CenterRow, double CenterColumn, double AngleRad);
}
