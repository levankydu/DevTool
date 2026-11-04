using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Data.SqlClient;
using PathwayDevTool.Models;
using PathwayDevTool.Services;
using PathwayDevTool.Views;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PathwayDevTool.ViewModels;

public partial class MainViewModel : ObservableObject
{
    #region Dependencies

    private readonly IProjectDetector _detector;
    private readonly SettingsService _settings;
    private readonly ProcessManager _processManager;
    private readonly IDialogService _dialog;
    private readonly ISystemMonitor _sysMonitor;

    #endregion

    #region Observable Properties

    [ObservableProperty] private string? solutionPath;
    [ObservableProperty] private int port;
    [ObservableProperty] private bool isLoaded;
    [ObservableProperty] private string loadMenuText = "_Load Solution";
    [ObservableProperty] private bool saveRecentPaths = true;
    [ObservableProperty] private int selectedTabIndex;
    [ObservableProperty] private double cpuUsage;
    [ObservableProperty] private double ramUsage;
    [ObservableProperty] private string ramUsageText = "0 MB";
    [ObservableProperty] private double systemCpuUsage;
    [ObservableProperty] private string systemRamText = "0 GB / 0 GB";
    [ObservableProperty] private int runningServicesCount;
    [ObservableProperty] private int stoppedServicesCount;
    [ObservableProperty] private string? lastPath;
    [ObservableProperty] private string searchText = string.Empty;

    public ObservableCollection<Microservice> Services { get; } = [];
    public ObservableCollection<Microservice> RunningServices { get; } = [];
    public ObservableCollection<Microservice> StoppedServices { get; } = [];
    public ObservableCollection<FrontendProject> FrontendProjects { get; } = [];
    public ObservableCollection<Microservice> CollectionServices { get; } = [];

    public IDialogService DialogService => _dialog;

    // ===== Presentation helpers =====

    public string AppDataPath => _settings.AppDataPath;
    public string AppVersion => typeof(MainViewModel).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    public bool IsServicesPage => SelectedTabIndex == 0;
    public bool IsRunningPage => SelectedTabIndex == 1;
    public bool IsFrontendPage => SelectedTabIndex == 2;
    public bool IsSettingsPage => SelectedTabIndex == 3;
    public bool IsServicePage => IsServicesPage || IsRunningPage;
    public bool IsNotSettingsPage => !IsSettingsPage;

    public string PageTitle => SelectedTabIndex switch
    {
        0 => "Services",
        1 => "Running services",
        2 => "Frontend builds",
        _ => "Settings"
    };

    public string PageSubtitle => SelectedTabIndex switch
    {
        0 => IsLoaded
            ? "Launch services and quick starts."
            : "Load a solution to get started.",
        1 => "Live processes and resource usage.",
        2 => "Build and watch the React frontends of the loaded solution.",
        _ => "Workspace preferences, shortcuts and application information."
    };

    public string PageCounterText => SelectedTabIndex switch
    {
        0 => $"{RunningServicesCount} running \u00b7 {StoppedServicesCount} stopped",
        1 => $"{RunningServicesCount} running",
        2 => $"{FrontendProjects.Count} projects",
        _ => string.Empty
    };

    public bool ShowPageCounter => !IsSettingsPage;

    public bool HasStoppedServices => StoppedServices.Count > 0;
    public bool HasRunningServices => RunningServices.Count > 0;
    public bool HasFrontendProjects => FrontendProjects.Count > 0;
    public bool HasAnyRunning => RunningServicesCount > 0;
    public bool HasSearchText => !string.IsNullOrWhiteSpace(SearchText);
    public int TotalServicesCount => Services.Count;

    public string StoppedEmptyText => string.IsNullOrWhiteSpace(SearchText)
        ? "Load a solution folder to discover services."
        : $"No services match \u201c{SearchText}\u201d.";

    public string RunningEmptyText => string.IsNullOrWhiteSpace(SearchText)
        ? "Start a service from the Services page to see it here."
        : $"No running services match \u201c{SearchText}\u201d.";

    public string LoadActionText => IsLoaded ? "Unload solution" : "Load solution";

    public string ServicesSummary => $"{RunningServicesCount} running \u00b7 {StoppedServicesCount} stopped";

    #endregion

    #region Console Window Management

    private readonly Dictionary<string, ConsoleWindow> _consoleWindows = new();
    private readonly Dictionary<string, BuildConsoleWindow> _buildConsoleWindows = new();

    #endregion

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

        Services.CollectionChanged += Services_CollectionChanged;

        _processManager.OutputReceived += OnOutputReceived;
        _processManager.ProcessExited += OnProcessExited;

        Dispatcher.UIThread.Post(async () => await LoadSettingsAsync());

        Dispatcher.UIThread.Post(() => StartSystemMonitoring(), DispatcherPriority.Background);

        OptimizeMemoryUsage();
    }

    private async Task LoadSettingsAsync()
    {
        try
        {
            var (saveRecent, lastPath) = await Task.Run(() =>
                (_settings.LoadSaveRecentPaths(), _settings.LoadLastPath()));

            SaveRecentPaths = saveRecent;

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

    #region Console Window

    private void ShowConsole(Microservice? service)
    {
        if (service == null) return;
        service.IsConsoleVisible = !service.IsConsoleVisible;

        if (service.IsConsoleVisible && service.ProcessId > 0)
        {
            if (_consoleWindows.TryGetValue(service.Name ?? "", out var existing))
            {
                existing.Show();
                return;
            }
            var window = new ConsoleWindow(service);
            window.Closed += (_, _) =>
            {
                service.IsConsoleVisible = false;
                _consoleWindows.Remove(service.Name ?? "");
            };
            _consoleWindows[service.Name ?? ""] = window;
            window.Show();
        }
        else
        {
            if (_consoleWindows.TryGetValue(service.Name ?? "", out var window))
            {
                window.Close();
                _consoleWindows.Remove(service.Name ?? "");
            }
        }
    }

    private void ShowFrontendConsole(FrontendProject? project)
    {
        if (project == null) return;
        project.IsConsoleVisible = !project.IsConsoleVisible;

        if (project.IsConsoleVisible)
        {
            if (_buildConsoleWindows.TryGetValue(project.Name ?? "", out var existing))
            {
                existing.Show();
                return;
            }

            var window = new BuildConsoleWindow(project.Name ?? "Unknown", project.BuildOutput ?? "");

            PropertyChangedEventHandler? handler = null;
            handler = (_, e) =>
            {
                if (e.PropertyName == nameof(FrontendProject.BuildOutput))
                    window.SetOutput(project.BuildOutput ?? "");
            };
            project.PropertyChanged += handler;

            window.Closed += (_, _) =>
            {
                project.IsConsoleVisible = false;
                project.PropertyChanged -= handler;
                _buildConsoleWindows.Remove(project.Name ?? "");
            };
            _buildConsoleWindows[project.Name ?? ""] = window;
            window.Show();
        }
        else
        {
            if (_buildConsoleWindows.TryGetValue(project.Name ?? "", out var window))
            {
                window.Close();
                _buildConsoleWindows.Remove(project.Name ?? "");
            }
        }
    }

    private void OnOutputReceived(Microservice service, string output)
    {
        service.ConsoleOutput = output;
        if (_consoleWindows.TryGetValue(service.Name ?? "", out var window))
            window.ScrollToEnd();
    }

    private void OnProcessExited(Microservice svc)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_consoleWindows.TryGetValue(svc.Name ?? "", out var window))
            {
                window.Close();
                _consoleWindows.Remove(svc.Name ?? "");
            }
            RefreshViews();
        });
    }

    private void RefreshViews()
    {
        Dispatcher.UIThread.Post(() =>
        {
            var term = SearchText.Trim();

            bool Matches(Microservice svc) =>
                term.Length == 0
                || (svc.Name?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)
                || (svc.ProjectPath?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false);

            var visible = Services
                .Where(Matches)
                .OrderByDescending(s => s.IsInCollection)
                .ThenBy(s => s.Name)
                .ToList();

            RunningServices.Clear();
            StoppedServices.Clear();
            foreach (var svc in visible)
            {
                if (svc.IsRunning) RunningServices.Add(svc);
                else StoppedServices.Add(svc);
            }

            RunningServicesCount = Services.Count(s => s.IsRunning);
            StoppedServicesCount = Services.Count(s => !s.IsRunning);

            NotifyStateChanged();
        });
    }

    private void NotifyStateChanged()
    {
        OnPropertyChanged(nameof(HasStoppedServices));
        OnPropertyChanged(nameof(HasRunningServices));
        OnPropertyChanged(nameof(HasFrontendProjects));
        OnPropertyChanged(nameof(HasAnyRunning));
        OnPropertyChanged(nameof(TotalServicesCount));
        OnPropertyChanged(nameof(StoppedEmptyText));
        OnPropertyChanged(nameof(RunningEmptyText));
        OnPropertyChanged(nameof(ServicesSummary));
        OnPropertyChanged(nameof(PageCounterText));
    }

    #endregion

    #region Service Collection Management

    private void Services_CollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems != null)
            foreach (Microservice svc in e.NewItems)
                svc.PropertyChanged += Service_PropertyChanged;
        if (e.OldItems != null)
            foreach (Microservice svc in e.OldItems)
                svc.PropertyChanged -= Service_PropertyChanged;
    }

    private void Service_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Microservice.IsRunning))
        {
            RefreshViews();
            StartAllCommand.NotifyCanExecuteChanged();
            StopAllCommand.NotifyCanExecuteChanged();
            StopCollectionCommand.NotifyCanExecuteChanged();
            RunCollectionCommand.NotifyCanExecuteChanged();
        }
    }

    partial void OnIsLoadedChanged(bool value)
    {
        StartAllCommand.NotifyCanExecuteChanged();
        StopAllCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(LoadActionText));
        OnPropertyChanged(nameof(PageSubtitle));
    }

    partial void OnSelectedTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsServicesPage));
        OnPropertyChanged(nameof(IsRunningPage));
        OnPropertyChanged(nameof(IsFrontendPage));
        OnPropertyChanged(nameof(IsSettingsPage));
        OnPropertyChanged(nameof(IsServicePage));
        OnPropertyChanged(nameof(IsNotSettingsPage));
        OnPropertyChanged(nameof(PageTitle));
        OnPropertyChanged(nameof(PageSubtitle));
        OnPropertyChanged(nameof(PageCounterText));
        OnPropertyChanged(nameof(ShowPageCounter));
    }

    partial void OnSearchTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasSearchText));
        RefreshViews();
    }

    [RelayCommand]
    private void ClearSearch() => SearchText = string.Empty;

    partial void OnSaveRecentPathsChanged(bool value)
    {
        _ = _settings.SaveSettingsAsync(value);
        if (!value)
        {
            LastPath = null;
            _ = _settings.SaveLastPathAsync(null);
        }
    }

    #endregion

    #region Load / Unload

    [RelayCommand]
    async Task Load()
    {
        if (IsLoaded)
        {
            await UnloadServicesAsync();
        }
        else
        {
            var path = await _dialog.OpenFolderAsync("Select solution root folder (contains src)");
            if (string.IsNullOrEmpty(path)) return;

            SolutionPath = path;
            await LoadServicesAsync();
        }
        StartAllCommand.NotifyCanExecuteChanged();
        StopAllCommand.NotifyCanExecuteChanged();
    }

    private async Task UnloadServicesAsync()
    {
        var running = Services.Where(s => s.IsRunning).ToList();
        if (running.Count != 0)
        {
            var confirmed = await _dialog.ConfirmAsync(
                $"There are {running.Count} service(s) still running.\n\nDo you want to stop them and unload?",
                "Confirm Unload");
            if (!confirmed) return;
            foreach (var s in running) _processManager.Stop(s);
        }

        foreach (var p in FrontendProjects.Where(p => p.IsBuilding).ToList())
            StopBuildFrontend(p);

        foreach (var p in FrontendProjects)
        {
            try { p.FileWatcher?.Dispose(); } catch { }
        }

        foreach (var w in _buildConsoleWindows.Values) try { w.Close(); } catch { }
        _buildConsoleWindows.Clear();
        foreach (var w in _consoleWindows.Values) try { w.Close(); } catch { }
        _consoleWindows.Clear();

        Services.Clear();
        CollectionServices.Clear();
        FrontendProjects.Clear();
        RunningServices.Clear();
        StoppedServices.Clear();
        RunningServicesCount = 0;
        StoppedServicesCount = 0;
        SolutionPath = null;
        IsLoaded = false;
        LoadMenuText = "_Load Solution";
        NotifyStateChanged();
        RunCollectionCommand.NotifyCanExecuteChanged();
        StopCollectionCommand.NotifyCanExecuteChanged();
    }

    private async Task LoadServicesAsync()
    {
        try
        {
            Services.Clear();

            var detected = await Task.Run(() => _detector.Detect(SolutionPath!));
            var allServices = detected.SelectMany(g => g.Projects ?? []).ToList();
            foreach (var svc in allServices)
            {
                svc.IsRunning = false;
                svc.ProcessId = 0;
                svc.ConfiguredPort = ProcessManager.GetPortFromLaunchSettings(svc.ProjectPath);
                svc.RelativeProjectPath = SolutionPath is { Length: > 0 } root
                                          && !string.IsNullOrEmpty(svc.ProjectPath)
                    ? Path.GetRelativePath(root, svc.ProjectPath)
                    : svc.ProjectPath;
                svc.RelativeFolderPath = svc.RelativeProjectPath is { Length: > 0 } relative
                    ? Path.GetDirectoryName(relative)
                    : svc.RelativeProjectPath;
            }

            var sorted = allServices.OrderByDescending(s => s.IsInCollection).ThenBy(s => s.Name).ToList();
            foreach (var svc in sorted) Services.Add(svc);

            var necessary = GetNecessaryServices([.. Services]);
            LoadGroup(necessary);

            if (CollectionServices.Count > 0)
            {
                var resorted = Services.OrderByDescending(s => s.IsInCollection).ThenBy(s => s.Name).ToList();
                Services.Clear();
                foreach (var svc in resorted) Services.Add(svc);
            }

            var frontendProjects = await Task.Run(() => FrontendDetector.DetectFrontendProjects(SolutionPath!));
            FrontendProjects.Clear();
            foreach (var fp in frontendProjects)
            {
                fp.RelativeProjectPath = SolutionPath is { Length: > 0 } root
                                         && !string.IsNullOrEmpty(fp.ProjectPath)
                    ? Path.GetRelativePath(root, fp.ProjectPath)
                    : fp.ProjectPath;
                FrontendProjects.Add(fp);
                SetupFileWatcher(fp);
            }

            IsLoaded = true;
            LoadMenuText = "_Unload Solution";

            if (SaveRecentPaths)
            {
                LastPath = SolutionPath;
                _ = _settings.SaveLastPathAsync(LastPath);
            }

            RefreshViews();

            _ = Task.Run(() =>
            {
                CheckRunningServices();
                Dispatcher.UIThread.Post(RefreshViews);
            });
        }
        catch (DirectoryNotFoundException)
        {
            await _dialog.ShowMessageAsync(
                $"Directory not found!\n\nThe solution does not exist at:\n{SolutionPath}\n\nPlease select a valid solution folder.",
                "Error Loading Services", MessageIcon.Error);
            IsLoaded = false;
            LoadMenuText = "_Load Solution";
        }
        catch (Exception ex)
        {
            await _dialog.ShowMessageAsync($"An error occurred while loading services:\n\n{ex.Message}",
                "Error", MessageIcon.Error);
            IsLoaded = false;
            LoadMenuText = "_Load Solution";
        }
    }

    private void CheckRunningServices()
    {
        // Resolve port-to-PID once: the fallback of picking any dotnet process gives
        // several services the same PID (and therefore the wrong CPU/RAM numbers).
        var portPids = GetListeningProcessIds();

        var tasks = Services.Select(async service =>
        {
            try
            {
                var p = ProcessManager.GetPortFromLaunchSettings(service.ProjectPath);
                if (!await IsPortOpenAsync("localhost", p, 200)) return;

                var process = FindProcessByPort(p, service.Name!, portPids);
                if (process == null || process.HasExited) return;

                // Read the PID before touching service state: the detected process may
                // exit at any moment, and Process.Id throws once that has happened.
                var pid = process.Id;

                service.ConsoleOutput = $"[Service detected running on port {p}]";
                var cts = new CancellationTokenSource();
                ProcessManager.AttachExitHandlerToExistingProcess(process, service, cts);
                service.Process = process;
                service.ProcessId = pid;
                service.Port = p;
                service.IsRunning = true;
            }
            catch (Exception ex) { Debug.WriteLine($"[CheckRunning] {ex.Message}"); }
        });
        Task.WhenAll(tasks).GetAwaiter().GetResult();
    }

    private static readonly Regex NetstatTcpRegex = new(
        @"^TCP\s+\S+:(\d+)\s+\S+\s+\S+\s+(\d+)\s*$",
        RegexOptions.Compiled);

    /// <summary>
    /// Maps listening TCP ports to the PID that owns them. Windows only; other
    /// platforms and failures fall back to the legacy name-based matching.
    /// </summary>
    private static Dictionary<int, int> GetListeningProcessIds()
    {
        var map = new Dictionary<int, int>();
        if (!OperatingSystem.IsWindows()) return map;

        try
        {
            var psi = new ProcessStartInfo("netstat", "-ano -p TCP")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var process = Process.Start(psi);
            if (process == null) return map;

            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(3000);

            foreach (var raw in output.Split('\n'))
            {
                var match = NetstatTcpRegex.Match(raw.Trim());
                if (!match.Success) continue;
                if (int.TryParse(match.Groups[1].Value, out var port)
                    && int.TryParse(match.Groups[2].Value, out var pid))
                {
                    map[port] = pid;
                }
            }
        }
        catch (Exception ex) { Debug.WriteLine($"[Netstat] {ex.Message}"); }

        return map;
    }

    private static Process? FindProcessByPort(int port, string serviceName,
        IReadOnlyDictionary<int, int>? portPids = null)
    {
        try
        {
            if (portPids != null && portPids.TryGetValue(port, out var pid))
            {
                try { return Process.GetProcessById(pid); } catch { }
            }

            var listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
            if (!listeners.Any(c => c.Port == port)) return null;

            var processes = Process.GetProcesses();

            // Prefer the process that carries the service name, then fall back to any
            // dotnet host (services are commonly launched through `dotnet run`).
            return processes.FirstOrDefault(p =>
            {
                try { return p.ProcessName.Contains(serviceName, StringComparison.OrdinalIgnoreCase); }
                catch { return false; }
            }) ?? processes.FirstOrDefault(p =>
            {
                try { return p.ProcessName.Contains("dotnet", StringComparison.OrdinalIgnoreCase); }
                catch { return false; }
            });
        }
        catch { return null; }
    }

    private static async Task<bool> IsPortOpenAsync(string host, int port, int timeoutMs = 200)
    {
        try
        {
            using var client = new TcpClient();
            using var cts = new CancellationTokenSource(timeoutMs);
            await client.ConnectAsync(host, port, cts.Token);
            return true;
        }
        catch { return false; }
    }

    #endregion

    #region Run / Stop Services

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ToggleAsync(Microservice svc)
    {
        if (svc.IsRunning)
            _processManager.Stop(svc);
        else
            await _processManager.RunServiceAsync(svc, CheckSqlServerHealthAsync);
        RefreshViews();
    }

    public void Cleanup()
    {
        _processManager.StopAll(Services);
        _systemTimer?.Stop();

        foreach (var w in _consoleWindows.Values) try { w.Close(); } catch { }
        foreach (var w in _buildConsoleWindows.Values) try { w.Close(); } catch { }

        foreach (var p in FrontendProjects)
            try { p.FileWatcher?.Dispose(); } catch { }

        _sysMonitor.Dispose();
    }

    #endregion

    #region System Monitoring

    private DispatcherTimer? _systemTimer;
    private readonly Dictionary<int, DateTime> _lastCpuTime = new();
    private readonly Dictionary<int, TimeSpan> _lastProcessorTime = new();

    private void StartSystemMonitoring()
    {
        try
        {
            Task.Run(() =>
            {
                try { _sysMonitor.Initialize(); }
                catch (Exception ex) { Debug.WriteLine($"[Monitor] Init failed: {ex.Message}"); }
            });

            _systemTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _systemTimer.Tick += UpdateServiceMetrics;
            _systemTimer.Start();
        }
        catch (Exception ex) { Debug.WriteLine($"[Monitor] Start failed: {ex.Message}"); }
    }

    private void UpdateServiceMetrics(object? sender, EventArgs e)
    {
        try
        {
            var running = Services.Where(s => s.IsRunning && s.ProcessId > 0).ToList();
            var activeIds = running.Select(s => s.ProcessId).ToHashSet();
            activeIds.Add(Process.GetCurrentProcess().Id);

            var toRemove = _lastCpuTime.Keys.Where(id => !activeIds.Contains(id)).ToList();
            foreach (var key in toRemove) { _lastCpuTime.Remove(key); _lastProcessorTime.Remove(key); }

            double totalCpu = 0, totalRam = 0;

            try
            {
                var cur = Process.GetCurrentProcess();
                cur.Refresh();
                totalCpu += CalculateCpuUsage(cur);
                totalRam += cur.WorkingSet64 / (1024.0 * 1024.0);
            }
            catch { }

            foreach (var service in running)
            {
                try
                {
                    var proc = Process.GetProcessById(service.ProcessId);
                    if (proc == null || proc.HasExited) continue;
                    proc.Refresh();
                    service.CpuUsage = Math.Round(CalculateCpuUsage(proc), 1);
                    service.RamUsageMB = Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 1);
                    totalCpu += service.CpuUsage;
                    totalRam += service.RamUsageMB;
                }
                catch (ArgumentException)
                {
                    service.IsRunning = false;
                    service.ProcessId = 0;
                    service.CpuUsage = 0;
                    service.RamUsageMB = 0;
                }
                catch { }
            }

            CpuUsage = Math.Round(totalCpu, 1);
            RamUsage = Math.Round(totalRam, 1);
            RamUsageText = $"{totalRam:F0} MB";

            SystemCpuUsage = Math.Round(_sysMonitor.GetSystemCpuPercent(), 1);
            var availGb = _sysMonitor.GetAvailableRamMb() / 1024.0;
            var totalGb = _sysMonitor.GetTotalRamMb() / 1024.0;
            SystemRamText = $"{availGb:F1} GB / {totalGb:F0} GB";

            if (running.Count == 0 && DateTime.Now.Second % 30 == 0)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }
        catch (Exception ex) { Debug.WriteLine($"[Monitor] UpdateMetrics: {ex.Message}"); }
    }

    private double CalculateCpuUsage(Process process)
    {
        try
        {
            var id = process.Id;
            var now = DateTime.UtcNow;
            var procTime = process.TotalProcessorTime;

            if (_lastCpuTime.TryGetValue(id, out var lastTime) && _lastProcessorTime.TryGetValue(id, out var lastProc))
            {
                var timeDiff = now - lastTime;
                var procDiff = procTime - lastProc;
                _lastCpuTime[id] = now;
                _lastProcessorTime[id] = procTime;
                if (timeDiff.TotalMilliseconds > 0)
                    return Math.Max(0, Math.Min(100, procDiff.TotalMilliseconds / timeDiff.TotalMilliseconds * 100.0 / Environment.ProcessorCount));
            }
            _lastCpuTime[id] = now;
            _lastProcessorTime[id] = procTime;
            return 0;
        }
        catch { return 0; }
    }

    #endregion

    #region Menu Commands

    [RelayCommand]
    private static void Exit()
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow?.Close();
    }

    [RelayCommand]
    private async Task About()
        => await _dialog.ShowMessageAsync(
            "Pathway Dev Tool v1.0\n\nA tool for managing microservices during development.\n\n© 2026",
            "About Pathway Dev Tool");

    [RelayCommand]
    private void OpenAppDataFolder()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = _settings.AppDataPath,
                UseShellExecute = true
            });
        }
        catch (Exception ex) { Debug.WriteLine($"[OpenAppDataFolder] {ex.Message}"); }
    }

    [RelayCommand(CanExecute = nameof(CanStartAll))]
    private async Task StartAllAsync(List<Microservice>? services)
    {
        services ??= [.. Services];
        var toStart = services.Where(s => !s.IsRunning).ToList();
        if (toStart.Count == 0) return;

        var comm = toStart.Where(s => CommunicationKeywords.Any(k => s.Name?.Contains(k, StringComparison.OrdinalIgnoreCase) == true)).ToList();
        var others = toStart.Except(comm).ToList();

        foreach (var s in others)
            await _processManager.RunServiceAsync(s, CheckSqlServerHealthAsync);

        if (comm.Count != 0)
            await Task.WhenAll(comm.Select(s => _processManager.RunServiceAsync(s, CheckSqlServerHealthAsync)));

        RefreshViews();
    }

    private static bool CanStartAll() => true;

    [RelayCommand(CanExecute = nameof(CanStopAll))]
    private void StopAll()
    {
        foreach (var s in Services.Where(s => s.IsRunning).ToList())
            _processManager.Stop(s);
    }

    private static bool CanStopAll() => true;

    #endregion

    #region Frontend File Watching

    private void SetupFileWatcher(FrontendProject project)
    {
        if (string.IsNullOrEmpty(project.ProjectPath) || !Directory.Exists(project.ProjectPath)) return;
        try
        {
            var watcher = new FileSystemWatcher(project.ProjectPath)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.DirectoryName,
                IncludeSubdirectories = true,
                EnableRaisingEvents = true
            };
            foreach (var ext in new[] { "*.ts", "*.tsx", "*.js", "*.jsx", "*.vue", "*.css", "*.scss", "*.sass", "*.less", "*.html" })
                watcher.Filters.Add(ext);

            System.Timers.Timer? debounce = null;
            void OnChanged(object _, FileSystemEventArgs e)
            {
                if (e.FullPath.Contains("node_modules") || e.FullPath.Contains("dist") || e.FullPath.Contains("build")) return;
                debounce?.Stop();
                debounce = new System.Timers.Timer(2000);
                debounce.Elapsed += (_, _) =>
                {
                    debounce.Stop();
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!project.IsBuilding && project.BuildStatus != "Building")
                            project.BuildStatus = "Not Built";
                    });
                };
                debounce.Start();
            }

            watcher.Changed += OnChanged;
            watcher.Created += OnChanged;
            watcher.Deleted += OnChanged;
            watcher.Renamed += OnChanged;
            project.FileWatcher = watcher;
        }
        catch (Exception ex) { Debug.WriteLine($"[FileWatcher] {ex.Message}"); }
    }

    #endregion

    #region Frontend Build Commands

    private static (string filename, string args) GetShellCommand(string command)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return ("cmd.exe", $"/c {command}");
        return ("bash", $"-c \"{command}\"");
    }

    [RelayCommand]
    private async Task BuildFrontendAsync(FrontendProject? project)
    {
        if (project == null || string.IsNullOrEmpty(project.ProjectPath)) return;
        if (project.IsBuilding)
        {
            await _dialog.ShowMessageAsync("Build is already in progress.", "Build In Progress");
            return;
        }

        project.IsBuilding = true;
        project.BuildStatus = "Building";
        project.BuildProgress = 0;
        project.BuildOutput = $"[{DateTime.Now:HH:mm:ss}] Starting build for {project.Name}...\n";
        project.BuildCancellation = new CancellationTokenSource();
        var buildStart = DateTime.Now;

        try
        {
            project.BuildProgress = 5;
            var (checkFile, checkArgs) = GetShellCommand("npm --version");
            using (var checkProc = Process.Start(new ProcessStartInfo
            {
                FileName = checkFile, Arguments = checkArgs,
                RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8
            }))
            {
                if (checkProc != null)
                {
                    await checkProc.WaitForExitAsync(project.BuildCancellation.Token);
                    if (checkProc.ExitCode != 0)
                    {
                        project.BuildOutput += "[ERROR] npm is not installed or not in PATH\n";
                        project.BuildStatus = "Failed";
                        return;
                    }
                }
            }

            var nodeModulesPath = Path.Combine(project.ProjectPath, "node_modules");
            if (!Directory.Exists(nodeModulesPath))
            {
                project.BuildProgress = 10;
                project.BuildOutput += $"[{DateTime.Now:HH:mm:ss}] Running npm install...\n";

                var (installFile, installArgs) = GetShellCommand("npm install");
                using var install = Process.Start(new ProcessStartInfo
                {
                    FileName = installFile, Arguments = installArgs,
                    WorkingDirectory = project.ProjectPath,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                    UseShellExecute = false, CreateNoWindow = true,
                    StandardOutputEncoding = System.Text.Encoding.UTF8,
                    StandardErrorEncoding = System.Text.Encoding.UTF8
                });

                if (install != null)
                {
                    project.BuildProcess = install;
                    install.OutputDataReceived += (_, e) =>
                    {
                        if (!string.IsNullOrEmpty(e.Data))
                            Dispatcher.UIThread.Post(() => project.BuildOutput += e.Data + "\n");
                    };
                    install.ErrorDataReceived += (_, e) =>
                    {
                        if (!string.IsNullOrEmpty(e.Data))
                            Dispatcher.UIThread.Post(() => project.BuildOutput += e.Data + "\n");
                    };
                    install.BeginOutputReadLine();
                    install.BeginErrorReadLine();
                    await install.WaitForExitAsync(project.BuildCancellation.Token);

                    if (install.ExitCode != 0)
                    {
                        project.BuildOutput += $"[{DateTime.Now:HH:mm:ss}] npm install failed\n";
                        project.BuildStatus = "Failed";
                        return;
                    }
                }
            }

            string buildCommand;
            if (project.Name?.Contains("Staff", StringComparison.OrdinalIgnoreCase) == true)
            {
                buildCommand = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                    ? "chcp 65001 >nul && npm run build:common-lib && npm run build"
                    : "npm run build:common-lib && npm run build";
                project.BuildProgress = 30;
            }
            else
            {
                buildCommand = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                    ? "chcp 65001 >nul && npm run build"
                    : "npm run build";
                project.BuildProgress = 50;
            }

            project.BuildOutput += $"[{DateTime.Now:HH:mm:ss}] Running build...\n";

            var (buildFile, buildArgs) = GetShellCommand(buildCommand);
            using var build = Process.Start(new ProcessStartInfo
            {
                FileName = buildFile, Arguments = buildArgs,
                WorkingDirectory = project.ProjectPath,
                RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8
            });

            if (build != null)
            {
                project.BuildProcess = build;
                build.OutputDataReceived += (_, e) =>
                {
                    if (!string.IsNullOrEmpty(e.Data))
                        Dispatcher.UIThread.Post(() => project.BuildOutput += e.Data + "\n");
                };
                build.ErrorDataReceived += (_, e) =>
                {
                    if (!string.IsNullOrEmpty(e.Data))
                        Dispatcher.UIThread.Post(() => project.BuildOutput += e.Data + "\n");
                };
                build.BeginOutputReadLine();
                build.BeginErrorReadLine();
                await build.WaitForExitAsync(project.BuildCancellation.Token);

                if (build.ExitCode == 0)
                {
                    project.BuildProgress = 100;
                    project.BuildOutput += $"[{DateTime.Now:HH:mm:ss}] Build completed successfully!\n";
                    project.BuildStatus = "Success";
                    project.LastBuildTime = DateTime.Now;
                    project.BuildDuration = DateTime.Now - buildStart;
                }
                else
                {
                    project.BuildOutput += $"[{DateTime.Now:HH:mm:ss}] Build failed with exit code {build.ExitCode}\n";
                    project.BuildStatus = "Failed";
                    project.BuildDuration = DateTime.Now - buildStart;
                }
            }
        }
        catch (OperationCanceledException)
        {
            project.BuildOutput += $"[{DateTime.Now:HH:mm:ss}] Build cancelled by user\n";
            project.BuildStatus = "Cancelled";
        }
        catch (Exception ex)
        {
            project.BuildOutput += $"[{DateTime.Now:HH:mm:ss}] Exception: {ex.Message}\n";
            project.BuildStatus = "Failed";
        }
        finally
        {
            project.IsBuilding = false;
            project.BuildProcess = null;
            project.BuildCancellation?.Dispose();
            project.BuildCancellation = null;
        }
    }

    [RelayCommand]
    private void StopBuildFrontend(FrontendProject? project)
    {
        if (project == null || !project.IsBuilding) return;
        try
        {
            project.BuildCancellation?.Cancel();
            if (project.BuildProcess != null && !project.BuildProcess.HasExited)
                project.BuildProcess.Kill(true);
            project.BuildOutput += $"[{DateTime.Now:HH:mm:ss}] Build stopped by user\n";
            if (_buildConsoleWindows.TryGetValue(project.Name ?? "", out var w))
            {
                w.Close();
                _buildConsoleWindows.Remove(project.Name ?? "");
                project.IsConsoleVisible = false;
            }
        }
        catch (Exception ex) { Debug.WriteLine($"[StopBuild] {ex.Message}"); }
    }

    [RelayCommand]
    private async Task BuildAllFrontendAsync()
    {
        if (FrontendProjects.Count == 0)
        {
            await _dialog.ShowMessageAsync("No frontend projects found.", "Build All");
            return;
        }
        await Task.WhenAll(FrontendProjects.Select(p => BuildFrontendAsync(p)));
    }

    #endregion

    #region SQL Health Check

    private static readonly ConcurrentDictionary<string, (string connectionString, DateTime lastCheck)> _sqlCache = new();
    private static readonly TimeSpan CacheExpiration = TimeSpan.FromMinutes(5);

    private async Task CheckSqlServerHealthAsync(Microservice? svc, CancellationToken token)
    {
        if (svc == null || string.IsNullOrEmpty(svc.ProjectPath))
            throw new Exception("Service not valid for SQL health check.");

        var buildDir = Path.Combine(Path.GetDirectoryName(svc.ProjectPath)!, "bin", "Debug");
        var settingsFile = Directory.GetFiles(buildDir, "appsettings.Development.json", SearchOption.AllDirectories).FirstOrDefault()
            ?? throw new Exception($"appsettings.Development.json not found in build output:\n{buildDir}");

        var key = svc.Name ?? "";
        string connectionString;

        if (_sqlCache.TryGetValue(key, out var cached) && DateTime.Now - cached.lastCheck < CacheExpiration)
        {
            connectionString = cached.connectionString;
        }
        else
        {
            var json = File.ReadAllText(settingsFile);
            var opts = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
            using var doc = JsonDocument.Parse(json, opts);

            if (!doc.RootElement.TryGetProperty("ConnectionStrings", out var cs) ||
                !cs.TryGetProperty("DefaultConnection", out var prop))
                throw new Exception("ConnectionStrings.DefaultConnection not found.");

            connectionString = prop.GetString() ?? "";
            if (!connectionString.Contains("TrustServerCertificate", StringComparison.OrdinalIgnoreCase))
                connectionString += ";TrustServerCertificate=true";
            // Integrated Security (Windows auth) only works on Windows; on Linux use SQL auth from connection string
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) &&
                !connectionString.Contains("Integrated Security", StringComparison.OrdinalIgnoreCase) &&
                !connectionString.Contains("User ID", StringComparison.OrdinalIgnoreCase))
                connectionString += ";Integrated Security=true";

            _sqlCache[key] = (connectionString, DateTime.Now);
        }

        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(token);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1";
        await cmd.ExecuteScalarAsync(token);
    }

    #endregion

    #region Collection / Group Management

    [RelayCommand(CanExecute = nameof(CanRunCollection))]
    private async Task RunCollectionAsync()
    {
        try
        {
            if (CollectionServices.Count == 0) throw new Exception("No services in collection");

            var toStart = CollectionServices.Where(s => !s.IsRunning).ToList();
            if (toStart.Count == 0)
            {
                await _dialog.ShowMessageAsync("All services in collection are already running.", "Collection Status");
                return;
            }

            foreach (var s in toStart) s.IsStarting = true;

            var gateway = toStart.FirstOrDefault(s => s.Name?.Contains("OcelotApiGw", StringComparison.OrdinalIgnoreCase) == true);
            var necessary = toStart.Where(s => s != gateway && NecessaryServiceKeywords.Any(k => s.Name?.Contains(k, StringComparison.OrdinalIgnoreCase) == true)).ToList();
            var others = toStart.Except(necessary).Where(s => s != gateway).ToList();
            var comm = others.Where(s => CommunicationKeywords.Any(k => s.Name?.Contains(k, StringComparison.OrdinalIgnoreCase) == true)).ToList();
            var regular = others.Except(comm).ToList();

            if (gateway != null) await _processManager.RunServiceAsync(gateway, CheckSqlServerHealthAsync);
            if (necessary.Count > 0) await Task.WhenAll(necessary.Select(s => _processManager.RunServiceAsync(s, CheckSqlServerHealthAsync)));
            if (regular.Count > 0) await Task.WhenAll(regular.Select(s => _processManager.RunServiceAsync(s, CheckSqlServerHealthAsync)));
            if (comm.Count > 0) await Task.WhenAll(comm.Select(s => _processManager.RunServiceAsync(s, CheckSqlServerHealthAsync)));

            RefreshViews();

            var notRunning = CollectionServices.Where(s => !s.IsRunning).ToList();
            if (notRunning.Count > 0)
                await _dialog.ShowMessageAsync($"Failed to start: {string.Join(", ", notRunning.Select(s => s.Name))}", "Collection Start Warning", MessageIcon.Warning);
        }
        catch (Exception ex)
        {
            await _dialog.ShowMessageAsync($"Error: {ex.Message}", "Run Collection Error", MessageIcon.Error);
        }
        finally
        {
            StopCollectionCommand.NotifyCanExecuteChanged();
        }
    }

    [RelayCommand(CanExecute = nameof(CanStopCollection))]
    private void StopCollection()
    {
        foreach (var s in CollectionServices.Where(s => s.IsRunning).ToList())
            _processManager.Stop(s);
        StopCollectionCommand.NotifyCanExecuteChanged();
    }

    private bool CanStopCollection() => CollectionServices.Any(s => s.IsRunning);
    private bool CanRunCollection() => CollectionServices.Any(s => !s.IsRunning);

    [RelayCommand]
    private async Task AddServiceToGroupAsync(Microservice? service)
    {
        if (service == null || CollectionServices.Contains(service)) return;
        CollectionServices.Add(service);
        service.IsInCollection = true;
        await SaveGroupAsync();
        RunCollectionCommand.NotifyCanExecuteChanged();
        StopCollectionCommand.NotifyCanExecuteChanged();
        RefreshViews();
    }

    [RelayCommand]
    private async Task RemoveServiceFromGroupAsync(Microservice? service)
    {
        if (service == null) return;
        CollectionServices.Remove(service);
        service.IsInCollection = false;
        await SaveGroupAsync();
        RunCollectionCommand.NotifyCanExecuteChanged();
        StopCollectionCommand.NotifyCanExecuteChanged();
        RefreshViews();
    }

    [RelayCommand]
    private async Task ToggleCollectionAsync(Microservice? service)
    {
        if (service == null) return;
        if (service.IsInCollection)
            await RemoveServiceFromGroupAsync(service);
        else
            await AddServiceToGroupAsync(service);
    }

    private async Task SaveGroupAsync()
        => await _settings.SaveGroupAsync(CollectionServices.Select(s => s.Name ?? ""));

    private void LoadGroup(List<Microservice> necessaryServices)
    {
        var savedNames = _settings.LoadGroup();
        var orderedNames = necessaryServices.Select(s => s.Name)
            .Concat(savedNames).Distinct().ToList();

        CollectionServices.Clear();
        foreach (var name in orderedNames)
        {
            var svc = Services.FirstOrDefault(s => s.Name == name);
            if (svc != null) { CollectionServices.Add(svc); svc.IsInCollection = true; }
        }

        RunCollectionCommand.NotifyCanExecuteChanged();
        StopCollectionCommand.NotifyCanExecuteChanged();
    }

    public void SortStoppedServices(System.ComponentModel.ListSortDirection direction)
    {
        var sorted = direction == System.ComponentModel.ListSortDirection.Ascending
            ? StoppedServices.OrderByDescending(s => s.IsInCollection).ThenBy(s => s.Name)
            : StoppedServices.OrderByDescending(s => s.IsInCollection).ThenByDescending(s => s.Name);
        var list = sorted.ToList();
        StoppedServices.Clear();
        foreach (var s in list) StoppedServices.Add(s);
    }

    public void SortRunningServices(System.ComponentModel.ListSortDirection direction)
    {
        var sorted = direction == System.ComponentModel.ListSortDirection.Ascending
            ? RunningServices.OrderByDescending(s => s.IsInCollection).ThenBy(s => s.Name)
            : RunningServices.OrderByDescending(s => s.IsInCollection).ThenByDescending(s => s.Name);
        var list = sorted.ToList();
        RunningServices.Clear();
        foreach (var s in list) RunningServices.Add(s);
    }

    #endregion

    #region Open Web

    [RelayCommand]
    private async Task OpenWebAsync(Microservice? service)
    {
        if (service == null || service.ProcessId == 0)
        {
            await _dialog.ShowMessageAsync("Service is not running.", "Error", MessageIcon.Error);
            return;
        }

        var p = ProcessManager.GetPortFromLaunchSettings(service.ProjectPath);
        var url = CheckType(service) switch
        {
            ServiceType.Web or ServiceType.Gateway => $"https://localhost:{p}",
            ServiceType.Api or ServiceType.SignalR => $"https://localhost:{p}/swagger/index.html",
            _ => $"https://localhost:{p}"
        };

        Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
    }

    #endregion

    #region Show Console Commands

    [RelayCommand] private void ShowConsoleWindow(Microservice? s) => ShowConsole(s);
    [RelayCommand] private void ShowFrontendConsoleWindow(FrontendProject? p) => ShowFrontendConsole(p);

    #endregion

    #region Helpers

    private enum ServiceType { Web, Api, Gateway, SignalR }

    private static ServiceType CheckType(Microservice service) => service.Name switch
    {
        var n when n?.Contains("Web", StringComparison.OrdinalIgnoreCase) == true => ServiceType.Web,
        var n when n?.Contains("Ocelot", StringComparison.OrdinalIgnoreCase) == true => ServiceType.Gateway,
        var n when n?.Contains("SignalR", StringComparison.OrdinalIgnoreCase) == true => ServiceType.SignalR,
        _ => ServiceType.Api
    };

    private static readonly HashSet<string> NecessaryServiceKeywords = ["Identity", "Locations", "Notifications"];
    private static readonly HashSet<string> CommunicationKeywords = ["Chat", "Messaging", "SignalR"];

    private static List<Microservice> GetNecessaryServices(List<Microservice> services) =>
        [.. services.Where(s => NecessaryServiceKeywords.Any(k => s.Name?.Contains(k, StringComparison.OrdinalIgnoreCase) == true))];

    private static void OptimizeMemoryUsage()
    {
        try
        {
            Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal;
            GCSettings.LatencyMode = GCLatencyMode.Interactive;
        }
        catch { }
    }

    #endregion
}
