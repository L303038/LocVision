using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;
using LocVision.Imaging;
using Microsoft.Win32;
using ZhongHao.Vision.Models;
using ZhongHao.Vision.Services;
using ZhongHao.Vision.Services.Cameras;
using ZhongHao.Vision.Views;

namespace ZhongHao.Vision.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly WorkflowInspectionEngine _engine = new();
    private readonly CameraWorkspaceService _workspaceService = new();
    private readonly CameraPackageService _cameraPackages = new();
    private readonly ProductRecipeService _productRecipes = new();
    private readonly ResultArchiveService _archive = new();
    private readonly TcpTriggerServer _tcpServer;
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(700) };
    private readonly Dictionary<string, CameraRuntime> _runtimes = new();
    private readonly Dictionary<string, RecipeResults> _recipeResults = new();
    private readonly Dictionary<CameraProfile, (PreprocessConfig Preprocess, TemplateConfig Template)> _templateSettings = new();
    private InspectionFrame? _currentFrame;
    private InspectionResult? _lastResult;
    private CameraProfile _currentCamera;
    private VisionToolConfig? _selectedTool;
    private CancellationTokenSource? _runCts;
    private bool _isBusy;
    private bool _isRunning;
    private bool _runAllMode;
    private bool _isBinaryView;
    private string _statusText = "正在加载多相机工作空间…";
    private string _currentSource = "等待图像输入";
    private string _imageInfo = "等待图像输入";
    private string _currentJudgement = "READY";
    private string _currentDetail = "请选择相机并配置检测工具";
    private string _cameraStatus = "相机未连接";
    private string _tcpStatus = "TCP 服务未启动";
    private string _clockText = DateTime.Now.ToString("yyyy-MM-dd  HH:mm:ss");
    private string _resultFilter = "全部";
    private string _searchText = string.Empty;
    private string _toolSearchText = string.Empty;
    private int _totalCount;
    private int _okCount;
    private int _ngCount;
    private int _undetectedCount;
    private double _lastCycleMs;

    private readonly ICameraSdkBackend? _cameraBackend;

    public MainViewModel() : this(null) { }

    internal MainViewModel(ICameraSdkBackend? backend)
    {
        _cameraBackend = backend;
        _tcpServer = new TcpTriggerServer(HandleTcpCommandAsync);
        (ActiveProductRecipe, Workspace) = LoadActiveProductRecipe();
        Cameras = Workspace.Cameras;
        _currentCamera = Cameras.FirstOrDefault(c => c.Id == Workspace.SelectedCameraId) ?? Cameras[0];
        Workspace.SelectedCameraId = _currentCamera.Id;
        ResultsView = CollectionViewSource.GetDefaultView(Results);
        ResultsView.Filter = FilterResult;
        ToolCatalogView = new ListCollectionView(ToolCatalog.ToList()) { Filter = FilterTool };

        AddCameraCommand = new RelayCommand(AddCamera, () => CanChangeProductRecipe);
        DuplicateCameraCommand = new RelayCommand(DuplicateCamera, () => CanChangeProductRecipe && CurrentCamera is not null);
        ImportCameraCommand = new AsyncRelayCommand(ImportCameraAsync, () => !IsBusy && !IsRunning);
        ExportCameraCommand = new AsyncRelayCommand(ExportCameraAsync, () => !IsBusy && !IsRunning);
        DeleteCameraCommand = new RelayCommand(DeleteCamera, () => !IsBusy && !IsRunning && Cameras.Count > 1);
        SaveWorkspaceCommand = new RelayCommand(() => SaveWorkspace(true));
        OpenImagesCommand = new AsyncRelayCommand(OpenImagesAsync, () => !IsBusy && !IsRunning);
        OpenFolderCommand = new AsyncRelayCommand(OpenFolderAsync, () => !IsBusy && !IsRunning);
        LoadDemoCommand = new AsyncRelayCommand(() => LoadDemoAsync(allowProjectRun: true), () => !IsBusy && !IsRunning);
        ConnectCameraCommand = new AsyncRelayCommand(ConnectCameraAsync,
            () => CanConfigureCamera && !string.IsNullOrWhiteSpace(CurrentCamera.DeviceId));
        DisconnectCameraCommand = new RelayCommand(DisconnectCamera, () => !IsBusy && !IsRunning && CurrentCameraSourceIsConnected);
        GrabCameraCommand = new AsyncRelayCommand(GrabCameraAsync, () => !IsBusy && !IsRunning && CurrentCameraSourceIsConnected);
        EnumerateDevicesCommand = new AsyncRelayCommand(EnumerateDevicesAsync, () => CanConfigureCamera);
        RunOnceCommand = new AsyncRelayCommand(() => RunOnceCoreAsync(false, false), () => !IsBusy && !IsRunning);
        RunAllOnceCommand = new AsyncRelayCommand(() => RunOnceCoreAsync(true, false), () => !IsBusy && !IsRunning);
        StartContinuousCommand = new AsyncRelayCommand(StartContinuousAsync, () => !IsRunning && !IsBusy);
        StopCommand = new RelayCommand(StopContinuous, () => IsRunning || _manualCapture!=null);
        AddToolCommand = new RelayCommand<string>(type => { if (!string.IsNullOrWhiteSpace(type)) AddTool(type); },
            type => CanChangeProductRecipe && !string.IsNullOrWhiteSpace(type));
        EditToolCommand = new RelayCommand<VisionToolConfig>(tool => { if (CanEditTool(tool)) ToolEditorRequested?.Invoke(tool!); }, CanEditTool);
        DeleteToolCommand = new RelayCommand<VisionToolConfig>(DeleteTool, CanEditTool);
        RestoreDeletedToolCommand = new RelayCommand(RestoreDeletedTool, CanRestoreDeletedTool);
        MoveToolUpCommand = new RelayCommand<VisionToolConfig>(tool => MoveTool(tool, -1),
            tool => CanEditTool(tool) && CurrentCamera.Tools.IndexOf(tool!) > 0);
        MoveToolDownCommand = new RelayCommand<VisionToolConfig>(tool => MoveTool(tool, 1),
            tool => CanEditTool(tool) && CurrentCamera.Tools.IndexOf(tool!) < CurrentCamera.Tools.Count - 1);
        EditTemplateCommand = new RelayCommand(EditTemplate, () => !IsBusy && !IsRunning);
        EditAiCommand = new RelayCommand(() => AiEditorRequested?.Invoke(CurrentCamera), () => CanChangeProductRecipe);
        ExportCsvCommand = new RelayCommand(ExportCsv, () => !ResultsView.IsEmpty);
        ClearResultsCommand = new RelayCommand(ClearWithUndo, () => CanChangeProductRecipe && Results.Count > 0 && !HasRecordFilter);
        RestoreResultsCommand = new RelayCommand(RestoreClearedRecords, () => CanChangeProductRecipe && HasClearedRecords);
        ResetResultsFilterCommand = new RelayCommand(ResetRecordsFilter, () => HasRecordFilter);
        ResultsView.CollectionChanged += (_, _) => RefreshRecordActions();
        FitViewsCommand = new RelayCommand(() => FitRequested?.Invoke());
        SaveSnapshotCommand = new RelayCommand(SaveSnapshot, () => _currentFrame is not null && CanChangeProductRecipe);
        OpenDataFolderCommand = new RelayCommand(OpenDataFolder);
        StopTcpCommand = new RelayCommand(_tcpServer.Stop, () => _tcpServer.IsRunning);

        foreach (var camera in Cameras) AttachCamera(camera);
        Cameras.CollectionChanged += OnCamerasChanged;
        // Debounce edits once. A DispatcherTimer otherwise rewrites the recipe indefinitely.
        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer.Stop();
            SaveWorkspace(false);
        };
        _tcpServer.StateChanged += () => Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            TcpStatus = _tcpServer.Status;
            StopTcpCommand.RaiseCanExecuteChanged();
        });
        AppLog.LogReceived += OnLogReceived;
        _clock.Tick += (_, _) => ClockText = DateTime.Now.ToString("yyyy-MM-dd  HH:mm:ss");
        _clock.Start();
        GetRuntime(_currentCamera.Id);
        StatusText = $"已加载 {Cameras.Count} 台相机配置";
    }

    public event Action<InspectionFrame?>? FrameReady;
    public event Action? FitRequested;
    public event Action<CameraProfile>? TemplateEditorRequested;
    public event Action<VisionToolConfig>? ToolEditorRequested;
    public event Action<CameraProfile>? AiEditorRequested;
    public event Action<string>? SnapshotSaveRequested;

    public CameraWorkspace Workspace { get; private set; }
    public ObservableCollection<CameraProfile> Cameras { get; private set; }
    internal ProductRecipe ActiveProductRecipe { get; private set; }
    public string ActiveProductRecipeName => ActiveProductRecipe.Name;
    public bool CanChangeProductRecipe => !IsBusy && !IsRunning;
    public ObservableCollection<InspectionResult> Results { get; } = new();
    public ICollectionView ResultsView { get; }
    public ObservableCollection<ToolRunResult> CurrentToolResults { get; } = new();
    public ObservableCollection<string> Logs { get; } = new();
    public IReadOnlyList<CameraDevice> AvailableDevices => GetRuntime(CurrentCamera.Id).DiscoveredDevices;
    public CameraDevice? SelectedCameraDevice
    {
        get => AvailableDevices.FirstOrDefault(device => device.Id == CurrentCamera.DeviceId);
        set
        {
            if (value is not null && AvailableDevices.Contains(value)) CurrentCamera.DeviceId = value.Id;
        }
    }
    public IReadOnlyList<ToolCatalogItem> ToolCatalog => VisionToolCatalog.Available;
    public ICollectionView ToolCatalogView { get; }
    public string ToolSearchText
    {
        get => _toolSearchText;
        set { if (Set(ref _toolSearchText, value)) ToolCatalogView.Refresh(); }
    }
    public IReadOnlyList<string> ResultFilters { get; } = new[] { "全部", "异常", "OK", "NG", "未检" };
    public IReadOnlyList<string> SourceModes { get; } = new[] { "离线图片", "实时相机" };
    public IReadOnlyList<string> CameraBrands { get; } = new[] { CameraSdkService.Hikrobot, CameraSdkService.Daheng, CameraSdkService.OptGigE };
    public string DataRoot => App.DataRoot;
    public WorkflowInspectionEngine Engine => _engine;
    internal TcpTriggerServer Communication => _tcpServer;
    internal IReadOnlyList<ProductRecipe> GetProductRecipes() => _productRecipes.List();
    public VisionObject CreateEditorImage()
    {
        var runtime = GetRuntime(CurrentCamera.Id);
        if (runtime.FrameFailure is not null)
            throw new InvalidOperationException("当前工位采图或检测失败。请先切换到可用图片或重新采集。");
        var image = runtime.LastFrame?.Original ?? runtime.CurrentImage;
        if (image is not null)
        {
            VisionOps.CopyObj(image, out VisionObject copy, 1, -1);
            return copy;
        }
        throw new InvalidOperationException("请先为当前相机导入图片、采集一帧或载入演示图，再设置检测区域。");
    }
    public InspectionFrame? CurrentFrame => _currentFrame;
    internal VisionObject? RegionEditorImage(string cameraId)
    {
        var runtime = GetRuntime(cameraId);
        var image = runtime.FrameFailure == null ? runtime.LastFrame?.Original ?? runtime.CurrentImage : null;
        return image?.CopyObj(1, 1);
    }
    public InspectionResult? LastResult => _lastResult;
    public CameraProfile CurrentCamera { get => _currentCamera; private set { if (Set(ref _currentCamera, value)) OnCurrentCameraChanged(); } }
    public VisionToolConfig? SelectedTool { get => _selectedTool; set => Set(ref _selectedTool, value); }
    public bool CurrentCameraSourceIsConnected => GetRuntime(CurrentCamera.Id).CameraService.IsConnected;
    public bool CanConfigureCamera => !IsBusy && !IsRunning && !CurrentCameraSourceIsConnected;
    public bool IsBusy { get => _isBusy; private set { if (Set(ref _isBusy, value)) RefreshCommandStates(); } }
    public bool IsRunning { get => _isRunning; private set { if (Set(ref _isRunning, value)) RefreshCommandStates(); } }
    public bool RunAllMode { get => _runAllMode; set { if (!IsRunning && Set(ref _runAllMode, value)) OnPropertyChanged(nameof(CanSelectCamera)); } }
    public bool CanSelectCamera => !_browsing && !_fileBatch && (!IsRunning || RunAllMode);
    internal Func<bool>? CheckCameraNumbers { get; set; }
    public bool IsBinaryView { get => _isBinaryView; set => Set(ref _isBinaryView, value); }
    public string StatusText { get => _statusText; set => Set(ref _statusText, value); }
    public string CurrentSource { get => _currentSource; private set => Set(ref _currentSource, value); }
    public string ImageInfo { get => _imageInfo; private set { if(Set(ref _imageInfo, value)) OnPropertyChanged(nameof(DimensionsText)); } }
    public string DimensionsText=>ImageInfo.Split(" | ",2)[0];
    public string CurrentJudgement { get => _currentJudgement; private set => Set(ref _currentJudgement, value); }
    public string CurrentDetail { get => _currentDetail; private set => Set(ref _currentDetail, value); }
    public string CameraStatus { get => _cameraStatus; private set => Set(ref _cameraStatus, value); }
    public string TcpStatus { get => _tcpStatus; private set => Set(ref _tcpStatus, value); }
    public string ClockText { get => _clockText; private set => Set(ref _clockText, value); }
    public int TotalCount { get => _totalCount; private set { if (Set(ref _totalCount, value)) UpdateRate(); } }
    public int OkCount { get => _okCount; private set { if (Set(ref _okCount, value)) UpdateRate(); } }
    public int NgCount { get => _ngCount; private set { if (Set(ref _ngCount, value)) UpdateRate(); } }
    public int UndetectedCount { get => _undetectedCount; private set { if (Set(ref _undetectedCount, value)) UpdateRate(); } }
    public double PassRate { get; private set; }
    public string PassRateText => OkCount + NgCount > 0 ? $"已检合格率 {PassRate:F1}%" : "已检合格率 —";
    public double LastCycleMs { get => _lastCycleMs; private set => Set(ref _lastCycleMs, value); }
    public string ResultFilter { get => _resultFilter; set { if (Set(ref _resultFilter, value ?? "全部")) RefreshRecordFilter(); } }
    public string SearchText { get => _searchText; set { if (Set(ref _searchText, value ?? "")) RefreshRecordFilter(); } }
    public string ImageSequence
    {
        get
        {
            var runtime = GetRuntime(CurrentCamera.Id);
            return runtime.PreviewOverride == null && runtime.DisplayedIndex is int index && index < runtime.Files.Count
                ? $"第 {index + 1} / {runtime.Files.Count} 张" : string.Empty;
        }
    }

    public RelayCommand AddCameraCommand { get; }
    public RelayCommand DuplicateCameraCommand { get; }
    public AsyncRelayCommand ImportCameraCommand { get; }
    public AsyncRelayCommand ExportCameraCommand { get; }
    public RelayCommand DeleteCameraCommand { get; }
    public RelayCommand SaveWorkspaceCommand { get; }
    public AsyncRelayCommand OpenImagesCommand { get; }
    public AsyncRelayCommand OpenFolderCommand { get; }
    public AsyncRelayCommand LoadDemoCommand { get; }
    public AsyncRelayCommand ConnectCameraCommand { get; }
    public RelayCommand DisconnectCameraCommand { get; }
    public AsyncRelayCommand GrabCameraCommand { get; }
    public AsyncRelayCommand EnumerateDevicesCommand { get; }
    public AsyncRelayCommand RunOnceCommand { get; }
    public AsyncRelayCommand RunAllOnceCommand { get; }
    public AsyncRelayCommand StartContinuousCommand { get; }
    public RelayCommand StopCommand { get; }
    public RelayCommand<string> AddToolCommand { get; }
    public RelayCommand<VisionToolConfig> EditToolCommand { get; }
    public RelayCommand<VisionToolConfig> DeleteToolCommand { get; }
    public RelayCommand<VisionToolConfig> MoveToolUpCommand { get; }
    public RelayCommand<VisionToolConfig> MoveToolDownCommand { get; }
    public RelayCommand EditTemplateCommand { get; }
    public RelayCommand EditAiCommand { get; }
    public RelayCommand ExportCsvCommand { get; }
    public RelayCommand ClearResultsCommand { get; }
    public RelayCommand FitViewsCommand { get; }
    public RelayCommand SaveSnapshotCommand { get; }
    public RelayCommand OpenDataFolderCommand { get; }
    public RelayCommand StopTcpCommand { get; }

    public void SelectCamera(CameraProfile camera)
    {
        if (CanSelectCamera && Cameras.Contains(camera)) CurrentCamera = camera;
    }

    private void OnCurrentCameraChanged()
    {
        SelectedTool = null;
        RefreshImageList();
        Workspace.SelectedCameraId = CurrentCamera.Id;
        var runtime = GetRuntime(CurrentCamera.Id);
        CameraStatus = runtime.CameraService.IsConnected ? runtime.CameraService.DeviceDescription : "相机未连接";
        CurrentSource = runtime.DisplayLabel;
        OnPropertyChanged(nameof(LiveCaptureHint));
        OnPropertyChanged(nameof(CurrentCameraSourceIsConnected));
        OnPropertyChanged(nameof(CurrentCamera));
        OnPropertyChanged(nameof(ImageSequence));
        OnPropertyChanged(nameof(AvailableDevices));
        OnPropertyChanged(nameof(SelectedCameraDevice));
        RefreshCommandStates();
        if (runtime.FrameFailure is { } failure) DisplayFrameFailure(failure);
        else if (runtime.LastFrame is not null) ShowFrame(runtime.LastFrame);
        else
        {
            _currentFrame = null;
            SaveSnapshotCommand.RaiseCanExecuteChanged();
            OnPropertyChanged(nameof(CurrentFrame));
            CurrentToolResults.Clear();
            CurrentJudgement = "READY";
            ImageInfo = "等待图像输入";
            CurrentDetail = "请导入图片或采集一帧";
            FrameReady?.Invoke(null);
        }
        QueueSave();
    }

    public void RaiseInitialBindings()
    {
        OnPropertyChanged(nameof(Cameras));
        OnPropertyChanged(nameof(CurrentCamera));
        OnPropertyChanged(nameof(ToolCatalog));
        OnPropertyChanged(nameof(ImageSequence));
    }

    private (ProductRecipe Recipe, CameraWorkspace Workspace) LoadActiveProductRecipe()
    {
        try
        {
            string id = _productRecipes.ReadActiveId();
            var recipe = _productRecipes.List().First(item => item.Id == id);
            return (recipe, _productRecipes.Load(id));
        }
        catch (Exception ex)
        {
            AppLog.Error("产品配方读取失败，已打开默认配方", ex);
            return (new ProductRecipe(ProductRecipeService.DefaultId, "默认配方"), _workspaceService.LoadOrCreate());
        }
    }

    internal async Task<(ProductRecipe Recipe, IReadOnlyList<string> Notices)> CopyProductRecipeAsync(string name, bool separateOutputs = true)
    {
        EnsureCanChangeRecipe();
        IsBusy = true;
        try
        {
            var source = new CameraWorkspace
            {
                Name = Workspace.Name,
                Version = Workspace.Version,
                SelectedCameraId = CurrentCamera.Id,
                Cameras = new ObservableCollection<CameraProfile>(Cameras.Select(_workspaceService.Snapshot)),
                ProjectWorkflow = Workspace.ProjectWorkflow.Clone()
            };
            string sourceRecipeId = ActiveProductRecipe.Id;
            var (recipe, _, notices) = await Task.Run(() => _productRecipes.CreateCopy(name, source, sourceRecipeId, separateOutputs));
            StatusText = $"已创建产品配方「{recipe.Name}」";
            AppLog.Info(StatusText);
            foreach (string notice in notices) AppLog.Warning(notice);
            return (recipe, notices);
        }
        finally { IsBusy = false; }
    }

    internal async Task SwitchProductRecipeAsync(ProductRecipe recipe)
    {
        if (recipe.Id == ActiveProductRecipe.Id) return;
        EnsureCanChangeRecipe();
        DisarmReceiveEvents();
        IsBusy = true;
        try
        {
            _saveTimer.Stop();
            _productRecipes.Save(ActiveProductRecipe.Id, Workspace);
            var next = await Task.Run(() => _productRecipes.Load(recipe.Id));
            _productRecipes.Activate(recipe.Id);

            _recipeResults[ActiveProductRecipe.Id] = new(Results.ToArray(), TotalCount, OkCount,
                NgCount, UndetectedCount, LastCycleMs, _lastResult);
            Cameras.CollectionChanged -= OnCamerasChanged;
            foreach (var camera in Cameras) DetachCamera(camera);
            bool wasConnected = _runtimes.Values.Any(runtime => runtime.CameraService.IsConnected);
            DisposeCameraRuntimes();

            Workspace = next;
            Cameras = next.Cameras;
            ActiveProductRecipe = recipe;
            foreach (var camera in Cameras) AttachCamera(camera);
            Cameras.CollectionChanged += OnCamerasChanged;
            CurrentCamera = Cameras.First(camera => camera.Id == next.SelectedCameraId);
            OnPropertyChanged(nameof(Workspace));
            OnPropertyChanged(nameof(Cameras));
            OnPropertyChanged(nameof(CurrentCamera));
            OnPropertyChanged(nameof(ActiveProductRecipeName));
            RestoreRecipeResults(recipe.Id);
            string previewNotice = await RestoreRecipePreviewAsync(CurrentCamera);
            StatusText = $"已切换到产品配方「{recipe.Name}」" + (wasConnected
                ? "，请重新连接需要采集的相机" : previewNotice);
            AppLog.Info(StatusText);
        }
        finally { IsBusy = false; }
    }

    private void EnsureCanChangeRecipe()
    {
        if (!CanChangeProductRecipe) throw new InvalidOperationException("请先停止检测，再管理产品配方。");
    }

    private void OnCamerasChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => QueueSave();

    private async Task<string> RestoreRecipePreviewAsync(CameraProfile camera)
    {
        if (camera.SourceMode != "离线图片" || string.IsNullOrWhiteSpace(camera.LastImagePath)) return "";
        string path = camera.LastImagePath;
        try
        {
            var (image, source) = await Task.Run(() =>
            {
                var file = InspectionSourceFile.Capture(path);
                return (_engine.LoadImage(path), file);
            });
            await SetRuntimeImageAsync(camera, image, Path.GetFileName(path), sourceFile: source);
            return "";
        }
        catch (Exception ex)
        {
            AppLog.Warning($"配方待检图片读取失败：{ex.Message}");
            return "，待检图片无法读取，请重新导入";
        }
    }

    private void RestoreRecipeResults(string id)
    {
        _clearedRecords = null;
        ResetRecordsFilter();
        ClearResults();
        _lastResult = null;
        if (!_recipeResults.Remove(id, out var previous)) return;
        _historyLimit=Math.Max(HistorySize,previous.Items.Length);
        foreach (var item in previous.Items) Results.Add(item);
        TotalCount = previous.Total;
        OkCount = previous.Ok;
        NgCount = previous.Ng;
        UndetectedCount = previous.Undetected;
        LastCycleMs = previous.CycleMs;
        _lastResult = previous.Last;
        ExportCsvCommand.RaiseCanExecuteChanged();
    }

    public async Task InitializeAsync()
    {
        var runtime = GetRuntime(CurrentCamera.Id);
        if (runtime.CurrentImage is not null) return;
        if (File.Exists(CurrentCamera.LastImagePath)) await LoadImageIntoRuntimeAsync(CurrentCamera, CurrentCamera.LastImagePath);
        else await LoadDemoAsync();
        StatusText = $"{CurrentCamera.Name} 已就绪，共 {Cameras.Count} 台相机";
    }

    private Task OpenImagesAsync() => OpenImagesForCameraAsync(CurrentCamera, null);

    internal async Task<bool> ImportWorkflowImagesAsync(CameraProfile camera, Window owner)
    {
        bool imported = await OpenImagesForCameraAsync(camera, owner);
        if (imported) SelectCamera(camera);
        return imported;
    }

    private async Task<bool> OpenImagesForCameraAsync(CameraProfile camera, Window? owner)
    {
        if (!CanChangeProductRecipe || !Cameras.Contains(camera)) return false;
        var dialog = new OpenFileDialog
        {
            Title = $"为 {camera.Name} 选择图像（可多选）",
            Filter = "工业图像|*.bmp;*.png;*.jpg;*.jpeg;*.tif;*.tiff;*.jp2|所有文件|*.*",
            InitialDirectory = Directory.Exists(camera.ImageFolder) ? camera.ImageFolder : "",
            Multiselect = true
        };
        bool? accepted = owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner);
        string[]? files = accepted == true ? dialog.FileNames : null;
        if (files is not { Length: > 0 }) return false;
        return await ImportImageSequenceAsync(camera, Path.GetDirectoryName(files[0]) ?? "", () => files.ToList());
    }

    private async Task OpenFolderAsync()
    {
        var camera = CurrentCamera;
        var dialog = new OpenFolderDialog { Title = $"为 {camera.Name} 选择待检文件夹", InitialDirectory = camera.ImageFolder };
        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FolderName)) return;
        await LoadFolderAsync(camera, dialog.FolderName);
    }

    internal Task LoadFolderAsync(CameraProfile camera, string folder) => ImportImageSequenceAsync(camera, folder, () =>
    {
        var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".bmp", ".png", ".jpg", ".jpeg", ".tif", ".tiff", ".jp2" };
        return Directory.EnumerateFiles(folder).Where(path => extensions.Contains(Path.GetExtension(path)))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToList();
    });

    private async Task<bool> ImportImageSequenceAsync(CameraProfile camera, string folder, Func<List<string>> getFiles)
    {
        if (!CanChangeProductRecipe || !Cameras.Contains(camera)) return false;
        IsBusy = true;
        try
        {
            var files = await Task.Run(getFiles);
            if (files.Count == 0)
            {
                StatusText = $"「{camera.Name}」所选文件夹没有受支持的图片，请选择其他文件夹。";
                return false;
            }

            var (image, source, preview, index) = await Task.Run(() => FirstReadablePreview(camera, files));
            var path = files[index];
            string name = Path.GetFileName(path);

            var runtime = GetRuntime(camera.Id);
            runtime.CurrentImage?.Dispose();
            runtime.CurrentImage = image;
            runtime.SourceFile = source;
            runtime.ExplicitDemo = false;
            SetSequence(runtime,files);
            if(camera==CurrentCamera) RefreshImageList();
            camera.SourceMode = "离线图片";
            camera.ImageFolder = folder;
            camera.LastImagePath = path;
            SetDisplayedSource(camera, name, index);
            PublishFrame(preview);
            StatusText = index == 0 ? $"{camera.Name} 已导入 {files.Count} 张图片 · 当前 {name}"
                : $"首张「{Path.GetFileName(files[0])}」无法读取，预览第 {index + 1}/{files.Count} 张。运行仍从第 1 张开始，坏图记未检。";
            return true;
        }
        catch (Exception ex)
        {
            StatusText = $"「{camera.Name}」导入图片失败。{ex.Message}";
            AppLog.Error("导入待检图片失败", ex);
            return false;
        }
        finally { IsBusy = false; }
    }

    private const string StartupDemoName="内置标准件演示图";
    private async Task LoadDemoAsync(bool allowProjectRun = false)
    {
        if (IsBusy) return;
        var camera = CurrentCamera;
        IsBusy = true;
        try
        {
            StopContinuous();
            var image = await Task.Run(_engine.CreateDemoImage);
            await SetRuntimeImageAsync(camera, image, StartupDemoName, explicitDemo: allowProjectRun);
            var runtime = GetRuntime(camera.Id);
            SetSequence(runtime,[]);
            if(camera==CurrentCamera) RefreshImageList();
            runtime.Index = 0;
            if (allowProjectRun)
            {
                camera.SourceMode = "离线图片";
                StatusText = $"{camera.Name} 已切换到内置标准件演示图。";
            }
            OnPropertyChanged(nameof(ImageSequence));
        }
        catch (Exception ex) { ShowError("演示图创建失败", ex); }
        finally { IsBusy = false; }
    }

    private async Task LoadImageIntoRuntimeAsync(CameraProfile camera, string path, int? fileIndex = null)
    {
        IsBusy = true;
        try
        {
            var (image, source) = await Task.Run(() =>
            {
                var file = InspectionSourceFile.Capture(path);
                return (_engine.LoadImage(path), file);
            });
            await SetRuntimeImageAsync(camera, image, Path.GetFileName(path), fileIndex, source);
            camera.LastImagePath = path;
            StatusText = $"{camera.Name} 已加载 {Path.GetFileName(path)}";
        }
        catch (Exception ex) { ShowError("图像读取失败", ex); }
        finally { IsBusy = false; }
    }

    private async Task SetRuntimeImageAsync(CameraProfile camera, VisionObject image, string sourceName, int? fileIndex = null,
        InspectionSourceFile? sourceFile = null, bool explicitDemo = false)
    {
        var runtime = GetRuntime(camera.Id);
        runtime.CurrentImage?.Dispose();
        runtime.CurrentImage = image;
        runtime.SourceFile = sourceFile;
        runtime.ExplicitDemo = explicitDemo;
        var preview = await Task.Run(() => _engine.CreatePreview(image, camera, templateOnly: false,
            showConfiguredRegions: camera.Template.Enabled));
        SetDisplayedSource(camera, sourceName, fileIndex);
        PublishFrame(preview);
    }

    private void SetDisplayedSource(CameraProfile camera, string sourceName, int? fileIndex, bool temporary = false)
    {
        var runtime = GetRuntime(camera.Id);
        // A workflow override changes the preview only. Never advance or rename the configured camera input.
        runtime.PreviewOverride = temporary ? sourceName : null;
        if (!temporary)
        {
            runtime.SourceName = sourceName;
            runtime.DisplayedIndex = fileIndex;
        }
        if (CurrentCamera.Id != camera.Id) return;
        CurrentSource = runtime.DisplayLabel;
        OnPropertyChanged(nameof(ImageSequence));
        OnPropertyChanged(nameof(DisplayedFile));
    }

    private CameraProfile[] CameraTargets(bool all)=>
        (all ? Cameras.Where(c=>c.Enabled) : Enumerable.Repeat(CurrentCamera,1))
            .Select(_workspaceService.Snapshot).ToArray();

    private async Task<InspectionResult?> RunOnceCoreAsync(bool all, bool fromContinuous,CameraProfile[]? prepared=null)
    {
        if (!fromContinuous && CheckCameraNumbers?.Invoke() == false) return null;
        if (IsBusy && !fromContinuous) return _lastResult;
        if(!fromContinuous)
        {
            _manualCapture=new CancellationTokenSource();
            IsBusy=true;
        }
        var runToken=fromContinuous ? _runCts!.Token : _manualCapture!.Token;
        try
        {
            StatusText = all ? "正在执行全部相机检测…" : $"正在执行 {CurrentCamera.Name}…";
            var targets=(prepared ?? CameraTargets(all))
                .Where(c=>!fromContinuous || c.SourceMode=="实时相机" || c.LoopFolder || !GetRuntime(c.Id).ReachedLastFile).ToList();
            if (targets.Count == 0)
            {
                StatusText = fromContinuous ? "连续检测结束，已无待检图像" : "没有已启用的相机";
                return null;
            }
            var batch = new List<InspectionResult>(targets.Count);
            // 先在界面线程准备每个工位的状态。硬触发工位分别等待自己的脉冲，
            // 其余工位最多同时处理两张大图，按相机顺序写入记录。
            foreach(var c in targets) _=GetRuntime(c.Id);
            bool hardware=targets.Any(c=>c.SourceMode=="实时相机" && c.TriggerMode==CameraTrigger.External);
            foreach(var group in targets.Chunk(hardware ? targets.Count : 2))
            {
                runToken.ThrowIfCancellationRequested();
                var first=RunSingleCameraAsync(group[0],fromContinuous,token:runToken);
                if(group.Length==1) batch.Add(await first);
                else
                {
                    var jobs=new List<Task<InspectionResult>> { first };
                    foreach(var camera in group.Skip(1))
                        jobs.Add(RunSingleCameraAsync(camera,fromContinuous,token:runToken,publishAfter:hardware ? null : first));
                    batch.AddRange(await Task.WhenAll(jobs));
                }
            }
            var result = batch[0];
            StatusText = all
                ? $"全部相机检测完成 · OK {batch.Count(r => r.IsOk)} · NG {batch.Count(r => !r.IsOk && !r.IsUndetected)} · 未检 {batch.Count(r => r.IsUndetected)}"
                : $"{result.CameraName} · {result.Status} · {result.SourceName}";
            return _lastResult;
        }
        catch (OperationCanceledException) { StatusText="已停止本次检测"; return null; }
        catch (Exception ex)
        {
            AppLog.Error("批量检测失败", ex);
            if (!fromContinuous) MessageBox.Show(ex.Message, "检测未完成", MessageBoxButton.OK, MessageBoxImage.Warning);
            else throw;
            return null;
        }
        finally
        {
            if(!fromContinuous)
            {
                _manualCapture?.Dispose();
                _manualCapture=null;
                IsBusy=false;
            }
        }
    }

    private async Task<InspectionResult> RunSingleCameraAsync(CameraProfile camera, bool fromContinuous,
        bool requireConfiguredSource = false, CancellationToken token = default,
        Action<VisionObject, string, int?>? retainInput = null, Action<InspectionFrame, VisionObject?, string>? publishPreview = null,
        TemporaryWorkflowImage? overrideInput = null, double? exposureUs = null,LiveFrame? liveFrame=null,Task? publishAfter=null)
    {
        VisionObject? input = null;
        InspectionFrame? frame = null;
        string sourceName = GetRuntime(camera.Id).SourceName;
        int? fileIndex = null;
        InspectionSourceFile? sourceFile = null;
        try
        {
            if(camera.SourceMode=="实时相机" && overrideInput==null && liveFrame==null) StatusText=CaptureMessage(camera);
            if (camera.SourceMode == "实时相机" && overrideInput is null && !string.IsNullOrWhiteSpace(camera.ExposureVariable))
                exposureUs ??= WorkflowExposure.ResolveCamera(camera, Workspace.ProjectWorkflow, CurrentWorkflowValues());
            using var manual=camera.SourceMode=="实时相机" && overrideInput==null && liveFrame==null && !requireConfiguredSource
                ? await ReadLiveFrameAsync(camera,exposureUs,token) : null;
            await Task.Run(() =>
            {
                input = AcquireInput(camera, out sourceName, out fileIndex, out sourceFile, requireConfiguredSource, overrideInput, exposureUs,token,liveFrame ?? manual);
                if(manual!=null) sourceName=LiveLabel(sourceName,manual.Number);
                token.ThrowIfCancellationRequested();
                retainInput?.Invoke(input, sourceName, fileIndex);
                frame = _engine.Inspect(input, sourceName, camera);
                if (frame.Result is not null)
                {
                    frame.Result.SourceFile = sourceFile;
                    if (fileIndex.HasValue && overrideInput==null) _archive.CameraMarks.Remember(frame);
                    _archive.SaveImages(frame, frame.Result, camera);
                }
            }, token);
            if(publishAfter!=null) await publishAfter.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
            token.ThrowIfCancellationRequested();
            if (frame?.Result is null) throw new InvalidOperationException("检测引擎未返回结果。");
            var result = frame.Result;
            TrackFile(result,fileIndex,overrideInput!=null);
            RecordResult(result);
            if(ReviewingBatch) return result;
            SetDisplayedSource(camera, sourceName, fileIndex, overrideInput != null);
            publishPreview?.Invoke(frame, input, sourceName);
            PublishFrame(frame);
            frame = null;
            return result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            if(publishAfter!=null && !publishAfter.IsCompleted)
                await publishAfter.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
            token.ThrowIfCancellationRequested();
            var failed = FailedFrame(camera, sourceName, sourceFile, input is null, ex.Message);
            TrackFile(failed,fileIndex,overrideInput!=null);
            RecordResult(failed);
            if(!ReviewingBatch) PublishFrameFailure(camera, failed, fileIndex, overrideInput != null);
            AppLog.Error($"{camera.Name} 检测失败", ex);
            // A non-looping offline batch is finite. Count bad files, then
            // continue with the next one. Retain the safety stop for live acquisition.
            if (fromContinuous && !(input is null && fileIndex.HasValue && !camera.LoopFolder)) throw;
            return failed;
        }
        finally { input?.Dispose(); frame?.Dispose(); }
    }

    private VisionObject AcquireInput(CameraProfile camera, out string sourceName, out int? fileIndex,
        out InspectionSourceFile? sourceFile, bool requireConfiguredSource, TemporaryWorkflowImage? overrideInput = null,
        double? exposureUs = null,CancellationToken token=default,LiveFrame? liveFrame=null)
    {
        token.ThrowIfCancellationRequested();
        fileIndex = null;
        if (overrideInput is not null)
        {
            sourceName = overrideInput.Source;
            return overrideInput.CreateCopy(_engine, out sourceFile);
        }
        var runtime = GetRuntime(camera.Id);
        sourceFile = null;
        sourceName = runtime.SourceName;
        if (camera.SourceMode == "实时相机")
        {
            sourceName = runtime.CameraService.DeviceDescription;
            return liveFrame?.Take() ?? runtime.CameraService.GrabImage(exposureUs,token,CameraTrigger.Read(camera));
        }
        if (runtime.Files.Count > 0)
        {
            fileIndex = runtime.Index % runtime.Files.Count;
            var path = runtime.Files[fileIndex.Value];
            runtime.ReachedLastFile = fileIndex == runtime.Files.Count - 1;
            runtime.Index = (runtime.Index + 1) % runtime.Files.Count;
            sourceName = Path.GetFileName(path);
            sourceFile = InspectionSourceFile.Capture(path);
            if(!requireConfiguredSource && runtime.ReadAhead.Take(sourceFile,runtime,camera.LoopFolder && !_fileBatch) is { } image)
                return image;
            return _engine.LoadImage(path);
        }
        if (runtime.CurrentImage is not null && (!requireConfiguredSource || runtime.SourceFile is not null || runtime.ExplicitDemo))
        {
            VisionOps.CopyObj(runtime.CurrentImage, out VisionObject copy, 1, -1);
            sourceFile = runtime.SourceFile;
            return copy;
        }
        if (requireConfiguredSource)
        {
            if (!string.IsNullOrWhiteSpace(camera.LastImagePath))
            {
                sourceName = Path.GetFileName(camera.LastImagePath);
                sourceFile = InspectionSourceFile.Capture(camera.LastImagePath);
                if (sourceFile is not null) return _engine.LoadImage(camera.LastImagePath);
            }
            throw new InvalidOperationException($"请为「{camera.Name}」导入待检图、选择演示图或连接实时相机。");
        }
        sourceName = "内置标准件演示图";
        return _engine.CreateDemoImage();
    }

    private void RecordResult(InspectionResult result)
    {
        _lastResult = result;
        if (_fileBatch) Results.Add(result);
        else Results.Insert(0, result);
        while (Results.Count > _historyLimit) Results.RemoveAt(Results.Count - 1);
        TotalCount++;
        if (result.IsUndetected) UndetectedCount++;
        else if (result.IsOk) OkCount++; else NgCount++;
        LastCycleMs = result.CycleMs;
        RefreshRecordActions();
        AppLog.Info($"[{result.CameraName}][{result.Status}] {result.SourceName} | {result.Summary} | {result.CycleMs:F1} ms");
    }

    private Task StartContinuousAsync()
    {
        if (IsRunning || CheckCameraNumbers?.Invoke() == false) return Task.CompletedTask;
        var targets=CameraTargets(RunAllMode);
        _runCts?.Dispose();
        _runCts = new CancellationTokenSource();
        IsRunning = true;
        foreach (var camera in Cameras)
        {
            var runtime = GetRuntime(camera.Id);
            runtime.Index = 0;
            runtime.ReachedLastFile = false;
        }
        _ = ContinuousLoopAsync(_runCts.Token,targets);
        return Task.CompletedTask;
    }

    private async Task ContinuousLoopAsync(CancellationToken token,CameraProfile[] targets)
    {
        int errors = 0;
        int interval=targets.Select(c=>c.IntervalMs).DefaultIfEmpty(500).Max();
        try
        {
            while (!token.IsCancellationRequested)
            {
                long started=Stopwatch.GetTimestamp();
                try
                {
                    if (await RunOnceCoreAsync(RunAllMode, true,targets) is null) break;
                    errors = 0;
                }
                catch (OperationCanceledException) { break; }
                catch
                {
                    if (++errors >= 3)
                    {
                        Application.Current?.Dispatcher.BeginInvoke(() => MessageBox.Show("连续检测已失败 3 次，系统已停止。", "连续检测", MessageBoxButton.OK, MessageBoxImage.Warning));
                        break;
                    }
                }
                // 连续间隔是两轮启动之间的时间，已花在读图、等待触发、保存和绘制的时间计入本轮。
                if(targets.All(c=>c.SourceMode!="实时相机" && !c.LoopFolder && GetRuntime(c.Id).ReachedLastFile)) break;
                double remaining=interval-Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                if(remaining>0) await Task.Delay(TimeSpan.FromMilliseconds(remaining),token);
                else await Dispatcher.Yield(DispatcherPriority.Background);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            IsRunning = false;
            _lastPaint=0;
            RefreshCurrentFrame();
            if (token.IsCancellationRequested) StatusText = "连续检测已停止";
        }
    }

    private void StopContinuous()
    {
        if(!IsRunning && _manualCapture==null) return;
        StatusText = "正在停止…";
        _manualCapture?.Cancel();
        if(IsRunning) _runCts?.Cancel();
    }

    public void AddTool(string type) => InsertTool(type, CurrentCamera.Tools.Count);

    public void InsertTool(string type, int index)
    {
        if (!CanChangeProductRecipe) return;
        var tool = VisionToolCatalog.Create(type);
        if(CaliperPlan.For(type)!=null)
        {
            // 新增的卡尺等待用户在图上绘制，不把模板矩形当作已配置好的扫描带。
            tool.Roi.Enabled=false;
            tool.Parameters["DrawnCaliper"]="true";
            tool.Parameters["Select"]="nearest";
        }
        else if (CurrentCamera.Template.IsTrained && tool.Type != "GoodSampleDefect") tool.Roi = CloneRoi(CurrentCamera.Template.Roi);
        CurrentCamera.Tools.Insert(Math.Clamp(index, 0, CurrentCamera.Tools.Count), tool);
        SelectedTool = tool;
        StatusText = CaliperPlan.For(type) is { } kind ? $"已添加「{tool.Name}」。点击「调参」→「画{CaliperPlan.Title(kind)}」在图像上找边。"
            : $"已添加工具「{tool.Name}」。点击「调参」可设置 ROI 与参数。";
    }

    public void MoveToolTo(VisionToolConfig tool, int index)
    {
        if (!CanEditTool(tool)) return;
        int old = CurrentCamera.Tools.IndexOf(tool);
        if (old < 0) return;
        int target = Math.Clamp(index - (old < index ? 1 : 0), 0, CurrentCamera.Tools.Count - 1);
        if (target == old) return;
        CurrentCamera.Tools.Move(old, target);
        QueueSave();
    }

    public void MoveTool(VisionToolConfig? tool, int direction)
    {
        if (tool is null || !CanEditTool(tool)) return;
        int index = CurrentCamera.Tools.IndexOf(tool), target = index + direction;
        if (index >= 0 && target >= 0 && target < CurrentCamera.Tools.Count)
            CurrentCamera.Tools.Move(index, target);
    }

    private void AddCamera()
    {
        var name = InputDialog.Show(CameraDialogOwner, "新增相机", "相机名称：", $"相机 {Cameras.Count + 1:00}");
        if (string.IsNullOrWhiteSpace(name)) return;
        var camera = _workspaceService.CreateCamera(Cameras.Count + 1, name);
        AttachCamera(camera);
        Cameras.Add(camera);
        CurrentCamera = camera;
        SaveWorkspace(true);
    }

    private void DuplicateCamera()
    {
        var copy = _workspaceService.Snapshot(CurrentCamera);
        copy.Id = Guid.NewGuid().ToString("N")[..8];
        copy.Name += " 副本";
        if (File.Exists(CurrentCamera.TemplateImagePath))
        {
            Directory.CreateDirectory(copy.ModelDirectory);
            File.Copy(CurrentCamera.TemplateImagePath, copy.TemplateImagePath);
        }
        if (File.Exists(CurrentCamera.ShapeModelPath))
        {
            Directory.CreateDirectory(copy.ModelDirectory);
            File.Copy(CurrentCamera.ShapeModelPath, copy.ShapeModelPath, true);
            copy.Template.ModelPath = copy.ShapeModelPath;
        }
        AttachCamera(copy);
        Cameras.Add(copy);
        CurrentCamera = copy;
        SaveWorkspace(true);
    }

    private void EditTemplate()
    {
        if (!CanChangeProductRecipe || _editingTemplate is not null) return;
        _editingTemplate = CurrentCamera;
        IsBusy = true;
        try { TemplateEditorRequested?.Invoke(CurrentCamera); }
        finally { _editingTemplate = null; IsBusy = false; }
    }

    private async Task ExportCameraAsync()
    {
        var camera = CurrentCamera;
        var invalid = Path.GetInvalidFileNameChars();
        string name = new string(camera.Name.Take(80).Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim(' ', '.');
        var dialog = new SaveFileDialog
        {
            Title = "导出当前相机",
            Filter = $"{App.ProductName} 相机包|*{CameraPackageService.Extension}",
            DefaultExt = CameraPackageService.Extension,
            InitialDirectory = Path.Combine(App.DataRoot, "Exports"),
            FileName = string.IsNullOrEmpty(name) ? "相机" : name
        };
        if (dialog.ShowDialog(CameraDialogOwner) != true) return;
        IsBusy = true;
        try
        {
            StatusText = $"正在导出 {camera.Name}…";
            var snapshot = _workspaceService.Snapshot(camera);
            var notices = await Task.Run(() => _cameraPackages.Export(dialog.FileName, snapshot));
            ReportCameraTransfer($"已导出 {camera.Name}，文件 {Path.GetFileName(dialog.FileName)}", notices);
        }
        catch (Exception ex) { ShowError("导出相机失败", ex); }
        finally { IsBusy = false; }
    }

    private async Task ImportCameraAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "导入相机包",
            Filter = $"{App.ProductName} 相机包|*{CameraPackageService.Extension}",
            InitialDirectory = Path.Combine(App.DataRoot, "Exports")
        };
        if (dialog.ShowDialog(CameraDialogOwner) != true) return;
        IsBusy = true;
        try
        {
            StatusText = "正在校验并导入相机包…";
            var (camera, notices) = await ImportCameraPackageAsync(dialog.FileName);
            ReportCameraTransfer($"已导入 {camera.Name}，含 {camera.Tools.Count} 个检测工具", notices);
        }
        catch (Exception ex) { ShowError("导入相机失败", ex); }
        finally { IsBusy = false; }
    }

    internal async Task<(CameraProfile Camera, IReadOnlyList<string> Notices)> ImportCameraPackageAsync(string path)
    {
        using var imported = await Task.Run(() => _cameraPackages.Import(path));
        var camera = imported.Camera;
        string baseName = camera.Name;
        for (int i = 1; Cameras.Any(c => string.Equals(c.Name, camera.Name, StringComparison.OrdinalIgnoreCase)); i++)
            camera.Name = i == 1 ? $"{baseName}（导入）" : $"{baseName}（导入 {i}）";

        string previous = Workspace.SelectedCameraId;
        AttachCamera(camera);
        try
        {
            Cameras.Add(camera);
            Workspace.SelectedCameraId = camera.Id;
            _productRecipes.Save(ActiveProductRecipe.Id, Workspace);
        }
        catch
        {
            DetachCamera(camera);
            Cameras.Remove(camera);
            Workspace.SelectedCameraId = previous;
            throw;
        }
        imported.Commit();
        CurrentCamera = camera;
        return (camera, imported.Notices);
    }

    private void ReportCameraTransfer(string message, IReadOnlyList<string> notices)
    {
        StatusText = message;
        AppLog.Info(message);
        if (notices.Count == 0) return;
        foreach (string notice in notices) AppLog.Info(notice);
        MessageBox.Show(CameraDialogOwner, message + "\n\n" + string.Join("\n", notices),
            "相机配置迁移", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void DeleteCamera()
    {
        if (Cameras.Count <= 1 || MessageBox.Show($"确认删除“{CurrentCamera.Name}”的配置？历史结果和模型文件不会删除。", "删除相机", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        var old = CurrentCamera;
        var runtime = GetRuntime(old.Id);
        runtime.CameraService.Dispose();
        runtime.ReadAhead.Reset();
        runtime.CurrentImage?.Dispose();
        runtime.LastFrame?.Dispose();
        _runtimes.Remove(old.Id);
        DetachCamera(old);
        Cameras.Remove(old);
        CurrentCamera = Cameras[0];
        SaveWorkspace(true);
    }

    public void SaveWorkspace(bool showStatus)
    {
        if (showStatus && CheckCameraNumbers?.Invoke() == false) return;
        _saveTimer.Stop();
        try
        {
            _productRecipes.Save(ActiveProductRecipe.Id, Workspace);
            if (showStatus) StatusText = $"产品配方「{ActiveProductRecipe.Name}」已保存";
        }
        catch (Exception ex) { ShowError("工作空间保存失败", ex); }
    }

    public void QueueSave()
    {
        if (Application.Current?.Dispatcher is null) return;
        Application.Current.Dispatcher.BeginInvoke(() =>
        {
            _saveTimer.Stop();
            _saveTimer.Start();
        });
    }

    private async Task ConnectCameraAsync()
    {
        if (CheckCameraNumbers?.Invoke() == false) return;
        var camera = CurrentCamera;
        var runtime = GetRuntime(camera.Id);
        IsBusy = true;
        try
        {
            var snapshot = _workspaceService.Snapshot(camera);
            await Task.Run(() => runtime.CameraService.Connect(snapshot.CameraBrand, snapshot.DeviceId,
                snapshot.ExposureTime, snapshot.Gain,CameraTrigger.Read(snapshot)));
            camera.SourceMode = "实时相机";
            runtime.AwaitingFirstFrame=true;
            if (ReferenceEquals(CurrentCamera, camera))
            {
                CameraStatus = runtime.CameraService.DeviceDescription;
                OnPropertyChanged(nameof(LiveCaptureHint));
                OnPropertyChanged(nameof(CurrentCameraSourceIsConnected));
            }
            StatusText = $"{camera.Name} 已通过 {snapshot.CameraBrand} SDK 连接";
        }
        catch (Exception ex) { ShowError("相机连接失败", ex); }
        finally { IsBusy = false; RefreshCommandStates(); }
    }

    private void DisconnectCamera()
    {
        var runtime = GetRuntime(CurrentCamera.Id);
        try
        {
            runtime.CameraService.Disconnect();
            CurrentCamera.SourceMode = "离线图片";
            StatusText = $"{CurrentCamera.Name} 已断开连接";
        }
        catch (Exception ex) { ShowError("断开相机失败", ex); }
        finally
        {
            CameraStatus = runtime.CameraService.DeviceDescription;
            runtime.AwaitingFirstFrame=false;
            OnPropertyChanged(nameof(LiveCaptureHint));
            OnPropertyChanged(nameof(CurrentCameraSourceIsConnected));
            RefreshCommandStates();
        }
    }

    private async Task GrabCameraAsync()
    {
        if (CheckCameraNumbers?.Invoke() == false) return;
        var camera = CurrentCamera;
        var runtime = GetRuntime(camera.Id);
        _manualCapture=new CancellationTokenSource();
        var token=_manualCapture.Token;
        IsBusy = true;
        try
        {
            StatusText=CaptureMessage(camera);
            double? exposure = WorkflowExposure.ResolveCamera(camera, Workspace.ProjectWorkflow, CurrentWorkflowValues());
            using var captured=await ReadLiveFrameAsync(camera,exposure,token);
            var image=captured.Take();
            if (token.IsCancellationRequested) { image.Dispose();token.ThrowIfCancellationRequested(); }
            SetSequence(runtime,[]);
            if(camera==CurrentCamera) RefreshImageList();
            await SetRuntimeImageAsync(camera,image,LiveLabel(runtime.CameraService.DeviceDescription,captured.Number));
            StatusText=camera.Name+" · 已采集一张图像";
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested) { StatusText="已取消采集"; }
        catch (Exception ex)
        {
            PublishFrameFailure(camera, FailedFrame(camera, runtime.CameraService.DeviceDescription, null, true, ex.Message), null);
            ShowError("相机采图失败", ex);
        }
        finally { _manualCapture.Dispose(); _manualCapture=null; IsBusy = false; }
    }

    private async Task EnumerateDevicesAsync()
    {
        var camera = CurrentCamera;
        string brand = camera.CameraBrand;
        var runtime = GetRuntime(camera.Id);
        IsBusy = true;
        StatusText = $"正在通过 {brand} SDK 搜索设备…";
        try
        {
            var devices = await Task.Run(() => CameraSdkService.Discover(brand));
            runtime.DiscoveredDevices = devices;
            if (string.IsNullOrWhiteSpace(camera.DeviceId) && devices.Count == 1) camera.DeviceId = devices[0].Id;
            if (ReferenceEquals(CurrentCamera, camera))
            {
                OnPropertyChanged(nameof(AvailableDevices));
                OnPropertyChanged(nameof(SelectedCameraDevice));
            }
            StatusText = devices.Count > 0 ? $"{camera.Name} 找到 {devices.Count} 台可选设备"
                : brand == CameraSdkService.OptGigE
                    ? "MVS 未发现兼容的 OPT GigE 相机，请核对相机供电、网段及 SDK 支持。"
                    : $"{camera.Name} 未发现设备，请检查相机供电、网线和本机网段";
        }
        catch (Exception ex)
        {
            StatusText = $"{camera.Name} 相机搜索失败";
            ShowError("相机搜索失败", ex);
        }
        finally { IsBusy = false; }
    }

    private async Task<string> HandleTcpCommandAsync(string command)
    {
        var upper = command.Split(' ', ':')[0].Trim().ToUpperInvariant();
        return await Application.Current.Dispatcher.InvokeAsync(async () =>
        {
            switch (upper)
            {
                case "TRIGGER":
                    if (IsRunning || IsBusy || ReceiveEventsArmed) return "BUSY";
                    var single = await RunOnceCoreAsync(false, false);
                    return single is null ? "ERR,INSPECTION_FAILED" : $"{single.Status},{single.CycleMs:F2},{single.CameraName}";
                case "RUNALL":
                    if (IsRunning || IsBusy || ReceiveEventsArmed) return "BUSY";
                    var all = await RunOnceCoreAsync(true, false);
                    return all is null ? "ERR,INSPECTION_FAILED" : $"{all.Status},{all.CycleMs:F2},{all.CameraName}";
                case "STOP": StopContinuous(); return "STOPPED";
                case "STATUS": return $"READY,{TotalCount},{OkCount},{NgCount},{PassRate:F2},{UndetectedCount}";
                default: return "ERR,UNKNOWN_COMMAND";
            }
        }).Task.Unwrap();
    }

    private void ExportCsv()
    {
        var selection = ResultsView.Cast<InspectionResult>().ToArray();
        if (selection.Length == 0) return;
        var recipe = ActiveProductRecipeName;
        var dialog = new SaveFileDialog
        {
            Title = $"导出{(HasRecordFilter ? "筛选后的" : "")}检测结果 · {selection.Length} 条", Filter = "CSV 表格|*.csv",
            InitialDirectory = Path.Combine(App.DataRoot, "Exports"),
            FileName = $"多相机检测结果{(HasRecordFilter ? "_筛选" : "")}_{DateTime.Now:yyyyMMdd_HHmmss}.csv"
        };
        string? path = dialog.ShowDialog(CameraDialogOwner) == true ? dialog.FileName : null;
        if (string.IsNullOrWhiteSpace(path)) return;
        try { _archive.ExportCsv(selection, path, recipe); StatusText = $"已导出 {selection.Length} 条检测记录 · {Path.GetFileName(path)}"; }
        catch (Exception ex) { ShowError("CSV 导出失败", ex); }
    }

    private void ClearResults()
    {
        Results.Clear();
        _historyLimit=HistorySize;
        _lastResult = null;
        TotalCount = OkCount = NgCount = UndetectedCount = 0;
        LastCycleMs = 0;
        RefreshRecordActions();
    }

    private void SaveSnapshot()
    {
        if (_currentFrame is null) return;
        var dialog = new SaveFileDialog
        {
            Title = "保存带轮廓结果图", Filter = "PNG 图像|*.png|JPEG 图像|*.jpg",
            InitialDirectory = Path.Combine(App.DataRoot, "Exports"), FileName = $"缺陷轮廓_{DateTime.Now:yyyyMMdd_HHmmss}.png"
        };
        if (dialog.ShowDialog() == true) SnapshotSaveRequested?.Invoke(dialog.FileName);
    }

    private void OpenDataFolder() => Process.Start(new ProcessStartInfo("explorer.exe", App.DataRoot) { UseShellExecute = true });
    public void PublishFrame(InspectionFrame frame)
    {
        var runtime = _runtimes.GetValueOrDefault(frame.CameraId);
        var previous = runtime?.LastFrame;
        if (runtime is not null)
        {
            runtime.FrameFailure = null;
            runtime.LastFrame = frame;
        }
        if (CurrentCamera.Id == frame.CameraId)
        {
            long now=Stopwatch.GetTimestamp();
            if (!IsRunning || _lastPaint==0 || Stopwatch.GetElapsedTime(_lastPaint,now).TotalMilliseconds>=(_fileBatch ? 120 : 50))
            {
                _lastPaint=now;
                ShowFrame(frame);
            }
            else _currentFrame=frame;
        }
        if (previous is not null && !ReferenceEquals(previous, frame)) previous.Dispose();
    }

    private void ShowFrame(InspectionFrame frame)
    {
        _currentFrame = frame;
        SaveSnapshotCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(CurrentFrame));
        CurrentToolResults.Clear();
        if (frame.Result is not null)
        {
            foreach (var item in frame.Result.ToolResults) CurrentToolResults.Add(item);
            CurrentJudgement = frame.Result.Status;
            CurrentDetail = frame.Result.Summary;
            ImageInfo = $"{frame.Width} × {frame.Height} px | {frame.Result.SourceName}";
        }
        else
        {
            CurrentJudgement = "READY";
            CurrentDetail = $"{CurrentCamera.Name} · {CurrentCamera.ToolSummary}";
            ImageInfo = $"{frame.Width} × {frame.Height} px | {CurrentSource}";
        }
        FrameReady?.Invoke(frame);
    }

    public void RefreshCurrentFrame() { if (_currentFrame is not null) ShowFrame(_currentFrame); }

    private CameraRuntime GetRuntime(string cameraId)
    {
        if (!_runtimes.TryGetValue(cameraId, out var runtime))
        {
            runtime = new CameraRuntime(_cameraBackend);
            _runtimes[cameraId] = runtime;
        }
        return runtime;
    }

    private void AttachCamera(CameraProfile camera)
    {
        camera.PropertyChanged += OnConfigurationChanged;
        AttachTemplateSettings(camera);
        camera.Ai.PropertyChanged += OnConfigurationChanged;
        camera.Tools.CollectionChanged += OnToolsCollectionChanged;
        foreach (var tool in camera.Tools) AttachTool(tool);
    }

    private void AttachTool(VisionToolConfig tool)
    {
        tool.PropertyChanged += OnConfigurationChanged;
        tool.Roi.PropertyChanged += OnConfigurationChanged;
    }

    private void DetachCamera(CameraProfile camera)
    {
        _deletedTools.Remove(camera);
        camera.PropertyChanged -= OnConfigurationChanged;
        DetachTemplateSettings(camera);
        camera.Ai.PropertyChanged -= OnConfigurationChanged;
        camera.Tools.CollectionChanged -= OnToolsCollectionChanged;
        foreach (var tool in camera.Tools) DetachTool(tool);
    }

    private void DetachTool(VisionToolConfig tool)
    {
        tool.PropertyChanged -= OnConfigurationChanged;
        tool.Roi.PropertyChanged -= OnConfigurationChanged;
    }

    private void AttachTemplateSettings(CameraProfile camera)
    {
        _templateSettings.Add(camera, (camera.Preprocess, camera.Template));
        camera.Preprocess.PropertyChanged += OnConfigurationChanged;
        camera.Template.PropertyChanged += OnConfigurationChanged;
        camera.Template.Roi.PropertyChanged += OnConfigurationChanged;
    }

    private void DetachTemplateSettings(CameraProfile camera)
    {
        if (!_templateSettings.Remove(camera, out var old)) return;
        old.Preprocess.PropertyChanged -= OnConfigurationChanged;
        old.Template.PropertyChanged -= OnConfigurationChanged;
        old.Template.Roi.PropertyChanged -= OnConfigurationChanged;
    }

    private void OnToolsCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != System.Collections.Specialized.NotifyCollectionChangedAction.Move)
        {
            if (e.OldItems is not null) foreach (VisionToolConfig tool in e.OldItems) DetachTool(tool);
            if (e.NewItems is not null) foreach (VisionToolConfig tool in e.NewItems) AttachTool(tool);
        }
        Cameras.FirstOrDefault(c => ReferenceEquals(c.Tools, sender))?.NotifySummaryChanged();
        UpdateToolCommands();
        QueueSave();
    }

    private void OnConfigurationChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (sender==CurrentCamera && e.PropertyName==nameof(CameraProfile.SourceMode)) RefreshImageList();
        if (sender is CameraProfile changed && e.PropertyName == nameof(CameraProfile.CameraBrand))
        {
            GetRuntime(changed.Id).DiscoveredDevices = [];
            changed.DeviceId = "";
            if (ReferenceEquals(changed, CurrentCamera))
            {
                OnPropertyChanged(nameof(AvailableDevices));
                OnPropertyChanged(nameof(SelectedCameraDevice));
            }
        }
        if (ReferenceEquals(sender, CurrentCamera) && e.PropertyName == nameof(CameraProfile.DeviceId))
        {
            OnPropertyChanged(nameof(SelectedCameraDevice));
            ConnectCameraCommand.RaiseCanExecuteChanged();
        }
        if (sender is CameraProfile camera && e.PropertyName is nameof(CameraProfile.Template) or nameof(CameraProfile.Preprocess))
        {
            DetachTemplateSettings(camera);
            AttachTemplateSettings(camera);
            camera.NotifySummaryChanged();
        }
        else if (e.PropertyName == nameof(TemplateConfig.Enabled) && sender is TemplateConfig or AiModelConfig)
        {
            Cameras.FirstOrDefault(c => ReferenceEquals(c.Template, sender) || ReferenceEquals(c.Ai, sender))?.NotifySummaryChanged();
        }
        else if (e.PropertyName == nameof(VisionToolConfig.Enabled) && sender is VisionToolConfig tool)
        {
            Cameras.FirstOrDefault(c => c.Tools.Contains(tool))?.NotifySummaryChanged();
        }
        OnPropertyChanged(nameof(CurrentCameraSourceIsConnected));
        OnPropertyChanged(nameof(ImageSequence));
        QueueSave();
    }

    private static RoiSettings CloneRoi(RoiSettings roi) => new() { Enabled = roi.Enabled, Row1 = roi.Row1, Column1 = roi.Column1, Row2 = roi.Row2, Column2 = roi.Column2, Angle = roi.Angle };

    private bool FilterTool(object item)
    {
        if (item is not ToolCatalogItem tool) return false;
        string query = ToolSearchText.Trim();
        return query.Length == 0 || tool.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
            || tool.Description.Contains(query, StringComparison.OrdinalIgnoreCase)
            || (query == "缺陷" && VisionToolCatalog.IsDefectTool(tool.Type));
    }

    private bool FilterResult(object item)
    {
        if (item is not InspectionResult result) return false;
        if (ResultFilter == "异常" ? result.IsOk : ResultFilter != "全部" && result.Status != ResultFilter) return false;
        if (string.IsNullOrWhiteSpace(SearchText)) return true;
        string keyword = SearchText.Trim();
        bool Match(string? value) => value?.Contains(keyword, StringComparison.OrdinalIgnoreCase) == true;
        return Match(result.CameraName) || Match(result.CameraId) || Match(result.SourceName) || Match(result.Summary)
            || Match(result.DecodedText) || Match(result.Id) || Match(result.TimeText)
            || result.ToolResults.Any(tool => Match(tool.ToolName) || Match(tool.ValueText) || Match(tool.Detail));
    }

    private void UpdateRate()
    {
        // 未检不计入良率分母
        int judged = TotalCount - UndetectedCount;
        PassRate = judged <= 0 ? 0 : OkCount * 100.0 / judged;
        OnPropertyChanged(nameof(PassRate));
        OnPropertyChanged(nameof(PassRateText));
    }

    private void OnLogReceived(string line)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null) return;
        dispatcher.BeginInvoke(() => { Logs.Add(line); while (Logs.Count > 300) Logs.RemoveAt(0); });
    }

    private void RefreshCommandStates()
    {
        ClearResultsCommand.RaiseCanExecuteChanged();
        RestoreResultsCommand.RaiseCanExecuteChanged();
        AddCameraCommand.RaiseCanExecuteChanged();
        DuplicateCameraCommand.RaiseCanExecuteChanged();
        EditAiCommand.RaiseCanExecuteChanged();
        UpdateToolCommands();
        ImportCameraCommand.RaiseCanExecuteChanged();
        ExportCameraCommand.RaiseCanExecuteChanged();
        OpenImagesCommand.RaiseCanExecuteChanged();
        OpenFolderCommand.RaiseCanExecuteChanged();
        EditTemplateCommand.RaiseCanExecuteChanged();
        LoadDemoCommand.RaiseCanExecuteChanged();
        DeleteCameraCommand.RaiseCanExecuteChanged();
        RunOnceCommand.RaiseCanExecuteChanged();
        RunAllOnceCommand.RaiseCanExecuteChanged();
        StartContinuousCommand.RaiseCanExecuteChanged();
        StopCommand.RaiseCanExecuteChanged();
        SaveSnapshotCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(CanSelectCamera));
        ConnectCameraCommand.RaiseCanExecuteChanged();
        DisconnectCameraCommand.RaiseCanExecuteChanged();
        GrabCameraCommand.RaiseCanExecuteChanged();
        EnumerateDevicesCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(CanConfigureCamera));
        OnPropertyChanged(nameof(CanBrowseImages));
        OnPropertyChanged(nameof(CanRunImageBatch));
        OnPropertyChanged(nameof(CanChangeProductRecipe));
    }

    private static void ShowError(string title, Exception ex)
    {
        AppLog.Error(title, ex);
        MessageBox.Show(ex.Message, title, MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private static Window CameraDialogOwner =>
        Application.Current.Windows.OfType<CameraConfigurationWindow>().FirstOrDefault(window => window.IsVisible)
        ?? Application.Current.MainWindow;

    public void Dispose()
    {
        DisarmReceiveEvents();
        StopContinuous();
        try { _productRecipes.Save(ActiveProductRecipe.Id, Workspace); }
        catch (Exception ex) { AppLog.Error("退出时保存工作空间失败", ex); }
        _clock.Stop();
        _saveTimer.Stop();
        AppLog.LogReceived -= OnLogReceived;
        _tcpServer.Dispose();
        DisposeCameraRuntimes();
        _engine.Dispose();
    }

    private void DisposeCameraRuntimes()
    {
        foreach (var runtime in _runtimes.Values)
        {
            runtime.CameraService.Dispose();
            runtime.ReadAhead.Reset();
            runtime.CurrentImage?.Dispose();
            runtime.LastFrame?.Dispose();
        }
        _runtimes.Clear();
    }

    private sealed record RecipeResults(InspectionResult[] Items, int Total, int Ok, int Ng, int Undetected,
        double CycleMs, InspectionResult? Last);

    private sealed class CameraRuntime(ICameraSdkBackend? backend)
    {
        public CameraSdkService CameraService { get; } = new(backend);
        public bool AwaitingFirstFrame { get; set; }
        public int WaitingForPulse { get; set; }
        public IReadOnlyList<CameraDevice> DiscoveredDevices { get; set; } = [];
        public VisionObject? CurrentImage { get; set; }
        public InspectionSourceFile? SourceFile { get; set; }
        public bool ExplicitDemo { get; set; }
        public InspectionFrame? LastFrame { get; set; }
        public InspectionResult? FrameFailure { get; set; }
        public ImageReadAhead ReadAhead { get; }=new();
        public List<string> Files { get; set; } = new();
        public PendingImage[] Sequence { get; set; } = [];
        public int Index { get; set; }
        public int? DisplayedIndex { get; set; }
        public bool ReachedLastFile { get; set; }
        public string SourceName { get; set; } = "等待图像输入";
        public string? PreviewOverride { get; set; }
        public string DisplayLabel => PreviewOverride == null ? SourceName : $"流程选图 · {PreviewOverride}（单检仍用原图源）";
    }
}
