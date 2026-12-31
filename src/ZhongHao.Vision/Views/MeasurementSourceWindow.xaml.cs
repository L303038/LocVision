using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Views;

internal sealed record MeasurementChoice(MeasurementLink Link,string Source,string Field,string Preview,bool Connected)
{
    public string Hint => $"{Source} · {Field}  ({Link.Field})\n{Preview}";
}

public partial class MeasurementSourceWindow : Window
{
    private readonly IReadOnlyList<MeasurementChoice> _all;
    private readonly MeasurementLink? _current;
    private readonly string _help;
    internal MeasurementChoice? Choice => Entries.SelectedItem as MeasurementChoice;

    internal MeasurementSourceWindow(string title,MeasurementInput type,IReadOnlyList<MeasurementChoice> rows,MeasurementLink? current)
    {
        _all=rows;
        _current=current;
        _help=type switch
        {
            MeasurementInput.Line=>"先添加沿边找线、直线卡尺、两点构线、主体轴线定位或工位找线工具。",
            MeasurementInput.Circle=>"先添加圆定位、内外径测量、三点构圆或区域外接圆工具。",
            MeasurementInput.Region=>"先添加灰度提取区域、提取连通区域、点位区域或集合运算工具。",
            MeasurementInput.Point=>"先添加坐标构点、区域重心、圆定位或找线工具。",
            MeasurementInput.Series=>"先添加提取连通区域或区域面积筛选工具。",
            _=>"先在同一流程中添加输出数值的工具。"
        };
        InitializeComponent();
        Heading.Text=title;
        Summary.Text="按节点名称或字段搜索。右栏显示上次试跑的值，运行时读取本轮新结果。";
        Filter();
        Loaded+=(_,_)=>{ Search.Focus(); if (Choice!=null) Entries.ScrollIntoView(Choice); };
    }
    private void Filter()
    {
        if (Entries==null) return;
        string text=Search.Text.Trim();
        var list=_all.Where(row=>row.Hint.Contains(text,StringComparison.OrdinalIgnoreCase)).ToList();
        Entries.ItemsSource=list;
        Entries.SelectedItem=list.FirstOrDefault(row=>row.Link==_current) ?? list.FirstOrDefault();
        if (Choice is { } selected) Entries.ScrollIntoView(selected);
        Empty.Visibility=list.Count==0 ? Visibility.Visible : Visibility.Collapsed;
        Empty.Text=_all.Count==0 ? "还没有可选的结果。\n"+_help : "没有匹配的节点或字段。";
        Refresh();
    }
    private void Refresh()
    {
        if (Apply==null) return;
        Apply.IsEnabled=Choice!=null;
        Info.Text=Choice==null ? "" : Choice.Connected ? Choice.Source+" · "+Choice.Field :
            "该工具尚未连到本节点。请在运行前接好流程线。";
    }
    private void Search_Changed(object sender,TextChangedEventArgs e)=>Filter();
    private void Selection_Changed(object sender,SelectionChangedEventArgs e)=>Refresh();
    private void Apply_Click(object sender,RoutedEventArgs e) { if (Choice!=null) DialogResult=true; }
    private void Entries_DoubleClick(object sender,MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject target && ItemsControl.ContainerFromElement(Entries,target) is ListBoxItem && Choice!=null)
            DialogResult=true;
    }
}
