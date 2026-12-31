using System.Windows;
using System.Windows.Controls;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Views;

public partial class PlcConnectionsWindow : Window
{
    private readonly PlcConnections _connections;
    private bool _closed;
    internal PlcConnectionsWindow(PlcConnections connections)
    {
        _connections = connections;
        InitializeComponent();
        _connections.Changed += RefreshLater;
        Feedback.Text = connections.LoadError ?? "保存后点「连接」。在 I/O 控制选择「复用通信」可勾选在线设备。";
        Refresh();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _connections.Changed -= RefreshLater;
        base.OnClosed(e);
    }

    private void RefreshLater()
    {
        if (!Dispatcher.HasShutdownStarted) Dispatcher.InvokeAsync(() => { if (!_closed) Refresh(); });
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (WorkflowTcpAddress.TrySplit(AddressBox.Text, out string host, out int pasted))
            {
                AddressBox.Text = host;
                PortBox.Text = pasted.ToString();
            }
            if (!int.TryParse(PortBox.Text, out int port) || !int.TryParse(UnitBox.Text, out int unit))
                throw new ArgumentException("请填写数字端口和单元 ID。");
            var address = new PlcConnections.Address(NameBox.Text.Trim(), AddressBox.Text.Trim(), port, unit);
            _connections.Add(address);
            Feedback.Text = $"已保存 {address.Name}。点击对应行的「连接」建立通信。";
            NameBox.Clear();
            AddressBox.Clear();
        }
        catch (Exception ex) { Feedback.Text = ex.Message; }
    }

    private void Refresh()
    {
        var devices = _connections.Devices;
        Summary.Text = $"PLC 列表    ·    在线 {devices.Count(d => d.Service.Peers.Count > 0)} / {devices.Count}";
        Rows.Children.Clear();
        if (devices.Count == 0)
            Rows.Children.Add(new TextBlock { Text = "暂无设备。可在上方逐台添加 PLC。", Margin = new Thickness(0,12,0,0) });
        foreach (var device in devices)
        {
            var addr = device.Address;
            var service = device.Service;
            var row = new DockPanel { Margin = new Thickness(0,5,5,8) };
            var remove = new Button { Content = "移除", IsEnabled = !service.IsRunning, Margin = new Thickness(8,0,0,0) };
            remove.Click += (_, _) =>
            {
                try { _connections.Remove(device); Feedback.Text = $"已移除 {addr.Name}。"; }
                catch (Exception ex) { Feedback.Text = ex.Message; }
            };
            DockPanel.SetDock(remove, Dock.Right);
            row.Children.Add(remove);
            bool running = service.IsRunning;
            var action = new Button { Content = running ? "断开" : "连接", MinWidth = 70, Margin = new Thickness(8,0,0,0) };
            action.Click += async (_, _) =>
            {
                try
                {
                    if (running) service.Stop();
                    else await _connections.ConnectAsync(device);
                }
                catch (Exception ex) { Feedback.Text = ex.Message; }
            };
            DockPanel.SetDock(action, Dock.Right);
            row.Children.Add(action);
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = $"{addr.Name}     {addr.Host}:{addr.Port}     单元 ID {addr.Unit}",
                FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            var status = new TextBlock { Text = service.Status, TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = service.Status, Margin = new Thickness(0,3,0,0) };
            status.SetResourceReference(TextBlock.ForegroundProperty, service.Peers.Count > 0 ? "AccentBrush" : "MutedBrush");
            text.Children.Add(status);
            row.Children.Add(text);
            Rows.Children.Add(row);
        }
    }
}
