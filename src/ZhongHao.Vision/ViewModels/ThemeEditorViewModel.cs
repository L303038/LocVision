using System.Collections.ObjectModel;
using System.Windows.Media;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.ViewModels;

public sealed class ColorItem : ObservableObject
{
    private string _value;
    public string Key { get; }
    public string Label { get; }
    public string Value { get => _value; set { if (Set(ref _value, Normalize(value))) OnPropertyChanged(nameof(Swatch)); } }
    public Brush Swatch
    {
        get
        {
            try { return new SolidColorBrush((Color)ColorConverter.ConvertFromString(Value)!); }
            catch { return new SolidColorBrush(Colors.Gray); }
        }
    }

    public ColorItem(string key, string label, string value)
    {
        Key = key; Label = label; _value = Normalize(value);
    }

    private static string Normalize(string value)
    {
        value = (value ?? string.Empty).Trim();
        if (!value.StartsWith('#')) value = "#" + value;
        return value.ToUpperInvariant();
    }
}

public sealed class ThemeEditorViewModel : ObservableObject
{
    private string _presetName = ThemePalette.Default.Name;
    private ThemePalette _palette = ThemePalette.Default.Clone();

    public ObservableCollection<ColorItem> Colors { get; } = new();
    public IReadOnlyList<string> PresetNames => ThemePalette.Presets.Select(p => p.Name).ToArray();

    public string PresetName
    {
        get => _presetName;
        set
        {
            if (!Set(ref _presetName, value)) return;
            var preset = ThemePalette.Presets.FirstOrDefault(p => p.Name == value);
            if (preset is not null) LoadPalette(preset);
        }
    }

    public ThemeEditorViewModel(ThemePalette current)
    {
        LoadPalette(current);
        _presetName = ThemePalette.Presets.Any(p => p.Name == current.Name) ? current.Name : "自定义";
    }

    internal void ResetToDefault()
    {
        var defaults = ThemePalette.Default;
        Set(ref _presetName, defaults.Name, nameof(PresetName));
        LoadPalette(defaults);
    }

    private void LoadPalette(ThemePalette palette)
    {
        _palette = palette.Clone();
        Colors.Clear();
        foreach (var item in Describe(palette)) Colors.Add(item);
    }

    public ThemePalette BuildPalette()
    {
        var result = _palette.Clone();
        foreach (var item in Colors)
            SetColor(result, item.Key, item.Value);
        result.Name = PresetName;
        return result;
    }

    private static IEnumerable<ColorItem> Describe(ThemePalette p)
    {
        yield return new ColorItem("Window", "窗口背景", p.Window);
        yield return new ColorItem("Panel", "面板 / 标题栏", p.Panel);
        yield return new ColorItem("Card", "卡片背景", p.Card);
        yield return new ColorItem("Input", "输入框背景", p.Input);
        yield return new ColorItem("Hover", "悬停高亮", p.Hover);
        yield return new ColorItem("Selected", "选中项", p.Selected);
        yield return new ColorItem("Border", "边框 / 分隔线", p.Border);
        yield return new ColorItem("Text", "正文文字", p.Text);
        yield return new ColorItem("Muted", "次要文字", p.Muted);
        yield return new ColorItem("Accent", "主色 / 通过 / 强调", p.Accent);
        yield return new ColorItem("Blue", "辅助色 / 未检", p.Blue);
        yield return new ColorItem("Danger", "失败 / 危险", p.Danger);
        yield return new ColorItem("Warning", "警告", p.Warning);
    }

    private static void SetColor(ThemePalette palette, string key, string value)
    {
        switch (key)
        {
            case "Window": palette.Window = value; break;
            case "Panel": palette.Panel = value; break;
            case "Card": palette.Card = value; break;
            case "Input": palette.Input = value; break;
            case "Hover": palette.Hover = value; break;
            case "Selected": palette.Selected = value; break;
            case "Border": palette.Border = value; break;
            case "Text": palette.Text = value; break;
            case "Muted": palette.Muted = value; break;
            case "Accent": palette.Accent = value; break;
            case "Blue": palette.Blue = value; break;
            case "Danger": palette.Danger = value; break;
            case "Warning": palette.Warning = value; break;
        }
    }
}
