using System.Net;
using System.Windows;
using System.Windows.Controls;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Views;

public partial class ProjectWorkflowWindow
{
    private sealed record ProcessingChoice(FlowReceiveProcessing Mode, string Title);
    private static readonly ProcessingChoice[] Processors =
    [
        new(FlowReceiveProcessing.Raw, "原文"),
        new(FlowReceiveProcessing.Trim, "去掉首尾空白"),
        new(FlowReceiveProcessing.Field, "按分隔符取字段"),
        new(FlowReceiveProcessing.Regex, "正则提取"),
        new(FlowReceiveProcessing.Json, "JSON 取字段")
    ];

    private void RefreshCommunication(FlowNode node)
    {
        ProcessingFields.Visibility = node.Kind == FlowNodeKind.ReceiveData ? Visibility.Visible : Visibility.Collapsed;
        if (node.Kind is not (FlowNodeKind.SendData or FlowNodeKind.ReceiveData)) return;
        TcpConnectBox.IsChecked = node.TcpConnectToEndpoint;
        var bound = BoundInput(node, "endpoint");
        TcpEndpointBox.Text = bound is null ? node.TcpEndpoint :
            bound.Source == FlowInputSource.Variable ? "{" + bound.Value + "}" : bound.Value;
        TcpEndpointBox.IsReadOnly = bound is not null;
        RefreshPeers(node);
        ShowEndpointHint(node);
        if (node.Kind == FlowNodeKind.ReceiveData)
        {
            ProcessingBox.ItemsSource = Processors;
            ProcessingBox.SelectedValue = node.ReceiveProcessing;
            ProcessingArgumentBox.Text = node.ReceiveArgument;
            ProcessingFieldBox.Text = node.ReceiveField;
            ShowProcessingFields(node.ReceiveProcessing);
        }
    }

    private void Processing_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || !CanEdit || _selection is not { Kind: FlowNodeKind.ReceiveData } node ||
            ProcessingBox.SelectedValue is not FlowReceiveProcessing mode || node.ReceiveProcessing == mode) return;
        node.ReceiveProcessing = mode;
        (node.ReceiveArgument, node.ReceiveField) = mode switch
        {
            FlowReceiveProcessing.Field => (",", "1"),
            FlowReceiveProcessing.Regex => (@"(\d+)", "1"),
            FlowReceiveProcessing.Json => ("/value", ""),
            _ => ("", "")
        };
        _loading = true;
        ProcessingArgumentBox.Text = node.ReceiveArgument;
        ProcessingFieldBox.Text = node.ReceiveField;
        _loading = false;
        ShowProcessingFields(mode);
        ReceivePreviewBox.Clear();
        Edited();
    }

    private void ProcessingParameter_Changed(object sender, TextChangedEventArgs e)
    {
        if (_loading || !CanEdit || _selection is not { Kind: FlowNodeKind.ReceiveData } node) return;
        node.ReceiveArgument = ProcessingArgumentBox.Text;
        node.ReceiveField = ProcessingFieldBox.Text;
        ReceivePreviewBox.Clear();
        Edited();
    }

    private void ShowProcessingFields(FlowReceiveProcessing mode)
    {
        ArgumentFields.Visibility = mode is FlowReceiveProcessing.Field or FlowReceiveProcessing.Regex or FlowReceiveProcessing.Json
            ? Visibility.Visible : Visibility.Collapsed;
        FieldFields.Visibility = mode is FlowReceiveProcessing.Field or FlowReceiveProcessing.Regex ? Visibility.Visible : Visibility.Collapsed;
        ProcessingArgumentLabel.Content = mode switch
        {
            FlowReceiveProcessing.Field => "分隔符",
            FlowReceiveProcessing.Regex => "提取表达式",
            _ => "JSON 路径"
        };
        ProcessingFieldLabel.Content = mode == FlowReceiveProcessing.Field ? "字段序号（从 1 开始）" : "捕获组名称或序号";
        ProcessingHint.Text = mode switch
        {
            FlowReceiveProcessing.Field => @"如 GO,0012,OK 取第 2 项得 0012。可用 \t 分隔。输出表可另选 field1、field3 等字段。",
            FlowReceiveProcessing.Regex => "如 SN=(?<id>[A-Z0-9]+)，组名填 id。输出表可用 regex.id。填 0 取完整匹配。",
            FlowReceiveProcessing.Json => "例如 /items/0/id。留空取整个 JSON。输出表可用 json.键名 另取顶层字段。",
            FlowReceiveProcessing.Trim => "移除两端空白，保留内容中的空格。",
            _ => "先匹配下方接收条件，再处理报文。可用 {rx.raw} 引用原文。"
        };
    }

    private void ReceiveExample_Changed(object sender, TextChangedEventArgs e) => ReceivePreviewBox?.Clear();

    private void PreviewReceive_Click(object sender, RoutedEventArgs e)
    {
        if (_selection is not { Kind: FlowNodeKind.ReceiveData } node) return;
        try
        {
            ReceivePreviewBox.SetResourceReference(ForegroundProperty, "TextBrush");
            ReceivePreviewBox.Text = ProjectWorkflowReception.Preview(node, ReceiveExampleBox.Text, GraphDraft.GlobalVariables);
        }
        catch (InvalidOperationException ex)
        {
            ReceivePreviewBox.SetResourceReference(ForegroundProperty, "DangerBrush");
            ReceivePreviewBox.Text = ex.Message;
        }
    }

    private int _tcpRefreshQueued;
    private void CommunicationPeersChanged()
    {
        if(Interlocked.Exchange(ref _tcpRefreshQueued,1)!=0 || Dispatcher.HasShutdownStarted) return;
        Dispatcher.InvokeAsync(()=>
        {
            Interlocked.Exchange(ref _tcpRefreshQueued,0);
            if(!IsLoaded || _selection is not { Kind:FlowNodeKind.SendData or FlowNodeKind.ReceiveData } node) return;
            if(!PeerPicker.IsDropDownOpen) RefreshPeers(node);
            ShowEndpointHint(node);
        });
    }

    private void PeerPicker_Opened(object sender, EventArgs e)
    {
        if (_selection is { } node) RefreshPeers(node);
    }

    private void RefreshPeers(FlowNode node)
    {
        var choices = new List<WorkflowVariableChoice> { new("", "选对端…") };
        if (node.Kind == FlowNodeKind.SendData)
            choices.Add(new(WorkflowTcpAddress.Reply, "回复最近接收方 · IP 和端口随报文"));
        choices.Add(new("", node.Kind == FlowNodeKind.SendData ? "全部连接 · 清空地址" : "任意对端 · 清空地址"));
        if (BoundInput(node, "endpoint") is not null) choices.Add(new("#edit", "将绑定转为可编辑地址"));
        if (_viewModel.Communication.ActiveSettings?.Framing != TcpFraming.ModbusTcp)
        {
            var peers=_viewModel.Communication.Peers.OrderBy(p=>p.Endpoint).ToArray();
            foreach(var group in peers.GroupBy(p=>IPEndPoint.Parse(p.Endpoint).Address.ToString()))
            {
                if(group.Count()==1 || node.Kind==FlowNodeKind.ReceiveData)
                    choices.Add(new(group.Key, $"按 IP · {group.Key} · 端口随连接"));
                foreach(var peer in group) choices.Add(new(peer.Endpoint, $"指定连接 · {peer.Endpoint}"));
            }
        }
        foreach (var rule in GraphDraft.ReceiveEvents.Where(r => r.Enabled && r.ConnectToEndpoint && r.Endpoint.Length > 0))
            choices.Add(new(rule.Endpoint, $"事件 · {rule.Name} · {rule.Endpoint}"));
        foreach (var variable in WorkflowVariableChoices.Available(GraphDraft, _currentFlow, false))
            choices.Add(new("{" + variable.Name + "}", variable.Title));
        PeerPicker.ItemsSource = choices;
        PeerPicker.SelectedIndex = 0;
    }

    private void PeerPicker_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || !CanEdit || _selection is not { } node || PeerPicker.SelectedIndex < 1 ||
            PeerPicker.SelectedItem is not WorkflowVariableChoice selected) return;
        PeerPicker.SelectedIndex = 0;
        SelectPeer(node,selected.Name);
    }

    private void UseConnectedPeer_Click(object sender,RoutedEventArgs e)
    {
        if(!CanEdit || _selection is not { Kind:FlowNodeKind.SendData or FlowNodeKind.ReceiveData } node) return;
        if(UseConnectedPeer.Tag is not string address || _viewModel.Communication.Peers.Count(p=>
            TcpTriggerServer.MatchesEndpoint(address,p.Endpoint))!=1)
        {
            ShowEndpointHint(node);
            return;
        }
        SelectPeer(node,address);
    }

    private void SelectPeer(FlowNode node,string address)
    {
        if (BoundInput(node, "endpoint") is { } binding)
        {
            node.Inputs.Remove(binding);
            TcpEndpointBox.IsReadOnly = false;
            RefreshBindingCount(node);
        }
        if (address != "#edit")
        {
            TcpConnectBox.IsChecked = false;
            TcpEndpointBox.Text = address;
        }
        Parameters_Changed(PeerPicker, new RoutedEventArgs());
    }

    private void ShowEndpointHint(FlowNode node)
    {
        bool send = node.Kind == FlowNodeKind.SendData;
        string address = TcpEndpointBox.Text.Trim();
        bool reply = send && string.Equals(address, WorkflowTcpAddress.Reply, StringComparison.OrdinalIgnoreCase);
        TcpConnectBox.IsEnabled = !reply;
        if (reply && TcpConnectBox.IsChecked == true) TcpConnectBox.IsChecked = false;
        var settings=_viewModel.Communication.ActiveSettings;
        var peers=_viewModel.Communication.Peers;
        bool connect=TcpConnectBox.IsChecked==true;
        bool warn=false;
        UseConnectedPeer.Visibility=Visibility.Collapsed;
        UseConnectedPeer.Tag=null;
        string hint = send ? "留空将发送给当前通道的全部连接。" : "留空接收当前通道的任意对端。";
        if(reply) hint="回复本次接收报文的原连接。原连接已断开时停止发送。";
        else if (connect) hint="对方必须是 TCP 服务端。使用 UTF-8 行文本，断线自动重连。";
        else if (settings is {Role:TcpRole.Server})
            hint=$"本机监听 {settings.Port} · 在线 {peers.Count} 个客户端。"+hint;
        if(!reply && !address.Contains('{') && (address.Length>0 || connect))
        {
            try
            {
                string selector=WorkflowTcpAddress.Normalize(address,connect);
                var matches=peers.Where(p=>TcpTriggerServer.MatchesEndpoint(selector,p.Endpoint)).ToArray();
                if(IPEndPoint.TryParse(selector,out var target) && target.Port>0 &&
                    WorkflowTcpAddress.ListenerConflict(settings,target) is { } conflict)
                {
                    hint=conflict;
                    warn=true;
                    if(peers.Count==1 && settings?.Framing!=TcpFraming.ModbusTcp && !TcpEndpointBox.IsReadOnly &&
                        IPEndPoint.TryParse(peers[0].Endpoint,out var actual))
                    {
                        UseConnectedPeer.Tag=actual.Address.ToString();
                        UseConnectedPeer.Content=$"改用在线客户端 · {actual.Address}";
                        UseConnectedPeer.Visibility=Visibility.Visible;
                    }
                }
                else if(settings?.Framing==TcpFraming.ModbusTcp && (!connect || matches.Length>0))
                {
                    hint="当前通道是 Modbus TCP。收发普通报文请使用文本或 HEX 通道。";
                    warn=true;
                }
                else if(matches.Length>1 && send)
                {
                    hint=$"同 IP 有 {matches.Length} 个连接。请从「选对端」指定端口，或选择回复最近接收方。";
                    warn=true;
                }
                else if(matches.Length==1)
                    hint=$"在线 · {matches[0].Endpoint}"+(IPAddress.TryParse(selector,out _) ? " · 按 IP 跟随重连端口。" : " · 固定对端端口。");
                else if(matches.Length>1) hint=$"匹配 {matches.Length} 条连接，将接收此 IP 任意端口的报文。";
                else if(!connect)
                {
                    hint="当前通信窗口没有匹配连接。请选在线对端，或先让对方连接。对方监听时可勾选主动连接。";
                    warn=true;
                }
            }
            catch (ArgumentException ex) { hint=ex.Message;warn=true; }
        }
        if (!send) ReceiveFramingTip.Text = (connect && !peers.Any(p=>p.Endpoint==address) ? TcpFraming.Utf8Line : settings?.Framing) switch
        {
            TcpFraming.Utf8Idle=>$"按换行或空闲 {TcpTriggerServer.IdleFrameMs} ms 分帧。紧邻的多条报文请用换行分隔。",
            TcpFraming.HexBytes=>"接收 HEX 原始字节。每次套接字读取作为一条，匹配时忽略十六进制空格。",
            _=>"等待匹配报文，直到收到或手动停止。请让对方发送 LF 或 CRLF。没有换行时可在「通信」选择 UTF-8 空闲分帧，并复用该连接。"
        };
        if(TcpEndpointBox.IsReadOnly) hint="由输入 endpoint 决定。"+hint;
        TcpEndpointHint.Text=hint;
        TcpEndpointHint.SetResourceReference(TextBlock.ForegroundProperty,warn ? "DangerBrush" : "MutedBrush");
    }
}
