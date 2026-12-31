using System.Windows.Media;

namespace ZhongHao.Vision.Models;

/// <summary>界面配色方案。颜色以 #RRGGBB 保存，便于写入 JSON 配置文件。</summary>
public sealed class ThemePalette
{
    public string Name { get; set; } = "纯白天蓝";
    public string Window { get; set; } = "#FFFFFF";
    public string Panel { get; set; } = "#F2F8FD";
    public string Card { get; set; } = "#FFFFFF";
    public string Hover { get; set; } = "#E4F2FC";
    public string Selected { get; set; } = "#D3E9F9";
    public string Border { get; set; } = "#D5E3EE";
    public string Text { get; set; } = "#223548";
    public string Muted { get; set; } = "#6E8397";
    public string Accent { get; set; } = "#159BD8";
    public string Blue { get; set; } = "#3EB6EF";
    public string Danger { get; set; } = "#E2566B";
    public string Warning { get; set; } = "#E5A23C";
    public string Input { get; set; } = "#FFFFFF";

    public static ThemePalette Default => new();

    public static IReadOnlyList<ThemePalette> Presets { get; } = new[]
    {
        new ThemePalette { Name = "纯白天蓝" },
        new ThemePalette
        {
            Name = "冰川蓝", Window="#FBFDFF", Panel="#EAF4FC", Card="#FFFFFF", Hover="#DCEEFF",
            Selected="#C7E4FA", Border="#C9DFF0", Text="#1D344A", Muted="#65809A",
            Accent="#0E86C9", Blue="#2FB0F2", Danger="#D94E63", Warning="#DE9A2B", Input="#FFFFFF"
        },
        new ThemePalette
        {
            Name = "薄荷清透", Window="#FFFFFF", Panel="#EFF9F6", Card="#FFFFFF", Hover="#DDF3EC",
            Selected="#C6E9DC", Border="#CFE7DE", Text="#1F3B34", Muted="#6C8B82",
            Accent="#0FA98A", Blue="#39B6DC", Danger="#E2566B", Warning="#E5A23C", Input="#FFFFFF"
        },
        new ThemePalette
        {
            Name = "暖阳橙", Window="#FFFFFF", Panel="#FFF7EC", Card="#FFFFFF", Hover="#FFEDD6",
            Selected="#FFE0B8", Border="#F0DCC2", Text="#3D2F22", Muted="#8B7865",
            Accent="#E58924", Blue="#4FA9D8", Danger="#D9504F", Warning="#D99322", Input="#FFFFFF"
        },
        new ThemePalette
        {
            Name = "经典深色", Window="#0E151C", Panel="#151F28", Card="#1A2630", Hover="#23333F",
            Selected="#245063", Border="#2C3D49", Text="#E7F0F5", Muted="#8CA1AF",
            Accent="#26D3A2", Blue="#36A9E1", Danger="#FF5B6C", Warning="#F3C969", Input="#101920"
        }
    };

    public ThemePalette Clone() => (ThemePalette)MemberwiseClone();

    /// <summary>把字符串颜色安全转成 WPF Color，非法值回退到默认方案对应项。</summary>
    public static Color ParseColor(string? value, string fallback)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(value))
                return (Color)ColorConverter.ConvertFromString(value)!;
        }
        catch { }
        try { return (Color)ColorConverter.ConvertFromString(fallback)!; }
        catch { return Colors.White; }
    }
}
