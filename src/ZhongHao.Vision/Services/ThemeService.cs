using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

/// <summary>
/// 运行期主题配色：把 ThemePalette 的颜色写入资源字典中的 SolidColorBrush，
/// 由于 XAML 里的 StaticResource 引用的是同一个画刷实例，所有界面会即时刷新。
/// </summary>
public sealed class ThemeService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _configPath;

    public ThemeService(string dataRoot)
    {
        _configPath = Path.Combine(dataRoot, "theme.json");
    }

    public ThemePalette Current { get; private set; } = ThemePalette.Default.Clone();

    public event Action? PaletteChanged;

    public ThemePalette Load()
    {
        try
        {
            if (File.Exists(_configPath))
            {
                var saved = JsonSerializer.Deserialize<ThemePalette>(File.ReadAllText(_configPath), JsonOptions);
                if (saved is not null) Current = saved;
            }
        }
        catch (Exception ex) { AppLog.Error("界面配色读取失败，已使用默认方案", ex); }
        Apply(Current);
        return Current;
    }

    public void Save(ThemePalette palette)
    {
        string temporary = _configPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_configPath)!);
            File.WriteAllText(temporary, JsonSerializer.Serialize(palette, JsonOptions));
            File.Move(temporary, _configPath, overwrite: true);
            Apply(palette);
        }
        catch (Exception ex)
        {
            AppLog.Error("界面配色保存失败", ex);
            throw;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public void Apply(ThemePalette palette)
    {
        Current = palette.Clone();
        ApplyBrush("WindowBrush", palette.Window, ThemePalette.Default.Window);
        ApplyBrush("PanelBrush", palette.Panel, ThemePalette.Default.Panel);
        ApplyBrush("CardBrush", palette.Card, ThemePalette.Default.Card);
        ApplyBrush("HoverBrush", palette.Hover, ThemePalette.Default.Hover);
        ApplyBrush("SelectedBrush", palette.Selected, ThemePalette.Default.Selected);
        ApplyBrush("BorderBrush", palette.Border, ThemePalette.Default.Border);
        ApplyBrush("TextBrush", palette.Text, ThemePalette.Default.Text);
        ApplyBrush("MutedBrush", palette.Muted, ThemePalette.Default.Muted);
        ApplyBrush("AccentBrush", palette.Accent, ThemePalette.Default.Accent);
        ApplyBrush("BlueBrush", palette.Blue, ThemePalette.Default.Blue);
        ApplyBrush("DangerBrush", palette.Danger, ThemePalette.Default.Danger);
        ApplyBrush("WarningBrush", palette.Warning, ThemePalette.Default.Warning);
        ApplyBrush("InputBrush", palette.Input, ThemePalette.Default.Input);
        ApplyBrush("OnAccentBrush", PrimaryButtonText(palette), "#FFFFFF");
        PaletteChanged?.Invoke();
    }

    private static string PrimaryButtonText(ThemePalette palette)
    {
        var accent = ThemePalette.ParseColor(palette.Accent, ThemePalette.Default.Accent);
        var surface = ThemePalette.ParseColor(palette.Panel, ThemePalette.Default.Panel);
        double opacity = accent.A / 255d;
        double luminance = 0.2126 * Linearize(accent.R, surface.R) + 0.7152 * Linearize(accent.G, surface.G)
            + 0.0722 * Linearize(accent.B, surface.B);
        return (luminance + 0.05) / 0.05 >= 1.05 / (luminance + 0.05) ? "#000000" : "#FFFFFF";

        double Linearize(byte foreground, byte background)
        {
            double channel = (foreground * opacity + background * (1 - opacity)) / 255d;
            return channel <= 0.04045 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4);
        }
    }

    private static ResourceDictionary? FindBrushDictionary(string key)
    {
        var root = Application.Current?.Resources;
        if (root is null) return null;
        if (root.Contains(key) && root[key] is Brush) return root;
        foreach (var merged in root.MergedDictionaries)
            if (merged.Contains(key) && merged[key] is Brush) return merged;
        return null;
    }

    private static void ApplyBrush(string key, string value, string fallback)
    {
        // XAML 中定义的画刷会被 WPF 冻结，不能直接改 Color；
        // 用新画刷实例替换资源，配合 DynamicResource 会自动刷新整个界面。
        var dict = FindBrushDictionary(key);
        if (dict is not null)
            dict[key] = new SolidColorBrush(ThemePalette.ParseColor(value, fallback));
    }
}
