using LocVision.Imaging;

namespace ZhongHao.Vision.Services;

internal sealed record ProjectImageLayer(VisionObject Image, bool IsRegion, double[]? ToRawTransform, int ColorIndex);

internal static partial class ProjectImageLayerComposer
{
    private const double ImageOpacity = 0.33;
    private const double RegionOpacity = 0.45;
    private static readonly (byte Red, byte Green, byte Blue)[] Palette =
    [
        (77, 233, 132), (255, 165, 59), (86, 207, 255), (251, 111, 167),
        (220, 232, 88), (177, 138, 255), (83, 237, 214), (255, 114, 86)
    ];

    internal static (byte Red, byte Green, byte Blue) GetRegionColor(int colorIndex) =>
        Palette[(int)((uint)colorIndex % (uint)Palette.Length)];

    // Copies and compositing touch display objects only. Callers continue to own all input objects.
    internal static VisionObject Compose(VisionObject raw, IReadOnlyList<ProjectImageLayer> layers)
    {
        if (layers.Count == 0) return raw.CopyObj(1, 1);
        var size = ImageSize(raw);
        VisionOps.GetDomain(raw, out VisionObject rawDomain);
        using var domain = rawDomain;
        var result = ToDisplayRgb(raw);
        try
        {
            // Keep colored regions visible above the processed-image layers.
            foreach (var layer in layers.OrderBy(layer => layer.IsRegion))
            {
                var next = layer.IsRegion
                    ? TintRegion(result, layer, domain, size)
                    : BlendImage(result, layer, domain, size);
                result.Dispose();
                result = next;
            }
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    private static VisionObject BlendImage(VisionObject background, ProjectImageLayer layer, VisionObject rawDomain, (int Width, int Height) size)
    {
        using var geometry = TransformedDomain(layer.Image, layer.ToRawTransform, rawDomain, size);
        if (!HasArea(geometry)) return background.CopyObj(1, 1);
        using var display = ToDisplayRgb(layer.Image);
        using var aligned = TransformImage(display, layer.ToRawTransform, size);
        VisionOps.ReduceDomain(aligned, geometry, out VisionObject imagePart);
        using var foreground = imagePart;
        VisionOps.ReduceDomain(background, geometry, out VisionObject basePart);
        using var original = basePart;
        VisionOps.ScaleImage(original, out VisionObject scaledBase, 1 - ImageOpacity, 0);
        using var weightedBase = scaledBase;
        VisionOps.ScaleImage(foreground, out VisionObject scaledLayer, ImageOpacity, 0);
        using var weightedLayer = scaledLayer;
        VisionOps.AddImage(weightedBase, weightedLayer, out VisionObject mixed, 1, 0);
        using var patch = mixed;
        VisionOps.PaintGray(patch, background, out VisionObject result);
        return result;
    }

    private static VisionObject TintRegion(VisionObject background, ProjectImageLayer layer, VisionObject rawDomain, (int Width, int Height) size)
    {
        VisionOps.Threshold(layer.Image, out VisionObject foreground, 1, 255);
        using var mask = foreground;
        using var geometry = TransformRegion(mask, ImageSize(layer.Image), layer.ToRawTransform, rawDomain, size);
        if (!HasArea(geometry)) return background.CopyObj(1, 1);
        VisionOps.ReduceDomain(background, geometry, out VisionObject basePart);
        using var selected = basePart;
        VisionOps.Decompose3(selected, out VisionObject r, out VisionObject g, out VisionObject b);
        using var red = r;
        using var green = g;
        using var blue = b;
        var color = GetRegionColor(layer.ColorIndex);
        using var tintedRed = Tint(red, color.Red);
        using var tintedGreen = Tint(green, color.Green);
        using var tintedBlue = Tint(blue, color.Blue);
        VisionOps.Compose3(tintedRed, tintedGreen, tintedBlue, out VisionObject tinted);
        using var patch = tinted;
        VisionOps.PaintGray(patch, background, out VisionObject result);
        return result;

        static VisionObject Tint(VisionObject plane, byte component)
        {
            VisionOps.ScaleImage(plane, out VisionObject result, 1 - RegionOpacity, component * RegionOpacity);
            return result;
        }
    }

    private static VisionObject TransformedDomain(VisionObject image, double[]? transform, VisionObject rawDomain, (int Width, int Height) size)
    {
        VisionOps.GetDomain(image, out VisionObject workingDomain);
        using var domain = workingDomain;
        return TransformRegion(domain, ImageSize(image), transform, rawDomain, size);
    }

    private static VisionObject TransformRegion(VisionObject region, (int Width, int Height) layerSize,
        double[]? transform, VisionObject rawDomain, (int Width, int Height) size)
    {
        if (transform is null)
        {
            if (layerSize != size) throw new ArgumentException("图层尺寸与原图不一致，缺少坐标变换。");
            VisionOps.Intersection(region, rawDomain, out VisionObject intersection);
            return intersection;
        }

        // Warp both the layer and its validity mask on the same pixel grid. This excludes the padded area
        // after alignment and avoids interpolating the original image through a cropped/invalid boundary.
        VisionOps.RegionToBin(region, out VisionObject mask, 255, 0, layerSize.Width, layerSize.Height);
        using var binary = mask;
        using var aligned = TransformImage(binary, transform, size);
        VisionOps.Threshold(aligned, out VisionObject warped, 128, 255);
        using var targetRegion = warped;
        VisionOps.Intersection(targetRegion, rawDomain, out VisionObject result);
        return result;
    }

    private static VisionObject TransformImage(VisionObject image, double[]? transform, (int Width, int Height) size)
    {
        if (transform is null) return image.CopyObj(1, 1);
        if (transform.Length != 6 || !transform.All(double.IsFinite))
            throw new ArgumentException("图层到原图的坐标变换无效。");
        using var matrix = new VisionValues(transform);
        VisionOps.AffineTransImageSize(image, out VisionObject aligned, matrix, "nearest_neighbor", size.Width, size.Height);
        return aligned;
    }

    internal static VisionObject ToDisplayRgb(VisionObject image)
    {
        VisionOps.CountChannels(image, out VisionValues channels);
        using var count = channels;
        using var bytes = ToDisplayByte(image);
        if (count.I == 3) return bytes.CopyObj(1, 1);
        if (count.I == 1)
        {
            VisionOps.Compose3(bytes, bytes, bytes, out VisionObject grayRgb);
            return grayRgb;
        }
        if (count.I > 3)
        {
            VisionOps.AccessChannel(bytes, out VisionObject r, 1);
            using var red = r;
            VisionOps.AccessChannel(bytes, out VisionObject g, 2);
            using var green = g;
            VisionOps.AccessChannel(bytes, out VisionObject b, 3);
            using var blue = b;
            VisionOps.Compose3(red, green, blue, out VisionObject color);
            return color;
        }
        VisionOps.AccessChannel(bytes, out VisionObject first, 1);
        using var plane = first;
        VisionOps.Compose3(plane, plane, plane, out VisionObject result);
        return result;
    }

    private static VisionObject ToDisplayByte(VisionObject image)
    {
        VisionOps.GetImageType(image, out VisionValues imageType);
        using var type = imageType;
        if (type.S == "byte") return image.CopyObj(1, 1);
        if (type.S is "real" or "int2" or "uint2" or "int4" or "int8")
        {
            VisionOps.ScaleImageMax(image, out VisionObject scaled);
            return scaled;
        }
        VisionOps.ConvertImageType(image, out VisionObject bytes, "byte");
        return bytes;
    }

    private static bool HasArea(VisionObject region)
    {
        VisionOps.AreaCenter(region, out VisionValues area, out VisionValues row, out VisionValues column);
        using (area)
        using (row)
        using (column)
            return area.Length != 0 && area.D > 0;
    }

    private static (int Width, int Height) ImageSize(VisionObject image)
    {
        VisionOps.GetImageSize(image, out VisionValues width, out VisionValues height);
        using (width)
        using (height)
            return (width.I, height.I);
    }
}
