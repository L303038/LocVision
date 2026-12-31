using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Views;

internal sealed record WorkflowVariableChoice(string Name, string Title, FlowVariableType Type = FlowVariableType.Text);

internal static class WorkflowVariableChoices
{
    internal static List<WorkflowVariableChoice> Available(ProjectWorkflow project, ProjectFlow? flow, bool includeFields)
    {
        var options = new List<WorkflowVariableChoice>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var variable in project.GlobalVariables)
        {
            if (!seen.Add(variable.Name)) continue;
            options.Add(new(variable.Name, $"全局 · {variable.Name}（{FlowVariableValues.Label(variable.Type)}）", variable.Type));
        }
        if (flow is not null)
        {
            foreach (var node in flow.Nodes)
            {
                if (node.Kind == FlowNodeKind.SetVariable) AddVariable(node.VariableName, node.VariableScope);
                foreach (var output in node.Outputs) AddVariable(output.Variable, output.Scope);
            }
        }
        if (includeFields)
        {
            void Field(string name, string label)
            {
                if (seen.Add(name)) options.Add(new(name, $"{label} · {name}"));
            }
            Field("text", "当前文本");
            Field("rx.text", "最近接收 · 处理结果");
            Field("rx.raw", "最近接收 · 原文");
            Field("rx.endpoint", "最近接收 · 对端");
            Field("qr.text", "最近扫码 · 码内容");
            Field("result", "检测判定");
            Field("camera", "当前相机");
            Field("value", "节点输出值");
            Field("count", "检测数量");
            Field("area", "面积");
            Field("score", "得分");
            Field("loopIndex", "循环序号");
            if (flow is not null)
            {
                foreach (var call in project.Flows.SelectMany(f => f.Nodes)
                    .Where(n => ProjectWorkflowRunner.CallsSubflow(n.Kind) && n.TargetFlowId == flow.Id))
                    foreach (var input in call.Inputs.Where(i => ProjectWorkflowBindings.IsName(i.Name)))
                        Field(input.Name, "调用传入");
                if (project.ReceiveEvents.Any(e => e.Enabled && e.TargetFlowId == flow.Id))
                {
                    Field("triggerText", "触发报文");
                    Field("triggerEndpoint", "触发对端");
                }
            }
        }
        return options;

        void AddVariable(string? name, FlowVariableScope scope)
        {
            name = name?.Trim() ?? "";
            if (!ProjectWorkflowBindings.IsName(name) || !seen.Add(name)) return;
            string label = scope switch
            {
                FlowVariableScope.Local => "局部",
                FlowVariableScope.Global => "全局已移除",
                _ => "未指定范围"
            };
            options.Add(new(name, $"{label} · {name}"));
        }
    }

    internal static FlowVariableScope TargetScope(ProjectWorkflow project, string name)
    {
        if (project.GlobalVariables.Any(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase)))
            return FlowVariableScope.Global;
        return FlowVariableScope.Local;
    }
}
