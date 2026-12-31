using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Views;

public partial class DashboardView
{
    internal bool Exporting => _exporting;

    private Window Dialog(string title, FrameworkElement content, int width, int height)
    {
        var window = new Window
        {
            Owner = Window.GetWindow(this), Title = title, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = Math.Min(width, SystemParameters.WorkArea.Width * .96),
            Height = Math.Min(height, SystemParameters.WorkArea.Height * .96),
            MinWidth = Math.Min(490, width), MinHeight = Math.Min(290, height),
            Background = Ink("WindowBrush"), Foreground = Ink("TextBrush"), FontFamily = FontFamily,
            FontSize = 14, Content = content, ShowInTaskbar = false
        };
        window.Resources.MergedDictionaries.Add(Resources);
        return window;
    }
    private Button ActionButton(string title, Action run, bool primary = false)
    {
        var b = new Button { Content = title, Style = (Style)FindResource(primary ? "Primary" : "Action"),
            Margin = new Thickness(8,0,0,0), Padding = new Thickness(14,5,14,5) };
        b.Click += (_, _) => run();
        return b;
    }
    private TextBlock Caption(string title, int size = 14, string color = "TextBrush") =>
        new() { Text = title, Foreground = Ink(color), FontSize = size, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,6,0,6) };

    private void SelectBatch(string batch, bool history)
    {
        if (InIndependentTrial) return;
        ForgetTrial();
        _history = history;
        _batch = batch;
        LoadArchives();
        RenderButtons();
        RefreshAll();
        Status(history ? $"正在查看批次 {batch}。返回实时后可运行流程。" : "已返回实时检测。");
    }

    internal void SetCurrent(string value)
    {
        if (_external || !_idle || value != "" && !PartTracking.Identifier(value))
            throw new InvalidOperationException("请使用 1 至 64 个汉字、字母、数字、短横线或下划线。");
        var next = new OperatorOptions { Stations = _useDefaults ? [] : _options.Stations, ManualBatch = value };
        OperatorOptions.Save(_optionsFile, next);
        _options.ManualBatch = value;
        string current = value == "" ? _automatic : value;
        if (_live != current)
        {
            _live = current;
            ResetFrames();
            ResetOutputs(close: true);
            LiveBatchReset?.Invoke();
        }
        SelectBatch(_live, false);
        Status("当前批次  " + _live);
    }

    internal static string NextBatch(string current, IEnumerable<string> history)
    {
        var taken = new HashSet<string>(history, StringComparer.OrdinalIgnoreCase) { current };
        int i = current.Length;
        while (i > 0 && char.IsAsciiDigit(current[i - 1])) i--;
        if (i < current.Length && current.Length <= 64 && PartTracking.Identifier(current))
        {
            var digits = current.ToCharArray();
            // Work on the digits directly so leading zeroes and 64-character IDs survive.
            while (true)
            {
                int n = digits.Length - 1;
                while (n >= i && digits[n] == '9') digits[n--] = '0';
                if (n < i)
                {
                    if (digits.Length == 64) break;
                    digits = [.. digits.Take(i), '0', .. digits.Skip(i)];
                    n = i;
                }
                digits[n]++;
                var next = new string(digits);
                if (!taken.Contains(next)) return next;
            }
        }
        string prefix = current.Length > 0 && current.Length <= 55 && PartTracking.Identifier(current)
            ? current + "-" : $"SP-{DateTime.Now:yyyyMMdd}-";
        for (int n = 1; ; n++)
        {
            string value = prefix + n.ToString("00", System.Globalization.CultureInfo.InvariantCulture);
            if (value.Length > 64) prefix = $"SP-{DateTime.Now:yyyyMMdd}-";
            else if (!taken.Contains(value)) return value;
        }
    }

    private void ChangeBatch()
    {
        if (Db == null) return;
        string[] history = Db.Batches();
        var body = new StackPanel { Margin = new Thickness(24,16,24,16) };
        var recent = history.Where(h => h != _live && h != _batch).Take(3).ToArray();
        var dialog = Dialog("批次管理", body, 610, recent.Length > 0 ? 333 : 300);
        dialog.MinWidth = Math.Min(dialog.Width, 555);
        dialog.MinHeight = dialog.Height;
        var heading = Caption("生产批次    " + (_live.Length == 0 ? "待接收" : _live), 16);
        heading.TextWrapping = TextWrapping.NoWrap;
        heading.TextTrimming = TextTrimming.CharacterEllipsis;
        heading.ToolTip = heading.Text;
        body.Children.Add(heading);
        bool edit = !_external && _idle;
        var select = new ComboBox { IsEditable = edit, ItemsSource = history, MinHeight = 36, Margin = new Thickness(0,6,0,6),
            IsTextSearchEnabled = false };
        if (edit) select.Text = _history ? _live : _batch;
        else select.SelectedItem = history.Contains(_batch) ? _batch : history.FirstOrDefault();
        var batchInput = new DockPanel();
        System.Windows.Automation.AutomationProperties.SetName(select, "批次号");
        if (edit)
        {
            var suggest = ActionButton("下一批号", () =>
            {
                select.Text = NextBatch(select.Text.Trim(), history.Concat(new[] { _batch, _live }));
                select.Focus();
                if (select.Template.FindName("PART_EditableTextBox", select) is TextBox box)
                { box.Focus(); box.SelectAll(); }
            });
            suggest.ToolTip = "末尾数字递增，跳过已有批次。点「设为当前」后才生效。";
            DockPanel.SetDock(suggest, Dock.Right);
            batchInput.Children.Add(suggest);
        }
        batchInput.Children.Add(select);
        body.Children.Add(batchInput);
        var hint = Caption(!edit ? "运行期间或批次由 PLC、流程变量指定时，只能查看历史。"
            : "输入批号或点「下一批号」，再点「设为当前」切换生产批次。「查看此批」只读回看。", 13, "MutedBrush");
        hint.MinHeight = 50;
        body.Children.Add(hint);
        void Browse(string value)
        {
            if (!history.Contains(value))
            {
                hint.Text = "此批次暂无记录。请选择已检测的批号。";
                hint.Foreground = Ink("WarningBrush");
                return;
            }
            SelectBatch(value, true);
            dialog.DialogResult = true;
        }
        if (recent.Length > 0)
        {
            var recentButtons = new StackPanel { Orientation = Orientation.Horizontal };
            recentButtons.Children.Add(Caption("最近批次  ·  只读", 13, "MutedBrush"));
            foreach (string id in recent)
            {
                var item = ActionButton(id, () => Browse(id));
                var text = new TextBlock { Text = id, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 103 };
                item.Content = text;
                item.Tag = id;
                item.Padding = new Thickness(7,5,7,5);
                item.ToolTip = $"查看历史批次 {id}，不更改生产批次";
                System.Windows.Automation.AutomationProperties.SetName(item, "回看 " + id);
                recentButtons.Children.Add(item);
            }
            body.Children.Add(recentButtons);
        }
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0,12,0,0) };
        body.Children.Add(actions);
        void Commit(string value)
        {
            try { SetCurrent(value); dialog.DialogResult = true; }
            catch (Exception ex) { hint.Text = ex.Message; hint.Foreground = Ink("WarningBrush"); }
        }
        var cancel = ActionButton("取消", dialog.Close);
        cancel.IsCancel = true;
        actions.Children.Add(cancel);
        actions.Children.Add(ActionButton("查看此批", () => Browse(select.Text.Trim())));
        if (edit)
        {
            actions.Children.Add(ActionButton("跟随流程", () => Commit("")));
            var use = ActionButton("设为当前", () =>
            {
                if (string.IsNullOrWhiteSpace(select.Text)) { hint.Text = "请输入批次号。"; return; }
                Commit(select.Text.Trim());
            }, true);
            actions.Children.Add(use);
            use.IsDefault = true;
            dialog.ContentRendered += (_, _) =>
            {
                select.Focus();
                if (select.Template.FindName("PART_EditableTextBox", select) is TextBox input)
                {
                    input.Focus();
                    input.SelectAll();
                }
            };
        }
        dialog.ShowDialog();
    }

    private void ClearStats()
    {
        if (_history || !_idle || _session == null || _exporting || _batch == "" || _error.Length != 0) return;
        string batch = _batch;
        bool ok = (MessageBox.Show(Window.GetWindow(this),
            $"确认清除批次「{batch}」的 {Totals.All.Total} 件统计、工位结果和逐件明细？\n\n批次号、其他批次、已保存的图片及已导出的文件会保留。清除后不可恢复。",
            "清除当前批次统计", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes);
        if (!ok) { Status("已取消清除，批次数据已保留。"); return; }
        if (!_idle || _history || _batch != batch) return;
        try
        {
            _session.ClearBatch(batch);
            ResetFrames();
            ResetOutputs(close: true);
            LiveBatchReset?.Invoke();
            RefreshAll();
            Status($"已清除当前统计，保留批次号 {batch}。");
        }
        catch (Exception ex) { StorageError(ex); }
    }

    private static string ExportPreference => Path.Combine(App.DataRoot, "Operator", "excel-folder.json");
    internal static string ExcelDirectory()
    {
        var fallback = Path.Combine(App.DataRoot, "Exports");
        try
        {
            string path = OperatorOptions.Read<List<string>>(ExportPreference).FirstOrDefault() ?? "";
            return Path.IsPathFullyQualified(path) && Directory.Exists(path) ? path : fallback;
        }
        catch (Exception e) { AppLog.Warning("读取报表目录失败。" + e.Message); return fallback; }
    }

    private async Task ExportAsync()
    {
        if (Db == null || _exporting || _batch == "" || _vm == null) return;
        var request = new DashboardWorkbook.Export(Db.FileName, _batch, _vm.ActiveProductRecipeName,
            _options.Stations.ToArray(), _cameras);
        _exporting = true;
        RenderButtons();
        try
        {
            string? path;

            {
                var dialog = new SaveFileDialog { Title = $"导出当前批次 {request.Batch}", Filter = "Excel 工作簿 (*.xlsx)|*.xlsx",
                    InitialDirectory = ExcelDirectory(), RestoreDirectory = true,
                    DefaultExt = ".xlsx", AddExtension = true, OverwritePrompt = true, FileName = $"LocVison_{request.Batch}_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx" };
                path = dialog.ShowDialog(Window.GetWindow(this)) == true ? dialog.FileName : null;
            }
            if (string.IsNullOrWhiteSpace(path)) { Status("已取消导出，批次数据已保留。"); return; }
            if (!string.Equals(Path.GetExtension(path), ".xlsx", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("请选择 .xlsx 文件。");
            // Do not hold a WAL snapshot while the user browses the save dialog.
            // Update the visible totals to the same cut as the workbook.
            if (_batch == request.Batch && _refreshStats) Flush();
            Status($"正在导出批次 {request.Batch}…");
            var snapshot = await DashboardWorkbook.WriteAsync(path, request);
            if (Path.GetDirectoryName(path) is { Length: > 0 } directory)
            {
                try { OperatorOptions.Save(ExportPreference, new[] { directory }); }
                catch (Exception e) { AppLog.Warning("报表已导出，但未能记住保存位置。" + e.Message); }
            }
            Status($"已导出批次 {request.Batch}  ·  {snapshot.Total:N0} 件（含在途 {snapshot.Pending:N0}）  ·  {path}");
        }
        catch (Exception ex)
        {
            Status($"导出失败。{ex.Message}");
            if (!_disposed)
                MessageBox.Show(Window.GetWindow(this), $"请检查文件是否被占用、目录权限和可用空间。\n{ex.Message}", "导出失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { _exporting = false; RenderButtons(); }
    }
}
