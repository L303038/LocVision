using System.Windows.Data;
using Microsoft.Win32;

namespace ZhongHao.Vision.ViewModels;

public sealed partial class MainViewModel
{
    private RecipeResults? _clearedRecords;
    public RelayCommand RestoreResultsCommand { get; }
    public RelayCommand ResetResultsFilterCommand { get; }
    public bool HasClearedRecords => _clearedRecords is not null;
    public bool HasRecordFilter => ResultFilter != "全部" || !string.IsNullOrWhiteSpace(SearchText);
    public string ExportCsvLabel => HasRecordFilter ? "导出筛选 CSV" : "导出 CSV";
    public string RecordsCountLabel => $"{(ResultsView is CollectionView view ? view.Count : ResultsView.Cast<object>().Count())}/{Results.Count}";
    public string RecordClearHint => HasRecordFilter ? "请先重置筛选，避免误清其他记录。"
        : "清空当前配方的统计和列表，归档文件保留。可在切换配方前撤销最近一次清空。";

    private void RefreshRecordFilter()
    {
        ResultsView.Refresh();
        OnPropertyChanged(nameof(ExportCsvLabel));
        OnPropertyChanged(nameof(RecordClearHint));
        ResetResultsFilterCommand.RaiseCanExecuteChanged();
    }

    private void RefreshRecordActions()
    {
        OnPropertyChanged(nameof(RecordsCountLabel));
        OnPropertyChanged(nameof(HasClearedRecords));
        ExportCsvCommand.RaiseCanExecuteChanged();
        ClearResultsCommand.RaiseCanExecuteChanged();
        RestoreResultsCommand.RaiseCanExecuteChanged();
    }

    private void ResetRecordsFilter()
    {
        ResultFilter = "全部";
        SearchText = "";
    }

    private void ClearWithUndo()
    {
        if (!ClearResultsCommand.CanExecute(null)) return;
        _clearedRecords = new(Results.ToArray(), TotalCount, OkCount, NgCount, UndetectedCount, LastCycleMs, _lastResult);
        ClearResults();
        StatusText = "已清空本配方统计，归档文件保留。点击「撤销清空」可恢复列表和统计。";
    }

    private void RestoreClearedRecords()
    {
        if (!CanChangeProductRecipe || _clearedRecords is not { } previous) return;
        _clearedRecords = null;
        // New inspections stay at the top. The list is capped independently from totals.
        int current = Results.Count;
        if (current == 0)
        {
            LastCycleMs = previous.CycleMs;
            _lastResult = previous.Last;
        }
        _historyLimit=Math.Max(_historyLimit,previous.Items.Length+current);
        foreach (var item in previous.Items) Results.Add(item);
        TotalCount += previous.Total;
        OkCount += previous.Ok;
        NgCount += previous.Ng;
        UndetectedCount += previous.Undetected;
        ResetRecordsFilter();
        RefreshRecordActions();
        StatusText = current == 0 ? $"已恢复统计和 {Results.Count} 条记录。"
            : $"已恢复统计，保留清空后产生的 {current} 条记录。列表显示最近 {Results.Count} 条。";
    }
}
