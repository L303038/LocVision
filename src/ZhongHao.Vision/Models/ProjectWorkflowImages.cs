using LocVision.Imaging;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Models;

// Native objects are borrowed and remain valid only during the synchronous preview callback.
// ToRawTransform maps the node's image coordinates to the acquisition's coordinates, or is null for identity.
internal sealed record ProjectImageUpdate(string FlowId, string FlowName, string NodeId, string NodeName,
    string Source, InspectionFrame Frame, VisionObject? RawImage, VisionObject? ExtractedRegionImage, VisionObject? OverlayImage = null,
    Guid AcquisitionId = default, double[]? ToRawTransform = null, string CameraId = "",
    string PositionId = "", bool IsIgnore = false, PositionReading? Position = null,
    FlowNodeKind? Kind = null, long StepId = 0, FlowJudgement? Outcome = null, string Detail = "");

internal sealed record WorkflowRunImageInput(string CameraId, string Path);
