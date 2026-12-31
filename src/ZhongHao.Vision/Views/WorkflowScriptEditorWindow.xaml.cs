using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;

namespace ZhongHao.Vision.Views;

public partial class WorkflowScriptEditorWindow : Window
{
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private static readonly Encoding Utf8WithBom = new UTF8Encoding(true, true);
    private readonly FlowNodeKind _kind;
    private readonly string _extension;
    private readonly string _suggestedName;
    private string[] _globalVariableNames = [];
    private Func<WorkflowScriptEditorWindow, IReadOnlyList<string>?>? _editGlobalVariables;
    private string? _currentPath;
    private byte[]? _savedHash;
    private Encoding _encoding = Utf8;
    private string _savedText = "";
    private CancellationTokenSource? _checking;
    private int _revision;
    private int _errorLine;
    private int _errorColumn;
    internal string? ScriptToolPath { get; init; }

    internal WorkflowScriptEditorWindow(
        FlowNodeKind kind, string? currentPath, string suggestedName, IEnumerable<string> globalVariableNames)
    {
        _kind = kind;
        _extension = ProjectWorkflowScriptTools.GetExtension(kind);
        if (_extension.Length == 0) throw new ArgumentException("请选择脚本类型。", nameof(kind));
        _suggestedName = SafeName(suggestedName);
        InitializeComponent();
        LanguageLabel.Text = $"{LanguageName(kind)} 脚本 · {_extension}";
        SetGlobalVariableNames(globalVariableNames);
        InitializeDocument(Starter(kind), DefaultEncoding, null, null);
        if (!string.IsNullOrWhiteSpace(currentPath)) OpenScript(currentPath);
        Loaded += (_, _) => ScriptTextBox.Focus();
    }

    internal string? SelectedScriptPath { get; private set; }

    internal Func<WorkflowScriptEditorWindow, IReadOnlyList<string>?>? EditGlobalVariables
    {
        get => _editGlobalVariables;
        set
        {
            _editGlobalVariables = value;
            ManageGlobalsButton.Visibility = value is null ? Visibility.Collapsed : Visibility.Visible;
            RefreshGlobalVariableList();
        }
    }

    private bool IsDirty => !string.Equals(ScriptTextBox.Text, _savedText, StringComparison.Ordinal);
    private string ScriptsDirectory => Path.Combine(App.DataRoot, "Scripts");
    private Encoding DefaultEncoding => _kind == FlowNodeKind.PowerShellScript ? Utf8WithBom : Utf8;
    private string Filter => $"{LanguageName(_kind)} 脚本 (*{_extension})|*{_extension}";

    private void SetGlobalVariableNames(IEnumerable<string> names)
    {
        _globalVariableNames = names.Where(ProjectWorkflowBindings.IsName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        RefreshGlobalVariableList();
    }

    private void RefreshGlobalVariableList()
    {
        if (GlobalVariablesEmptyText is null) return;
        string filter = GlobalVariableFilterBox.Text.Trim();
        var matches = filter.Length == 0 ? _globalVariableNames
            : _globalVariableNames.Where(name => name.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToArray();
        GlobalVariablesList.ItemsSource = matches;
        GlobalVariableFilterBox.IsEnabled = _globalVariableNames.Length > 0;
        GlobalVariablesEmptyText.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        GlobalVariablesEmptyText.Text = _globalVariableNames.Length > 0 ? "没有匹配的变量。"
            : EditGlobalVariables is null ? "当前配方还没有全局变量。" : "点击「管理…」添加全局变量。";
    }

    private void GlobalVariableFilter_TextChanged(object sender, TextChangedEventArgs e) => RefreshGlobalVariableList();

    private void ManageGlobals_Click(object sender, RoutedEventArgs e)
    {
        if (EditGlobalVariables?.Invoke(this) is { } names) SetGlobalVariableNames(names);
    }

    private void GlobalVariableItem_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || sender is not ListBoxItem { Content: string name }) return;
        InsertGlobalVariable(name);
        e.Handled = true;
    }

    private void GlobalVariablesList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || GlobalVariablesList.SelectedItem is not string name) return;
        InsertGlobalVariable(name);
        e.Handled = true;
    }

    private void InsertGlobalVariable(string name)
    {
        bool write = GlobalWriteRadio.IsChecked == true;
        string code = (_kind, write) switch
        {
            (FlowNodeKind.PythonScript, false) => $"__import__(\"locvison_globals\").get(\"{name}\")",
            (FlowNodeKind.PythonScript, true) => $"__import__(\"locvison_globals\").set(\"{name}\", \"\")",
            (FlowNodeKind.CSharpScript, false) => $"LocVisonGlobals.Get(\"{name}\")",
            (FlowNodeKind.CSharpScript, true) => $"LocVisonGlobals.Set(\"{name}\", \"\");",
            (FlowNodeKind.CppScript, false) => $"locvison::get_global(\"{name}\")",
            (FlowNodeKind.CppScript, true) => $"locvison::set_global(\"{name}\", \"\");",
            (_, false) => $"(Get-LocVisonGlobal '{name}')",
            (_, true) => $"Set-LocVisonGlobal '{name}' ''"
        };
        int start = ScriptTextBox.SelectionStart;
        ScriptTextBox.SelectedText = code;
        int offset = write ? code.LastIndexOf(_kind == FlowNodeKind.PowerShellScript ? '\'' : '"') : code.Length;
        ScriptTextBox.Focus();
        ScriptTextBox.Select(start + offset, 0);
        if (write) ShowFeedback("在引号内输入要写入的值，或把空字符串替换为表达式。");
    }

    internal bool OpenScript(string path)
    {
        try
        {
            string fullPath = ValidatePath(path);
            if (!ConfirmDocumentChange()) return false;
            byte[] bytes = File.ReadAllBytes(fullPath);
            var (text, encoding) = ReadScript(bytes);
            InitializeDocument(text, encoding, fullPath, SHA256.HashData(bytes));
            ShowFeedback("文件已打开。可在此编辑，或点击「保存并使用」绑定到当前节点。");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ShowFeedback($"打开脚本失败。{ex.Message}", error: true);
            return false;
        }
    }

    private void InitializeDocument(string text, Encoding encoding, string? path, byte[]? hash)
    {
        _encoding = encoding;
        _currentPath = path;
        _savedHash = hash;
        ScriptTextBox.IsUndoEnabled = false;
        ScriptTextBox.Text = text;
        ScriptTextBox.IsUndoEnabled = true;
        _savedText = ScriptTextBox.Text;
        RefreshPath();
        ShowFeedback("脚本从标准输入读取 JSON，标准输出可传给后续节点。");
    }

    private void New_Click(object sender, RoutedEventArgs e) => NewDocument();

    private void NewDocument()
    {
        if (!ConfirmDocumentChange()) return;
        InitializeDocument(Starter(_kind), DefaultEncoding, null, null);
        ScriptTextBox.Focus();
    }

    private void OpenFile_Click(object sender, RoutedEventArgs e) => ChooseScript();

    private void ChooseScript()
    {
        var dialog = new OpenFileDialog
        {
            Title = "打开脚本文件", Filter = Filter, DefaultExt = _extension,
            CheckFileExists = true, InitialDirectory = InitialDirectory()
        };
        if (dialog.ShowDialog(this) == true && OpenScript(dialog.FileName)) ScriptTextBox.Focus();
    }

    private void Save_Click(object sender, RoutedEventArgs e) => SaveDocument();

    private void SaveAs_Click(object sender, RoutedEventArgs e) => SaveDocument(saveAs: true);

    private void SaveAndUse_Click(object sender, RoutedEventArgs e)
    {
        if (!SaveDocument()) return;
        SelectedScriptPath = _currentPath;
        DialogResult = true;
    }

    private bool SaveDocument(bool saveAs = false)
    {
        try
        {
            string path;
            if (saveAs)
            {
                var dialog = new SaveFileDialog
                {
                    Title = "另存脚本文件", Filter = Filter, DefaultExt = _extension, AddExtension = true,
                    FileName = _currentPath is null ? _suggestedName : Path.GetFileNameWithoutExtension(_currentPath),
                    InitialDirectory = InitialDirectory(), OverwritePrompt = true
                };
                if (dialog.ShowDialog(this) != true) return false;
                path = ValidatePath(dialog.FileName);
            }
            else if (_currentPath is { } currentPath)
            {
                path = currentPath;
                if (!IsDirty && File.Exists(path))
                {
                    ShowFeedback("脚本已保存。点击「保存并使用」绑定到节点。");
                    return true;
                }
            }
            else path = CreateDefaultPath();

            bool existing = File.Exists(path);
            bool editingSameFile = string.Equals(path, _currentPath, StringComparison.OrdinalIgnoreCase);
            if (existing && editingSameFile && _savedHash is not null && !SHA256.HashData(File.ReadAllBytes(path)).AsSpan().SequenceEqual(_savedHash)
                && MessageBox.Show(this, "该文件已在其他程序中修改。是否覆盖？", "保存脚本", MessageBoxButton.YesNo,
                    MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                return false;

            string text = ScriptTextBox.Text;
            Encoding encoding = _kind == FlowNodeKind.PowerShellScript ? Utf8WithBom : _encoding;
            byte[] content = encoding.GetPreamble().Concat(encoding.GetBytes(text)).ToArray();
            WriteScript(path, content, existing && (saveAs || editingSameFile));
            _currentPath = path;
            _encoding = encoding;
            _savedHash = SHA256.HashData(content);
            _savedText = text;
            RefreshPath();
            ShowFeedback("脚本已保存。点击「保存并使用」绑定到节点。");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ShowFeedback($"保存脚本失败。{ex.Message}", error: true);
            return false;
        }
    }

    private string ValidatePath(string path)
    {
        string fullPath = Path.GetFullPath(path);
        if (!string.Equals(Path.GetExtension(fullPath), _extension, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"此节点需要 {_extension} 脚本文件。");
        return fullPath;
    }

    private string InitialDirectory()
    {
        if (_currentPath is not null && Path.GetDirectoryName(_currentPath) is { } folder && Directory.Exists(folder)) return folder;
        return Directory.Exists(ScriptsDirectory) ? ScriptsDirectory : App.DataRoot;
    }

    private string CreateDefaultPath()
    {
        Directory.CreateDirectory(ScriptsDirectory);
        string path = Path.Combine(ScriptsDirectory, _suggestedName + _extension);
        return File.Exists(path) || Directory.Exists(path)
            ? Path.Combine(ScriptsDirectory, $"{_suggestedName}-{Guid.NewGuid():N}{_extension}")
            : path;
    }

    private static void WriteScript(string path, byte[] bytes, bool overwrite)
    {
        string temporary = Path.Combine(Path.GetDirectoryName(path)!, $".locvison-script-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(temporary, bytes);
            if (overwrite) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static (string Text, Encoding Encoding) ReadScript(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        using var reader = new StreamReader(stream, Utf8, detectEncodingFromByteOrderMarks: true);
        try
        {
            string text = reader.ReadToEnd();
            return (text, reader.CurrentEncoding);
        }
        catch (DecoderFallbackException)
        {
            var encoding = CodePagesEncodingProvider.Instance.GetEncoding(54936,
                EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            if (encoding is null) throw;
            return (encoding.GetString(bytes), encoding);
        }
    }

    private void ScriptTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        RefreshPath();
        _revision++;
        if (DiagnosticText is null) return;
        if (_checking is not null) _checking.Cancel();
        if (DiagnosticText.Visibility == Visibility.Visible || _checkResultVisible || _checking is not null)
            ShowFeedback("代码已更改，按 F7 重新检查。");
        _checkResultVisible = false;
        DiagnosticText.Visibility = GoToErrorButton.Visibility = Visibility.Collapsed;
    }

    private bool _checkResultVisible;

    private async void Compile_Click(object sender, RoutedEventArgs e)
    {
        if (_checking is not null) { _checking.Cancel(); return; }
        int revision = _revision;
        using var stop = _checking = new CancellationTokenSource();
        CompileButton.Content = "停止检查";
        DiagnosticText.Visibility = GoToErrorButton.Visibility = Visibility.Collapsed;
        DiagnosticText.Clear();
        ShowFeedback($"正在检查 {LanguageName(_kind)} 代码，脚本不会执行。");
        try
        {
            var encoding = _kind == FlowNodeKind.PowerShellScript ? Utf8WithBom : _encoding;
            await ProjectWorkflowScriptTools.CheckAsync(_kind, ScriptTextBox.Text, _currentPath, ScriptToolPath, encoding, stop.Token);
            stop.Token.ThrowIfCancellationRequested();
            if (revision != _revision) return;
            string action = _kind is FlowNodeKind.CSharpScript or FlowNodeKind.CppScript ? "编译" : "语法检查";
            ShowFeedback($"{LanguageName(_kind)} {action}通过。未执行脚本，运行时的变量值和设备状态需在试跑中验证。");
            _checkResultVisible = true;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            if (revision == _revision) ShowFeedback("检查已停止。");
        }
        catch (Exception ex)
        {
            if (revision != _revision) return;
            var match = Regex.Match(ex.Message, @"Script\.(?:cs|cpp|py|ps1)(?:\(|:)(\d+)[,:](\d+)", RegexOptions.IgnoreCase);
            bool located = match.Success && int.TryParse(match.Groups[1].Value, out _errorLine)
                && int.TryParse(match.Groups[2].Value, out _errorColumn) && _errorLine > 0;
            ShowFeedback(located ? $"检查未通过 · 第 {_errorLine} 行，第 {_errorColumn} 列" : "检查未通过，详见下方信息。", true);
            DiagnosticText.Text = ex.Message;
            DiagnosticText.Visibility = Visibility.Visible;
            DiagnosticText.ScrollToHome();
            GoToErrorButton.Visibility = located ? Visibility.Visible : Visibility.Collapsed;
            _checkResultVisible = true;
        }
        finally
        {
            _checking = null;
            CompileButton.Content = "编译检查";
        }
    }

    private void GoToError_Click(object sender, RoutedEventArgs e)
    {
        ScriptTextBox.Focus();
        int line = Math.Clamp(_errorLine - 1, 0, Math.Max(0, ScriptTextBox.LineCount - 1));
        int column = Math.Clamp(_errorColumn - 1, 0, ScriptTextBox.GetLineText(line).TrimEnd('\r', '\n').Length);
        ScriptTextBox.CaretIndex = ScriptTextBox.GetCharacterIndexFromLineIndex(line) + column;
        ScriptTextBox.ScrollToLine(line);
    }

    private void RefreshPath()
    {
        if (PathText is null || ScriptTextBox is null) return;
        string path = _currentPath ?? $"新脚本 · 保存至 {ScriptsDirectory}";
        PathText.Text = IsDirty ? $"未保存 · {path}" : path;
    }

    private void ShowFeedback(string text, bool error = false)
    {
        FeedbackText.Text = text;
        FeedbackText.SetResourceReference(TextBlock.ForegroundProperty, error ? "DangerBrush" : "MutedBrush");
    }

    private bool ConfirmDocumentChange()
    {
        if (!IsDirty) return true;
        return MessageBox.Show(this, "是否保存当前脚本的修改？", "未保存的脚本", MessageBoxButton.YesNoCancel,
            MessageBoxImage.Question, MessageBoxResult.Cancel) switch
        {
            MessageBoxResult.Yes => SaveDocument(),
            MessageBoxResult.No => true,
            _ => false
        };
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel && SelectedScriptPath is null && !ConfirmDocumentChange()) e.Cancel = true;
        if (!e.Cancel) _checking?.Cancel();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F7 && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            if (!e.IsRepeat) Compile_Click(CompileButton, e);
        }
        else if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.S)
        {
            e.Handled = true;
            SaveDocument(saveAs: true);
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            switch (e.Key)
            {
                case Key.N: e.Handled = true; NewDocument(); break;
                case Key.O: e.Handled = true; ChooseScript(); break;
                case Key.S: e.Handled = true; SaveDocument(); break;
            }
        }
    }

    private static string SafeName(string suggestedName)
    {
        var invalid = Path.GetInvalidFileNameChars();
        string stem = string.Concat(suggestedName.Where(character => !invalid.Contains(character))).Trim(' ', '.');
        if (stem.Length > 72) stem = stem[..72].TrimEnd(' ', '.');
        return stem.Length == 0 ? "流程脚本" : $"流程脚本-{stem}";
    }

    private static string LanguageName(FlowNodeKind kind) => kind switch
    {
        FlowNodeKind.PythonScript => "Python",
        FlowNodeKind.CSharpScript => "C#",
        FlowNodeKind.CppScript => "C++",
        _ => "PowerShell"
    };

    private static string Starter(FlowNodeKind kind) => kind switch
    {
        FlowNodeKind.PythonScript => """
            import json
            import sys

            data = json.load(sys.stdin)
            print(json.dumps({"reply": data["text"]}, ensure_ascii=False))
            """,
        FlowNodeKind.CSharpScript => """
            using System.Text.Json;

            using var data = JsonDocument.Parse(Console.ReadLine()!);
            string? text = data.RootElement.GetProperty("text").GetString();
            Console.WriteLine(JsonSerializer.Serialize(new { reply = text }));
            """,
        FlowNodeKind.CppScript => """
            #include <iostream>
            #include <string>

            int main() {
                std::string request;
                std::getline(std::cin, request);
                std::cout << request << '\n';
            }
            """,
        _ => """
            $data = ConvertFrom-Json -InputObject ([Console]::ReadLine())
            [Console]::WriteLine((ConvertTo-Json -InputObject @{ reply = $data.text } -Compress))
            """
    };
}
