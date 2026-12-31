using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Views;

public partial class ModbusPanel : UserControl, IDisposable
{
    private sealed record Editor(Grid Row, TextBox Name, ComboBox Area, TextBox Address, TextBox Bit, CheckBox Write);
    private sealed record Indicator(Ellipse Led, TextBlock State, Button Toggle);
    private readonly List<Editor> _edit = [];
    private readonly Dictionary<IoPoint, Indicator> _lamps = new();
    private readonly Dictionary<IoPoint, ushort> _values = new();
    private ModbusMap _map = new();
    private CancellationTokenSource? _stop;
    private ModbusIo? _client;
    private bool _simulation, _writing, _loaded;
    internal bool IsOnline { get; private set; }
    internal bool IsSimulation => _simulation;
    internal bool Editing => EditPane.IsVisible;
    internal bool Running => _stop != null;
    internal string ConnectionLabel { get; private set; } = "未连接";
    internal event Action? ConnectionChanged;
    internal IReadOnlyDictionary<IoPoint, bool> States => _values.ToDictionary(k => k.Key, k => k.Value != 0);
    internal IReadOnlyDictionary<IoPoint, ushort> Values => _values;

    public ModbusPanel()
    {
        InitializeComponent();
        Arm.Checked += (_, _) => UpdateIndicators();
        Arm.Unchecked += (_, _) => UpdateIndicators();
    }

    internal void Init()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            if (File.Exists(OperatorOptions.IoFile))
            {
                var map = OperatorOptions.Read<ModbusMap>(OperatorOptions.IoFile);
                map.Validate(); _map = map;
                MapHint.Text = Hint;
            }
        }
        catch (Exception e) { Feedback.Text = "读取点表失败，已载入未连接示例。" + e.Message; }
        PopulateEndpoint();
        BuildIndicators();
        RefreshPeers();
    }
    private const string Hint = "地址从 0 起算 · 输入只读，寄存器可选择单个位或 16 位整字。";
    private static IoArea Area(int index) => index switch
    {
        4 => IoArea.Holding, 5 => IoArea.Input, _ => (IoArea)(index + 1)
    };
    private void PopulateEndpoint()
    {
        HostBox.Text = _map.Host; PortBox.Text = _map.Port.ToString(); UnitBox.Text = _map.Unit.ToString();
        IntervalBox.Text = _map.Interval.ToString(); AutoReconnect.IsChecked = _map.Reconnect;
    }
    private static int Number(TextBox box, string label, int max)
    {
        if (!int.TryParse(box.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int n) || n < 0 || n > max)
        {
            box.Focus(); throw new ArgumentException($"{label} 需要 0–{max} 的整数。");
        }
        return n;
    }
    private bool ReadMap(bool persist, bool connecting = false)
    {
        try
        {
            var map = new ModbusMap
            {
                Host = Shared ? _map.Host : HostBox.Text.Trim(), Port = Shared ? _map.Port : Number(PortBox, "端口", 65535),
                Unit = Number(UnitBox, "单元 ID", 255), Interval = Number(IntervalBox, "轮询间隔", 60000),
                Reconnect = Shared ? _map.Reconnect : AutoReconnect.IsChecked == true,
                Points = EditPane.Visibility != Visibility.Visible ? _map.Points : _edit.Select(x =>
                    new IoPoint(x.Name.Text.Trim(), Area(x.Area.SelectedIndex),
                        (ushort)Number(x.Address, "点位地址", 65535), x.Bit.IsEnabled ? Number(x.Bit, "寄存器位", 15) : 0,
                        x.Write.IsEnabled && x.Write.IsChecked == true, Whole: x.Area.SelectedIndex >= 4)).ToList()
            };
            map.Validate(connecting);
            if (persist) OperatorOptions.Save(OperatorOptions.IoFile, map);
            _map = map;
            if (persist)
            {
                CloseEditor();
                BuildIndicators();
                MapHint.Text = Hint;
                Feedback.Text = $"已保存 {map.Points.Count} 个点位和连接参数。";
            }
            return true;
        }
        catch (Exception e) { Feedback.Text = e.Message; return false; }
    }

    private void Save_Click(object sender, RoutedEventArgs e) => ReadMap(true);
    private void Cancel_Click(object sender, RoutedEventArgs e) { CloseEditor(); Feedback.Text = "未保存点位修改。"; }
    private void CloseEditor()
    {
        _edit.Clear(); Editors.Children.Clear(); EditPane.Visibility = Visibility.Collapsed; LivePane.Visibility = Visibility.Visible;
        SourceBox.IsEnabled = ConnectButton.IsEnabled = SimulateButton.IsEnabled = SaveEndpoint.IsEnabled = true;
    }
    private void Edit_Click(object sender, RoutedEventArgs e)
    {
        if (_stop != null || _simulation) return;
        EditPane.Visibility = Visibility.Visible; LivePane.Visibility = Visibility.Collapsed;
        SourceBox.IsEnabled = ConnectButton.IsEnabled = SimulateButton.IsEnabled = SaveEndpoint.IsEnabled = false;
        foreach (var p in _map.Points) AddEditor(p);
        Feedback.Text = "线圈与保持寄存器可手动写入。整字写会替换该地址的全部 16 位，请核对授权。";
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        if (_edit.Count >= 256) { Feedback.Text = "最多配置 256 个点位。"; return; }
        var taken = _edit.Where(x => x.Area.SelectedIndex == 1).Select(x => x.Address.Text).ToHashSet();
        int a = Enumerable.Range(0, 257).First(i => !taken.Contains(i.ToString()));
        AddEditor(new("输入 " + a, IoArea.Discrete, (ushort)a));
        EditorsScroll.ScrollToEnd();
    }

    private void AddEditor(IoPoint p)
    {
        var row = new Grid { Margin = new Thickness(6, 4, 4, 4) };
        foreach (var s in new[] { "45", "1.6*", "1.3*", "*", "90", "100", "60" })
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = (GridLength)new GridLengthConverter().ConvertFromInvariantString(s)! });
        T Put<T>(T element, int col) where T : FrameworkElement
        {
            element.Margin = new Thickness(0,0,10,0);
            Grid.SetColumn(element, col); row.Children.Add(element); return element;
        }
        var index = Put(new TextBlock { Text = (_edit.Count+1).ToString("00"), Foreground = Ink("MutedBrush") }, 0);
        var name = Put(new TextBox { Text = p.Name, MaxLength = 64 }, 1);
        var type = Put(new ComboBox
        {
            ItemsSource = new[] { "线圈", "离散输入", "保持寄存器位", "输入寄存器位", "保持寄存器 · 整字", "输入寄存器 · 整字" },
            SelectedIndex = p.Whole ? (p.Area == IoArea.Holding ? 4 : 5) : (int)p.Area - 1
        }, 2);
        var address = Put(new TextBox { Text = p.Address.ToString() }, 3);
        var bit = Put(new TextBox { Text = p.Bit.ToString() }, 4);
        var write = Put(new CheckBox { IsChecked = p.Writable, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center }, 5);
        var remove = Put(new Button { Style = (Style)FindResource("Bare"), Foreground = Ink("DangerBrush"), Content = "移除" }, 6);
        void Fields()
        {
            bit.IsEnabled = type.SelectedIndex is 2 or 3;
            write.IsEnabled = type.SelectedIndex is 0 or 2 or 4;
            bit.Visibility = bit.IsEnabled ? Visibility.Visible : Visibility.Hidden;
            if (!write.IsEnabled) write.IsChecked = false;
        }
        type.SelectionChanged += (_, _) => { write.IsChecked = false; Fields(); };
        address.TextChanged += (_, _) => write.IsChecked = false;
        bit.TextChanged += (_, _) => write.IsChecked = false;
        Fields();
        var editor = new Editor(row, name, type, address, bit, write);
        _edit.Add(editor);
        remove.Click += (_, _) =>
        {
            _edit.Remove(editor); Editors.Children.Remove(row);
            for (int i=0;i<_edit.Count;i++) ((TextBlock)_edit[i].Row.Children[0]).Text = (i+1).ToString("00");
        };
        Editors.Children.Add(row);
    }

    private Brush Ink(string key) => (Brush)FindResource(key);
    internal void PaletteChanged()
    {
        foreach (var x in _lamps.Values)
        {
            if (x.Led.Parent is DockPanel dock && dock.Parent is Border row)
            {
                row.Background = Ink("PanelBrush");
                ((TextBlock)dock.Children[3]).Foreground = Ink("MutedBrush");
            }
        }
        StateText.Foreground = IsOnline ? Ink("GoodInk") : Ink("WarningBrush");
        UpdateIndicators();
    }

    private void BuildIndicators()
    {
        Inputs.Children.Clear(); Outputs.Children.Clear(); _lamps.Clear(); _values.Clear();
        foreach (var p in _map.Points)
        {
            var dock = new DockPanel { LastChildFill = true };
            var lamp = new Ellipse { Width = 11, Height = 11, Margin = new Thickness(3,0,11,0) };
            var text = new TextBlock { Text = p.Name, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = p.Name };
            var address = new TextBlock { Text = p.Location, Width = p.Whole ? 158 : 137, Foreground = Ink("MutedBrush"), FontSize = 12 };
            var status = new TextBlock { Width = 54, FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Center };
            var toggle = new Button { Width = 84, Padding = new Thickness(2), MinHeight=29, Margin = new Thickness(9,0,0,0) };
            DockPanel.SetDock(toggle, Dock.Right); DockPanel.SetDock(status, Dock.Right); DockPanel.SetDock(address, Dock.Right);
            dock.Children.Add(lamp); dock.Children.Add(toggle); dock.Children.Add(status); dock.Children.Add(address); dock.Children.Add(text);
            var block = new Border { Background = Ink("PanelBrush"), CornerRadius = new CornerRadius(5), Padding = new Thickness(9,9,9,9),
                Margin = new Thickness(0,0,0,6), Child = dock };
            (p.Output ? Outputs : Inputs).Children.Add(block);
            _lamps[p] = new(lamp, status, toggle);
            toggle.Click += async (_, _) => await ToggleAsync(p);
        }
        UpdateIndicators();
    }

    private void UpdateIndicators()
    {
        foreach (var (p, d) in _lamps)
        {
            var known = _values.TryGetValue(p, out ushort value);
            bool on = value != 0;
            d.Led.Fill = d.State.Foreground = known && on ? Ink("GoodInk") : known ? Ink("MutedBrush") : Brushes.SlateGray;
            d.State.Text = !known ? "—" : p.Whole ? value.ToString(CultureInfo.InvariantCulture) : on ? "ON" : "OFF";
            d.State.ToolTip = known && p.Whole ? $"无符号 16 位 · 0x{value:X4}" : null;
            d.Toggle.IsEnabled = !_writing && known && (_simulation || IsOnline && p.Writable && Arm.IsChecked == true);
            d.Toggle.Content = _simulation ? p.Whole ? "模拟值…" : on ? "模拟关" : "模拟开" : !p.Output ? "只读"
                : !p.Writable || Arm.IsChecked != true ? "已锁定" : p.Whole ? "写数值…" : on ? "写 OFF" : "写 ON";
        }
        string Count(bool output, int total) => _values.Count == 0 && total > 0
            ? $"读取  — / {total}" : $"已读取  {_values.Count(k => k.Key.Output == output)} / {total}";
        InputsCounter.Text = Count(false, Inputs.Children.Count);
        OutputsCounter.Text = Count(true, Outputs.Children.Count);
    }

    private void SetState(string state, bool online)
    {
        ConnectionLabel = state; IsOnline = online;
        StateText.Text = state + (_stop == null ? "" : $"    {ActiveEndpoint}   ·   ID {ActiveUnit}");
        StateText.Foreground = online ? Ink("GoodInk") : Ink("WarningBrush");
        bool idle = _stop == null && !_simulation;
        DisconnectButton.IsEnabled = !idle;
        SourceBox.IsEnabled = ConnectButton.IsEnabled = SimulateButton.IsEnabled = Endpoint.IsEnabled = EditButton.IsEnabled = idle;
        Arm.IsEnabled = online && !_writing && _map.Points.Any(x => x.Writable);
        if (!online) { Arm.IsChecked = false; _values.Clear(); ReadTime.Text = ""; }
        UpdateIndicators();
        ConnectionChanged?.Invoke();
    }

    private void Simulate_Click(object sender, RoutedEventArgs e)
    {
        if (_stop != null || _simulation) return;
        _simulation = true;
        SetState("离线模拟", false);
        foreach (var p in _map.Points) _values[p] = 0;
        Feedback.Text = "仅本机模拟，点位不会发送给 PLC，也不会触发检测。";
        UpdateIndicators();
    }

    private void Disconnect_Click(object sender, RoutedEventArgs e) => Disconnect();
    internal void Disconnect()
    {
        _stop?.Cancel();
        if (_watches.Count > 0) _stop?.Dispose();
        _stop = null; _client?.Dispose(); _client = null; _simulation = false;
        ClearWatches();
        SetState("未连接", false);
        RefreshPeers();
        Feedback.Text = Shared ? "已停止监视。通信窗口中的原连接仍然保留。" : "已断开，显示值已清空。没有向 PLC 写入复位指令。";
    }

    internal static string ConnectionFailure(Exception error)
    {
        if (error is OperationCanceledException or TimeoutException) return "连接或读取超时，请检查地址和网络。";
        if (error is EndOfStreamException) return "PLC 已断开连接。";
        if (error.GetBaseException() is not SocketException socket) return error.Message;
        return socket.SocketErrorCode switch
        {
            SocketError.ConnectionRefused => "连接被拒绝，请核对 PLC 地址、端口和 Modbus TCP 服务。",
            SocketError.TimedOut => "连接或读取超时，请检查网络。",
            SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.Shutdown => "PLC 通信中断。",
            SocketError.HostNotFound or SocketError.HostUnreachable or SocketError.NetworkUnreachable => "无法到达 PLC，请检查主机名、地址和网络。",
            _ => $"PLC 通信异常（{socket.ErrorCode}）。"
        };
    }

    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        if (_stop != null || _simulation || !ReadMap(false, !Shared)) return;
        if (Shared) { StartWatches(); return; }
        using var stop = new CancellationTokenSource();
        _stop = stop;
        int attempts = 0;
        while (!stop.IsCancellationRequested)
        {
            SetState(attempts == 0 ? "连接中" : $"重连 {attempts}", false);
            Feedback.Text = "正在读取点表…";
            var token = stop.Token;
            try
            {
                using var plc = new ModbusIo(_map);
                _client = plc;
                await plc.ConnectAsync(token);
                while (!token.IsCancellationRequested)
                {
                    var next = await plc.ReadAsync(token);
                    if (token.IsCancellationRequested) return;
                    if (!IsOnline)
                    {
                        SetState("已连接", true);
                        Feedback.Text = "读取正常。请核实设备状态和点位后再解锁手动输出。";
                    }
                    attempts = 0;
                    if (_writing) { await Task.Delay(_map.Interval, token); continue; }
                    _values.Clear();
                    foreach (var kv in next) _values[kv.Key] = kv.Value;
                    ReadTime.Text = DateTime.Now.ToString("HH:mm:ss.fff") + "  读取";
                    UpdateIndicators();
                    await Task.Delay(_map.Interval, token);
                }
            }
            catch (Exception ex)
            {
                if (stop.IsCancellationRequested) return;
                _client = null;
                string why = ConnectionFailure(ex);
                if (!_map.Reconnect)
                {
                    _stop = null; SetState("连接失败", false);
                    Feedback.Text = why;
                    return;
                }
                attempts++;
                int delay = Math.Min(12, 2 * attempts);
                SetState("离线 · 等待重连", false);
                Feedback.Text = $"{why}   {delay} 秒后重试，只恢复监视。";
                try { await Task.Delay(delay * 1000, token); } catch (OperationCanceledException) { return; }
            }
        }
    }

    private async Task ToggleAsync(IoPoint p)
    {
        if (_writing || !_values.TryGetValue(p, out ushort old)) return;
        var plc = _client;
        var watch = ActiveWatch;
        bool simulate = _simulation;
        if (!simulate && (plc == null || _stop == null || !IsOnline || !p.Writable || Arm.IsChecked != true)) return;
        var token = _stop?.Token ?? CancellationToken.None;
        ushort value = (ushort)(old == 0 ? 1 : 0);
        if (p.Whole)
        {
            var prompt = new InputDialog(simulate ? "模拟寄存器" : "写入保持寄存器",
                $"{(simulate ? "本机模拟" : ActiveEndpoint)}  /  {p.Name}  /  {p.Location}   当前 {old}",
                old.ToString(CultureInfo.InvariantCulture),
                input => ushort.TryParse(input, NumberStyles.None, CultureInfo.InvariantCulture, out _) ? null : "请输入 0–65535 的整数。")
                { Owner = Window.GetWindow(this) };
            if (prompt.ShowDialog() != true) { Arm.IsChecked = false; return; }
            value = ushort.Parse(prompt.Value, CultureInfo.InvariantCulture);
        }
        if (simulate)
        {
            if (_simulation) { _values[p] = value; UpdateIndicators(); }
            return;
        }
        if (plc == null || _client != plc || token.IsCancellationRequested || Arm.IsChecked != true) return;
        string Format(ushort v) => p.Whole ? v.ToString(CultureInfo.InvariantCulture) : v == 0 ? "OFF" : "ON";
        string action = $"{ActiveEndpoint}  ID {ActiveUnit}  /  {p.Name}  /  {p.Location}  {Format(old)} → {Format(value)}"
            + (p.Whole ? "（整字覆盖 16 位）" : "");
        var confirmed = MessageBox.Show(Window.GetWindow(this), action + "\n此操作可能驱动现场设备。请确认工位安全、设备已进入检修状态并允许操作。",
            "确认写入实际 PLC", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (confirmed != MessageBoxResult.Yes)
        {
            Arm.IsChecked = false;
            if (_client == plc && IsOnline) Feedback.Text = "已取消写入，手动输出已重新锁定。";
            return;
        }
        if (_client != plc || token.IsCancellationRequested || !_values.TryGetValue(p, out ushort live) || live != old ||
            !IsOnline || Arm.IsChecked != true)
        { Arm.IsChecked = false; Feedback.Text = "点位或连接已变化，已取消写入。"; return; }
        _writing = true;
        WatchBox.IsEnabled = false;
        Arm.IsEnabled = false;
        Arm.IsChecked = false;
        try
        {
            TraceOutput("请求", action);
            await plc.WriteAsync(p, value, token, old);
            TraceOutput("已读回", action);
            if (_client != plc) return;
            if (!IsOnline) return;
            _values[p] = value;
            if (watch?.Values is { } values) values[p] = value;
            Feedback.Text = "回读一致 · " + action;
        }
        catch (OutputCancelled ex)
        {
            Feedback.Text = ex.Message;
            try { TraceOutput("取消", action + " " + ex.Message); } catch (Exception logError) { AppLog.Warning(logError.Message); }
        }
        catch (Exception ex)
        {
            try { TraceOutput("未确认", action + " " + ex.Message); } catch (Exception logError) { AppLog.Warning(logError.Message); }
            if (_client == plc)
            {
                if (watch != null) Failed(watch, "输出未确认。已停止该设备的监视，请检查现场。");
                else Disconnect();
                Feedback.Text = $"输出未确认，未重发，请检查现场。{ex.Message}";
            }
        }
        finally
        {
            _writing = false;
            WatchBox.IsEnabled = true;
            Arm.IsEnabled = IsOnline && _map.Points.Any(x => x.Writable);
            UpdateIndicators();
        }
    }

    private static void TraceOutput(string result, string action)
    {
        string folder = System.IO.Path.Combine(App.DataRoot,"Logs");
        Directory.CreateDirectory(folder);
        File.AppendAllText(System.IO.Path.Combine(folder, $"io-{DateTime.Now:yyyyMMdd}.log"),
            $"{DateTimeOffset.Now:O}  {result}  {action.ReplaceLineEndings(" ")}{Environment.NewLine}");
    }
}
