using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

internal static class ProjectWorkflowProductionTools
{
    private const string Category = "生产与追溯";
    private const int MaxQueueItems = 128;
    private const int MaxQueueChars = 32_768;
    private const int MaxFields = 32;
    private const int MaxRecordChars = 65_536;
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static readonly Encoding CsvEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true);
    // Batch names can be generated indefinitely. Use bounded stripes rather than retaining one lock per file.
    private static readonly SemaphoreSlim[] FileGates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    internal static async Task<IDisposable> LockOutputAsync(string path, CancellationToken token)
    {
        int index = (int)((uint)StringComparer.OrdinalIgnoreCase.GetHashCode(path) % (uint)FileGates.Length);
        var gate = FileGates[index];
        await gate.WaitAsync(token).ConfigureAwait(false);
        return new FileLock(gate);
    }

    private sealed class FileLock(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    internal static IReadOnlyList<FlowToolDefinition> Definitions { get; } =
    [
        new(FlowNodeKind.ProductionCounter, "生产计数", "在同一配方的流程之间累加、读取或重置计数。", Category, "+1",
            [new("name", "配方全局变量", "产量", "在「全局变量」中创建，初始值为整数或留空。"),
             new("operation", "操作", "累加", Options: ["累加", "读取", "重置"]),
             new("step", "步长", "1", "累加时使用有符号整数。"),
             new("reset", "重置值", "0")], "count、value"),
        new(FlowNodeKind.DataQueue, "数据队列（FIFO）", "按先进先出传递工件号、测量文本和条码。", Category, "⇄",
            [new("name", "配方全局变量", "待检队列", "使用专用变量，初始值留空或填 []。"),
             new("operation", "操作", "入队", Options: ["入队", "出队", "查看长度", "清空"]),
             new("item", "入队内容", "{text}", "入队时有效。可引用 {变量名}。")],
            "count、value、success。出队无数据走「否」，其余成功操作走「是」。", HasBooleanBranches: true),
        new(FlowNodeKind.Timestamp, "时间戳", "获取时间及 Unix 毫秒，可用于批次编号和追溯。", Category, "◷",
            [new("zone", "时区", "本地", Options: ["本地", "UTC"]),
             new("format", "时间格式", "O", "例如 yyyy-MM-dd HH:mm:ss.fff，O 为 ISO 格式。")], "timestamp、unixMs、value"),
        new(FlowNodeKind.CsvLog, "写入 CSV 记录", "首次写入创建表头，后续每次追加一行。", Category, "CSV",
            TableParameters(".csv"), "filePath、row"),
        new(FlowNodeKind.ExcelLog, "写入 Excel 记录", "创建 .xlsx 工作簿，或向本节点格式的工作簿追加一行。按文本写入，保留条码前导零。", Category, "XLS",
            TableParameters(".xlsx"), "filePath、row"),
        new(FlowNodeKind.JsonCompose, "组装 JSON", "为 TCP 发送或后续处理生成 JSON 对象。", Category, "{ }",
            [new("fields", "字段映射", "result={result}\ncamera={camera}\ntext={text}",
                 "格式为 键=值，各字段用换行或分号分隔。输出值为字符串，可引用 {变量名}。", Multiline: true)], "json、text")
    ];

    private static FlowToolParameter[] TableParameters(string extension) =>
        [WorkflowOutputPath.RecordDirectory, new("file", "文件名", "生产追溯", $"自动补全 {extension}，可使用变量。"),
         WorkflowOutputPath.Group, WorkflowOutputPath.Condition,
         new("fields", "字段映射", "结果={result}\n工位={camera}\n内容={text}",
             "格式为 列名=值，各列用换行或分号分隔。可从时间戳等上游节点取值。", Multiline: true)];

    internal static async Task<FlowStepResult> ExecuteAsync(FlowNode node, FlowRunContext context, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return SplitFlowTools.Family(node.Kind) switch
        {
            FlowNodeKind.ProductionCounter => ProjectWorkflowBindings.UpdateGlobals(context, () => Counter(node, context)),
            FlowNodeKind.DataQueue => ProjectWorkflowBindings.UpdateGlobals(context, () => Queue(node, context)),
            FlowNodeKind.Timestamp => Timestamp(node, context),
            FlowNodeKind.CsvLog or FlowNodeKind.ExcelLog => await AppendTableAsync(node, context, token),
            FlowNodeKind.JsonCompose => ComposeJson(node, context),
            _ => throw new InvalidOperationException("无法执行此生产与追溯节点。")
        };
    }

    private static FlowStepResult Counter(FlowNode node, FlowRunContext context)
    {
        string name = GlobalName(node, context);
        string operation = ProjectFlowToolCatalog.Read(node, context, "operation").Trim();
        string previous = context.Variables.GetValueOrDefault(name, "");
        long current = operation == "重置" || string.IsNullOrWhiteSpace(previous) ? 0 : Integer(previous, "当前计数");
        long next;
        try
        {
            next = operation switch
            {
                "累加" => checked(current + Integer(ProjectFlowToolCatalog.Read(node, context, "step"), "步长")),
                "读取" => current,
                "重置" => Integer(ProjectFlowToolCatalog.Read(node, context, "reset"), "重置值"),
                _ => throw new InvalidOperationException("计数操作应为累加、读取或重置。")
            };
        }
        catch (OverflowException ex) { throw new InvalidOperationException("计数超出 64 位整数范围。", ex); }

        string value = next.ToString(Invariant);
        if (operation != "读取") ProjectWorkflowBindings.SetVariable(context, name, value);
        context.Values["count"] = value;
        context.Values["value"] = value;
        return new FlowStepResult(Detail: $"{name} = {value}");
    }

    private static FlowStepResult Queue(FlowNode node, FlowRunContext context)
    {
        string name = GlobalName(node, context);
        string operation = ProjectFlowToolCatalog.Read(node, context, "operation").Trim();
        var values = operation == "清空" ? new List<string>() : ReadQueue(context.Variables.GetValueOrDefault(name, ""));
        string value = "";
        bool succeeded = true;
        bool changed = true;
        switch (operation)
        {
            case "入队":
                if (values.Count >= MaxQueueItems) throw new InvalidOperationException($"队列已满，最多 {MaxQueueItems} 项。");
                value = ProjectFlowToolCatalog.Read(node, context, "item");
                values.Add(value);
                break;
            case "出队":
                succeeded = changed = values.Count > 0;
                if (succeeded)
                {
                    value = values[0];
                    values.RemoveAt(0);
                }
                break;
            case "查看长度":
                changed = false;
                break;
            case "清空":
                break;
            default: throw new InvalidOperationException("队列操作应为入队、出队、查看长度或清空。");
        }
        if (changed)
        {
            string serialized = JsonSerializer.Serialize(values);
            if (serialized.Length > MaxQueueChars) throw new InvalidOperationException("队列文本已达容量上限，请先出队或清空。");
            ProjectWorkflowBindings.SetVariable(context, name, serialized);
        }
        context.Values["count"] = values.Count.ToString(Invariant);
        context.Values["value"] = value;
        context.Values["success"] = succeeded ? "true" : "false";
        return new FlowStepResult(Branch: succeeded ? FlowPort.True : FlowPort.False,
            Detail: succeeded ? $"{name} · {operation} · 余 {values.Count} 项" : $"{name} · 队列为空");
    }

    private static List<string> ReadQueue(string stored)
    {
        if (string.IsNullOrWhiteSpace(stored)) return [];
        if (stored.Length > MaxQueueChars) throw new InvalidOperationException("队列变量过长，请清空队列后重试。");
        try
        {
            var values = JsonSerializer.Deserialize<List<string>>(stored);
            if (values is not null && values.Count <= MaxQueueItems && values.All(item => item is not null)) return values;
        }
        catch (JsonException) { }
        throw new InvalidOperationException("队列变量应为空或 JSON 字符串数组，请清空队列或更换变量。");
    }

    private static FlowStepResult Timestamp(FlowNode node, FlowRunContext context)
    {
        string zone = ProjectFlowToolCatalog.Read(node, context, "zone").Trim();
        var time = zone switch
        {
            "本地" => DateTimeOffset.Now,
            "UTC" => DateTimeOffset.UtcNow,
            _ => throw new InvalidOperationException("时区应选择本地或 UTC。")
        };
        string format = ProjectFlowToolCatalog.Read(node, context, "format", expandVariables: false);
        if (format.Length is 0 or > 128) throw new InvalidOperationException("时间格式须为 1～128 个字符。");
        string value;
        try { value = time.ToString(format, Invariant); }
        catch (FormatException ex) { throw new InvalidOperationException("时间格式无效，可使用 O 或 yyyy-MM-dd HH:mm:ss.fff。", ex); }
        context.Values["timestamp"] = value;
        context.Values["unixMs"] = time.ToUnixTimeMilliseconds().ToString(Invariant);
        context.Values["value"] = value;
        return new FlowStepResult(Detail: value);
    }

    private static FlowStepResult ComposeJson(FlowNode node, FlowRunContext context)
    {
        var fields = ReadFields(node, context);
        string json = JsonSerializer.Serialize(fields);
        if (json.Length > MaxRecordChars) throw new InvalidOperationException("组装后的 JSON 超过 65536 字符。");
        context.Text = json;
        context.Values["json"] = json;
        return new FlowStepResult(Detail: ProjectWorkflowRunner.Preview(json));
    }

    private static async Task<FlowStepResult> AppendTableAsync(FlowNode node, FlowRunContext context, CancellationToken token)
    {
        string condition = ProjectFlowToolCatalog.Read(node, context, "saveWhen").Trim();
        if (!bool.TryParse(condition, out bool save)) throw new InvalidOperationException("写入条件必须是 true 或 false。");
        if (!save) { context.Values["filePath"] = ""; context.Values["row"] = ""; return new FlowStepResult(Detail: "写入条件为 false，已跳过"); }
        var fields = ReadFields(node, context);
        string Read(string key) => ProjectFlowToolCatalog.Read(node, context, key);
        bool excel = node.Kind == FlowNodeKind.ExcelLog;
        string path = WorkflowOutputPath.Record(Read("file"), excel ? ".xlsx" : ".csv", Read("directory"),
            WorkflowOutputPath.Dated(Read("directoryMode")), context.OutputRecipe);
        string header = CsvRow(fields.Keys);
        string record = CsvRow(fields.Values);
        if (record.Length > MaxRecordChars) throw new InvalidOperationException("单行记录超过 65536 字符。");

        using var lease = await LockOutputAsync(path, token);
        token.ThrowIfCancellationRequested();
        WorkflowOutputPath.Prepare(path);
        if (excel)
            await Task.Run(() => DashboardWorkbook.AppendTrace(path, fields.Keys.ToArray(), fields.Values.ToArray(), token), token);
        else
            await AppendCsvAsync(path, header, record, token);
        context.Values["filePath"] = path;
        context.Values["row"] = record;
        return new FlowStepResult(Detail: $"已追加记录 · {Path.GetFileName(path)}",
            Artifact: new FlowRunArtifact(excel ? FlowRunArtifactKind.Excel : FlowRunArtifactKind.Csv, path, fields.ToArray()));
    }

    private static async Task AppendCsvAsync(string path, string header, string record, CancellationToken token)
    {
        string row = record;
        await using var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read,
            bufferSize: 4096, FileOptions.Asynchronous);
        long length = stream.Length;
        if (length > 0)
        {
            using var reader = new StreamReader(stream, CsvEncoding, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            if (await reader.ReadLineAsync(token) != header)
                throw new InvalidOperationException("CSV 表头与当前字段映射不同，请换一个文件名或恢复原字段顺序。");
            stream.Seek(-1, SeekOrigin.End);
            if (stream.ReadByte() is not ('\n' or '\r')) row = "\r\n" + row;
        }

        stream.Position = length;
        try
        {
            if (length == 0)
            {
                await stream.WriteAsync(CsvEncoding.GetPreamble(), token);
                row = header + "\r\n" + row;
            }
            await stream.WriteAsync(CsvEncoding.GetBytes(row + "\r\n"), token);
            await stream.FlushAsync(token);
        }
        catch
        {
            stream.SetLength(length);
            throw;
        }
    }

    internal static string CsvPath(string file, bool dateDirectory = false, ProductRecipe? recipe = null)
    {
        string path = WorkflowOutputPath.Record(file, Path.GetExtension(file), "", dateDirectory, recipe);
        WorkflowOutputPath.Prepare(path);
        return path;
    }

    private static string CsvRow(IEnumerable<string> values) =>
        string.Join(',', values.Select(value => $"\"{value.Replace("\"", "\"\"")}\""));

    private static Dictionary<string, string> ReadFields(FlowNode node, FlowRunContext context)
    {
        string mapping = ProjectFlowToolCatalog.Read(node, context, "fields", expandVariables: false);
        if (mapping.Length > MaxRecordChars) throw new InvalidOperationException("字段映射超过 65536 字符。");
        string[] rows = mapping.Split([';', '\r', '\n', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (rows.Length is 0 or > MaxFields) throw new InvalidOperationException($"请配置 1～{MaxFields} 个字段。");
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string row in rows)
        {
            int index = row.IndexOf('=');
            string key = index > 0 ? row[..index].Trim() : "";
            if (key.Length is 0 or > 64 || key.Any(char.IsControl))
                throw new InvalidOperationException("字段映射格式为「名称=值」，名称最多 64 个字符。");
            if (!fields.TryAdd(key, ProjectWorkflowDataTools.Format(row[(index + 1)..], context)))
                throw new InvalidOperationException($"字段名称重复：{key}。");
        }
        return fields;
    }

    private static long Integer(string value, string label) => long.TryParse(value, NumberStyles.Integer, Invariant, out long number)
        ? number : throw new InvalidOperationException($"{label}须为 64 位整数。");

    private static string GlobalName(FlowNode node, FlowRunContext context)
    {
        string name = ProjectFlowToolCatalog.Read(node, context, "name").Trim();
        if (!ProjectWorkflowBindings.IsName(name) || !context.GlobalVariableNames.Contains(name))
            throw new InvalidOperationException($"请在配方中创建全局变量「{name}」，并在属性中填写它的名称。");
        return name;
    }
}
