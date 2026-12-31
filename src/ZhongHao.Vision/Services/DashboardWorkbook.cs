using System.IO;
using System.IO.Compression;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml;

namespace ZhongHao.Vision.Services;

// Streaming, typed OOXML. Text is never interpreted as a formula. The read transaction
// fixes the batch snapshot even while the acquisition thread continues to append.
internal static partial class DashboardWorkbook
{
    private const string Ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private sealed record Rate(string Formula, double? Value);
    private sealed record Line(int Style, params object?[] Values);
    internal sealed record Export(string Database, string Batch, string Recipe, MonitorBinding[] Layout, MonitorCamera[] Cameras);

    internal static void Write(string path, Export request) => WriteAsync(path, request).GetAwaiter().GetResult();

    internal static async Task<DashboardCounts> WriteAsync(string path, Export request)
    {
        // Take the count and read snapshot synchronously before the next part can
        // enter the dashboard. Only streaming the actual workbook goes off-thread.
        using var db = ProductionStore.OpenSnapshot(request.Database, request.Batch, out var totals);
        var at = DateTime.Now;
        await Task.Run(() => Save(path, Lines(request, db, totals, at))).ConfigureAwait(false);
        return totals.All;
    }
    internal static void TextSheet(string path, List<string[]> rows) =>
        Save(path, rows.Select(row => new Line(0, row)));

    private static IEnumerable<Line> Lines(Export req, ProductionStore db, DashboardTotals totals, DateTime at)
    {
        yield return new(1, "LocVison  /  批次检测记录");
        yield return new(0, "当前批次", req.Batch, "产品配方", req.Recipe, "快照时间", at.ToString("yyyy-MM-dd HH:mm:ss.fff"));
        yield return new(2, "统计范围", "产品总数", "良品数", "不良品数", "未检数", "在途数", "已检数", "良率", "不良率");
        yield return new(0, ["整件", ..Counts(totals.All, 4)]);
        yield return new(3, "按工件号去重，复拍替换同站数据。良率与不良率只按 OK 和 NG 计算，未检和在途另计。");
        var cameras = req.Layout.Select(b => b.CameraId).Concat(req.Cameras.Select(c => c.Id))
            .Concat(totals.Cameras.Keys).Distinct().Where(id => id.Length > 0).ToArray();
        var faults = OperatorOptions.Columns(req.Cameras, totals);
        var names = req.Layout.GroupBy(x => x.CameraId).ToDictionary(g => g.Key, g => string.Join(" / ", g.Select(x => x.Name)));
        int r = 5;
        foreach (bool hits in new[] { false, true })
        {
            yield return new(1, hits ? "各相机缺陷数量  /  处" : "各相机检测数量与缺陷件数  /  件");
            yield return new(2, ["工位名称", "检测数", "良品数", "不良品数", "未检数", "在途数", "已检数", "良率", "不良率", "工位代号", "相机名称", ..faults, "相机 ID"]);
            r += 2;
            foreach (string id in cameras)
            {
                var camera = req.Cameras.FirstOrDefault(c => c.Id == id);
                var c = totals.Cameras.GetValueOrDefault(id) ?? new();
                var name = camera?.Name ?? c.Camera;
                var counts = hits ? c.Hits : c.ByPart;
                yield return new(0, [names.GetValueOrDefault(id, name), ..Counts(c, ++r), camera?.Station ?? c.Station, name,
                    ..faults.Select(k => counts.TryGetValue(k, out var n) ? (object)n : camera?.Faults.Contains(k) == true ? 0L : "—"), id]);
            }
        }
        yield return new(1, "逐件明细  /  每个工件的各工位占一行，按最近更新排序");
        string[] standard = ["工件号", "整件判定", "工位代号", "工位名称", "工位判定", "检测时间", "缺陷数", "缺陷类型与数量", "代码",
            "格位", "相机名称", "触发号", "设备帧号", "采图号", "图像来源", "存图路径", "长度 mm", "A 角度 °", "B 角度 °",
            "内径 mm", "外径 mm", "磨削覆盖 °", "最小宽度 mm", "中位宽度 mm", "最大宽度 mm", "候选数", "整件耗时 ms",
            "缺站", "未检站", "不良站", "工位说明", "整件说明", "建档时间", "相机 ID", "尺寸判定启用", "框选区域 xywh", "工位输出", "整件输出",
            "整件应答", "逐站快照（每件首行）"];
        // Discover recipe-specific fields and overflow columns inside the same SQLite
        // snapshot. Read twice to keep memory bounded even for a long production batch.
        var custom = new SortedSet<string>(StringComparer.Ordinal);
        var extra = new SortedDictionary<int, int>();
        foreach (var (cells, station) in Details())
        {
            if (station != null)
                foreach (var key in station.Fields.Keys)
                    if (key is "decodedText" or "traceFile" || key.StartsWith("trace.", StringComparison.Ordinal)
                        || key.StartsWith("变量 · ", StringComparison.Ordinal) || key.StartsWith("limit.", StringComparison.Ordinal))
                        custom.Add(key);
            for (int i = 0; i < cells.Length; i++)
                if (cells[i] is string { Length: > 32767 } text)
                    extra[i] = Math.Max(extra.GetValueOrDefault(i), Pieces(text).Count() - 1);
        }
        string CustomTitle(string field) => field switch
        {
            "decodedText" => "读码结果",
            "traceFile" => "追溯文件",
            _ when field.StartsWith("trace.", StringComparison.Ordinal) => "追溯 · " + field[6..],
            _ when field.StartsWith("limit.", StringComparison.Ordinal) => "公差 · " + field[6..],
            _ => field
        };
        var continuation = extra.SelectMany(kv => Enumerable.Range(1, kv.Value).Select(i => $"{standard[kv.Key]} · 续 {i}")).ToArray();
        yield return new(2, [.. standard, ..custom.Select(CustomTitle), ..continuation]);
        foreach (var (cells, station) in Details())
        {
            var tails = new List<object?>();
            foreach (var (index, count) in extra)
            {
                var values = Pieces(cells[index]?.ToString() ?? "").ToArray();
                cells[index] = values[0];
                for (int i = 1; i <= count; i++) tails.Add(i < values.Length ? values[i] : null);
            }
            object? CustomValue(string key)
            {
                if (station?.Get(key) is not { Length: > 0 } value) return null;
                if (key.StartsWith("trace.", StringComparison.Ordinal) &&
                    (key.EndsWith("px", StringComparison.OrdinalIgnoreCase) || key.EndsWith("mm", StringComparison.OrdinalIgnoreCase)
                        || key.EndsWith("分数", StringComparison.Ordinal))) return Num(value) ?? value;
                // Full oversized values remain in the split raw output; never cut a trace silently.
                return value.Length > 32767 ? "内容超长，见工位输出及续列" : value;
            }
            yield return new(0, [..cells, ..custom.Select(CustomValue), ..tails]);
        }
        static IEnumerable<string> Pieces(string text)
        {
            int offset = 0;
            while (text.Length - offset > 32767)
            {
                int take = char.IsHighSurrogate(text[offset + 32766]) ? 32766 : 32767;
                yield return text.Substring(offset, take);
                offset += take;
            }
            yield return text[offset..];
        }
        IEnumerable<(object?[] Cells, DashboardSession.Station? Station)> Details()
        {
            foreach (var p in db.List(req.Batch))
            {
                string Final(string key) => p.Final.GetValueOrDefault(key, "");
                string state = p.Verdict == "" ? "在途" : p.Verdict;
                var finalInfo = JsonSerializer.Serialize(p.Final.Where(x => x.Key is not ("snapshot" or "reply")).ToDictionary(), ProductionStore.Json);
                // Store the original exchange as text, without embedding a potentially
                // large per-part snapshot in every station row.
                string snapshot = Final("snapshot");
                foreach (var s in p.Stations.Values.OrderBy(x => x.Name).DefaultIfEmpty())
                {
                    string Get(string field) => s?.Get(field) ?? "";
                    string id = Get("cameraId");
                    var camera = req.Cameras.FirstOrDefault(c => c.Id == id);
                    var data = s == null ? "" : JsonSerializer.Serialize(s.Fields, ProductionStore.Json);
                    yield return ([p.Id, state, s?.Name, names.GetValueOrDefault(id, Get("cameraName")), s?.Result, Get("eventTime"),
                        s?.Faults.Values.Sum(x => (long)x), s == null ? "" : string.Join("、", s.Faults.Select(d => d.Key + " × " + d.Value)),
                        Get("code"), p.Slot, Get("cameraName") == "" ? camera?.Name : Get("cameraName"), Get("trigger"), Get("deviceFrame"),
                        Get("frameId"), Get("source"), Get("imagePath"), Num(Get("lengthMm")), Num(Get("angleA")), Num(Get("angleB")),
                        Num(Get("innerMm")), Num(Get("outerMm")), Num(Get("grindDeg")), Num(Get("widthMinMm")), Num(Get("widthMedianMm")),
                        Num(Get("widthMaxMm")), Num(Get("count")), Num(Final("durationMs")), Final("missing"), Final("invalid"),
                        Final("ngStations"), Get("detail"), p.Summary, p.StartTime, id, Get("calibratedLimits"), Get("boxes"), data, finalInfo,
                        Final("reply"), snapshot], s);
                    snapshot = "";
                }
            }
        }
        static object? Num(string value) => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double x)
            && double.IsFinite(x) ? x : null;
        static object?[] Counts(DashboardCounts c, int row) => [c.Total, c.Good, c.Bad, c.NoTest, c.Pending, c.Checked,
            new Rate($"IF(G{row}=0,\"—\",C{row}/G{row})", c.Ratio(c.Good)),
            new Rate($"IF(G{row}=0,\"—\",D{row}/G{row})", c.Ratio(c.Bad))];
    }

    private static void Save(string path, IEnumerable<Line> rows, TraceAppend? trace = null)
    {
        string file = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                void Entry(string name, string text)
                {
                    using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
                    writer.Write(text);
                }
                const string rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
                const string rels = "<Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'>";
                Entry("[Content_Types].xml", "<Types xmlns='http://schemas.openxmlformats.org/package/2006/content-types'><Default Extension='rels' ContentType='application/vnd.openxmlformats-package.relationships+xml'/><Default Extension='xml' ContentType='application/xml'/><Override PartName='/xl/workbook.xml' ContentType='application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml'/><Override PartName='/xl/styles.xml' ContentType='application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml'/><Override PartName='/xl/worksheets/sheet1.xml' ContentType='application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml'/></Types>");
                Entry("_rels/.rels", $"{rels}<Relationship Id='r1' Type='{rel}/officeDocument' Target='xl/workbook.xml'/></Relationships>");
                string workbook = $"<workbook xmlns='{Ns}' xmlns:r='{rel}'><sheets><sheet name='{(trace == null ? "批次统计" : "流程记录")}' sheetId='1' r:id='r1'/></sheets></workbook>";
                Entry("xl/workbook.xml", workbook);
                Entry("xl/_rels/workbook.xml.rels", $"{rels}<Relationship Id='r1' Type='{rel}/worksheet' Target='worksheets/sheet1.xml'/><Relationship Id='r2' Type='{rel}/styles' Target='styles.xml'/></Relationships>");
                Entry("xl/styles.xml", Styles);
                using var xml = XmlWriter.Create(zip.CreateEntry("xl/worksheets/sheet1.xml", CompressionLevel.Fastest).Open(),
                    new XmlWriterSettings { Encoding = new UTF8Encoding(false), CloseOutput = true, NewLineHandling = NewLineHandling.Entitize });
                Render(xml, rows, trace, workbook);
            }
            trace?.Token.ThrowIfCancellationRequested();
            // MoveFileEx cannot replace a destination still held open on Windows.
            trace?.Previous?.Dispose();
            File.Move(file, path, trace == null || trace.Previous != null);
        }
        finally { if (File.Exists(file)) File.Delete(file); }
    }

    private static void Render(XmlWriter x, IEnumerable<Line> rows, TraceAppend? trace, string workbook)
    {
        x.WriteStartElement("worksheet", Ns);
        int frozen = trace == null ? 4 : 1;
        x.WriteRaw($"<sheetViews><sheetView showGridLines='0' workbookViewId='0'><pane xSplit='1' ySplit='{frozen}' topLeftCell='B{frozen + 1}' activePane='bottomRight' state='frozen'/></sheetView></sheetViews>");
        x.WriteRaw("<sheetFormatPr defaultColWidth='17' defaultRowHeight='19'/><cols>");
        int[] widths = [32,24,14,36,17,34,14,32,23,15,30,15,16,38,32,56,15,15,15,15,15,17,19,19,19,15,18,18,18,18,54,54,32,38,20,48,58,58,58,62];
        if (trace != null) widths = trace.Header.Select(name => Math.Clamp(name.Length * 2 + 6, 22, 60)).ToArray();
        for (int i = 0; i < widths.Length; i++) x.WriteRaw($"<col min='{i+1}' max='{i+1}' width='{widths[i]}' customWidth='1'/>");
        x.WriteRaw("</cols>");
        x.WriteStartElement("sheetData", Ns);
        var merges = new List<string>();
        int row = trace?.CopyRows(x, workbook) ?? 0;
        int detail = trace == null ? 0 : 1, lastDetailColumn = (trace?.Header.Length ?? 1) - 1;
        foreach (var line in rows)
        {
            if (++row > 1048576 || line.Values.Length > 16384) throw new InvalidDataException("数据超过 Excel 单表限制，未覆盖原文件。");
            x.WriteStartElement("row", Ns);
            x.WriteAttributeString("r", row.ToString());
            if (line.Style > 0)
            {
                x.WriteAttributeString("ht", line.Style == 1 ? "26" : "22"); x.WriteAttributeString("customHeight", "1");
                if (trace == null && line.Style == 2 && line.Values.FirstOrDefault()?.ToString() == "工件号")
                {
                    detail = row;
                    lastDetailColumn = line.Values.Length - 1;
                }
            }
            if (line.Style is 1 or 3) merges.Add($"A{row}:I{row}");
            for (int c = 0; c < line.Values.Length; c++)
            {
                object? value = line.Values[c];
                if (value == null) continue;
                x.WriteStartElement("c", Ns);
                x.WriteAttributeString("r", Column(c) + row);
                int style = line.Style;
                if (value is Rate) style = 4;
                if (style == 0 && value is string flag) style = flag switch { "OK" => 5, "NG" => 6, "未检" => 7, _ => 0 };
                x.WriteAttributeString("s", style.ToString());
                if (value is Rate rate)
                {
                    if (rate.Value == null) x.WriteAttributeString("t", "str");
                    x.WriteElementString("f", Ns, rate.Formula);
                    x.WriteElementString("v", Ns, rate.Value?.ToString("R", CultureInfo.InvariantCulture) ?? "—");
                }
                else if (value is string text)
                {
                    if (text.Length > 32767) throw new InvalidDataException($"第 {row} 行文字超过 Excel 单元格限制，未截断数据。");
                    x.WriteAttributeString("t", "inlineStr");
                    x.WriteStartElement("is", Ns);
                    x.WriteStartElement("t", Ns); x.WriteAttributeString("xml","space",null,"preserve");
                    x.WriteString(CellText(text));
                    x.WriteEndElement(); x.WriteEndElement();
                }
                else x.WriteElementString("v", Ns, Convert.ToString(value, CultureInfo.InvariantCulture));
                x.WriteEndElement();
            }
            x.WriteEndElement();
        }
        x.WriteEndElement();
        if (detail != 0 && row > detail) x.WriteRaw($"<autoFilter ref='A{detail}:{Column(lastDetailColumn)}{row}'/>");
        if (merges.Count > 0)
        {
            x.WriteRaw($"<mergeCells count='{merges.Count}'>");
            foreach (var span in merges) x.WriteRaw($"<mergeCell ref='{span}'/>");
            x.WriteRaw("</mergeCells>");
        }
        x.WriteEndElement();
    }

    // GS1 data can contain ASCII group separators which are illegal XML 1.0.
    // Use Excel's escaped character notation without interpreting user text as a formula.
    private static string CellText(string text)
    {
        StringBuilder? escaped = null;
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsSurrogatePair(text, i)) { i++; continue; }
            bool literal = c == '_' && i + 6 < text.Length && text[i+1] == 'x' && text[i+6] == '_' &&
                ushort.TryParse(text.AsSpan(i+2, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _);
            if (!literal && XmlConvert.IsXmlChar(c)) continue;
            escaped ??= new StringBuilder();
            escaped.Append(text, start, i - start).Append("_x").Append(((int)c).ToString("X4")).Append('_');
            start = i + 1;
        }
        return escaped == null ? text : escaped.Append(text, start, text.Length - start).ToString();
    }

    private static string Column(int index)
    {
        string name = "";
        for (int j = index + 1; j > 0; j = (j - 1) / 26) name = (char)('A' + (j - 1) % 26) + name;
        return name;
    }

    private const string Styles = """
        <styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
          <fonts count="6">
            <font><sz val="10"/><color rgb="FF1C334D"/><name val="Microsoft YaHei"/></font>
            <font><b/><sz val="13"/><color rgb="FFFFFFFF"/><name val="Microsoft YaHei"/></font>
            <font><b/><sz val="10"/><color rgb="FF163D60"/><name val="Microsoft YaHei"/></font>
            <font><b/><sz val="10"/><color rgb="FF047352"/><name val="Microsoft YaHei"/></font>
            <font><b/><sz val="10"/><color rgb="FFBC2941"/><name val="Microsoft YaHei"/></font>
            <font><b/><sz val="10"/><color rgb="FFA05307"/><name val="Microsoft YaHei"/></font>
          </fonts>
          <fills count="4">
            <fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill>
            <fill><patternFill patternType="solid"><fgColor rgb="FF163554"/></patternFill></fill>
            <fill><patternFill patternType="solid"><fgColor rgb="FFE3EFFB"/></patternFill></fill>
          </fills>
          <borders count="1"><border><left/><right/><top/><bottom/><diagonal/></border></borders>
          <cellStyleXfs count="1"><xf fontId="0" fillId="0" borderId="0" numFmtId="0"/></cellStyleXfs>
          <cellXfs count="8">
            <xf xfId="0" fontId="0" fillId="0" borderId="0" numFmtId="0"/>
            <xf xfId="0" fontId="1" fillId="2" borderId="0" numFmtId="0" applyFont="1" applyFill="1"/>
            <xf xfId="0" fontId="2" fillId="3" borderId="0" numFmtId="0" applyFont="1" applyFill="1"/>
            <xf xfId="0" fontId="0" fillId="3" borderId="0" numFmtId="0" applyFill="1"/>
            <xf xfId="0" fontId="2" fillId="0" borderId="0" numFmtId="10" applyNumberFormat="1" applyFont="1"/>
            <xf xfId="0" fontId="3" fillId="0" borderId="0" numFmtId="0" applyFont="1"/>
            <xf xfId="0" fontId="4" fillId="0" borderId="0" numFmtId="0" applyFont="1"/>
            <xf xfId="0" fontId="5" fillId="0" borderId="0" numFmtId="0" applyFont="1"/>
          </cellXfs>
          <cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles>
        </styleSheet>
        """;
}
