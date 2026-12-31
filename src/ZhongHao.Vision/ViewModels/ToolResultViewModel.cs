using System.Windows.Media;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.ViewModels;

/// <summary>工具调参窗口里展示单次预览结果的可观察视图模型。</summary>
public sealed class ToolResultViewModel : ObservableObject
{
    private string _status = "—";
    private Brush _statusBrush = new SolidColorBrush(Color.FromRgb(140, 152, 163));
    private string _count = "—";
    private string _area = "—";
    private string _maxArea = "—";
    private string _width = "—";
    private string _height = "—";
    private string _center = "—";
    private string _score = "—";
    private string _detail = "运行预览后显示抓取结果";
    private string _value = "—";

    public string Status { get => _status; private set => Set(ref _status, value); }
    public Brush StatusBrush { get => _statusBrush; private set => Set(ref _statusBrush, value); }
    public string Count { get => _count; private set => Set(ref _count, value); }
    public string Area { get => _area; private set => Set(ref _area, value); }
    public string MaxArea { get => _maxArea; private set => Set(ref _maxArea, value); }
    public string Width { get => _width; private set => Set(ref _width, value); }
    public string Height { get => _height; private set => Set(ref _height, value); }
    public string Center { get => _center; private set => Set(ref _center, value); }
    public string Score { get => _score; private set => Set(ref _score, value); }
    public string Detail { get => _detail; private set => Set(ref _detail, value); }
    public string Value { get => _value; private set => Set(ref _value, value); }

    public void SetMessage(string message) => Detail = message;

    public void Reset()
    {
        Status = "—";
        StatusBrush = new SolidColorBrush(Color.FromRgb(140, 152, 163));
        Count = Area = MaxArea = Width = Height = Center = Score = Value = "—";
        Detail = "运行预览后显示抓取结果";
    }

    public void Update(ToolRunResult result, double pixelSizeUm)
    {
        if (result.ExecutionFailed || result.MissingPrerequisites || result.IsUndetected)
        {
            Reset();
            Status = result.IsUndetected ? "未检" : "未完成";
            StatusBrush = new SolidColorBrush(Color.FromRgb(220, 60, 75));
            Detail = result.Detail;
            return;
        }
        Status = result.Status;
        StatusBrush = new SolidColorBrush(result.IsOk ? Color.FromRgb(21, 155, 216) : Color.FromRgb(226, 86, 107));
        Count = result.MeasuredEdgePoints > 0 ? $"{result.MeasuredEdgePoints} 点" : result.ContourCount.ToString();
        bool metric=result.CalibratedPitch!=null;
        string Length(double px,double mm) => px<=0 ? "—" : metric ? $"{result.LengthText(px)} / {px:0.###} px"
            : result.ScaleIssue.Length>0 ? result.LengthText(px) : $"{px:F1} px / {mm:F3} mm";
        Area = metric ? $"{result.DisplayArea} / {result.Area:0.###} px²" : $"{result.Area:F1} px²";
        MaxArea = result.MaxArea > 0 ? result.AreaText(result.MaxArea) : "—";
        Width = Length(result.WidthPx,result.WidthMm);
        Height = Length(result.HeightPx,result.HeightMm);
        Center = result.ContourCount > 0 || result.MeasuredEdgePoints > 0
            ? $"({result.CenterRow:F1}, {result.CenterColumn:F1})" : "—";
        Score = result.Score > 0 ? $"{result.Score:F4}" : "—";
        Value = string.IsNullOrWhiteSpace(result.DisplayValue) ? "—" : result.DisplayValue;
        Detail = string.IsNullOrWhiteSpace(result.Detail) ? "—" : result.Detail;
    }
}
