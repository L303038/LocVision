using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ZhongHao.Vision.ViewModels;

namespace ZhongHao.Vision.Views;

public partial class ThemeSettingsWindow
{
    private bool _updating=true;
    private string _partKey="Accent";
    private readonly Dictionary<string,string> _undo=new();
    private ColorItem? Part=>ColorsControl.SelectedItem as ColorItem;

    private void StartPicker()
    {
        foreach(var hex in new[]{"#FFFFFF","#F2F6FA","#DCE6EE","#AABCCB","#8195A9","#64788C","#40596F","#223548","#101B28","#000000",
            "#E84654","#F07A28","#F3BF2E","#78BF47","#0DA66D","#00A6AC","#159BD8","#2864CA","#8257D8","#CC4C99"})
        {
            var c=(Color)ColorConverter.ConvertFromString(hex);
            var button=new Button { Tag=c,ToolTip=hex,MinWidth=0,Height=30,Margin=new Thickness(2),
                HorizontalContentAlignment=HorizontalAlignment.Stretch,VerticalContentAlignment=VerticalAlignment.Stretch,
                Padding=new Thickness(0),Cursor=Cursors.Hand,
                Content=new Border { Background=new SolidColorBrush(c),CornerRadius=new CornerRadius(4),
                    BorderThickness=new Thickness(1),BorderBrush=new SolidColorBrush(Color.FromArgb(45,0,0,0)) } };
            button.Click+=(_,_)=>SelectColor(c);
            Swatches.Children.Add(button);
        }
        _viewModel.Colors.CollectionChanged+=(_,_) =>
        {
            if(_viewModel.Colors.Count==0) _undo.Clear();
            if(_viewModel.Colors.LastOrDefault()?.Key==_partKey) ColorsControl.SelectedItem=_viewModel.Colors.Last();
        };
        _updating=false;
        ColorsControl.SelectedItem=_viewModel.Colors.First(c=>c.Key==_partKey);
    }
    private void ChooseColor(object sender,SelectionChangedEventArgs e)
    {
        if(Part is not { } item) return;
        _partKey=item.Key;
        PartTitle.Text=item.Label;
        _undo.TryAdd(item.Key,item.Value);
        if(item.Swatch is SolidColorBrush brush) SetSliders(brush.Color);
    }
    private void UndoColor_Click(object sender,RoutedEventArgs e)
    {
        if(Part is not { } item || !_undo.TryGetValue(item.Key,out var previous)) return;
        item.Value=previous;
        SetSliders(((SolidColorBrush)item.Swatch).Color);
    }

    internal void SelectColor(Color c)
    {
        if(Part==null) return;
        SetSliders(c);
        UpdatePicker(true);
    }
    private void SetSliders(Color c)
    {
        _updating=true;
        double r=c.R/255d,g=c.G/255d,b=c.B/255d;
        double max=Math.Max(r,Math.Max(g,b)),min=Math.Min(r,Math.Min(g,b)),d=max-min;
        if(d>0)
        {
            double h=max==r ? (g-b)/d : max==g ? 2+(b-r)/d : 4+(r-g)/d;
            Hue.Value=(60*h+360)%360;
        }
        Brightness.Value=max*100;
        Saturation.Value=max>0 ? d/max*100 : 0;
        Alpha.Value=c.A;
        _updating=false;
        UpdatePicker(false);
    }

    private void Code_Changed(object sender,TextChangedEventArgs e)
    {
        if (_updating || sender is not TextBox box || !box.IsKeyboardFocused || box.Text.Length is not (7 or 9)) return;
        if(box.Text[0]=='#' && box.Text.Skip(1).All(Uri.IsHexDigit))
            SetSliders((Color)ColorConverter.ConvertFromString(box.Text));
    }

    private static Color Hsv(double hue,double s,double v,byte alpha=255)
    {
        double h=hue%360/60d;
        double c=v*s,x=c*(1-Math.Abs(h%2-1)),m=v-c;
        (double r,double g,double b)=((int)h) switch
        {
            0=>(c,x,0d),1=>(x,c,0d),2=>(0d,c,x),3=>(0d,x,c),4=>(x,0d,c),_=>(c,0d,x)
        };
        byte Channel(double component)=>(byte)Math.Clamp(Math.Round((component+m)*255),0,255);
        return Color.FromArgb(alpha,Channel(r),Channel(g),Channel(b));
    }

    private void UpdatePicker(bool commit)
    {
        if(_updating || Part is not { } item) return;
        _updating=true;
        try
        {
            double h=Hue.Value,s=Saturation.Value/100,v=Brightness.Value/100;
            var c=Hsv(h,s,v,(byte)Math.Round(Alpha.Value));
            HueBase.Fill=new SolidColorBrush(Hsv(h,1,1));
            Saturation.Background=new LinearGradientBrush(Hsv(h,0,v),Hsv(h,1,v),0);
            Brightness.Background=new LinearGradientBrush(Colors.Black,Hsv(h,s,1),0);
            Alpha.Background=new LinearGradientBrush(Hsv(h,s,v,0),Hsv(h,s,v),0);
            HueText.Text=$"{h:0}°";SaturationText.Text=$"{s*100:0}%";
            BrightnessText.Text=$"{v*100:0}%";AlphaText.Text=$"{Alpha.Value*100/255:0}%";
            Canvas.SetLeft(Marker,Math.Clamp(s*ColorPlane.ActualWidth-8,-3,Math.Max(-3,ColorPlane.ActualWidth-13)));
            Canvas.SetTop(Marker,Math.Clamp((1-v)*ColorPlane.ActualHeight-8,-3,Math.Max(-3,ColorPlane.ActualHeight-13)));
            if(commit)
            {
                item.Value=c.A==255 ? $"#{c.R:X2}{c.G:X2}{c.B:X2}" : c.ToString();
                Feedback.Text="";
            }
        }
        finally { _updating=false; }
    }

    internal void SelectPlane(double x,double y)
    {
        _updating=true;
        Saturation.Value=100*Math.Clamp(x,0,1);
        Brightness.Value=100*(1-Math.Clamp(y,0,1));
        _updating=false;
        UpdatePicker(true);
    }
    private void DragPlane(MouseEventArgs e)
    {
        var p=e.GetPosition(ColorPlane);
        SelectPlane(p.X/Math.Max(1,ColorPlane.ActualWidth),p.Y/Math.Max(1,ColorPlane.ActualHeight));
    }
    private void Plane_Down(object sender,MouseButtonEventArgs e)
    { ColorPlane.Focus();ColorPlane.CaptureMouse();DragPlane(e);e.Handled=true; }
    private void Plane_Move(object sender,MouseEventArgs e)
    { if(ColorPlane.IsMouseCaptured && e.LeftButton==MouseButtonState.Pressed) DragPlane(e); }
    private void Plane_Up(object sender,MouseButtonEventArgs e)
    { if(ColorPlane.IsMouseCaptured) { DragPlane(e);ColorPlane.ReleaseMouseCapture(); } }
    private void Plane_SizeChanged(object sender,SizeChangedEventArgs e) => UpdatePicker(false);
    private void Plane_Key(object sender,KeyEventArgs e)
    {
        switch(e.Key)
        {
            case Key.Left:Saturation.Value--;break;
            case Key.Right:Saturation.Value++;break;
            case Key.Up:Brightness.Value++;break;
            case Key.Down:Brightness.Value--;break;
            default:return;
        }
        e.Handled=true;
    }
    private void Slider_Changed(object sender,RoutedPropertyChangedEventArgs<double> e)=>UpdatePicker(true);
}
