using System.Globalization;
using System.Text.Json;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

internal static class ProjectWorkflowBindings
{
    private const int MaxVariables = 512;
    private static readonly HashSet<string> BuiltInNames = new(StringComparer.OrdinalIgnoreCase)
        { "text", "result", "camera", "loopIndex", "rx.raw", "rx.text", "rx.endpoint", "qr.text" };

    internal static bool IsBuiltIn(string name) => BuiltInNames.Contains(name);

    internal static bool IsName(string? value) => value is { Length: > 0 and <= 64 }
        && (char.IsLetter(value[0]) || value[0] == '_')
        && value.All(character => char.IsLetterOrDigit(character) || character is '_' or '.');

    internal static string? ValidateGlobalVariables(IReadOnlyList<FlowGlobalVariable> variables) =>
        ValidateGlobalVariables(variables, out _, out _);

    internal static string? ValidateGlobalVariables(IReadOnlyList<FlowGlobalVariable> variables,
        out int invalidIndex, out bool invalidValue)
    {
        invalidIndex = -1;
        invalidValue = false;
        if (variables.Count > MaxVariables) return $"配方最多可定义 {MaxVariables} 个全局变量。";

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < variables.Count; index++)
        {
            invalidIndex = index;
            var variable = variables[index];
            string name = variable?.Name?.Trim() ?? "";
            if (!IsName(name)) return $"第 {index + 1} 行变量名应以汉字、字母或下划线开头，后续可含数字和点，最多 64 个字符。";
            if (BuiltInNames.Contains(name)) return $"「{name}」是流程内置字段，请为全局变量换一个名称。";
            if (!names.Add(name)) return $"全局变量名「{name}」重复。";
            try { FlowVariableValues.Normalize(name, variable!.Type, variable.InitialValue); }
            catch (InvalidOperationException ex) { invalidValue = true; return $"初始值无效。{ex.Message}"; }
        }
        invalidIndex = -1;
        return null;
    }

    internal static IReadOnlySet<string> GetGlobalVariableNames(ProjectWorkflow workflow) =>
        workflow.GlobalVariables.Select(item => item.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

    internal static void InitializeGlobals(FlowRunContext context, ProjectWorkflow workflow)
    {
        context.GlobalVariableNames = GetGlobalVariableNames(workflow);
        context.VariableTypes = workflow.GlobalVariables.ToDictionary(item => item.Name, item => item.Type, StringComparer.OrdinalIgnoreCase);
        if (context.ShareLiveGlobals)
        {
            // Persist implicit outputs across runs, but keep each concurrent root's working values private.
            context.LiveGlobalNames = workflow.GlobalVariables.Select(item => item.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        if (context.RecipeGlobalValues is { } currentValues)
        {
            lock (currentValues)
            {
                foreach (var (name, value) in currentValues)
                    if (context.GlobalVariableNames.Contains(name)) context.Variables.TryAdd(name, Normalize(context, name, value));
            }
        }
        foreach (var variable in workflow.GlobalVariables)
            context.Variables.TryAdd(variable.Name, Normalize(context, variable.Name, variable.InitialValue));
        if (context.Variables.Count > MaxVariables)
            throw new InvalidOperationException($"单次流程最多可保存 {MaxVariables} 个变量。");
    }

    internal static void RefreshLiveGlobals(FlowRunContext context)
    {
        if (!context.ShareLiveGlobals || context.LiveGlobalNames.Count == 0 ||
            context.RecipeGlobalValues is not { } values) return;
        lock (values)
        {
            foreach (var name in context.LiveGlobalNames)
                if (values.TryGetValue(name, out var value)) context.Variables[name] = value;
        }
    }

    // Only synchronous read/modify/write operations belong here. Never hold a recipe lock during I/O.
    internal static FlowStepResult UpdateGlobals(FlowRunContext context, Func<FlowStepResult> update)
    {
        if (!context.ShareLiveGlobals || context.RecipeGlobalValues is not { } values) return update();
        lock (values)
        {
            RefreshLiveGlobals(context);
            return update();
        }
    }

    internal static string? Validate(FlowNode node)
    {
        if (node.Inputs is null || node.Outputs is null || node.Inputs.Any(item => item is null) || node.Outputs.Any(item => item is null))
            return "节点的输入或输出变量配置无效。";
        if (node.Inputs.Count > 32 || node.Outputs.Count > 32) return "节点最多支持 32 个输入和 32 个输出变量。";
        if (node.Inputs.Any(item => !IsName(item.Name?.Trim()) || !Enum.IsDefined(item.Source)
            || item.Source == FlowInputSource.Variable && !IsName(item.Value?.Trim())))
            return "请输入有效的输入参数名及变量来源。名称以字母或下划线开头，可包含汉字、数字、下划线和点。";
        if (node.Outputs.Any(item => !IsName(item.Source?.Trim()) || !IsName(item.Variable?.Trim())))
            return "请输入有效的输出字段和变量名。";
        if (node.Inputs.Select(item => item.Name.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != node.Inputs.Count)
            return "同一节点的输入参数名不能重复。";
        if (node.Outputs.Select(item => item.Variable.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != node.Outputs.Count)
            return "同一节点的输出变量名不能重复。";
        return null;
    }

    internal static IReadOnlyDictionary<string, string> ResolveInputs(FlowNode node, FlowRunContext context)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in node.Inputs)
        {
            values.Add(item.Name.Trim(), item.Source == FlowInputSource.Variable
                ? context.Variables.TryGetValue(item.Value.Trim(), out string? saved) ? saved : Read(context, item.Value.Trim())
                : ProjectWorkflowDataTools.Format(item.Value, context));
        }
        return values;
    }

    internal static string Read(FlowRunContext context, string name) =>
        TryRead(context, name, out string? value) ? value! : throw new InvalidOperationException($"流程中没有变量「{name}」。");

    private static bool TryRead(FlowRunContext context, string name, out string? value, bool preferOutputs = false)
    {
        if (!preferOutputs && (context.Inputs.TryGetValue(name, out value) || context.InheritedInputs.TryGetValue(name, out value)))
            return true;
        value = name.ToLowerInvariant() switch
        {
            "text" => context.Text,
            "result" => ProjectWorkflowRunner.JudgementLabel(context.LastJudgement ?? FlowJudgement.Undetected),
            "camera" => context.Camera,
            "rx.raw" => context.ReceivedRaw,
            "rx.text" => context.ReceivedText,
            "rx.endpoint" => context.ReceivedEndpoint,
            "qr.text" => context.QrText,
            "loopindex" when context.LoopIndex is int index && !preferOutputs => index.ToString(CultureInfo.InvariantCulture),
            _ => null
        };
        if (value is not null) return true;
        if (!preferOutputs && context.LocalNames.Contains(name))
            return context.Variables.TryGetValue(name, out value);
        return preferOutputs
            ? context.Values.TryGetValue(name, out value) || context.Inputs.TryGetValue(name, out value)
                || context.Variables.TryGetValue(name, out value) || context.InheritedInputs.TryGetValue(name, out value)
            : context.Variables.TryGetValue(name, out value) || context.Values.TryGetValue(name, out value);
    }

    internal static string Input(FlowRunContext context, string name, string fallback) =>
        context.Inputs.TryGetValue(name, out var value) ? value : fallback;

    internal static int Integer(FlowRunContext context, string name, int fallback, int minimum, int maximum)
    {
        if (!context.Inputs.TryGetValue(name, out var text)) return fallback;
        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)
            && value >= minimum && value <= maximum) return value;
        throw new InvalidOperationException($"输入「{name}」须为 {minimum} 至 {maximum} 的整数。");
    }

    internal static double Number(FlowRunContext context, string name, double fallback)
    {
        if (!context.Inputs.TryGetValue(name, out var text)) return fallback;
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) && double.IsFinite(value))
            return value;
        throw new InvalidOperationException($"输入「{name}」须为有限数值。");
    }

    internal static void CaptureOutputs(FlowNode node, FlowRunContext context, bool allowMissing = false)
    {
        var updates = node.Outputs.Select(item =>
        {
            string source = item.Source.Trim();
            if (source.Equals("loopIndex", StringComparison.OrdinalIgnoreCase) && context.LoopIndex is int index
                && node.Kind is not (FlowNodeKind.Repeat or FlowNodeKind.While))
                return (Name: item.Variable.Trim(), Value: index.ToString(CultureInfo.InvariantCulture));
            string target = item.Variable.Trim();
            // 测量单位由本帧及其来源相机决定。同名输入或全局变量不能代替本次实际尺寸。
            bool found;
            string? value;
            if (CalibratedMeasurements.PixelSource(node.Kind, source) is { } pixels)
            {
                found = context.Values.TryGetValue(source, out value);
                if (!allowMissing && (!found || string.IsNullOrWhiteSpace(value) &&
                    context.VariableTypes.GetValueOrDefault(target) is FlowVariableType.Number or FlowVariableType.Integer))
                {
                    var frame = context.Results?.Frame;
                    string why = frame?.Camera.Calibration is not { } calibration ? "来源图像没有有效标定"
                        : calibration.Problem(frame.Camera, frame.Width, frame.Height);
                    if (string.IsNullOrWhiteSpace(why)) why = "请检查本次测量是否有有效结果";
                    throw new InvalidOperationException($"本次无法输出「{source}」，{why}。需要实际尺寸请在来源相机完成两线标定，只需像素可绑定「{pixels}」。");
                }
            }
            else found = TryRead(context, source, out value, preferOutputs: true);
            if (!found && !allowMissing)
                throw new InvalidOperationException($"节点没有可绑定的输出字段「{source}」。");
            if (allowMissing && string.IsNullOrWhiteSpace(value) &&
                context.VariableTypes.GetValueOrDefault(target) is FlowVariableType.Number or FlowVariableType.Integer)
                throw new InvalidOperationException($"未检 · 字段「{source}」没有测量值，本次未写入数值变量「{target}」。请先按检测结果分支，在有有效测量值时再赋值。");
            return (Name: target, Value: value ?? "");
        }).ToArray();
        SetVariables(context, updates);
    }

    internal static void SetVariables(FlowRunContext context, IReadOnlyCollection<(string Name, string Value)> updates)
    {
        if (updates.Count == 0) return;
        if (context.Variables.Count + updates.Count(item => !context.Variables.ContainsKey(item.Name)) > MaxVariables)
            throw new InvalidOperationException($"单次流程最多可保存 {MaxVariables} 个变量。");
        // Validate all fields before making even the first write visible.
        var normalized = updates.Select(item => (item.Name, Value: Normalize(context, item.Name, item.Value))).ToArray();
        lock (context.RecipeGlobalValues ?? context.Variables)
        {
            foreach (var (name, value) in normalized) Commit(context, name, value);
        }
    }

    private static string Normalize(FlowRunContext context, string name, string value) =>
        FlowVariableValues.Normalize(name, context.VariableTypes.GetValueOrDefault(name), value);

    internal static string SetVariable(FlowRunContext context, string name, string value)
    {
        if (context.Variables.Count >= MaxVariables && !context.Variables.ContainsKey(name))
            throw new InvalidOperationException($"单次流程最多可保存 {MaxVariables} 个变量。");
        value = Normalize(context, name, value);
        Commit(context, name, value);
        return value;
    }

    private static void Commit(FlowRunContext context, string name, string value)
    {
        context.Variables[name] = value;
        if (context.RecipeGlobalValues is { } currentValues && context.GlobalVariableNames.Contains(name)
            && !context.LocalNames.Contains(name))
        {
            lock (currentValues) currentValues[name] = value;
        }
    }

    internal static IReadOnlyList<string> ReadScriptOutputs(FlowRunContext context)
    {
        if (!context.Text.AsSpan().TrimStart().StartsWith("{", StringComparison.Ordinal)) return [];
        var keys = new List<string>();
        try
        {
            using var document = JsonDocument.Parse(context.Text);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return [];
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!IsName(property.Name)) continue;
                if (property.Value.ValueKind == JsonValueKind.String)
                    context.Values[property.Name] = property.Value.GetString() ?? "";
                else if (property.Value.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                    context.Values[property.Name] = property.Value.GetRawText();
                else continue;
                if (keys.Count < 64) keys.Add(property.Name);
            }
        }
        catch (JsonException) { }
        return keys;
    }
}
