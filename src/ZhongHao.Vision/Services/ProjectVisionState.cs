using LocVision.Imaging;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

internal sealed class ProjectVisionState(bool keepRawForPreview,bool saveMarks) : IDisposable
{
    public VisionObject? Image { get; private set; }
    public VisionObject? RawImage { get; private set; }
    public VisionObject? OverlayBase { get; private set; }
    public Guid AcquisitionId { get; private set; }
    public Guid SpaceId { get; private set; }
    public double[]? ToRawTransform { get; private set; }
    public string CameraId { get; private set; } = string.Empty;
    public string SourceName { get; private set; } = string.Empty;
    public int? FileIndex { get; private set; }
    public ToolRunResult? Pose { get; set; }
    public PositionReading? MatchedLocation { get; set; }
    public bool IsCorrected { get; private set; }
    public bool IsTemporary { get; private set; }
    public double ExposureUs { get; private set; }
    public Dictionary<string, ToolRunResult> Features { get; } = new(StringComparer.Ordinal);
    public PointSegmentation? Segmentation { get; set; }
    public PrecisionInspection.CircleReference? Circle { get; set; }
    internal string PositionId { get; private set; } = "";
    internal PositionReading? Location { get; private set; }
    internal bool Named => PositionId.Length!=0;

    internal ProjectVisionState Fork(string id,VisionObject input,PositionReading? location,ToolRunResult? pose)
    {
        var branch=new ProjectVisionState(true,saveMarks)
        {
            AcquisitionId=AcquisitionId,SpaceId=AcquisitionId,CameraId=CameraId,SourceName=SourceName,
            FileIndex=FileIndex,IsTemporary=IsTemporary,ExposureUs=ExposureUs,PositionId=id,Location=location,Pose=pose
        };
        try
        {
            branch.RawImage=(RawImage ?? throw new InvalidOperationException("本次采集未保留原图。")).CopyObj(1,1);
            if(location==null) branch.Image=input.CopyObj(1,1);
            else
            {
                var aligned=WorkflowInspectionEngine.CorrectProjectImage(input,location.Reference,location.Current,out var mapping,location.IsFeature);
                branch.Correct(aligned,mapping);
                if(pose!=null) branch.Features[pose.ToolId]=pose;
            }
            return branch;
        }
        catch { branch.Dispose(); throw; }
    }

    private WorkflowImageMarks? _marks;
    private bool _segmentationMarks;
    private int _maskColor;

    public void ClearMarks()
    {
        _marks?.Dispose();
        _marks = null;
        _segmentationMarks = false;
    }

    public void Remember(FlowNode node,InspectionFrame frame)
    {
        if (!saveMarks || node.Kind==FlowNodeKind.SaveInspectionView) return;
        var family = SplitFlowTools.Family(node.Kind);
        if (family is FlowNodeKind.ImageStatistics or FlowNodeKind.SaveImage) return;
        ClearMarks();
        if (Segmentation!=null && ProjectWorkflowPointTools.IsVision(node.Kind)
            && family is not (FlowNodeKind.PointRegion or FlowNodeKind.RegionCrop or FlowNodeKind.Read2DCode))
        {
            _segmentationMarks = true;
            return;
        }
        if (frame.Original==null || family==FlowNodeKind.ImageSource) return;
        bool binary=family is FlowNodeKind.ImageThreshold or FlowNodeKind.ImageMorphology;
        _maskColor=node.Kind==FlowNodeKind.IgnoreRegion ? 7 : node.Kind==FlowNodeKind.DetectionRegion ? 0 : 2;
        var mask=binary ? frame.Original : frame.HasExtractedRegionMask ? frame.Binary : null;
        if (mask!=null || frame.Overlays.Count>0)
            _marks=new WorkflowImageMarks(binary ? OverlayBase ?? frame.Original : frame.Original,mask,frame.Overlays);
    }

    public VisionObject RenderMarks(VisionObject image)
    {
        var raw=Named && IsCorrected ? RawImage : null;
        var map=raw==null ? null : ToRawTransform;
        if (_marks!=null) return _marks.Render(raw,map,_maskColor);
        if (!_segmentationMarks || Segmentation==null)
            throw new InvalidOperationException("本帧没有可保存的标记。请先完成找线、区域提取、几何测量或检测。");
        using var mask=Segmentation.SelectedMask();
        using var highlighted=Segmentation.Mask(rejectedOnly:true);
        return ProjectImageLayerComposer.Compose(raw ?? image,[new(mask,true,map,2),new(highlighted,true,map,7)]);
    }

    public void ClearSegmentation()
    {
        Segmentation?.Dispose();
        Segmentation = null;
    }

    public void SetSource(VisionObject image, string cameraId, string sourceName, int? fileIndex, bool isTemporary, double exposureUs)
    {
        Circle = null;
        Image = image;
        RawImage = keepRawForPreview ? image : null;
        SpaceId = AcquisitionId = Guid.NewGuid();
        ToRawTransform = null;
        CameraId = cameraId;
        SourceName = sourceName;
        FileIndex = fileIndex;
        IsTemporary = isTemporary;
        ExposureUs = exposureUs;
    }

    public void RetainSource(VisionObject image, string cameraId, string sourceName, int? fileIndex, bool isTemporary, double exposureUs)
    {
        VisionOps.CopyObj(image, out VisionObject retained, 1, 1);
        SetSource(retained, cameraId, sourceName, fileIndex, isTemporary, exposureUs);
    }

    public void Correct(VisionObject image, double[] toRawTransform)
    {
        ReplacePreprocessed(image, FlowNodeKind.PositionCorrection);
        SpaceId = Guid.NewGuid();
        IsCorrected = true;
        ToRawTransform = toRawTransform;
    }

    public void ReplacePreprocessed(VisionObject image, FlowNodeKind kind)
    {
        Circle = null;
        ClearSegmentation();
        if (keepRawForPreview && kind is (FlowNodeKind.ImageThreshold or FlowNodeKind.ImageMorphology))
            OverlayBase ??= Image;
        else
        {
            ClearOverlayBase();
            if (keepRawForPreview && kind == FlowNodeKind.ImageCrop) OverlayBase = Image;
        }
        if (!ReferenceEquals(Image, RawImage) && !ReferenceEquals(Image, OverlayBase)) Image?.Dispose();
        Image = image;
        Features.Clear();
    }

    public void Reset()
    {
        ClearMarks();
        Circle = null;
        ClearSegmentation();
        ClearOverlayBase();
        if (!ReferenceEquals(Image, RawImage)) Image?.Dispose();
        RawImage?.Dispose();
        Image = null;
        RawImage = null;
        SpaceId = AcquisitionId = Guid.Empty;
        ToRawTransform = null;
        CameraId = string.Empty;
        SourceName = string.Empty;
        FileIndex = null;
        Pose = null;
        MatchedLocation=null;
        IsCorrected = false;
        IsTemporary = false;
        ExposureUs = 0;
        Features.Clear();
    }

    public void Dispose() => Reset();

    private void ClearOverlayBase()
    {
        if (!ReferenceEquals(OverlayBase, Image) && !ReferenceEquals(OverlayBase, RawImage)) OverlayBase?.Dispose();
        OverlayBase = null;
    }
}
