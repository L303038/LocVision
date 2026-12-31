using System.Text;
using System.Text.RegularExpressions;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

internal static class ProjectWorkflowTcpTools
{
    internal sealed record Received(string Payload, string Endpoint, int ByteCount,
        IReadOnlyDictionary<string, string> Captures, Guid? PeerId = null, long ArrivalTick = 0);

    internal static async Task<Received> ReceiveAsync(TcpTriggerServer.ReceivedDataSubscription subscription, string endpoint,
        FlowTcpMatch match, string pattern, bool useBuffered, int? timeoutMs, CancellationToken token,
        TcpTriggerServer.TcpIncomingMessage? initialMessage = null)
    {
        token.ThrowIfCancellationRequested();
        endpoint = WorkflowTcpAddress.Normalize(endpoint);
        var matchMessage = CreateMatcher(endpoint, match, pattern);
        if (initialMessage is not null && matchMessage(initialMessage) is { } initial)
            return initial;

        Received? value = null;
        await subscription.ReadAsync(endpoint, candidate => (value = matchMessage(candidate)) is not null,
            useBuffered, timeoutMs, token);
        return value ?? throw new InvalidOperationException("收到的报文与节点配置不匹配。");
    }

    internal static Func<TcpTriggerServer.TcpIncomingMessage, Received?> CreateMatcher(string? endpoint, FlowTcpMatch mode, string? pattern)
    {
        pattern ??= "";
        string peer = WorkflowTcpAddress.Normalize(endpoint);
        if (!Enum.IsDefined(mode)) throw new InvalidOperationException("接收匹配方式无效。");
        if (mode != FlowTcpMatch.Any && pattern.Length == 0)
            throw new InvalidOperationException("请填写接收匹配内容，或选择接收任意消息。");
        if (pattern.Length > 4096)
            throw new InvalidOperationException("接收匹配内容最多支持 4096 个字符。");
        Regex? regex = mode == FlowTcpMatch.Regex ? new Regex(pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)) : null;
        string[] namedGroups = regex?.GetGroupNames().Where(ProjectWorkflowBindings.IsName).ToArray() ?? [];
        string hexPattern = string.Concat(pattern.Where(character => !char.IsWhiteSpace(character))).ToUpperInvariant();
        return message =>
        {
            if (!TcpTriggerServer.MatchesEndpoint(peer, message.Endpoint)) return null;
            string expected = message.Framing == TcpFraming.HexBytes ? hexPattern : pattern;
            Match? result = null;
            bool matched = mode switch
            {
                FlowTcpMatch.Any => true,
                FlowTcpMatch.Equal => string.Equals(message.Payload, expected, StringComparison.Ordinal),
                FlowTcpMatch.Contains => message.Payload.Contains(expected, StringComparison.Ordinal),
                FlowTcpMatch.StartsWith => message.Payload.StartsWith(expected, StringComparison.Ordinal),
                FlowTcpMatch.Regex => (result = MatchRegex(regex!, message.Payload)).Success,
                _ => false
            };
            if (!matched) return null;
            var captures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (result is not null)
            {
                foreach (string name in namedGroups)
                {
                    var group = result.Groups[name];
                    captures[name] = group.Success ? group.Value : "";
                }
            }
            int bytes = message.Framing == TcpFraming.HexBytes ? message.Payload.Length / 2 : Encoding.UTF8.GetByteCount(message.Payload);
            return new Received(message.Payload, message.Endpoint, bytes, captures, message.PeerId, message.ArrivalTick);
        };
    }

    private static Match MatchRegex(Regex regex, string payload)
    {
        try { return regex.Match(payload); }
        catch (RegexMatchTimeoutException ex)
        {
            throw new InvalidOperationException("接收正则匹配耗时过长，请简化表达式。", ex);
        }
    }
}
