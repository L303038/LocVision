using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Views;

public partial class AiModelWindow : Window
{
    private readonly AiModelConfig _target;
    private readonly AiModelConfig _draft = new();

    public AiModelWindow(CameraProfile camera)
    {
        InitializeComponent();
        _target = camera.Ai;
        _draft.CopyFrom(_target);
        DataContext = _draft;
        Title = $"{camera.Name} · AI 模型参数";
        CombinedAiBox.IsEnabled = AiFailureBox.IsEnabled = camera.RunVisionTools;
        AiOnlyHint.Visibility = camera.RunVisionTools ? Visibility.Collapsed : Visibility.Visible;
        BackendBox.ItemsSource = new[] { "外部JSON适配器", CameraOnnx.Backend };
        BackendBox.SelectedItem = _draft.Backend;
        if (BackendBox.SelectedIndex < 0)
            Feedback.Text = "请选择 ONNX 或外部 JSON 适配器。";
        BackendBox.SelectionChanged += (_, _) =>
        {
            if (BackendBox.SelectedItem is not string backend) return;
            _draft.Backend = backend;
            Feedback.Text=string.Empty;
            UpdateBackend();
        };
        UpdateBackend();
    }

    private void UpdateBackend()
    {
        bool onnx=_draft.Backend==CameraOnnx.Backend;
        AdapterFields.Visibility=AdapterClasses.Visibility=AdapterProtocol.Visibility=
            onnx?Visibility.Collapsed:Visibility.Visible;
        OnnxHint.Visibility=onnx?Visibility.Visible:Visibility.Collapsed;
        ConfidenceBox.IsEnabled=MaxDetectionsBox.IsEnabled=!onnx;
    }

    private void BrowseModel_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "选择深度学习模型", Filter = _draft.Backend==CameraOnnx.Backend ? "ONNX 模型|*.onnx" : "第三方模型（适配器）|*.onnx;*.pdmodel;*.bin;*.ckpt;*.param|所有文件|*.*" };
        if (dialog.ShowDialog() == true && DataContext is AiModelConfig ai) ai.ModelPath = dialog.FileName;
    }

    private void BrowseAdapter_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "选择 AI 推理适配器", Filter = "适配器程序|*.exe;*.py;*.bat;*.cmd|所有文件|*.*" };
        if (dialog.ShowDialog() == true && DataContext is AiModelConfig ai) ai.AdapterPath = dialog.FileName;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!NumberBinding.Check(this, message => Feedback.Text = message)) return;
        if((_draft.Enabled||!CombinedAiBox.IsEnabled) && BackendBox.SelectedIndex<0) { Feedback.Text="请选择有效的推理后端。";return; }
        if(_draft.Backend==CameraOnnx.Backend)
        {
            if(!string.Equals(_draft.Device,"cpu",StringComparison.OrdinalIgnoreCase))
            { Feedback.Text="内置 ONNX 仅支持 CPU，请将设备设为 cpu。";return; }
            if(!string.IsNullOrWhiteSpace(_draft.ModelPath)&&!_draft.ModelPath.EndsWith(".onnx",StringComparison.OrdinalIgnoreCase))
            { Feedback.Text="请选 .onnx 模型，其他格式须使用适配器。";return; }
        }
        _target.CopyFrom(_draft);
        DialogResult = true;
    }
}
