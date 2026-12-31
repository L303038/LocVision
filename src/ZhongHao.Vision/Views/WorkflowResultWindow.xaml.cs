using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Views;

public partial class WorkflowResultWindow : Window
{

    private bool _linking = true;
    private readonly ArtifactOption[] _images, _rows;

    internal WorkflowResultWindow(string flowName, string status, IReadOnlyList<FlowRunArtifact> artifacts)
    {
        InitializeComponent();
        FlowTitleText.Text = flowName;
        OutcomeText.Text = status;
        OutcomeText.SetResourceReference(TextBlock.ForegroundProperty, status switch
        {
            "OK" => "AccentBrush",
            "NG" => "DangerBrush",
            _ when status.StartsWith("失败", StringComparison.Ordinal) => "DangerBrush",
            _ => "MutedBrush"
        });
        _images = Options(FlowRunArtifactKind.Image);
        _rows = artifacts.Where(a => a.Kind != FlowRunArtifactKind.Image)
            .Select((a, i) => new ArtifactOption(a, i + 1)).ToArray();
        // Join only a one-to-one, full output path from this run. The six stations
        // can append to one CSV, and files in different folders may have the same name.
        var comparer = StringComparer.OrdinalIgnoreCase;
        var byPath = _rows.Where(x => x.Archive.Length != 0).ToLookup(x => x.Archive, comparer);
        foreach (var group in _images.Where(x => x.LocalPath != null).GroupBy(x => x.LocalPath!, comparer))
        {
            if (group.Count() != 1) continue;
            var matches = byPath[group.Key];
            if (matches.Count() != 1) continue;
            var picture = group.First();
            picture.Linked = matches.First();
            picture.Linked.Linked = picture;
        }
        ImageFileBox.ItemsSource = _images;
        CsvFileBox.ItemsSource = _rows;
        ImageFileBox.IsEnabled = _images.Length > 0;
        CsvFileBox.IsEnabled = _rows.Length > 0;
        ImageFileBox.SelectedIndex = _images.Length - 1;
        CsvFileBox.SelectedIndex = _rows.Length - 1;
        _linking = false;
        Synchronize(true);

        ArtifactOption[] Options(FlowRunArtifactKind kind) => artifacts.Where(a => a.Kind == kind)
            .Select((a, i) => new ArtifactOption(a, i + 1)).ToArray();
    }

    private void ImageFile_SelectionChanged(object sender, SelectionChangedEventArgs e) => Synchronize(false);
    private void CsvFile_SelectionChanged(object sender, SelectionChangedEventArgs e) => Synchronize(true);
    private void BackImage_Click(object sender, RoutedEventArgs e) => ImageFileBox.SelectedIndex--;
    private void NextImage_Click(object sender, RoutedEventArgs e) => ImageFileBox.SelectedIndex++;
    private void BackRow_Click(object sender, RoutedEventArgs e) => CsvFileBox.SelectedIndex--;
    private void NextRow_Click(object sender, RoutedEventArgs e) => CsvFileBox.SelectedIndex++;
    private void Marks_Click(object sender, RoutedEventArgs e) => ResultImage.ShowMarks(Marks.IsChecked == true);
    private void WholePart_Click(object sender, RoutedEventArgs e)
    {
        if (WholePart.Tag is ArtifactOption summary) CsvFileBox.SelectedItem = summary;
    }

    private void Synchronize(bool fromRow)
    {
        if (_linking) return;
        _linking = true;
        try
        {
            ActionFeedback.Text = "";
            var row = CsvFileBox.SelectedItem as ArtifactOption;
            var image = ImageFileBox.SelectedItem as ArtifactOption;
            if (fromRow && row != null)
            {
                if (row.IsSummary)
                {
                    // A summary represents a whole part. Keep a previously chosen
                    // station only when that station belongs to the same part.
                    if (!row.SamePart(image?.Linked))
                        ImageFileBox.SelectedItem = _images.LastOrDefault(x => row.SamePart(x.Linked));
                }
                else if (row.HasArchiveField || row.Station.Length > 0)
                    ImageFileBox.SelectedItem = row.Linked;
            }
            else if (!fromRow && image != null)
            {
                if (image.Linked != null || row?.HasArchiveField == true || row?.IsSummary == true || row?.Station.Length > 0)
                    CsvFileBox.SelectedItem = image.Linked;
            }
            row = CsvFileBox.SelectedItem as ArtifactOption;
            var summary = _rows.LastOrDefault(x => x.IsSummary && x.SamePart(row));
            WholePart.Tag = summary;
            WholePart.IsEnabled = summary != null && summary != row;
            WholePart.Visibility = _rows.Any(x => x.IsSummary) ? Visibility.Visible : Visibility.Collapsed;
            BackImage.IsEnabled = ImageFileBox.SelectedIndex > 0;
            NextImage.IsEnabled = ImageFileBox.SelectedIndex + 1 < _images.Length;
            BackRow.IsEnabled = CsvFileBox.SelectedIndex > 0;
            NextRow.IsEnabled = CsvFileBox.SelectedIndex + 1 < _rows.Length;
            ShowImage();
            if (ResultImage.Source == null)
            {
                var caption = row is { Station.Length: > 0 } ? $"{row.Station}   {row.Verdict}\n" : "";
                EmptyFrame.Text = caption + ImageFeedback.Text;
                EmptyFrame.Visibility = Visibility.Visible;
                if (row?.Identity.Length > 0) ImageFeedback.Text = row.Identity + "   ·   " + ImageFeedback.Text;
            }
            else
            {
                EmptyFrame.Text = "";
                EmptyFrame.Visibility = Visibility.Collapsed;
            }
            ShowCsv();
        }
        finally { _linking = false; }
    }

    private void ShowImage()
    {
        ResultImage.Source = null;
        ResultImage.SetRegions("", default);
        Marks.IsEnabled = false;
        Marks.Content = "候选框";
        var item = ImageFileBox.SelectedItem as ArtifactOption;
        OpenImageFolderButton.IsEnabled = item?.LocalPath is not null;
        ImageFileBox.ToolTip = item?.Artifact.Path;
        if (item is null)
        {
            ImageFeedback.Text = CsvFileBox.SelectedItem is ArtifactOption row && (row.HasArchiveField || row.Station.Length > 0)
                ? (row.Archive.Length == 0 ? "此工位未保存图像。" : "本次运行中没有唯一匹配的留图。")
                : _images.Length == 0 ? "本次运行未保存图像。" : "此记录没有可关联的图像。";
            return;
        }
        if (item.LocalPath is not { } path)
        {
            ImageFeedback.Text = "此图像保存在非本地位置。";
            return;
        }
        ResultImage.Source = DashboardView.ReadArchive(path, 2048, out var size);
        if (ResultImage.Source == null)
        {
            ImageFeedback.Text = "无法读取留图，文件可能已移动或损坏。";
            return;
        }
        if (item.Linked != null)
        {
            ResultImage.SetRegions(item.Linked.Get("候选框前48个_xywh"), size);
            ResultImage.ShowMarks(Marks.IsChecked == true);
            Marks.IsEnabled = ResultImage.Count > 0;
            if (Marks.IsEnabled) Marks.Content = $"候选框 {ResultImage.Count} 处";
        }
        ImageFeedback.Text = item.Linked?.Identity ?? "";
    }

    private void ShowCsv()
    {
        var item = CsvFileBox.SelectedItem as ArtifactOption;
        CsvFields.ItemsSource = item?.Artifact.Fields;
        OpenCsvFolderButton.IsEnabled = item?.LocalPath is not null;
        CsvFileBox.ToolTip = item?.Artifact.Path;
        CsvFeedback.Text = item?.Identity ?? (_rows.Length == 0 ? "本次运行未写入记录。" : "未找到与该留图唯一对应的记录。");
        if (CsvFields.Items.Count > 0 && IsLoaded) CsvFields.ScrollIntoView(CsvFields.Items[0]);
    }

    private void OpenImageFolder_Click(object sender, RoutedEventArgs e) => OpenFolder(ImageFileBox);

    private void OpenCsvFolder_Click(object sender, RoutedEventArgs e) => OpenFolder(CsvFileBox);

    private void OpenFolder(ComboBox box)
    {
        ActionFeedback.Text = "";
        if (box.SelectedItem is not ArtifactOption { LocalPath: { } path }) return;
        string? directory = Path.GetDirectoryName(path);
        if (!Directory.Exists(directory))
        {
            ActionFeedback.Text = "输出文件夹已移动或无法访问。";
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo { FileName = directory, UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            ActionFeedback.Text = $"无法打开输出文件夹。{ex.Message}";
        }
    }

    private sealed class ArtifactOption
    {
        private readonly int _number;
        internal ArtifactOption(FlowRunArtifact artifact, int number)
        {
            _number = number;
            Artifact = artifact;
            string saved = Get("存图");
            Archive = saved.Length > 0 ? saved : Get("NG图像");
            string camera = Get("相机");
            Station = camera.Length > 0 ? camera : Get("工位");
            HasArchiveField = artifact.Fields?.Any(p => p.Key is "存图" or "NG图像") == true;
            IsSummary = Get("工件号").Length > 0 && Station.Length == 0 &&
                artifact.Fields?.Any(p => p.Key == "已登记") == true && Get("应检").Length > 0;
            Identity = string.Join("  ·  ", new[] { Get("批次"), Get("工件号") }.Where(v => v.Length > 0));
            if (!Path.IsPathFullyQualified(artifact.Path) || Path.GetPathRoot(artifact.Path) is not { Length: 3 } root
                || !char.IsAsciiLetter(root[0]) || root[1] != ':') return;
            try
            {
                if (new DriveInfo(root).DriveType is DriveType.Fixed or DriveType.Removable or DriveType.Ram)
                    LocalPath = Path.GetFullPath(artifact.Path);
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { }
        }

        internal string Verdict => Get("结果") is { Length: > 0 } result ? result : Get("判定");

        public string Name
        {
            get
            {
                var record = Artifact.Kind == FlowRunArtifactKind.Image ? Linked : this;
                string label = record?.IsSummary == true ? "整件汇总" : record?.Station ?? "";
                string state = record?.Verdict ?? "";
                return string.Join("  ·  ", new[] { $"{_number:00}", label, state, Path.GetFileName(Artifact.Path) }
                    .Where(x => x.Length > 0));
            }
        }
        internal string Get(string key) => Artifact.Fields?.FirstOrDefault(x => x.Key == key).Value?.Trim() ?? "";
        internal bool SamePart(ArtifactOption? other) => other != null && Get("工件号").Length > 0 &&
            Get("工件号") == other.Get("工件号") && Get("批次") == other.Get("批次");
        internal bool IsSummary { get; }
        internal bool HasArchiveField { get; }
        internal string Identity { get; }
        internal string Archive { get; }
        internal string Station { get; }
        internal ArtifactOption? Linked { get; set; }
        internal FlowRunArtifact Artifact { get; }
        internal string? LocalPath { get; }
    }
}
