namespace ZhongHao.Vision.Models;

public sealed class FlowReceiveEvent
{
    public bool Enabled { get; set; } = true;
    public string Name { get; set; } = "";
    public string TargetFlowId { get; set; } = "";
    public string Endpoint { get; set; } = "";
    public bool ConnectToEndpoint { get; set; }
    public FlowTcpMatch Match { get; set; } = FlowTcpMatch.Equal;
    public string Pattern { get; set; } = "START";

    internal FlowReceiveEvent Clone() => new()
    {
        Enabled = Enabled, Name = Name, TargetFlowId = TargetFlowId, Endpoint = Endpoint,
        ConnectToEndpoint = ConnectToEndpoint, Match = Match, Pattern = Pattern
    };
}
