using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using PathwayDevTool.Models;
using PathwayDevTool.Services;
using PathwayDevTool.Services.Detection;
using PathwayDevTool.Services.Monitoring;
using PathwayDevTool.Services.Processes;
using PathwayDevTool.Services.Remote;
using PathwayDevTool.Services.Ui;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime;

namespace PathwayDevTool.ViewModels;

public partial class MainViewModel : ObservableObject
{
    #region Dependencies

    private readonly IProjectDetector _detector;
    private readonly SettingsService _settings;
    private readonly ProcessManager _processManager;
    private readonly IDialogService _dialog;
    private readonly ISystemMonitor _sysMonitor;
    private readonly RemoteProfileStore _remoteStore;

    #endregion

    // ----- Workspace -----

    [ObservableProperty]
    private string? solutionPath;

    [ObservableProperty]
    private int port;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LoadActionText))]
    [NotifyPropertyChangedFor(nameof(PageSummaryText))]
    private bool isLoaded;

    [ObservableProperty]
    private string loadMenuText = "_Load Solution";

    [ObservableProperty]
    private string? lastPath;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSearchText))]
    private string searchText = string.Empty;

    public ObservableCollection<Microservice> Services { get; } = [];
    /// <summary>
    /// The cards of the Services page (search applied), running or not, split in its two sections. Kept in step by
    /// <c>RefreshViews</c>.
    /// </summary>
    public ObservableCollection<Microservice> ShownCollectionServices { get; } = [];
    public ObservableCollection<Microservice> ShownOtherServices { get; } = [];
    public ObservableCollection<FrontendProject> FrontendProjects { get; } = [];
    public ObservableCollection<Microservice> CollectionServices { get; } = [];
    public ObservableCollection<RemoteProfile> RemoteProfiles { get; } = [];
    public ObservableCollection<RemoteProfile> RemoteCategoryProfiles { get; } = [];

    public IDialogService DialogService => _dialog;

    #region Constructor

    public MainViewModel(
        IProjectDetector detector,
        SettingsService settings,
        ProcessManager processManager,
        IDialogService dialog,
        ISystemMonitor sysMonitor)
    {
        _detector = detector;
        _settings = settings;
        _processManager = processManager;
        _dialog = dialog;
        _sysMonitor = sysMonitor;
        _remoteStore = new RemoteProfileStore();

        // Assign the field (not the property) so restoring the saved state neither saves nor animates.
        isSidebarCollapsed = settings.LoadSidebarCollapsed();
        isListView = settings.LoadListView();

        Services.CollectionChanged += Services_CollectionChanged;
        RemoteProfiles.CollectionChanged += RemoteProfiles_CollectionChanged;

        _processManager.ProcessExited += OnProcessExited;

        Dispatcher.UIThread.Post(async () => await LoadSettingsAsync());

        Dispatcher.UIThread.Post(() => StartSystemMonitoring(), DispatcherPriority.Background);

        OptimizeMemoryUsage();
    }

    private async Task LoadSettingsAsync()
    {
        try
        {
            var (saveRecent, lastPath, hotReload, exposeProcessId, darkMode, itemOrder, frontendModules, testResults) = await Task.Run(() =>
                (_settings.LoadSaveRecentPaths(), _settings.LoadLastPath(), _settings.LoadApplyHotReload(), _settings.LoadExposeProcessId(), _settings.LoadIsDarkMode(),
                 _settings.LoadItemOrder(), _settings.LoadFrontendModules(), _settings.LoadTestResults()));

            // Before the first LoadServicesAsync, so the very first refresh already shows the saved order and test results.
            _itemOrder = itemOrder;
            _frontendModules = frontendModules;
            _testResults = testResults;
            SaveRecentPaths = saveRecent;
            ApplyHotReload = hotReload;
            ExposeProcessId = exposeProcessId;
            IsDarkMode = darkMode;

            foreach (var profile in await Task.Run(_remoteStore.LoadAll))
                RemoteProfiles.Add(profile);

            if (SaveRecentPaths && !string.IsNullOrEmpty(lastPath))
            {
                SolutionPath = lastPath;
                await LoadServicesAsync();
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[LoadSettings] Error: {ex.Message}");
        }
    }

    #endregion

    private static void OptimizeMemoryUsage()
    {
        try
        {
            Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal;
            GCSettings.LatencyMode = GCLatencyMode.Interactive;
        }
        catch { }
    }
}
