using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using Microsoft.Win32;

namespace ZhongHao.Vision.Views;

public partial class PointRegionWindow
{
    private Dictionary<string, List<string>> _matches = new(StringComparer.OrdinalIgnoreCase);
    private string? _imageFolder;

    private void ChooseImages_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择底图目录。支持 a1.png、a1_原图.png 及流程按时间保存的原图",
            InitialDirectory = _imageFolder ?? App.DataRoot
        };
        if (dialog.ShowDialog(this) != true || !LeavePoint()) return;
        try { MatchImages(dialog.FolderName); }
        catch (Exception ex) { Note("无法读取底图目录。" + ex.Message, true); }
    }

    // Look only at the chosen directory. Never pick the first of several exposures.
    internal void MatchImages(string folder)
    {
        var names = new HashSet<string>(_names, StringComparer.OrdinalIgnoreCase);
        var matches = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in Directory.EnumerateFiles(folder))
        {
            if (Path.GetExtension(path).ToLowerInvariant() is not (".png" or ".bmp" or ".jpg" or ".jpeg" or ".tif" or ".tiff")) continue;
            string key = Path.GetFileNameWithoutExtension(path);
            if (!names.Contains(key) && key.EndsWith("_原图", StringComparison.Ordinal))
            {
                key = key[..^3];
                if (!names.Contains(key))
                    key = Regex.Replace(key, @"^[0-9]{8}_[0-9]{6}_[0-9]{1,7}_", "");
            }
            if (!names.Contains(key)) continue;
            if (!matches.TryGetValue(key, out var paths)) matches[key] = paths = [];
            paths.Add(path);
        }
        _imageFolder = folder;
        _matches = matches;
        int unique = matches.Values.Count(paths => paths.Count == 1);
        ImageFolderButton.ToolTip = $"{folder}\n匹配 {unique} 个点位，{matches.Count - unique} 个点位有多张。已保存的底图优先。";
        if (_point.Length > 0) LoadPoint(_point);
        Filter();
        if (matches.Count == 0) Note("目录中没有匹配的底图。请使用点位编号命名，例如 a1.png 或 a1_原图.png。", true);
        else if (!_matches.ContainsKey(_point) || _pinned)
            Note($"已匹配 {unique} 个点位，{matches.Count - unique} 个点位有多张。原有底图优先，核对后可逐点保存。");
    }

    private string EntryStatus(string name)
    {
        if (name.Equals(_point, StringComparison.OrdinalIgnoreCase) && _pinned) return "已配图";
        string status = !_saved.Contains(name) ? "未绘制" : "已保存";
        if (!_matches.TryGetValue(name, out var paths)) return status;
        return status + (paths.Count > 1 ? " · 多图" : " · 匹配");
    }
}
