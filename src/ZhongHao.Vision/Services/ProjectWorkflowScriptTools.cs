using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using ZhongHao.Vision.Models;

namespace ZhongHao.Vision.Services;

internal static class ProjectWorkflowScriptTools
{
    private const int MaxStreamChars = 65_536;
    private const int MaxInputBytes = 1_048_576;
    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    internal static bool IsScript(FlowNodeKind kind) => GetExtension(kind).Length > 0;

    internal static string GetExtension(FlowNodeKind kind) => kind switch
    {
        FlowNodeKind.PythonScript => ".py",
        FlowNodeKind.CSharpScript => ".cs",
        FlowNodeKind.CppScript => ".cpp",
        FlowNodeKind.PowerShellScript => ".ps1",
        _ => ""
    };

    // Compile the editor snapshot in a disposable workspace. Never run the output, import user modules,
    // invoke a script file or even create a writable global-variable session for a check.
    internal static async Task CheckAsync(FlowNodeKind kind, string text, string? sourcePath, string? toolPath,
        Encoding encoding, CancellationToken token)
    {
        string extension = GetExtension(kind);
        if (extension.Length == 0) throw new InvalidOperationException("请选择脚本语言。");
        if (string.IsNullOrWhiteSpace(text)) throw new InvalidOperationException("请先输入脚本内容。");
        var tool = ResolveTool(new FlowNode { Kind = kind, PythonPath = toolPath ?? "", ScriptToolPath = toolPath ?? "" });
        using var workspace = new BuildWorkspace();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        try
        {
            string build = workspace.CreateBuildDirectory();
            string source = Path.Combine(build, "Script" + extension);
            await File.WriteAllTextAsync(source, text, encoding, ct).ConfigureAwait(false);
            switch (kind)
            {
                case FlowNodeKind.CSharpScript:
                    await CompileCSharpAsync(tool, source, build, ct).ConfigureAwait(false);
                    break;
                case FlowNodeKind.CppScript:
                    string? folder = string.IsNullOrEmpty(sourcePath) ? null : Path.GetDirectoryName(sourcePath);
                    await CompileCppAsync(tool, source, build, ct, folder).ConfigureAwait(false);
                    break;
                case FlowNodeKind.PythonScript:
                {
                    const string check = """
                        import sys
                        try:
                            with open(sys.argv[1], 'rb') as f:
                                compile(f.read(), 'Script.py', 'exec')
                        except SyntaxError as e:
                            print('Script.py(%d,%d) %s: %s' % (e.lineno or 1, e.offset or 1, type(e).__name__, e.msg), file=sys.stderr)
                            sys.exit(1)
                        """;
                    await RunProcessAsync(ProcessInfo(tool, build, "-I", "-S", "-B", "-X", "utf8", "-c", check, source),
                        "", "Python 语法检查", ct).ConfigureAwait(false);
                    break;
                }
                case FlowNodeKind.PowerShellScript:
                {
                    const string check = """
                        $ProgressPreference = 'SilentlyContinue'
                        [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
                        $ErrorActionPreference = 'Stop'
                        $parseErrors = $null
                        $source = [System.IO.File]::ReadAllText($env:LOCVISON_CHECK_SOURCE)
                        $null = [System.Management.Automation.Language.Parser]::ParseInput($source, [ref]$null, [ref]$parseErrors)
                        $outputStream = [Console]::OpenStandardError()
                        foreach ($err in $parseErrors) {
                            $line = 'Script.ps1({0},{1}) {2}' -f $err.Extent.StartLineNumber, $err.Extent.StartColumnNumber, $err.Message
                            $bytes = [Text.Encoding]::UTF8.GetBytes($line + [Environment]::NewLine)
                            $outputStream.Write($bytes, 0, $bytes.Length)
                        }
                        $outputStream.Flush()
                        if ($parseErrors.Count) { exit 1 }
                        """;
                    var shell = ProcessInfo(tool, build, "-NoLogo", "-NoProfile", "-NonInteractive", "-OutputFormat", "Text",
                        "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(check)));
                    shell.Environment["LOCVISON_CHECK_SOURCE"] = source;
                    await RunProcessAsync(shell, "", "PowerShell 语法检查", ct).ConfigureAwait(false);
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("编译检查超过 60 秒，已停止。请检查编译器和引用文件。");
        }
    }

    internal static async Task<string> RunAsync(FlowNode node, FlowRunContext context, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string extension = GetExtension(node.Kind);
        string script = node.ScriptPath?.Trim() ?? "";
        if (!Path.IsPathFullyQualified(script) || !string.Equals(Path.GetExtension(script), extension, StringComparison.OrdinalIgnoreCase)
            || !File.Exists(script))
            throw new InvalidOperationException($"请选择可访问的 {extension} 脚本文件。");
        int duration = ProjectWorkflowBindings.Integer(context, "timeoutMs", node.TimeoutMs, 1, ProjectWorkflowRunner.MaxToolTimeoutMs);
        var inputs = context.InheritedInputs.Concat(context.Inputs)
            .GroupBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Last().Value, StringComparer.OrdinalIgnoreCase);
        string input = JsonSerializer.Serialize(new
        {
            text = context.Text,
            result = ProjectWorkflowRunner.JudgementLabel(context.LastJudgement ?? FlowJudgement.Undetected),
            camera = context.Camera,
            values = context.Values,
            inputs,
            variables = context.Variables,
            loopIndex = context.LoopIndex
        });
        if (Utf8.GetByteCount(input) > MaxInputBytes)
            throw new InvalidOperationException("传入脚本的 JSON 数据超过 1 MiB。");

        string tool = ResolveTool(node);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(duration);
        try
        {
            var process = await PrepareAsync(node.Kind, tool, script, context.Scripts, limit.Token).ConfigureAwait(false);
            using var globals = await ProjectWorkflowScriptGlobals.CreateAsync(
                context.Scripts.CreateInvocationDirectory(), context, limit.Token).ConfigureAwait(false);
            globals.Configure(process);
            string output = await RunProcessAsync(process, input, "脚本", limit.Token).ConfigureAwait(false);
            await globals.CommitAsync(context, limit.Token).ConfigureAwait(false);
            return output;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException($"脚本编译或执行超过 {duration} 毫秒。");
        }
    }

    private static string ResolveTool(FlowNode node)
    {
        string configured = (node.Kind == FlowNodeKind.PythonScript ? node.PythonPath : node.ScriptToolPath)?.Trim() ?? "";
        if (configured.Length > 0)
        {
            if (!Path.IsPathFullyQualified(configured) || !File.Exists(configured) ||
                !string.Equals(Path.GetExtension(configured), ".exe", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("请选择可访问的解释器或编译器 .exe 文件。");
            return configured;
        }

        return node.Kind switch
        {
            FlowNodeKind.PythonScript => FindExecutable("python.exe") ?? FindInstalledPython() ?? "python.exe",
            FlowNodeKind.CSharpScript => FindExecutable("dotnet.exe") ?? "dotnet.exe",
            FlowNodeKind.CppScript => FindExecutable("g++.exe") ?? "g++.exe",
            FlowNodeKind.PowerShellScript => Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            _ => throw new InvalidOperationException("脚本语言无效。")
        };
    }

    private static string? FindExecutable(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(folder => Path.Combine(folder.Trim().Trim('"'), name))
            .FirstOrDefault(path => Path.IsPathFullyQualified(path)
                && !path.Contains(@"\Microsoft\WindowsApps\", StringComparison.OrdinalIgnoreCase) && File.Exists(path));

    private static string? FindInstalledPython()
    {
        string packs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "packs");
        return Directory.Exists(packs)
            ? Directory.EnumerateDirectories(packs, "Microsoft.NET.Runtime.Emscripten.*.Python.win-x64")
                .SelectMany(path => Directory.EnumerateDirectories(path))
                .OrderByDescending(path => Version.TryParse(Path.GetFileName(path), out var version) ? version : new Version())
                .Select(path => Path.Combine(path, "tools", "python.exe"))
                .FirstOrDefault(File.Exists)
            : null;
    }

    private static async Task<ProcessStartInfo> PrepareAsync(FlowNodeKind kind, string tool, string script,
        BuildWorkspace workspace, CancellationToken token)
    {
        string folder = Path.GetDirectoryName(script)!;
        if (kind == FlowNodeKind.PythonScript)
        {
            string helper = await workspace.WriteSupportFileAsync("locvison_globals.py",
                ProjectWorkflowScriptGlobals.PythonHelper, token).ConfigureAwait(false);
            var python = ProcessInfo(tool, folder, "-u", "-c", ProjectWorkflowScriptGlobals.PythonLauncher, helper, script);
            python.Environment["PYTHONIOENCODING"] = "utf-8";
            return python;
        }
        if (kind == FlowNodeKind.PowerShellScript)
        {
            const string command = "[Console]::InputEncoding = New-Object System.Text.UTF8Encoding($false); " +
                "[Console]::OutputEncoding = [Console]::InputEncoding; $ErrorActionPreference = 'Stop'; " +
                ". $env:LOCVISON_GLOBALS_HELPER; & $env:LOCVISON_SCRIPT_FILE";
            var powershell = ProcessInfo(tool, folder, "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(command)));
            powershell.Environment["LOCVISON_SCRIPT_FILE"] = script;
            powershell.Environment["LOCVISON_GLOBALS_HELPER"] = await workspace.WriteSupportFileAsync(
                "LocVisonGlobals.ps1", ProjectWorkflowScriptGlobals.PowerShellHelper, token).ConfigureAwait(false);
            return powershell;
        }

        var key = (kind, tool, script);
        if (!workspace.Outputs.TryGetValue(key, out string? output))
        {
            string build = workspace.CreateBuildDirectory();
            output = kind == FlowNodeKind.CSharpScript
                ? await CompileCSharpAsync(tool, script, build, token).ConfigureAwait(false)
                : await CompileCppAsync(tool, script, build, token).ConfigureAwait(false);
            workspace.Outputs.Add(key, output);
        }

        return kind == FlowNodeKind.CSharpScript ? ProcessInfo(tool, folder, output) : ProcessInfo(output, folder);
    }

    private static async Task<string> CompileCSharpAsync(string tool, string source, string build, CancellationToken token)
    {
        var sdkQuery = ProcessInfo(tool, build, "--list-sdks");
        ConfigureDotnet(sdkQuery, build);
        string installed = await RunProcessAsync(sdkQuery, "", ".NET SDK", token).ConfigureAwait(false);
        var sdks = installed.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(ParseSdk).OfType<(Version Version, string Sdk, string Compiler)>()
            .OrderByDescending(item => item.Version);
        foreach (var sdk in sdks)
        {
            string target = $"net{sdk.Version.Major}.0";
            string packs = Path.Combine(Path.GetDirectoryName(sdk.Sdk)!, "packs", "Microsoft.NETCore.App.Ref");
            if (!File.Exists(sdk.Compiler) || !Directory.Exists(packs)) continue;
            string? references = Directory.EnumerateDirectories(packs)
                .Select(folder => (Version: Version.TryParse(Path.GetFileName(folder), out var version) ? version : new Version(), Folder: folder))
                .Where(item => item.Version.Major == sdk.Version.Major)
                .OrderByDescending(item => item.Version)
                .Select(item => Path.Combine(item.Folder, "ref", target))
                .FirstOrDefault(Directory.Exists);
            if (references is null) continue;

            string output = Path.Combine(build, "FlowScript.dll");
            string imports = Path.Combine(build, "GlobalUsings.cs");
            await File.WriteAllTextAsync(imports, """
                global using System;
                global using System.Collections.Generic;
                global using System.IO;
                global using System.Linq;
                global using System.Net.Http;
                global using System.Threading;
                global using System.Threading.Tasks;
                """, token).ConfigureAwait(false);
            string globals = Path.Combine(build, "LocVisonGlobals.cs");
            await File.WriteAllTextAsync(globals, ProjectWorkflowScriptGlobals.CSharpHelper, token).ConfigureAwait(false);
            string options = Path.Combine(build, "compiler.rsp");
            await File.WriteAllLinesAsync(options, new[]
            {
                "-nologo", "-target:exe", "-nullable:enable", $"-out:\"{output}\"", $"\"{source}\"", $"\"{imports}\"", $"\"{globals}\""
            }.Concat(Directory.EnumerateFiles(references, "*.dll").Select(file => $"-reference:\"{file}\"")), token).ConfigureAwait(false);
            var compilation = ProcessInfo(tool, build, sdk.Compiler, "-noconfig", "-utf8output", "@" + options);
            ConfigureDotnet(compilation, build);
            await RunProcessAsync(compilation, "", "C# 编译", token).ConfigureAwait(false);
            string runtime = JsonSerializer.Serialize(new
            {
                runtimeOptions = new
                {
                    tfm = target,
                    framework = new { name = "Microsoft.NETCore.App", version = $"{sdk.Version.Major}.0.0" }
                }
            });
            await File.WriteAllTextAsync(Path.ChangeExtension(output, "runtimeconfig.json"), runtime, token).ConfigureAwait(false);
            return output;
        }
        throw new InvalidOperationException("C# 脚本需要本机 .NET 8 或更新版本的 SDK 和对应引用程序集。");

        static (Version Version, string Sdk, string Compiler)? ParseSdk(string text)
        {
            int start = text.IndexOf('['), end = text.LastIndexOf(']');
            if (start < 1 || end <= start) return null;
            string versionText = text[..start].Trim();
            if (!Version.TryParse(versionText.Split('-')[0], out var version) || version.Major < 8) return null;
            string path = text[(start + 1)..end];
            return (version, path, Path.Combine(path, versionText, "Roslyn", "bincore", "csc.dll"));
        }
    }

    private static void ConfigureDotnet(ProcessStartInfo info, string build)
    {
        info.Environment["DOTNET_CLI_HOME"] = build;
        info.Environment["DOTNET_NOLOGO"] = "1";
        info.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        info.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
    }

    private static async Task<string> CompileCppAsync(string tool, string source, string build, CancellationToken token,
        string? includeDirectory = null)
    {
        const string header = "LocVisonGlobals.h";
        string headerPath = Path.Combine(build, header);
        await File.WriteAllTextAsync(headerPath, ProjectWorkflowScriptGlobals.CppHelper, token)
            .ConfigureAwait(false);
        string output = Path.Combine(build, "FlowScript.exe");
        bool msvc = Path.GetFileName(tool).Equals("cl.exe", StringComparison.OrdinalIgnoreCase);
        var compilation = msvc
            ? ProcessInfo(tool, build, "/nologo", "/utf-8", "/EHsc", "/std:c++20", $"/FI{headerPath}", source, $"/Fe:{output}")
            : ProcessInfo(tool, build, "-std=c++20", "-O2", "-static", "-include", header, source, "-o", output);
        if (!string.IsNullOrEmpty(includeDirectory))
        {
            compilation.ArgumentList.Insert(0, includeDirectory);
            compilation.ArgumentList.Insert(0, msvc ? "/I" : "-iquote");
        }
        await RunProcessAsync(compilation, "", "C++ 编译", token).ConfigureAwait(false);
        return output;
    }

    private static ProcessStartInfo ProcessInfo(string executable, string folder, params string[] arguments)
    {
        var info = new ProcessStartInfo
        {
            FileName = executable, WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = Utf8, StandardOutputEncoding = Utf8, StandardErrorEncoding = Utf8
        };
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        return info;
    }

    private static async Task<string> RunProcessAsync(ProcessStartInfo info, string input, string operation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var process = new Process { StartInfo = info };
        try
        {
            if (!process.Start()) throw new InvalidOperationException($"{operation}进程无法启动。");
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException($"无法启动 {info.FileName}。请在节点属性中选择可用的解释器或编译器。", ex);
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var stdout = ReadStreamAsync(process.StandardOutput, "标准输出", stop.Token);
        var stderr = ReadStreamAsync(process.StandardError, "错误输出", stop.Token);
        Task[] tasks = [stdout, stderr, WriteInputAsync(process.StandardInput, input, stop.Token), process.WaitForExitAsync(stop.Token)];
        try
        {
            var pending = tasks.ToList();
            while (pending.Count > 0)
            {
                Task finished = await Task.WhenAny(pending).ConfigureAwait(false);
                await finished.ConfigureAwait(false);
                pending.Remove(finished);
            }
        }
        finally
        {
            if (!tasks.All(task => task.IsCompletedSuccessfully))
            {
                await stop.CancelAsync().ConfigureAwait(false);
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                catch (Win32Exception) { }
                try { await Task.WhenAll(tasks).ConfigureAwait(false); }
                catch (Exception) { }
            }
        }
        if (process.ExitCode != 0)
        {
            string detail = stderr.Result.Trim();
            if (detail.Length == 0) detail = stdout.Result.Trim();
            if (detail.Length > 1200) detail = detail[..1200] + "…";
            throw new InvalidOperationException($"{operation}退出码 {process.ExitCode}。{detail}");
        }
        return stdout.Result.TrimEnd('\r', '\n');
    }

    private static async Task<string> ReadStreamAsync(StreamReader stream, string name, CancellationToken token)
    {
        var output = new StringBuilder();
        var buffer = new char[4096];
        int count;
        while ((count = await stream.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) != 0)
        {
            if (output.Length + count > MaxStreamChars)
                throw new InvalidOperationException($"{name}超过 {MaxStreamChars} 字符。");
            output.Append(buffer, 0, count);
        }
        return output.ToString();
    }

    private static async Task WriteInputAsync(StreamWriter stream, string input, CancellationToken token)
    {
        try
        {
            await stream.WriteLineAsync(input.AsMemory(), token).ConfigureAwait(false);
            await stream.FlushAsync(token).ConfigureAwait(false);
        }
        catch (IOException) { }
        finally
        {
            try { stream.Close(); }
            catch (IOException) { }
        }
    }

    internal sealed class BuildWorkspace : IDisposable
    {
        private string? _directory;
        private string Root => _directory ??= Path.Combine(App.DataRoot, "Runtime", "Scripts", Guid.NewGuid().ToString("N"));
        internal Dictionary<(FlowNodeKind Kind, string Tool, string Source), string> Outputs { get; } = [];

        internal string CreateBuildDirectory() => Directory.CreateDirectory(Path.Combine(Root, Outputs.Count.ToString())).FullName;

        internal string CreateInvocationDirectory() => Path.Combine(Root, Guid.NewGuid().ToString("N"));

        internal async Task<string> WriteSupportFileAsync(string filename, string contents, CancellationToken token)
        {
            string path = Path.Combine(Directory.CreateDirectory(Root).FullName, filename);
            if (!File.Exists(path))
                await File.WriteAllTextAsync(path, contents, token).ConfigureAwait(false);
            return path;
        }

        public void Dispose()
        {
            if (_directory is null) return;
            try { Directory.Delete(_directory, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLog.Warning($"清理临时脚本编译文件失败：{ex.Message}");
            }
        }
    }
}
