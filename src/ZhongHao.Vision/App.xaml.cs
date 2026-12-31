using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using LocVision.Imaging;
using ZhongHao.Vision.Services;
using ZhongHao.Vision.ViewModels;
using ZhongHao.Vision.Views;

namespace ZhongHao.Vision;

public partial class App : Application
{
    private MainViewModel? _viewModel;

    public static string ProductName { get; } =
        typeof(App).Assembly.GetCustomAttribute<AssemblyProductAttribute>()!.Product;

    public static string DataRoot { get; private set; } = string.Empty;
    public static ThemeService Theme { get; private set; } = null!;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        WindowWorkArea.Register();

        DataRoot = ResolveDataRoot(e.Args);
        Directory.CreateDirectory(DataRoot);
        foreach (var folder in new[] { "Logs", "Exports", Path.Combine("Images", "OK"), Path.Combine("Images", "NG") })
        {
            Directory.CreateDirectory(Path.Combine(DataRoot, folder));
        }

        // 在窗口创建前套用用户配色，避免主题闪烁
        Theme = new ThemeService(DataRoot);
        Theme.Load();

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            AppLog.Error("未处理的后台异常", args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            AppLog.Error("未观察到的任务异常", args.Exception);
            args.SetObserved();
        };

        try
        {
            VisionOps.Initialize();
            var viewModel = _viewModel = new MainViewModel();
            await viewModel.InitializeAsync();
            viewModel.RaiseInitialBindings();
            var window = new ProjectWorkflowWindow(viewModel, isPrimaryWindow: true);
            MainWindow = window;
            window.OpenDashboard();
            window.Show();
        }
        catch (Exception ex)
        {
            AppLog.Error("系统启动失败", ex);
            MessageBox.Show($"系统启动失败：{ex.Message}\n\n请确认使用 Windows x64、.NET 8 桌面运行时、VC++ 运行库，且发布目录中的 OpenCvSharpExtern.dll 完整。",
                ProductName, MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(-1);
        }
    }

    private static string ResolveDataRoot(string[] args)
    {
        int index = Array.FindIndex(args, a => a.Equals("--data-root", StringComparison.OrdinalIgnoreCase));
        if (index >= 0)
        {
            if (index + 1 >= args.Length || string.IsNullOrWhiteSpace(args[index + 1]) || args[index + 1].StartsWith("--"))
                throw new ArgumentException("--data-root 需要指定工作空间的数据目录。");
            return Path.GetFullPath(args[index + 1]);
        }
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 9 && directory is not null; i++, directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, $"{ProductName}.sln")))
                return Path.Combine(directory.FullName, "Data");
        }
        return Path.Combine(AppContext.BaseDirectory, "Data");
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        AppLog.Error("界面操作异常", e.Exception);
        MessageBox.Show($"操作未完成：{e.Exception.Message}", ProductName,
            MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _viewModel?.Dispose(); }
        catch (Exception ex) { AppLog.Error("退出时释放相机工作空间失败", ex); }
        base.OnExit(e);
    }
}
