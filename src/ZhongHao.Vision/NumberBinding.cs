using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace ZhongHao.Vision;

/// <summary>Validate text before WPF converts it or a setter silently clips the value.</summary>
public sealed class NumberBinding : Binding
{
    public NumberBinding(string path) : base(path)
    {
        Mode = BindingMode.TwoWay;
        UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged;
        NotifyOnValidationError = true;
        ValidatesOnExceptions = true;
        ValidationRules.Add(new RangeRule(path));
    }

    private sealed class RangeRule(string path) : ValidationRule
    {
        public override ValidationResult Validate(object value, CultureInfo cultureInfo)
        {
            string text = value?.ToString()?.Trim() ?? "";
            if (!double.TryParse(text, NumberStyles.Float, cultureInfo, out var number) || !double.IsFinite(number))
                return new(false, "请输入有效的有限数值。");
            bool integer = int.TryParse(text, NumberStyles.Integer, cultureInfo, out int whole);
            string? error = path.Split('.')[^1] switch
            {
                "MinScore" or "MaxOverlap" or "Confidence" or "NgThreshold" when number is < 0 or > 1 => "分数和比例应在 0 到 1 之间。",
                "AngleStart" when number is < -180 or > 180 => "起始角度应在 -180° 到 180° 之间。",
                "AngleExtent" when number is < 0 or > 360 => "角度范围应在 0° 到 360° 之间。",
                "MatchBudgetMs" when !integer || whole is < 0 or > 60000 => "匹配耗时上限应为 0 到 60000 毫秒的整数，0 表示不限。",
                "NumMatches" when !integer || whole is < 1 or > 100 => "最大匹配数应为 1 到 100 的整数。",
                "Contrast" when path.StartsWith("Template.") && (!integer || whole is < 0 or > 255) => "强边阈值应为 0 到 255 的整数。",
                "WeakEdgeThreshold" or "MinContrast" when !integer || whole is < 0 or > 255 => "边缘与对比度阈值应为 0 到 255 的整数。",
                "GaussSize" when !integer || whole is not (0 or 3 or 5 or 7 or 9) => "高斯核可填 3、5、7、9，填 0 关闭。",
                "NumLevels" or "MinContourSize" or "SearchMargin" when !integer || whole < 0 => "请输入不小于 0 的整数。",
                "MedianRadius" or "InputWidth" or "InputHeight" or "MaxDetections" when !integer || whole < 1 => "请输入大于 0 的整数。",
                "MeanMask" or "EmphasizeMask" when !integer || whole < 3 => "滤波核应为不小于 3 的整数。",
                "PixelSizeUm" when number <= 0 => "像素当量必须大于 0。",
                "ExposureTime" when number <= 0 => "曝光时间必须大于 0 μs。",
                "TimeoutMs" when !integer || whole < 1000 => "AI 超时应为不小于 1000 毫秒的整数。",
                "IntervalMs" when !integer || whole < 30 => "连续检测间隔应为不小于 30 毫秒的整数。",
                _ => null
            };
            return error is null ? ValidationResult.ValidResult : new ValidationResult(false, error);
        }
    }

    internal static bool Check(FrameworkElement root, Action<string> report)
    {
        var field = FirstError(root);
        if (field is null) return true;
        report(Validation.GetErrors(field).FirstOrDefault()?.ErrorContent?.ToString() ?? "请检查数值。");
        for (DependencyObject? parent = field; parent is not null; parent = LogicalTreeHelper.GetParent(parent))
        {
            if (parent is Expander expander) expander.IsExpanded = true;
            if (parent is TabItem tab) tab.IsSelected = true;
        }
        field.BringIntoView();
        field.Focus();
        field.SelectAll();
        return false;
    }

    private static TextBox? FirstError(FrameworkElement root)
    {
        if (root is TextBox box)
            return Validation.GetHasError(box) && box.GetBindingExpression(TextBox.TextProperty)?.ParentBinding is NumberBinding
                ? box : null;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<FrameworkElement>())
            if (FirstError(child) is { } invalid) return invalid;
        return null;
    }
}
