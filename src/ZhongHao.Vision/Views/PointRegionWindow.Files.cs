using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using LocVision.Imaging;
using Microsoft.Win32;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Views;

public partial class PointRegionWindow
{
    private string? _referenceFile;
    private DateTime? _loadedVersion;

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        string layer = Surface.Ignore ? "屏蔽区" : "检测区";
        var dialog = new SaveFileDialog
        {
            Title = $"另存 {_point} 的{layer}", FileName = $"{_point}.{layer}.layer.json",
            DefaultExt = ".layer.json", Filter = "独立区域图层|*.layer.json", OverwritePrompt = true
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            PointRegionStore.ExportLayer(dialog.FileName, Surface.Document, Surface.Ignore);
            Note($"已另存{layer}。{dialog.FileName}");
        }
        catch (Exception ex) { Note("另存失败。" + ex.Message, true); }
    }

    private void Import_Click(object sender, RoutedEventArgs e)
    {
        string label = Surface.Ignore ? "屏蔽区" : "检测区";
        var dialog = new OpenFileDialog
        {
            Title = $"载入{label}", Filter = "区域图层或单点文件|*.layer.json;*.roi.json"
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var doc = Surface.Document;
            if (doc.Width < 2 || doc.Height < 2) throw new InvalidOperationException("请先选择底图。");
            PointRegionLayer layer;
            if (dialog.FileName.EndsWith(".roi.json", StringComparison.OrdinalIgnoreCase))
            {
                var other = PointRegionStore.ReadDocument(dialog.FileName);
                layer = new(other.Point, other.Width, other.Height, label, other.Layer(Surface.Ignore));
            }
            else layer = PointRegionStore.ReadLayer(dialog.FileName);
            if (layer.Layer != label) throw new InvalidDataException($"所选文件是{layer.Layer}，请先切换至对应图层。");
            bool scale = doc.Width != layer.Width || doc.Height != layer.Height;
            if ((scale || !layer.Point.Equals(_point, StringComparison.OrdinalIgnoreCase) || Surface.Shapes.Length > 0) &&
                MessageBox.Show(this, $"将 {layer.Point} 的{label}载入 {_point}，替换本层 {Surface.Shapes.Length} 个图形。" +
                    (scale ? $"\n将从 {layer.Width} × {layer.Height} 缩放到 {doc.Width} × {doc.Height}。" : "") +
                    "\n另一图层不会改变。继续吗？", "载入区域", MessageBoxButton.YesNo,
                    MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            Surface.ReplaceLayer(Surface.Ignore, scale
                ? layer.Shapes.Select(s => s.Scale((double)doc.Width / layer.Width, (double)doc.Height / layer.Height)).ToArray()
                : layer.Shapes);
            ShowEffective.IsChecked = false;
            (Surface.Ignore ? ShowIgnore : ShowDetection).IsChecked = true;
            ApplyVisibility();
            RenderControls();
            Note("图层已载入。核对底图和轮廓后保存此点位。");
        }
        catch (Exception ex) { Note("载入失败。" + ex.Message, true); }
    }

    private void Save_Click(object sender, RoutedEventArgs e) => SavePoint();

    internal bool SavePoint()
    {
        string? created = null;
        try
        {
            if (!_loaded) throw new InvalidOperationException("请先选择点位。");
            if (Surface.Pending) throw new InvalidOperationException("请先完成当前图形或按 Esc 取消。");
            var doc = Surface.Document;
            if (doc.Detection.Length == 0)
                throw new InvalidOperationException("请绘制检测区。若只需要屏蔽部分图像，请点「全图检测」后保存。");
            if (!Dirty && _saved.Contains(_point)) { Note("此点位没有待保存的修改。"); return true; }
            string target = _store.PathFor(_point);
            if (VersionOf(target) != _loadedVersion)
                throw new InvalidOperationException("此点位文件已被其他操作修改，请重新打开并核对后再保存。");
            VisionOps.GenImageConst(out var reference, "byte", doc.Width, doc.Height);
            using (reference)
            using (var regions = PointRegionSet.FromDocument(doc, reference))
                if (regions.Area() == 0)
                    throw new InvalidDataException("有效区为空，请核对检测区与屏蔽区的重叠范围。");

            string? file = RememberImage.IsChecked == true ? _referenceFile : null;
            if (RememberImage.IsChecked == true && (file == null || _imageChanged) && Surface.Image != null)
            {
                file = $"{_point}-{Guid.NewGuid():N}.png";
                string path = ReferencePath(file);
                WorkflowOutputPath.Prepare(path);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(Surface.Image));
                using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                created = path;
                encoder.Save(stream);
            }
            _store.Save(doc with { ReferenceImage = file });
            created = null;
            _referenceFile = file;
            _loadedVersion = VersionOf(target);
            _baseline = doc;
            _imageChanged = false;
            _pinned = file != null;
            _source = _pinned ? "点位底图 · " + file : "临时底图 · 未保存参考图";
            _saved.Add(_point);
            Saved = true;
            Filter();
            RenderControls();
            Note($"已保存 {_point}。检测区 {doc.Detection.Length} 个，屏蔽区 {doc.Ignore.Length} 个。下次运行生效。");
            return true;
        }
        catch (Exception ex)
        {
            if (created != null)
                try { File.Delete(created); } catch (Exception cleanup) { AppLog.Warning(cleanup.Message); }
            Note("未保存。" + ex.Message, true);
            return false;
        }
    }

    private static DateTime? VersionOf(string path) => File.Exists(path) ? File.GetLastWriteTimeUtc(path) : null;

    private bool LeavePoint()
    {
        if (!Dirty) return true;
        return MessageBox.Show(this, $"点位 {_point} 有未保存的修改。是否保存后继续？", "点位区域",
            MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) switch
        {
            MessageBoxResult.Yes => SavePoint(),
            MessageBoxResult.No => true,
            _ => false
        };
    }

    private void Window_Closing(object? sender, CancelEventArgs e) => e.Cancel = !LeavePoint();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
