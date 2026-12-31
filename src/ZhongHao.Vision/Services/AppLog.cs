using System.IO;
using System.Text;

namespace ZhongHao.Vision.Services;

public static class AppLog
{
    private static readonly object Sync = new();
    public static event Action<string>? LogReceived;

    public static void Info(string message) => Write("INFO", message, null);
    public static void Warning(string message) => Write("WARN", message, null);
    public static void Error(string message, Exception? exception = null) => Write("ERROR", message, exception);

    private static void Write(string level, string message, Exception? exception)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}";
        if (exception is not null) line += $" | {exception.GetType().Name}: {exception.Message}";
        lock (Sync)
        {
            try
            {
                var root = string.IsNullOrWhiteSpace(App.DataRoot)
                    ? Path.Combine(AppContext.BaseDirectory, "Data") : App.DataRoot;
                var directory = Path.Combine(root, "Logs");
                Directory.CreateDirectory(directory);
                File.AppendAllText(Path.Combine(directory, $"system-{DateTime.Now:yyyyMMdd}.log"),
                    line + Environment.NewLine + (exception is null ? string.Empty : exception + Environment.NewLine), Encoding.UTF8);
            }
            catch { /* 日志失败不能影响检测主流程 */ }
        }
        LogReceived?.Invoke(line);
    }
}
