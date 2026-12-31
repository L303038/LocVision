using System.IO;
using System.Text;

namespace ZhongHao.Vision.Services;

internal sealed class ProjectWorkflowScriptGlobals(string directory) : IDisposable
{
    private const string DirectoryVariable = "LOCVISON_GLOBALS_DIR";
    private const string FilePrefix = "v-";
    private const string FileExtension = ".txt";
    private const string UpdatesFolder = "updates";
    private const int MaxUpdateBytes = 1_048_576;
    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private readonly Dictionary<string, string> _names = new(StringComparer.OrdinalIgnoreCase);

    internal static async Task<ProjectWorkflowScriptGlobals> CreateAsync(string directory, FlowRunContext context,
        CancellationToken token)
    {
        var globals = new ProjectWorkflowScriptGlobals(directory);
        try
        {
            Directory.CreateDirectory(Path.Combine(directory, UpdatesFolder));
            foreach (string name in context.GlobalVariableNames.Concat(context.Variables.Keys))
            {
                if (!ProjectWorkflowBindings.IsName(name) || !globals._names.TryAdd(name, name))
                    continue;
                context.Variables.TryGetValue(name, out string? value);
                string file = Path.Combine(directory, FilePrefix + name + FileExtension);
                await File.WriteAllBytesAsync(file, Utf8.GetBytes(value ?? ""), token).ConfigureAwait(false);
            }
            return globals;
        }
        catch
        {
            globals.Dispose();
            throw;
        }
    }

    internal void Configure(System.Diagnostics.ProcessStartInfo process) => process.Environment[DirectoryVariable] = directory;

    internal async Task CommitAsync(FlowRunContext context, CancellationToken token)
    {
        var updates = new List<(string Name, string Value)>();
        int remainingBytes = MaxUpdateBytes;
        foreach (string file in Directory.EnumerateFiles(Path.Combine(directory, UpdatesFolder), FilePrefix + "*" + FileExtension))
        {
            string filename = Path.GetFileName(file);
            string name = filename[FilePrefix.Length..^FileExtension.Length];
            if (!_names.TryGetValue(name, out string? canonical)
                || (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException($"脚本写入了无效的全局变量「{name}」。");

            using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length > remainingBytes)
                throw new InvalidOperationException("脚本写入的全局变量合计超过 1 MiB。");
            var bytes = new byte[(int)input.Length];
            await input.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
            remainingBytes -= bytes.Length;
            updates.Add((canonical, Utf8.GetString(bytes)));
        }

        token.ThrowIfCancellationRequested();
        ProjectWorkflowBindings.SetVariables(context, updates);
    }

    public void Dispose()
    {
        try { Directory.Delete(directory, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warning($"清理脚本全局变量临时文件失败：{ex.Message}");
        }
    }

    internal const string PythonLauncher = """
        import importlib.util
        import os
        import runpy
        import sys

        helper = sys.argv.pop(1)
        script = sys.argv.pop(1)
        spec = importlib.util.spec_from_file_location("locvison_globals", helper)
        module = importlib.util.module_from_spec(spec)
        sys.modules[spec.name] = module
        spec.loader.exec_module(module)
        sys.argv[0] = script
        if sys.path and not sys.path[0]:
            sys.path[0] = os.path.dirname(script)
        runpy.run_path(script, run_name="__main__")
        """;

    internal const string PythonHelper = """
        import os
        from pathlib import Path

        def _paths(name):
            if (not 1 <= len(name) <= 64 or not (name[0].isalpha() or name[0] == "_")
                    or any(not (ch.isalnum() or ch in "_.") for ch in name)):
                raise ValueError(f"Invalid LocVison global variable name: {name}")
            root = Path(os.environ["LOCVISON_GLOBALS_DIR"])
            file = "v-" + name + ".txt"
            original = root / file
            if not original.is_file():
                raise KeyError(f"Unknown LocVison global variable: {name}")
            return original, root / "updates" / file

        def get(name):
            original, updated = _paths(name)
            return (updated if updated.is_file() else original).read_bytes().decode("utf-8")

        def set(name, value):
            _, updated = _paths(name)
            updated.write_bytes(value.encode("utf-8"))
        """;

    internal const string PowerShellHelper = """
        function Get-LocVisonGlobalPaths([string]$Name) {
            if ($Name -cnotmatch '\A[\p{L}_][\p{L}\p{Nd}_.]{0,63}\z') {
                throw "Invalid LocVison global variable name: $Name"
            }
            $file = "v-$Name.txt"
            $original = [IO.Path]::Combine($env:LOCVISON_GLOBALS_DIR, $file)
            if (-not [IO.File]::Exists($original)) {
                throw "Unknown LocVison global variable: $Name"
            }
            $original
            [IO.Path]::Combine($env:LOCVISON_GLOBALS_DIR, 'updates', $file)
        }

        function Get-LocVisonGlobal([string]$Name) {
            $original, $updated = Get-LocVisonGlobalPaths $Name
            $file = if ([IO.File]::Exists($updated)) { $updated } else { $original }
            [Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes($file))
        }

        function Set-LocVisonGlobal([string]$Name, [string]$Value) {
            $null, $updated = Get-LocVisonGlobalPaths $Name
            [IO.File]::WriteAllBytes($updated, [Text.Encoding]::UTF8.GetBytes($Value))
        }
        """;

    internal const string CSharpHelper = """
        internal static class LocVisonGlobals
        {
            public static string Get(string name)
            {
                var (original, updated) = Paths(name);
                return System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(File.Exists(updated) ? updated : original));
            }

            public static void Set(string name, string value)
            {
                var (_, updated) = Paths(name);
                File.WriteAllBytes(updated, System.Text.Encoding.UTF8.GetBytes(value));
            }

            private static (string Original, string Updated) Paths(string name)
            {
                if (name.Length is 0 or > 64 || !(char.IsLetter(name[0]) || name[0] == '_')
                    || name.Any(character => !char.IsLetterOrDigit(character) && character is not ('_' or '.')))
                    throw new ArgumentException($"Invalid LocVison global variable name: {name}");
                string root = Environment.GetEnvironmentVariable("LOCVISON_GLOBALS_DIR")
                    ?? throw new InvalidOperationException("LocVison global variables are available when running a LocVison flow.");
                string file = "v-" + name + ".txt";
                string original = Path.Combine(root, file);
                if (!File.Exists(original))
                    throw new KeyNotFoundException($"Unknown LocVison global variable: {name}");
                return (original, Path.Combine(root, "updates", file));
            }
        }
        """;

    internal const string CppHelper = """
        #pragma once
        #include <cstdlib>
        #include <filesystem>
        #include <fstream>
        #include <iterator>
        #include <stdexcept>
        #include <string>
        #include <utility>

        namespace locvison {
        namespace detail {
            inline bool global_name_letter(unsigned char ch) {
                return (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || ch >= 128;
            }

            inline std::pair<std::filesystem::path, std::filesystem::path>
            global_paths(const std::string& name) {
                if (name.empty() || name.size() > 192 || !(global_name_letter(name.front()) || name.front() == '_'))
                    throw std::invalid_argument("Invalid LocVison global variable name: " + name);
                for (unsigned char ch : name) {
                    if (!global_name_letter(ch) && !(ch >= '0' && ch <= '9') && ch != '_' && ch != '.')
                        throw std::invalid_argument("Invalid LocVison global variable name: " + name);
                }
                const wchar_t* root_dir = _wgetenv(L"LOCVISON_GLOBALS_DIR");
                if (!root_dir)
                    throw std::runtime_error("LocVison global variables are available when running a LocVison flow.");
                const std::filesystem::path root(root_dir);
                const std::filesystem::path file = u8"v-" + std::u8string(name.begin(), name.end()) + u8".txt";
                auto original = root / file;
                if (!std::filesystem::is_regular_file(original))
                    throw std::runtime_error("Unknown LocVison global variable: " + name);
                return {original, root / "updates" / file};
            }
        }

        inline std::string get_global(const std::string& name) {
            auto [original, updated] = detail::global_paths(name);
            std::ifstream input(std::filesystem::is_regular_file(updated) ? updated : original, std::ios::binary);
            if (!input)
                throw std::runtime_error("Cannot read LocVison global variable: " + name);
            return {std::istreambuf_iterator<char>(input), std::istreambuf_iterator<char>()};
        }

        inline void set_global(const std::string& name, const std::string& value) {
            auto [original, updated] = detail::global_paths(name);
            std::ofstream output(updated, std::ios::binary | std::ios::trunc);
            output.write(value.data(), static_cast<std::streamsize>(value.size()));
            output.close();
            if (!output)
                throw std::runtime_error("Cannot write LocVison global variable: " + name);
        }
        }
        """;
}
