using System.IO;
using Microsoft.Win32;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Views;

internal static class MeasurementImagePicker
{
    internal static OpenFileDialog Dialog(CameraProfile camera,string title)
    {
        string? directory=Directory.Exists(camera.ImageFolder) ? camera.ImageFolder
            : File.Exists(camera.LastImagePath) ? Path.GetDirectoryName(camera.LastImagePath) : null;
        return new OpenFileDialog
        {
            Title=title, CheckFileExists=true, InitialDirectory=directory ?? "",
            Filter="图像文件|*.bmp;*.png;*.jpg;*.jpeg;*.tif;*.tiff;*.gif;*.jp2|全部文件|*.*"
        };
    }

    internal static void Read(string file,Action<LocVision.Imaging.VisionObject,string> open)
    {
        LocVision.Imaging.VisionOps.ReadImage(out var image, file);
        using (image) open(image,file);
    }
}
