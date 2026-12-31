using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.ViewModels;

public sealed partial class MainViewModel
{
    internal CameraProfile? FindWorkflowInputCamera(ProjectWorkflow draft, string flowId)
    {
        // This suggestion is only used to route a manual import. Leave dynamic or ambiguous inputs to the operator.
        var flows = ProjectWorkflowRunner.ReachableFlows(draft, flowId)
            .ToDictionary(flow => flow.Id, flow => ProjectWorkflowRunner.ReachableNodes(flow).ToArray(), StringComparer.Ordinal);
        if (flows.Count == 0) return null;

        var nodes = flows.Values.SelectMany(flow => flow).ToArray();
        bool mayWriteAnyVariable = nodes.Any(node => ProjectWorkflowScriptTools.IsScript(node.Kind)
            || SplitFlowTools.Family(node.Kind) is FlowNodeKind.ProductionCounter or FlowNodeKind.DataQueue);
        var assignedVariables = nodes.SelectMany(node => node.Outputs.Select(output => output.Variable?.Trim() ?? ""))
            .Concat(nodes.Where(node => node.Kind == FlowNodeKind.SetVariable).Select(node => node.VariableName?.Trim() ?? ""))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var defaults = draft.GlobalVariables.Where(variable => ProjectWorkflowBindings.IsName(variable.Name?.Trim()))
            .DistinctBy(variable => variable.Name.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(variable => variable.Name.Trim(), variable => variable.InitialValue, StringComparer.OrdinalIgnoreCase);
        var globalNames = ProjectWorkflowBindings.GetGlobalVariableNames(draft);
        var saved = CurrentWorkflowValues();

        string? selectedId = null;
        var callStack = new HashSet<string>(StringComparer.Ordinal);
        int visitsRemaining = 256;
        bool resolved = Inspect(flowId, new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase));
        return resolved && selectedId is not null ? Cameras.FirstOrDefault(camera => camera.Id == selectedId) : null;

        bool Inspect(string id, Dictionary<string, string?> inherited)
        {
            if (visitsRemaining-- <= 0 || !flows.TryGetValue(id, out var flowNodes) || !callStack.Add(id)) return false;
            try
            {
                foreach (var node in flowNodes)
                {
                    if (node.Kind is FlowNodeKind.Camera or FlowNodeKind.ImageSource)
                    {
                        var binding = node.Inputs.FirstOrDefault(input => string.Equals(input.Name?.Trim(), "cameraId", StringComparison.OrdinalIgnoreCase));
                        string? cameraId = binding is null ? node.CameraId : Resolve(binding, inherited);
                        if (string.IsNullOrWhiteSpace(cameraId) || selectedId is not null && selectedId != cameraId) return false;
                        selectedId = cameraId;
                    }
                    if (ProjectWorkflowRunner.CallsSubflow(node.Kind))
                    {
                        var childInputs = new Dictionary<string, string?>(inherited, StringComparer.OrdinalIgnoreCase);
                        foreach (var input in node.Inputs)
                            if (input.Name?.Trim() is { Length: > 0 } name) childInputs[name] = Resolve(input, inherited);
                        if (!Inspect(node.TargetFlowId, childInputs)) return false;
                    }
                }
                return true;
            }
            finally { callStack.Remove(id); }
        }

        string? Resolve(FlowInputBinding binding, Dictionary<string, string?> inherited)
        {
            // A variable binding reads saved variables first. A text placeholder gives inherited inputs precedence.
            if (binding.Source == FlowInputSource.Variable)
            {
                string name = binding.Value?.Trim() ?? "";
                if (assignedVariables.Contains(name) || (globalNames.Contains(name) && mayWriteAnyVariable)) return null;
                return Global(name) ?? inherited.GetValueOrDefault(name);
            }
            var value = binding.Value.AsSpan();
            if (value.IndexOfAny('{', '}') < 0) return binding.Value;
            if (value.Length < 3 || value[0] != '{' || value[^1] != '}') return null;
            string key = value[1..^1].Trim().ToString();
            if (!ProjectWorkflowBindings.IsName(key)) return null;
            return inherited.TryGetValue(key, out var input) ? input : key.ToLowerInvariant() switch
            {
                "camera" or "result" or "text" or "loopindex" => null,
                _ => Global(key)
            };
        }

        string? Global(string name)
        {
            if (mayWriteAnyVariable || assignedVariables.Contains(name) || !globalNames.Contains(name)) return null;
            return saved.GetValueOrDefault(name) ?? defaults.GetValueOrDefault(name);
        }
    }
}
