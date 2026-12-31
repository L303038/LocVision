namespace ZhongHao.Vision.Models;

internal sealed record ChannelPreviewChoice(string Id, string Label, string Channel, double Red = 0, double Green = 0, double Blue = 0)
{
    internal const string ResultId = "result";

    private static readonly ChannelPreviewChoice[] Standard =
    [
        new(ResultId, "检测结果", ""),
        new("gray", "灰度", "Gray"),
        new("red", "红色 R", "R"),
        new("green", "绿色 G", "G"),
        new("blue", "蓝色 B", "B")
    ];

    internal static IEnumerable<ChannelPreviewChoice> ForCamera(CameraProfile camera)
    {
        foreach (var choice in Standard) yield return choice;

        var settings = camera.Preprocess;
        var cameraChoice = Custom("camera-custom", "相机", settings.Channel,
            settings.RedWeight, settings.GreenWeight, settings.BlueWeight);
        if (cameraChoice is not null) yield return cameraChoice;

        foreach (var tool in camera.Tools.Where(t => VisionToolCatalog.UsesDefectChannel(t.Type)))
        {
            var choice = Custom($"tool:{tool.Id}", tool.Name, tool.GetString("DefectChannel", "Camera"),
                tool.GetDouble("DefectRedWeight", .299), tool.GetDouble("DefectGreenWeight", .587),
                tool.GetDouble("DefectBlueWeight", .114));
            if (choice is not null) yield return choice;
        }
    }

    private static ChannelPreviewChoice? Custom(string id, string owner, string mode, double red, double green, double blue)
    {
        if (mode is not ("Custom" or "SignedCustom") && (red, green, blue) == (.299, .587, .114))
            return null;
        bool signed = mode == "SignedCustom" || (mode != "Custom" && (red < 0 || green < 0 || blue < 0));
        return new ChannelPreviewChoice(id, $"{owner} · {(signed ? "RGB 差分" : "自定义 RGB")}",
            signed ? "SignedCustom" : "Custom", red, green, blue);
    }
}
