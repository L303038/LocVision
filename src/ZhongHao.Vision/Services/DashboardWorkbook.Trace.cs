using System.IO;
using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;

namespace ZhongHao.Vision.Services;

internal static partial class DashboardWorkbook
{
    // Only append to our own one-sheet trace format. Arbitrary Excel workbooks
    // may contain formulas, other sheets or drawings which must not be discarded.
    internal static void AppendTrace(string path, string[] header, string[] values, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var writerLock = new FileStream(path + ".locvison.lock", FileMode.CreateNew, FileAccess.Write,
            FileShare.None, 1, FileOptions.DeleteOnClose);
        using var previous = File.Exists(path)
            ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
        Line[] rows = previous == null ? [new(2, header), new(0, values)] : [new(0, values)];
        try { Save(path, rows, new TraceAppend(previous, header, token)); }
        catch (Exception ex) when (ex is InvalidDataException or XmlException)
        {
            throw new InvalidOperationException($"Excel 写入失败，未覆盖原文件。{ex.Message}", ex);
        }
    }

    private sealed record TraceAppend(FileStream? Previous, string[] Header, CancellationToken Token)
    {
        internal int CopyRows(XmlWriter output, string workbook)
        {
            if (Previous == null) return 0;
            using var zip = new ZipArchive(Previous, ZipArchiveMode.Read, leaveOpen: true);
            const string incompatible = "请选择由「写入 Excel 记录」生成且未被其他软件修改的工作簿，或改用新文件名。";
            if (zip.Entries.Count != 6 || zip.GetEntry("xl/workbook.xml") is not { Length: < 4096 } book
                || zip.GetEntry("xl/worksheets/sheet1.xml") is not { } sheet)
                throw new InvalidDataException(incompatible);
            using (var reader = new StreamReader(book.Open()))
                if (reader.ReadToEnd() != workbook) throw new InvalidDataException(incompatible);

            using var input = sheet.Open();
            using var xml = XmlReader.Create(input, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            if (!xml.ReadToFollowing("sheetData", Ns) || !xml.ReadToDescendant("row", Ns))
                throw new InvalidDataException(incompatible);
            XNamespace ns = Ns;
            var first = (XElement)XNode.ReadFrom(xml);
            if ((string?)first.Attribute("r") != "1" ||
                !first.Descendants(ns + "t").Select(x => x.Value).SequenceEqual(Header.Select(CellText)))
                throw new InvalidOperationException("Excel 表头与当前字段映射不同，请换一个文件名或恢复原字段顺序。");
            first.WriteTo(output);
            int count = 1;
            while (xml.MoveToContent() == XmlNodeType.Element && xml.LocalName == "row")
            {
                Token.ThrowIfCancellationRequested();
                if (xml.NamespaceURI != Ns || xml.GetAttribute("r") != (++count).ToString(System.Globalization.CultureInfo.InvariantCulture))
                    throw new InvalidDataException(incompatible);
                output.WriteNode(xml, false);
            }
            if (xml.NodeType != XmlNodeType.EndElement || xml.LocalName != "sheetData")
                throw new InvalidDataException(incompatible);
            while (xml.Read())
                if (xml.NodeType == XmlNodeType.Element && xml.LocalName != "autoFilter")
                    throw new InvalidDataException(incompatible);
            return count;
        }
    }
}
