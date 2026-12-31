using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Converters;

public sealed class InverseBooleanConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is bool b && !b;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => value is bool b && !b;
}

public sealed class ResultBrushConverter : IValueConverter
{
    private static Brush Resource(string key, byte r, byte g, byte b)
    {
        if (Application.Current?.Resources.Contains(key) == true && Application.Current.Resources[key] is Brush brush)
            return brush;
        return new SolidColorBrush(Color.FromRgb(r, g, b));
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is string text && !text.Equals("OK", StringComparison.OrdinalIgnoreCase) &&
            !text.Equals("NG", StringComparison.OrdinalIgnoreCase))
            return Resource("BlueBrush", 54, 169, 225);
        var ok = value switch
        {
            bool b => b,
            string s => s.Equals("OK", StringComparison.OrdinalIgnoreCase),
            InspectionResult r => r.IsOk,
            _ => false
        };
        return ok ? Resource("AccentBrush", 39, 183, 145) : Resource("DangerBrush", 226, 86, 107);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class UndetectedBrushConverter : IValueConverter
{
    // 未检用天蓝色，与 OK/NG 区分；无未检时用柔和灰
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is int n && n > 0 && Application.Current?.Resources.Contains("BlueBrush") == true)
            return Application.Current.Resources["BlueBrush"];
        return new SolidColorBrush(Color.FromRgb(140, 152, 163));
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class BooleanToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Visibility.Visible : Visibility.Collapsed;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is Visibility.Visible;
}

public sealed class ObjectToStringConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value?.ToString() ?? string.Empty;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => value;
}

public sealed class NullToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        string.IsNullOrWhiteSpace(value?.ToString()) ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
