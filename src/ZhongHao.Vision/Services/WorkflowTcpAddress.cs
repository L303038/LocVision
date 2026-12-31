using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

internal static class WorkflowTcpAddress
{
    internal const string Reply = "{rx.endpoint}";

    internal static bool IsReply(FlowNode node)
    {
        if (node.Kind != FlowNodeKind.SendData) return false;
        var binding = node.Inputs.FirstOrDefault(input => string.Equals(input.Name?.Trim(), "endpoint", StringComparison.OrdinalIgnoreCase));
        if (binding is null) return string.Equals(node.TcpEndpoint?.Trim(), Reply, StringComparison.OrdinalIgnoreCase);
        return string.Equals(binding.Value?.Trim(), binding.Source == FlowInputSource.Variable ? "rx.endpoint" : Reply,
            StringComparison.OrdinalIgnoreCase);
    }

    // 只对本程序正在监听的本地地址拦截。对方设备使用同一端口、另一台本机服务均可正常连接。
    internal static string? ListenerConflict(TcpCommunicationSettings? settings, IPEndPoint target)
    {
        if (settings is not { Role: TcpRole.Server } || settings.Port != target.Port ||
            !IPAddress.TryParse(settings.Host, out var listener)) return null;
        static IPAddress Native(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
        var remote = Native(target.Address);
        listener = Native(listener);
        if (listener.AddressFamily != remote.AddressFamily) return null;
        if (!listener.Equals(remote))
        {
            if (!listener.Equals(IPAddress.Any) && !listener.Equals(IPAddress.IPv6Any)) return null;
            if (!IPAddress.IsLoopback(remote))
            {
                try
                {
                    if (!NetworkInterface.GetAllNetworkInterfaces().SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
                        .Any(address => Native(address.Address).Equals(remote))) return null;
                }
                catch (NetworkInformationException) { return null; }
            }
        }
        return $"「{target}」是 LocVison 本机监听地址，不能作为对端。请取消主动连接，在「选对端」选择已连接的客户端，或只填对方 IP。";
    }

    internal static string Normalize(string? address, bool requirePort = false)
    {
        string text = address?.Trim().Replace('：', ':') ?? "";
        if (text.Length == 0 && !requirePort) return "";
        if (text.Length > 256) throw new ArgumentException("TCP 对端最多支持 256 个字符。");
        if (TrySplit(text, out var host, out int port))
        {
            return new IPEndPoint(ParseAddress(host), port).ToString();
        }
        if (requirePort) throw new ArgumentException("主动连接请填写服务端 IP:端口，如 127.0.0.1:5020。");
        if (text.StartsWith('[') && text.EndsWith(']')) text = text[1..^1];
        return ParseAddress(text).ToString();
    }

    private static IPAddress ParseAddress(string host)
    {
        IPAddress ip;
        if (host.Contains(':'))
        {
            if (!IPAddress.TryParse(host, out var ipv6))
                throw new ArgumentException("请填写有效的 IPv6 地址，带端口时请用方括号，如 [::1]:5020。");
            ip = ipv6;
        }
        else
        {
            // IPAddress.TryParse also accepts integers, octal and short forms. An incomplete device
            // number must not silently resolve to an unrelated host.
            string[] fields = host.Split('.');
            Span<byte> octets = stackalloc byte[4];
            if (fields.Length != 4) throw new ArgumentException("对端请填写完整 IP、IP:端口或 [IPv6]:端口，如 192.168.1.20:5020。");
            for (int i = 0; i < octets.Length; i++)
                if (fields[i].Length > 3 || !byte.TryParse(fields[i], NumberStyles.None, CultureInfo.InvariantCulture, out octets[i]))
                    throw new ArgumentException("IPv4 地址每段应为 0 至 255 的十进制数，如 192.168.1.20。");
            ip = new IPAddress(octets);
        }
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
            throw new ArgumentException("0.0.0.0 和 :: 是本机监听地址，请选择实际的远端 IP。");
        return ip;
    }

    // Accept a pasted address from the connection window, preserving bare IPv6 and requiring
    // brackets when an IPv6 port is present. Do not interpret a missing port as wildcard port 0.
    internal static bool TrySplit(string address, out string host, out int port)
    {
        string value = address.Trim().Replace('：', ':');
        host = value;
        port = 0;
        int split = value.LastIndexOf(':');
        if (split < 0) return false;
        bool bracketed = value.StartsWith('[');
        if (bracketed && value.EndsWith(']') || !bracketed && value.IndexOf(':') != split) return false;
        host = value[..split].Trim();
        if (bracketed && host.EndsWith(']')) host = host[1..^1];
        if (host.Length == 0 || !int.TryParse(value[(split + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out port)
            || port is < 1 or > 65535)
            throw new ArgumentException("TCP 端口必须填写 1 至 65535 的整数。");
        return true;
    }

    internal static string Resolve(FlowNode node, FlowRunContext context)
    {
        bool bound = context.Inputs.TryGetValue("endpoint", out string? input);
        if (IsReply(node) && string.IsNullOrEmpty(context.ReceivedEndpoint))
            throw new InvalidOperationException("尚未收到报文。请先接收数据，或由接收事件触发后再回复。");
        string? address = bound ? input : ProjectWorkflowDataTools.Format(node.TcpEndpoint, context);
        if (string.IsNullOrWhiteSpace(address) && (bound || !string.IsNullOrWhiteSpace(node.TcpEndpoint)))
            throw new InvalidOperationException("绑定的 TCP 对端为空，请检查变量，未改为全部连接。");
        return Normalize(address, node.TcpConnectToEndpoint);
    }

    internal static string? Validate(FlowNode node)
    {
        try
        {
            bool bound = ProjectWorkflowRunner.HasInput(node, "endpoint");
            if (!bound && !(node.TcpEndpoint ?? "").Contains('{'))
                Normalize(node.TcpEndpoint, node.TcpConnectToEndpoint);
            if (node.Kind == FlowNodeKind.ReceiveData)
            {
                _ = ProjectWorkflowReception.CreateProcessor(node);
                if (node.TcpMatch == FlowTcpMatch.Regex && !ProjectWorkflowRunner.HasInput(node, "filter"))
                    _ = ProjectWorkflowTcpTools.CreateMatcher("", node.TcpMatch, node.TcpPattern);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return ex.Message; }
        return null;
    }
}
