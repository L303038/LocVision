using System.Globalization;
using System.IO;

namespace ZhongHao.Vision.Services;

// A node's chosen folder replaces the default root. Relative templates stay under
// that folder, even when part of the template comes from a workflow variable.
internal static class WorkflowOutputPath
{
    internal static readonly FlowToolParameter ImageDirectory = new("directory", "保存目录", "",
        "可选择文件夹或填入含变量的路径。留空使用 Exports/流程图像 下的默认目录。");
    internal static readonly FlowToolParameter ImageName = new("path", "文件名或相对路径", "",
        "支持子目录、变量和 PNG、JPEG、BMP、TIFF。留空自动命名。填完整路径时请留空保存目录。");
    internal static readonly FlowToolParameter RecordDirectory = new("directory", "保存目录", "",
        "可选择文件夹或填入含变量的路径。留空使用 Exports/Workflow 下的默认目录。");
    internal static readonly FlowToolParameter Group = new("directoryMode", "目录分组", "平铺",
        "按日期时在保存目录下建立 yyyy-MM-dd 子目录。", Options: ["平铺", "按日期"]);
    internal static readonly FlowToolParameter Condition = new("saveWhen", "写入条件", "true",
        "true 写入，false 跳过。可绑定上游布尔值。");

    internal static bool Dated(string mode) => mode.Trim() switch
    {
        "平铺" => false, "按日期" => true, _ => throw new InvalidOperationException("目录分组无效。")
    };

    internal static string Record(string name, string extension, string directory, bool dated, ProductRecipe? recipe)
    {
        string file = name.Trim();
        if (!file.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) file += extension;
        string stem = Path.GetFileNameWithoutExtension(file);
        if (file.Length > 180 || string.IsNullOrWhiteSpace(stem) || stem.EndsWith('.') || stem.EndsWith(' ')
            || file.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidOperationException("请在「文件名」中填写有效的名称，目录请单独填写。");
        string root = Path.Combine(App.DataRoot, "Exports", "Workflow", recipe?.ExportFolder ?? "");
        return Resolve(root, directory, file, dated);
    }

    internal static string Resolve(string defaultDirectory, string directory, string file, bool dated = false)
    {
        directory = directory.Trim();
        string root = Path.GetFullPath(defaultDirectory);
        if (directory.Length > 0) root = Combine(root, directory);
        if (dated) root = Path.Combine(root, DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        if (Path.IsPathFullyQualified(file) && directory.Length > 0)
            throw new ArgumentException("已指定保存目录，请在文件名中使用相对路径，或清空保存目录后填写完整路径。");
        string target = Combine(root, file);
        if (Path.GetFileName(target).Length == 0) throw new ArgumentException("缺少保存文件名。");
        return target;
    }

    private static string Combine(string root, string value)
    {
        if (Path.IsPathRooted(value) && !Path.IsPathFullyQualified(value))
            throw new ArgumentException("路径不完整，请填写完整盘符和目录，或使用相对路径。");
        string path = Path.GetFullPath(value, root);
        if (!Path.IsPathFullyQualified(value))
        {
            string relative = Path.GetRelativePath(root, path);
            if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || Path.IsPathRooted(relative))
                throw new ArgumentException("相对保存路径不能离开指定目录。");
        }
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new ArgumentException("请使用普通文件路径。");
        foreach (string part in path[Path.GetPathRoot(path)!.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            string prefix = part.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
            bool device = prefix is "CON" or "CONIN$" or "CONOUT$" or "PRN" or "AUX" or "NUL"
                || prefix.Length == 4 && (prefix[..3] is "COM" or "LPT") && "123456789¹²³".Contains(prefix[3]);
            if (device || part.EndsWith(' ') || part.EndsWith('.') || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new ArgumentException($"路径中的名称「{part}」无效。");
        }
        return path;
    }

    internal static void Prepare(string target)
    {
        string folder = Path.GetDirectoryName(target)!;
        for (var info = new DirectoryInfo(folder); info != null; info = info.Parent)
            if (info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException($"保存目录不能经过链接「{info.FullName}」。");
        Directory.CreateDirectory(folder);
        try
        {
            var attributes = File.GetAttributes(target);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidOperationException($"请指定普通文件，不能写入目录或链接「{target}」。");
        }
        catch (FileNotFoundException) { }
    }
}
