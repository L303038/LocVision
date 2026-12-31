using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Views;

public partial class PointRulesWindow : Window
{
    private readonly string _path;
    private readonly string? _original;
    private readonly InspectionPointRules _rules;
    private readonly List<PointRow> _rows;

    internal PointRulesWindow(string absolutePath)
    {
        _path = Path.GetFullPath(absolutePath);
        if (File.Exists(_path))
        {
            _original = File.ReadAllText(_path);
            _rules = InspectionPointRules.Parse(_original);
        }
        else
        {
            if (Directory.Exists(_path) || !".json".Equals(Path.GetExtension(_path), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("新建点位规则请指定 .json 文件。");
            _rules = new InspectionPointRules
            {
                Points = [], InitialAreaLimit = 0, MaxBubbles = 0,
                SmallLength = 64, LargeLength = 256,
                SmallHalfSize = 64, MediumHalfSize = 128, LargeHalfSize = 256
            };
        }
        _rows = _rules.Points.Select(p => new PointRow(p)).ToList();
        if (_rows.Count == 0) _rows.Add(EmptyPoint("a1"));
        InitializeComponent();
        MaxCandidates.Text = _original is null ? "" : _rules.MaxBubbles.ToString(CultureInfo.InvariantCulture);
        FileLabel.Text = (_original is null ? "新建 · " : "") + _path;
        FileLabel.ToolTip = _path;
        Filter();
    }

    // Require an explicit exposure and threshold before saving a new point.
    private static PointRow EmptyPoint(string name) => new(new InspectionPointRule(name, 0, 0, 0, 0, []))
    {
        ExposureP1 = "", ExposureP2 = "", AreaLimit = ""
    };

    private void AddPoint_Click(object sender, RoutedEventArgs e)
    {
        if (!CommitEdits()) return;
        int index = 1;
        var used = _rows.Select(row => row.Name.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        while (used.Contains($"a{index}")) index++;
        var point = EmptyPoint($"a{index}");
        _rows.Add(point);
        SearchBox.Clear();
        Filter();
        PointsGrid.SelectedItem = point;
        PointsGrid.ScrollIntoView(point);
        Feedback.Text = "请填写两套曝光和面积阈值。需要检测孔时，填写要求孔数并添加孔筛选区间。";
    }

    private void DeletePoint_Click(object sender, RoutedEventArgs e)
    {
        if (!CommitEdits() || PointsGrid.SelectedItem is not PointRow row || _rows.Count < 2) return;
        _rows.Remove(row);
        Filter();
        Feedback.Text = $"已从草稿中移除「{row.Name}」。取消可放弃本次修改。";
    }

    private void Search_Changed(object sender, TextChangedEventArgs e)
    {
        if (PointsGrid is not null) Filter();
    }

    private void Filter()
    {
        string term = SearchBox.Text.Trim();
        var rows = _rows.Where(row => row.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
            || row.AreaGroup.Contains(term, StringComparison.OrdinalIgnoreCase)).ToArray();
        PointsGrid.ItemsSource = rows;
        PointsGrid.SelectedItem = rows.FirstOrDefault(row => row.Name.Equals(term, StringComparison.OrdinalIgnoreCase))
            ?? rows.FirstOrDefault();
        PointCount.Text = $"点位参数  {rows.Length} / {_rows.Count}";
        if (PointsGrid.SelectedItem is not null) PointsGrid.ScrollIntoView(PointsGrid.SelectedItem);
    }

    private void Point_Changed(object sender, SelectionChangedEventArgs e)
    {
        var selected = PointsGrid.SelectedItem as PointRow;
        BandTitle.Text = selected is null ? "请选择点位" : $"{selected.Name} · 孔筛选区间";
        BandsGrid.ItemsSource = selected?.Bands;
        AddBandButton.IsEnabled = selected is not null;
        DeletePointButton.IsEnabled = selected is not null && _rows.Count > 1;
        RemoveBandButton.IsEnabled = false;
    }

    private void Band_Changed(object sender, SelectionChangedEventArgs e) =>
        RemoveBandButton.IsEnabled = BandsGrid.SelectedItem is BandRow;

    private void AddBand_Click(object sender, RoutedEventArgs e)
    {
        if (PointsGrid.SelectedItem is not PointRow point) return;
        var row = new BandRow();
        point.Bands.Add(row);
        BandsGrid.SelectedItem = row;
        BandsGrid.ScrollIntoView(row);
    }

    private void RemoveBand_Click(object sender, RoutedEventArgs e)
    {
        if (PointsGrid.SelectedItem is PointRow point && BandsGrid.SelectedItem is BandRow row)
            point.Bands.Remove(row);
    }

    private bool CommitEdits()
    {
        Feedback.Text = "";
        foreach (var grid in new[] { PointsGrid, BandsGrid })
            if (!grid.CommitEdit(DataGridEditingUnit.Cell, true) || !grid.CommitEdit(DataGridEditingUnit.Row, true))
            {
                Feedback.Text = "请完成当前单元格的编辑。";
                return false;
            }
        return true;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!CommitEdits()) return;
        if (!int.TryParse(MaxCandidates.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int max) || max < 0)
        {
            Feedback.Text = "分割数量上限需填写非负整数。";
            return;
        }
        var points = new InspectionPointRule[_rows.Count];
        for (int index = 0; index < _rows.Count; index++)
        {
            var row = _rows[index];
            try { points[index] = row.Read(_rules.InitialAreaLimit); }
            catch (InvalidDataException ex)
            {
                // Keep the operator's filter while correcting a visible row.
                if (!PointsGrid.Items.Contains(row)) SearchBox.Clear();
                PointsGrid.SelectedItem = row;
                PointsGrid.ScrollIntoView(row);
                Feedback.Text = $"{row.Name} · {ex.Message}";
                return;
            }
        }

        try
        {
            var updated = new InspectionPointRules
            {
                Points = points, InitialAreaLimit = _rules.InitialAreaLimit, MaxBubbles = max,
                SmallLength = _rules.SmallLength, LargeLength = _rules.LargeLength,
                SmallHalfSize = _rules.SmallHalfSize, MediumHalfSize = _rules.MediumHalfSize,
                LargeHalfSize = _rules.LargeHalfSize
            };
            string json = JsonSerializer.Serialize(updated, new JsonSerializerOptions
            {
                WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            });
            InspectionPointRules.Parse(json);
            ReplaceFile(json);
            DialogResult = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            Feedback.Text = $"保存失败。{ex.Message}";
        }
    }

    private void ReplaceFile(string json)
    {
        string temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        string backup = $"{_path}.{DateTime.Now:yyyyMMdd-HHmmss-fff}.{Guid.NewGuid():N}.bak";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(temporary, json + Environment.NewLine, new UTF8Encoding(false));
            if (_original is null)
            {
                // A concurrent creator must win without losing their file.
                File.Move(temporary, _path, overwrite: false);
                return;
            }
            if (!string.Equals(File.ReadAllText(_path), _original, StringComparison.Ordinal))
                throw new IOException("规则文件已在其他窗口修改，请关闭并重新打开参数表。");
            File.Replace(temporary, _path, backup);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static string Format(double? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "";

    private static double Number(string text, string field)
    {
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            || !double.IsFinite(value))
            throw new InvalidDataException($"{field}需填写有效数字，小数请用英文句点。");
        return value;
    }

    internal sealed class PointRow(InspectionPointRule point)
    {
        public string Name { get; set; } = point.Name;
        public string AreaGroup { get; set; } = point.AreaGroup ?? "";
        public string ExposureP1 { get; set; } = Format(point.ExposureP1);
        public string ExposureP2 { get; set; } = Format(point.ExposureP2);
        public string AreaLimit { get; set; } = Format(point.AreaLimit);
        public string ExpectedHoles { get; set; } = point.ExpectedHoles.ToString(CultureInfo.InvariantCulture);
        public ObservableCollection<BandRow> Bands { get; } = new(point.HoleBands.Select(band => new BandRow(band)));

        internal InspectionPointRule Read(double minArea)
        {
            try
            {
                if (PointRegionStore.Key(Name) != Name)
                    throw new InvalidDataException("请使用与区域文件相同的点位编号，例如 a1，且不要含首尾空格。");
            }
            catch (ArgumentException ex) { throw new InvalidDataException(ex.Message, ex); }
            double p1 = Number(ExposureP1, "P1 曝光");
            double p2 = Number(ExposureP2, "P2 曝光");
            double area = Number(AreaLimit, "面积阈值");
            if (p1 <= 0 || p2 <= 0) throw new InvalidDataException("两套曝光均须大于 0。");
            if (area < minArea) throw new InvalidDataException($"面积阈值须大于或等于初筛阈值 {minArea}。");
            if (!int.TryParse(ExpectedHoles, out int count) || count < 0)
                throw new InvalidDataException("要求孔数须为非负整数。");
            if ((count == 0) != (Bands.Count == 0))
                throw new InvalidDataException("孔数大于 0 时至少需要一个区间，孔数为 0 时请删除全部区间。");
            var bands = Bands.Select((band, index) => band.Read(index + 1)).ToArray();
            return new InspectionPointRule(Name, p1, p2, area, count, bands, AreaGroup);
        }
    }

    internal sealed class BandRow(InspectionHoleBand? band = null)
    {
        public string MinX { get; set; } = Format(band?.MinX);
        public string MaxX { get; set; } = Format(band?.MaxX);
        public string MinY { get; set; } = Format(band?.MinY);
        public string MaxY { get; set; } = Format(band?.MaxY);
        public string MinArea { get; set; } = Format(band?.MinArea);
        public string MaxArea { get; set; } = Format(band?.MaxArea);

        internal InspectionHoleBand Read(int index)
        {
            string prefix = $"区间 {index} 的";
            double? Optional(string text, string name) => string.IsNullOrWhiteSpace(text) ? null : Number(text, prefix + name);
            var value = new InspectionHoleBand(Number(MinArea, prefix + "最小面积"), Number(MaxArea, prefix + "最大面积"),
                Optional(MinX, "X 下限"), Optional(MaxX, "X 上限"), Optional(MinY, "Y 下限"), Optional(MaxY, "Y 上限"));
            if (!value.Valid)
                throw new InvalidDataException($"{prefix}坐标须成对填写且下限小于上限，面积须非负且最小值不超过最大值。");
            return value;
        }
    }
}

