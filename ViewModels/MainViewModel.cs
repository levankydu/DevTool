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
using System.Management;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime;
using System.Text.RegularExpressions;
using System.Windows.Data;
using System.Windows.Forms;
using System.Windows.Input;

namespace PathwayDevTool.ViewModels;

public partial class MainViewModel : ObservableObject
{
    #region Dependencies

    private readonly IProjectDetector _detector;
    private readonly SettingsService _settings;
    private readonly ProcessManager _processManager;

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

    public ObservableCollection<Microservice> Services { get; } = [];
    public ObservableCollection<FrontendProject> FrontendProjects { get; } = [];

    private readonly CollectionViewSource _runningServicesSource;
    private readonly CollectionViewSource _stoppedServicesSource;

    public ICollectionView RunningServicesView => _runningServicesSource.View;
    public ICollectionView StoppedServicesView => _stoppedServicesSource.View;

    public ICommand ShowConsoleCommand { get; }
    public ICommand ShowFrontendConsoleCommand { get; }

    #endregion

    #region Constructor

    public MainViewModel(IProjectDetector detector, SettingsService settings, ProcessManager processManager)
    {
        _detector = detector;
        _settings = settings;
        _processManager = processManager;

        CollectionServices = [];

        _runningServicesSource = new CollectionViewSource { Source = Services };
        _runningServicesSource.Filter += static (s, e) =>
            e.Accepted = e.Item is Microservice svc && svc.IsRunning;

        _stoppedServicesSource = new CollectionViewSource { Source = Services };
        _stoppedServicesSource.Filter += static (s, e) =>
            e.Accepted = e.Item is Microservice svc && !svc.IsRunning;

        Services.CollectionChanged += Services_CollectionChanged;

        // Subscribe to process output
        _processManager.OutputReceived += OnOutputReceived;
        _processManager.ProcessExited += _ => RefreshViews();

        // Load settings asynchronously to avoid blocking UI thread
        System.Windows.Application.Current.Dispatcher.BeginInvoke(new Action(async () =>
        {
            await LoadSettingsAsync();
        }));

        ShowConsoleCommand = new RelayCommand<Microservice>(ShowConsole);
        ShowFrontendConsoleCommand = new RelayCommand<FrontendProject>(ShowFrontendConsole);

        // Delay system monitoring start to improve startup time
        System.Windows.Application.Current.Dispatcher.BeginInvoke(new Action(() =>
        {
            StartSystemMonitoring();
        }), System.Windows.Threading.DispatcherPriority.Background);

        // Memory optimization
        OptimizeMemoryUsage();
    }

    private async Task LoadSettingsAsync()
    {
        try
        {
            var sw = Stopwatch.StartNew();
            Debug.WriteLine("[LoadSettings] Starting...");
            
            // Load settings on background thread
            var (saveRecent, lastPath) = await Task.Run(() => 
                (_settings.LoadSaveRecentPaths(), _settings.LoadLastPath()));

            SaveRecentPaths = saveRecent;

            Debug.WriteLine($"[LoadSettings] Settings loaded in {sw.ElapsedMilliseconds}ms");

            // Auto-load last solution (keep original behavior)
            if (SaveRecentPaths && !string.IsNullOrEmpty(lastPath))
            {
                SolutionPath = lastPath;
                Debug.WriteLine($"[LoadSettings] Auto-loading solution: {lastPath}");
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
            service.ConsoleWindow?.Close();
            service.ConsoleWindow = new ConsoleWindow(service);
            service.ConsoleWindow.Closed += (s, e) =>
            {
                service.IsConsoleVisible = false;
                service.ConsoleWindow = null;
            };
            service.ConsoleWindow.Show();
        }
        else
        {
            service.ConsoleWindow?.Close();
            service.ConsoleWindow = null;
        }
    }

    private void ShowFrontendConsole(FrontendProject? project)
    {
        if (project == null) return;

        project.IsConsoleVisible = !project.IsConsoleVisible;

        if (project.IsConsoleVisible)
        {
            project.BuildConsoleWindow?.Close();
            
            // Create simple console window without complex binding
            project.BuildConsoleWindow = new BuildConsoleWindow(
                project.Name ?? "Unknown", 
                project.BuildOutput ?? "Waiting for build output...");
            
            // Update console when BuildOutput changes
            PropertyChangedEventHandler? handler = null;
            handler = (s, e) =>
            {
                if (e.PropertyName == nameof(FrontendProject.BuildOutput))
                {
                    project.BuildConsoleWindow?.SetOutput(project.BuildOutput ?? "");
                }
            };
            
            project.PropertyChanged += handler;
            
            project.BuildConsoleWindow.Closed += (s, e) =>
            {
                project.IsConsoleVisible = false;
                project.PropertyChanged -= handler;
                project.BuildConsoleWindow = null;
            };
            
            project.BuildConsoleWindow.Show();
        }
        else
        {
            project.BuildConsoleWindow?.Close();
            project.BuildConsoleWindow = null;
        }
    }

    private void OnOutputReceived(Microservice service, string output)
    {
        service.ConsoleOutput = output;
        service.ConsoleWindow?.ScrollToEnd();
    }

    private void RefreshViews()
    {
        System.Windows.Application.Current?.Dispatcher.Invoke(() =>
        {
            _runningServicesSource.View.Refresh();
            _stoppedServicesSource.View.Refresh();
        });
    }

    #endregion

    #region Service Collection Management

    private void Services_CollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems != null)
            foreach (Microservice svc in e.NewItems)
            {
                svc.PropertyChanged += Service_PropertyChanged;
                svc.PropertyChanged += Service_ConsoleVisibility_PropertyChanged;
            }

        if (e.OldItems != null)
            foreach (Microservice svc in e.OldItems)
                svc.PropertyChanged -= Service_PropertyChanged;
    }

    private void Service_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Microservice.IsRunning))
        {
            _runningServicesSource.View.Refresh();
            _stoppedServicesSource.View.Refresh();
            StartAllCommand.NotifyCanExecuteChanged();
            StopAllCommand.NotifyCanExecuteChanged();
            StopCollectionCommand.NotifyCanExecuteChanged(); // Update Stop Collection button
        }
    }

    private void Service_ConsoleVisibility_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is Microservice svc && e.PropertyName == nameof(Microservice.IsConsoleVisible))
        {
            if (!svc.IsConsoleVisible && svc.ConsoleWindow != null)
            {
                svc.ConsoleWindow.Hide();
                svc.ConsoleWindow = null;
            }
        }
    }

    partial void OnIsLoadedChanged(bool value)
    {
        StartAllCommand.NotifyCanExecuteChanged();
        StopAllCommand.NotifyCanExecuteChanged();
    }

    partial void OnSaveRecentPathsChanged(bool value)
    {
        _ = _settings.SaveSettingsAsync(value);
        if (!value)
        {
            LastPath = null;
            _ = _settings.SaveLastPathAsync(null);
        }
    }

    [ObservableProperty] private string? lastPath;

    #endregion

    #region Load / Unload

    [RelayCommand]
    async Task Load()
    {
        if (IsLoaded)
        {
            UnloadServices();
        }
        else
        {
            using var dialog = new FolderBrowserDialog
            {
                Description = "Select solution root folder (contains src)",
                UseDescriptionForTitle = true
            };

            if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK)
                return;

            SolutionPath = dialog.SelectedPath;
            await LoadServicesAsync();
        }
        StartAllCommand.NotifyCanExecuteChanged();
        StopAllCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    void UnloadServices()
    {
        var running = Services.Where(s => s.IsRunning).ToList();
        if (running.Count != 0)
        {
            var result = System.Windows.MessageBox.Show(
                $"There are {running.Count} service(s) still running.\n\nDo you want to stop them and unload?",
                "Confirm Unload", System.Windows.MessageBoxButton.OKCancel,
                System.Windows.MessageBoxImage.Question);

            if (result == System.Windows.MessageBoxResult.Cancel) return;

            foreach (var service in running)
                _processManager.Stop(service);
        }

        // Stop any building FE projects
        var buildingProjects = FrontendProjects.Where(p => p.IsBuilding).ToList();
        foreach (var project in buildingProjects)
        {
            StopBuildFrontend(project);
        }

        // Dispose file watchers
        foreach (var project in FrontendProjects)
        {
            try 
            { 
                project.FileWatcher?.Dispose();
                project.BuildConsoleWindow?.Close();
            } 
            catch { }
        }

        Services.Clear();
        CollectionServices.Clear();
        FrontendProjects.Clear();
        SolutionPath = null;
        IsLoaded = false;
        LoadMenuText = "_Load Solution";
    }

    private async Task LoadServicesAsync()
    {
        try
        {
            var startTime = DateTime.Now;
            Debug.WriteLine("[LoadServices] Starting...");

            Services.Clear();

            // 1. Detect projects (already parallel)
            var detectStart = DateTime.Now;
            var detected = await Task.Run(() => _detector.Detect(SolutionPath!));
            Debug.WriteLine($"[LoadServices] Detection took {(DateTime.Now - detectStart).TotalMilliseconds}ms");

            // 2. Add all services at once (avoid multiple UI updates)
            var allServices = detected.SelectMany(g => g.Projects ?? []).ToList();
            foreach (var svc in allServices)
            {
                svc.IsRunning = false;
                svc.ProcessId = 0;
            }

            // 3. Sort and add to Services collection first
            var sortStart = DateTime.Now;
            var sorted = allServices
                .OrderByDescending(s => s.IsInCollection)
                .ThenBy(s => s.Name)
                .ToList();

            foreach (var svc in sorted)
                Services.Add(svc);
            Debug.WriteLine($"[LoadServices] Sorting and adding took {(DateTime.Now - sortStart).TotalMilliseconds}ms");

            // 4. Load collection AFTER services are added to Services collection
            var necessary = GetNecessaryServices([.. Services]);
            LoadGroup(necessary);
            Debug.WriteLine($"[LoadServices] Collection loaded with {CollectionServices.Count} services");

            // 5. Re-sort to show collection services on top
            if (CollectionServices.Count > 0)
            {
                var resorted = Services
                    .OrderByDescending(s => s.IsInCollection)
                    .ThenBy(s => s.Name)
                    .ToList();

                Services.Clear();
                foreach (var svc in resorted)
                    Services.Add(svc);
                
                Debug.WriteLine($"[LoadServices] Re-sorted with collection services on top");
            }

            // 6. Detect Frontend projects
            var feDetectStart = DateTime.Now;
            var frontendProjects = await Task.Run(() => FrontendDetector.DetectFrontendProjects(SolutionPath!));
            FrontendProjects.Clear();
            foreach (var feProject in frontendProjects)
            {
                FrontendProjects.Add(feProject);
                SetupFileWatcher(feProject);
            }
            Debug.WriteLine($"[LoadServices] Frontend detection took {(DateTime.Now - feDetectStart).TotalMilliseconds}ms, found {FrontendProjects.Count} projects");

            IsLoaded = true;
            LoadMenuText = "_Unload Solution";

            if (SaveRecentPaths)
            {
                LastPath = SolutionPath;
                _ = _settings.SaveLastPathAsync(LastPath);
            }

            // 4. Check running services in background (don't block UI)
            _ = Task.Run(async () =>
            {
                var checkStart = DateTime.Now;
                CheckRunningServices();
                Debug.WriteLine($"[LoadServices] CheckRunningServices took {(DateTime.Now - checkStart).TotalMilliseconds}ms");
                
                // Refresh UI after checking
                await System.Windows.Application.Current.Dispatcher.InvokeAsync(() => RefreshViews());
            });

            Debug.WriteLine($"[LoadServices] UI ready in: {(DateTime.Now - startTime).TotalMilliseconds}ms");
        }
        catch (DirectoryNotFoundException)
        {
            System.Windows.MessageBox.Show(
                $"Directory not found!\n\nThe solution does not exist at:\n{SolutionPath}\n\nPlease select a valid solution folder.",
                "Error Loading Services", System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Error);
            IsLoaded = false;
            LoadMenuText = "_Load Solution";
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(
                $"An error occurred while loading services:\n\n{ex.Message}",
                "Error", System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Error);
            IsLoaded = false;
            LoadMenuText = "_Load Solution";
        }
    }

    private void CheckRunningServices()
    {
        var sw = Stopwatch.StartNew();
        
        var tasks = Services.Select(async service =>
        {
            try
            {
                var port = ProcessManager.GetPortFromLaunchSettings(service.ProjectPath);
                
                // Quick port check with very short timeout (200ms instead of 500ms)
                if (!await IsPortOpenAsync("localhost", port, 200)) return;

                var process = FindProcessByPort(port, service.Name!);
                if (process == null) return;

                service.ConsoleOutput = $"[Service detected running on port {port}]";
                
                var cts = new CancellationTokenSource();
                ProcessManager.AttachExitHandlerToExistingProcess(process, service, cts);
                service.IsRunning = true;
                service.ProcessId = process.Id;
                service.Process = process;
                
                Debug.WriteLine($"[CheckRunningServices] Found {service.Name} on port {port}");
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[CheckRunningServices] Error checking {service.Name}: {ex.Message}");
            }
        });

        Task.WhenAll(tasks).GetAwaiter().GetResult();
        
        Debug.WriteLine($"[CheckRunningServices] Checked {Services.Count} services in {sw.ElapsedMilliseconds}ms");
    }

    private static Process? FindProcessByPort(int port, string serviceName)
    {
        try
        {
            var listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
            if (!listeners.Any(c => c.Port == port)) return null;

            return Process.GetProcesses().FirstOrDefault(p =>
            {
                try
                {
                    return p.ProcessName.Contains("dotnet") ||
                           p.ProcessName.Contains(serviceName);
                }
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
        
        // Cleanup system monitoring
        _systemTimer?.Stop();
        
        // Cleanup CPU counters
        foreach (var counter in _cpuCounters.Values)
        {
            try { counter.Dispose(); } catch { }
        }
        _cpuCounters.Clear();
        _lastCpuTime.Clear();
        _lastProcessorTime.Clear();
        
        // Cleanup system counters
        try { _systemCpuCounter?.Dispose(); } catch { }
        try { _availableRamCounter?.Dispose(); } catch { }
        
        // Cleanup file watchers
        foreach (var project in FrontendProjects)
        {
            try { project.FileWatcher?.Dispose(); } catch { }
        }
    }

    #endregion

    #region System Monitoring

    private System.Windows.Threading.DispatcherTimer? _systemTimer;
    private readonly Dictionary<int, PerformanceCounter> _cpuCounters = new();
    private readonly Dictionary<int, DateTime> _lastCpuTime = new();
    private readonly Dictionary<int, TimeSpan> _lastProcessorTime = new();
    private PerformanceCounter? _systemCpuCounter;
    private PerformanceCounter? _availableRamCounter;

    private void StartSystemMonitoring()
    {
        try
        {
            Debug.WriteLine("[ServiceMonitoring] Starting system monitoring...");
            
            // Initialize performance counters on background thread to avoid blocking UI
            Task.Run(() =>
            {
                try
                {
                    _systemCpuCounter = new PerformanceCounter("Processor", "% Processor Time", "_Total");
                    _availableRamCounter = new PerformanceCounter("Memory", "Available MBytes");
                    
                    // Initial read (first read is always 0 for CPU)
                    _systemCpuCounter.NextValue();
                    
                    Debug.WriteLine("[ServiceMonitoring] Performance counters initialized");
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[ServiceMonitoring] Error initializing system counters: {ex.Message}");
                }
            });
            
            // Start timer immediately (will use counters when ready)
            _systemTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(2)
            };
            _systemTimer.Tick += UpdateServiceMetrics;
            _systemTimer.Start();
            
            Debug.WriteLine("[ServiceMonitoring] Timer started successfully");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ServiceMonitoring] Error starting monitoring: {ex.Message}");
        }
    }

    private void UpdateServiceMetrics(object? sender, EventArgs e)
    {
        try
        {
            Debug.WriteLine("[ServiceMonitoring] UpdateServiceMetrics called");
            
            var runningServices = Services.Where(s => s.IsRunning && s.ProcessId > 0).ToList();
            
            // Clean up old process data to prevent memory leaks
            var activeProcessIds = runningServices.Select(s => s.ProcessId).ToHashSet();
            activeProcessIds.Add(Process.GetCurrentProcess().Id); // Add current app
            
            // Remove data for processes that are no longer running
            var keysToRemove = _lastCpuTime.Keys.Where(id => !activeProcessIds.Contains(id)).ToList();
            foreach (var key in keysToRemove)
            {
                _lastCpuTime.Remove(key);
                _lastProcessorTime.Remove(key);
                if (_cpuCounters.TryGetValue(key, out var counter))
                {
                    counter.Dispose();
                    _cpuCounters.Remove(key);
                }
            }

            double totalCpu = 0;
            double totalRam = 0;

            // Always calculate current app's resource usage first
            try
            {
                var currentProcess = Process.GetCurrentProcess();
                currentProcess.Refresh();
                var appCpuUsage = CalculateCpuUsage(currentProcess);
                var appRamMB = currentProcess.WorkingSet64 / (1024.0 * 1024.0);
                
                totalCpu += appCpuUsage;
                totalRam += appRamMB;
                
                Debug.WriteLine($"[ServiceMonitoring] App usage - CPU: {appCpuUsage:F1}%, RAM: {appRamMB:F1} MB");
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ServiceMonitoring] Error calculating app usage: {ex.Message}");
            }

            // Calculate for service processes
            foreach (var service in runningServices)
            {
                try
                {
                    var process = Process.GetProcessById(service.ProcessId);
                    
                    if (process != null && !process.HasExited)
                    {
                        process.Refresh();
                        
                        // Calculate CPU usage like Task Manager
                        var cpuUsage = CalculateCpuUsage(process);
                        service.CpuUsage = Math.Round(cpuUsage, 1);

                        // Calculate RAM usage like Task Manager (Working Set)
                        var ramMB = process.WorkingSet64 / (1024.0 * 1024.0);
                        service.RamUsageMB = Math.Round(ramMB, 1);

                        totalCpu += service.CpuUsage;
                        totalRam += service.RamUsageMB;
                        
                        Debug.WriteLine($"[ServiceMonitoring] Service {service.Name} - CPU: {service.CpuUsage:F1}%, RAM: {service.RamUsageMB:F1} MB");
                    }
                }
                catch (ArgumentException)
                {
                    // Process not found, mark as not running
                    service.IsRunning = false;
                    service.ProcessId = 0;
                    service.CpuUsage = 0;
                    service.RamUsageMB = 0;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[ServiceMonitoring] Error updating service {service.Name}: {ex.Message}");
                }
            }

            CpuUsage = Math.Round(totalCpu, 1);
            RamUsage = Math.Round(totalRam, 1);
            RamUsageText = $"{totalRam:F0} MB";
            
            // Update system resources
            UpdateSystemResources();
            
            Debug.WriteLine($"[ServiceMonitoring] Total - CPU: {CpuUsage:F1}%, RAM: {RamUsageText}");
            Debug.WriteLine($"[ServiceMonitoring] System - CPU: {SystemCpuUsage:F1}%, RAM: {SystemRamText}");

            // Force garbage collection occasionally when no services running
            if (runningServices.Count == 0 && DateTime.Now.Second % 30 == 0)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ServiceMonitoring] Error updating metrics: {ex.Message}");
        }
    }

    private double CalculateCpuUsage(Process process)
    {
        try
        {
            var processId = process.Id;
            var currentTime = DateTime.UtcNow;
            var currentProcessorTime = process.TotalProcessorTime;

            if (_lastCpuTime.ContainsKey(processId) && _lastProcessorTime.ContainsKey(processId))
            {
                var timeDiff = currentTime - _lastCpuTime[processId];
                var processorTimeDiff = currentProcessorTime - _lastProcessorTime[processId];

                if (timeDiff.TotalMilliseconds > 0)
                {
                    var cpuUsage = (processorTimeDiff.TotalMilliseconds / timeDiff.TotalMilliseconds) * 100.0 / Environment.ProcessorCount;
                    
                    // Update for next calculation
                    _lastCpuTime[processId] = currentTime;
                    _lastProcessorTime[processId] = currentProcessorTime;
                    
                    return Math.Max(0, Math.Min(100, cpuUsage)); // Clamp between 0-100%
                }
            }

            // First time or no previous data
            _lastCpuTime[processId] = currentTime;
            _lastProcessorTime[processId] = currentProcessorTime;
            return 0;
        }
        catch
        {
            return 0;
        }
    }

    private void UpdateSystemResources()
    {
        try
        {
            // Update system CPU usage
            if (_systemCpuCounter != null)
            {
                SystemCpuUsage = Math.Round(_systemCpuCounter.NextValue(), 1);
            }

            // Update system RAM usage (available/total in GB)
            if (_availableRamCounter != null)
            {
                var availableRamMB = _availableRamCounter.NextValue();
                var totalRamMB = GetTotalPhysicalMemory();
                
                var availableRamGB = availableRamMB / 1024.0;
                var totalRamGB = totalRamMB / 1024.0;
                
                SystemRamText = $"{availableRamGB:F1} GB / {totalRamGB:F0} GB";
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[UpdateSystemResources] Error: {ex.Message}");
        }
    }

    private static double GetTotalPhysicalMemory()
    {
        try
        {
            // Use WMI to get total physical memory
            using var searcher = new System.Management.ManagementObjectSearcher("SELECT TotalPhysicalMemory FROM Win32_ComputerSystem");
            foreach (System.Management.ManagementObject obj in searcher.Get())
            {
                var totalBytes = Convert.ToUInt64(obj["TotalPhysicalMemory"]);
                return (double)(totalBytes / (1024 * 1024)); // Convert to MB
            }
            return 8192; // Default 8GB if can't detect
        }
        catch
        {
            return 8192; // Default 8GB if can't detect
        }
    }

    private static void OptimizeMemoryUsage()
    {
        try
        {
            // Set process priority to reduce resource usage
            Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal;
            
            // Optimize GC for low latency
            GCSettings.LatencyMode = GCLatencyMode.Interactive;
            
            // Set working set limits to encourage memory cleanup
            var currentProcess = Process.GetCurrentProcess();
            var maxWorkingSet = (IntPtr)(150 * 1024 * 1024); // 150MB limit
            var minWorkingSet = (IntPtr)(50 * 1024 * 1024);  // 50MB minimum
            
            try
            {
                currentProcess.MaxWorkingSet = maxWorkingSet;
                currentProcess.MinWorkingSet = minWorkingSet;
            }
            catch
            {
                // Ignore if can't set working set limits
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[OptimizeMemory] Error: {ex.Message}");
        }
    }

    #endregion

    #region Menu Commands

    [RelayCommand]
    private static void Exit() => System.Windows.Application.Current.MainWindow?.Close();

    [RelayCommand]
    private static void About() => System.Windows.MessageBox.Show(
        "Pathway Dev Tool v1.0\n\nA tool for managing microservices during development.\n\n© 2025",
        "About Pathway Dev Tool", System.Windows.MessageBoxButton.OK,
        System.Windows.MessageBoxImage.Information);

    [RelayCommand(CanExecute = nameof(CanStartAll))]
    private async Task StartAllAsync(List<Microservice>? services)
    {
        services ??= [.. Services];

        var toStart = services.Where(s => !s.IsRunning).ToList();
        if (toStart.Count == 0) return;

        var comm = toStart.Where(s => CommunicationKeywords.Any(k => s.Name?.Contains(k, StringComparison.OrdinalIgnoreCase) == true)).ToList();
        var others = toStart.Except(comm).ToList();

        foreach (var service in others)
            await _processManager.RunServiceAsync(service, CheckSqlServerHealthAsync);

        if (comm.Count != 0)
            await Task.WhenAll(comm.Select(s => _processManager.RunServiceAsync(s, CheckSqlServerHealthAsync)));

        RefreshViews();
    }

    private static bool CanStartAll() => true; // updated via NotifyCanExecuteChanged

    [RelayCommand(CanExecute = nameof(CanStopAll))]
    private void StopAll()
    {
        foreach (var service in Services.Where(s => s.IsRunning).ToList())
            _processManager.Stop(service);
    }

    private static bool CanStopAll() => true;

    #endregion

    #region Frontend File Watching

    private void SetupFileWatcher(FrontendProject project)
    {
        if (string.IsNullOrEmpty(project.ProjectPath) || !Directory.Exists(project.ProjectPath))
            return;

        try
        {
            var watcher = new FileSystemWatcher(project.ProjectPath)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.DirectoryName,
                IncludeSubdirectories = true,
                EnableRaisingEvents = true
            };

            // Watch for common FE file types
            watcher.Filters.Add("*.ts");
            watcher.Filters.Add("*.tsx");
            watcher.Filters.Add("*.js");
            watcher.Filters.Add("*.jsx");
            watcher.Filters.Add("*.vue");
            watcher.Filters.Add("*.css");
            watcher.Filters.Add("*.scss");
            watcher.Filters.Add("*.sass");
            watcher.Filters.Add("*.less");
            watcher.Filters.Add("*.html");

            // Debounce file changes (wait 2 seconds after last change)
            System.Timers.Timer? debounceTimer = null;

            void OnFileChanged(object sender, FileSystemEventArgs e)
            {
                // Ignore node_modules and dist/build folders
                if (e.FullPath.Contains("node_modules") || 
                    e.FullPath.Contains("dist") || 
                    e.FullPath.Contains("build"))
                    return;

                // Reset debounce timer
                debounceTimer?.Stop();
                debounceTimer = new System.Timers.Timer(2000);
                debounceTimer.Elapsed += (s, args) =>
                {
                    debounceTimer.Stop();
                    System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
                    {
                        // Only update if not currently building
                        if (!project.IsBuilding && project.BuildStatus != "Building")
                        {
                            project.BuildStatus = "Not Built";
                            Debug.WriteLine($"[FileWatcher] {project.Name} changed to Not Built due to file change: {e.Name}");
                        }
                    });
                };
                debounceTimer.Start();
            }

            watcher.Changed += OnFileChanged;
            watcher.Created += OnFileChanged;
            watcher.Deleted += OnFileChanged;
            watcher.Renamed += OnFileChanged;

            project.FileWatcher = watcher;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[FileWatcher] Error setting up watcher for {project.Name}: {ex.Message}");
        }
    }

    #endregion

    #region Frontend Build Commands

    [RelayCommand]
    private async Task BuildFrontendAsync(FrontendProject? project)
    {
        if (project == null || string.IsNullOrEmpty(project.ProjectPath))
            return;

        if (project.IsBuilding)
        {
            System.Windows.MessageBox.Show(
                "Build is already in progress for this project.",
                "Build In Progress",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Information);
            return;
        }

        project.IsBuilding = true;
        project.BuildStatus = "Building";
        project.BuildProgress = 0;
        project.BuildOutput = $"[{DateTime.Now:HH:mm:ss}] Starting build for {project.Name}...\n";
        project.BuildCancellation = new CancellationTokenSource();
        
        var buildStartTime = DateTime.Now;

        try
        {
            // Check if npm is available
            project.BuildProgress = 5;
            var npmCheck = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c npm --version",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8
            };

            using (var checkProcess = Process.Start(npmCheck))
            {
                if (checkProcess != null)
                {
                    await checkProcess.WaitForExitAsync(project.BuildCancellation.Token);
                    if (checkProcess.ExitCode != 0)
                    {
                        project.BuildOutput += "[ERROR] npm is not installed or not in PATH\n";
                        project.BuildStatus = "Failed";
                        project.IsBuilding = false;
                        return;
                    }
                }
            }

            // Run npm install first (if node_modules doesn't exist)
            var nodeModulesPath = Path.Combine(project.ProjectPath, "node_modules");
            if (!Directory.Exists(nodeModulesPath))
            {
                project.BuildProgress = 10;
                project.BuildOutput += $"[{DateTime.Now:HH:mm:ss}] Running npm install...\n";
                
                var installProcess = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = "/c npm install",
                    WorkingDirectory = project.ProjectPath,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = System.Text.Encoding.UTF8,
                    StandardErrorEncoding = System.Text.Encoding.UTF8
                };

                using var install = Process.Start(installProcess);
                if (install != null)
                {
                    project.BuildProcess = install;

                    install.OutputDataReceived += (s, e) =>
                    {
                        if (!string.IsNullOrEmpty(e.Data))
                        {
                            System.Windows.Application.Current.Dispatcher.Invoke(() =>
                            {
                                project.BuildOutput += e.Data + "\n";
                            });
                        }
                    };

                    install.ErrorDataReceived += (s, e) =>
                    {
                        if (!string.IsNullOrEmpty(e.Data))
                        {
                            System.Windows.Application.Current.Dispatcher.Invoke(() =>
                            {
                                project.BuildOutput += e.Data + "\n";
                            });
                        }
                    };

                    install.BeginOutputReadLine();
                    install.BeginErrorReadLine();
                    await install.WaitForExitAsync(project.BuildCancellation.Token);

                    if (install.ExitCode != 0)
                    {
                        project.BuildOutput += $"[{DateTime.Now:HH:mm:ss}] npm install failed\n";
                        project.BuildStatus = "Failed";
                        project.IsBuilding = false;
                        return;
                    }
                }
            }

            // Determine build command based on project name
            string buildCommand;
            if (project.Name?.Contains("Staff", StringComparison.OrdinalIgnoreCase) == true)
            {
                // Staff needs to build common-lib first
                buildCommand = "chcp 65001 >nul && npm run build:common-lib && npm run build";
                project.BuildProgress = 30;
            }
            else
            {
                // Inmate and External just need regular build
                buildCommand = "chcp 65001 >nul && npm run build";
                project.BuildProgress = 50;
            }

            project.BuildOutput += $"[{DateTime.Now:HH:mm:ss}] Running {buildCommand}...\n";

            var buildProcess = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c {buildCommand}",
                WorkingDirectory = project.ProjectPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8
            };

            using var build = Process.Start(buildProcess);
            if (build != null)
            {
                project.BuildProcess = build;

                build.OutputDataReceived += (s, e) =>
                {
                    if (!string.IsNullOrEmpty(e.Data))
                    {
                        System.Windows.Application.Current.Dispatcher.Invoke(() =>
                        {
                            project.BuildOutput += e.Data + "\n";
                        });
                    }
                };

                build.ErrorDataReceived += (s, e) =>
                {
                    if (!string.IsNullOrEmpty(e.Data))
                    {
                        System.Windows.Application.Current.Dispatcher.Invoke(() =>
                        {
                            project.BuildOutput += e.Data + "\n";
                        });
                    }
                };

                build.BeginOutputReadLine();
                build.BeginErrorReadLine();
                await build.WaitForExitAsync(project.BuildCancellation.Token);

                if (build.ExitCode == 0)
                {
                    project.BuildProgress = 100;
                    project.BuildOutput += $"[{DateTime.Now:HH:mm:ss}] ✅ Build completed successfully!\n";
                    project.BuildStatus = "Success";
                    project.LastBuildTime = DateTime.Now;
                    project.BuildDuration = DateTime.Now - buildStartTime;
                }
                else
                {
                    project.BuildOutput += $"[{DateTime.Now:HH:mm:ss}] ❌ Build failed with exit code {build.ExitCode}\n";
                    project.BuildStatus = "Failed";
                    project.BuildDuration = DateTime.Now - buildStartTime;
                }
            }
        }
        catch (OperationCanceledException)
        {
            project.BuildOutput += $"[{DateTime.Now:HH:mm:ss}] ⚠️ Build cancelled by user\n";
            project.BuildStatus = "Cancelled";
        }
        catch (Exception ex)
        {
            project.BuildOutput += $"[{DateTime.Now:HH:mm:ss}] ❌ Exception: {ex.Message}\n";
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
        if (project == null || !project.IsBuilding)
            return;

        try
        {
            // Cancel the build
            project.BuildCancellation?.Cancel();

            // Kill the process if it's still running
            if (project.BuildProcess != null && !project.BuildProcess.HasExited)
            {
                project.BuildProcess.Kill(true); // Kill entire process tree
            }

            project.BuildOutput += $"[{DateTime.Now:HH:mm:ss}] Build stopped by user\n";

            // Close console window if it's open
            if (project.IsConsoleVisible && project.BuildConsoleWindow != null)
            {
                project.BuildConsoleWindow.Close();
                project.BuildConsoleWindow = null;
                project.IsConsoleVisible = false;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[StopBuild] Error: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task BuildAllFrontendAsync()
    {
        if (FrontendProjects.Count == 0)
        {
            System.Windows.MessageBox.Show(
                "No frontend projects found.",
                "Build All",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Information);
            return;
        }

        var tasks = FrontendProjects.Select(p => BuildFrontendAsync(p));
        await Task.WhenAll(tasks);
    }

    #endregion

    #region SQL Health Check

    // Cache connection strings to avoid repeated file I/O
    private static readonly ConcurrentDictionary<string, (string connectionString, DateTime lastCheck)> _sqlConnectionCache = new();
    private static readonly TimeSpan CacheExpiration = TimeSpan.FromMinutes(5);

    private async Task CheckSqlServerHealthAsync(Microservice? svc, CancellationToken token)
    {
        if (svc == null || string.IsNullOrEmpty(svc.ProjectPath))
            throw new Exception("Service not valid for SQL health check.");

        var projectDir = Path.GetDirectoryName(svc.ProjectPath)!;
        var buildDir = Path.Combine(projectDir, "bin", "Debug");

        var settingsFile = Directory.GetFiles(buildDir, "appsettings.Development.json", SearchOption.AllDirectories).FirstOrDefault()
            ?? throw new Exception($"appsettings.Development.json not found in build output:\n{buildDir}");

        // Check cache first
        var cacheKey = svc.Name ?? "";
        string connectionString;

        if (_sqlConnectionCache.TryGetValue(cacheKey, out var cached) && 
            DateTime.Now - cached.lastCheck < CacheExpiration)
        {
            // Use cached connection string
            connectionString = cached.connectionString;
            Debug.WriteLine($"[SQL Check] Using cached connection string for {svc.Name}");
        }
        else
        {
            // Read and parse connection string
            var json = File.ReadAllText(settingsFile);
            try
            {
                var options = new System.Text.Json.JsonDocumentOptions
                {
                    CommentHandling = System.Text.Json.JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                };
                
                using var doc = System.Text.Json.JsonDocument.Parse(json, options);

                if (!doc.RootElement.TryGetProperty("ConnectionStrings", out var connStrings) ||
                    !connStrings.TryGetProperty("DefaultConnection", out var connStrProp))
                    throw new Exception("ConnectionStrings.DefaultConnection not found in appsettings.Development.json");

                connectionString = connStrProp.GetString() ?? "";

                // Ensure TrustServerCertificate=true
                if (!connectionString.Contains("TrustServerCertificate", StringComparison.OrdinalIgnoreCase))
                    connectionString += ";TrustServerCertificate=true";

                // Ensure Integrated Security=true
                if (!connectionString.Contains("Integrated Security", StringComparison.OrdinalIgnoreCase))
                    connectionString += ";Integrated Security=true";

                // Cache the connection string
                _sqlConnectionCache[cacheKey] = (connectionString, DateTime.Now);
                Debug.WriteLine($"[SQL Check] Cached connection string for {svc.Name}");
            }
            catch (System.Text.Json.JsonException ex)
            {
                throw new Exception($"JSON parsing error in {settingsFile}:\n{ex.Message}");
            }
        }

        // Test connection
        await using var connection = new Microsoft.Data.SqlClient.SqlConnection(connectionString);
        await connection.OpenAsync(token);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT 1";
        await cmd.ExecuteScalarAsync(token);
    }

    #endregion

    #region Collection / Group Management

    public ObservableCollection<Microservice> CollectionServices { get; }

    [RelayCommand]
    private async Task RunCollectionAsync()
    {
        try
        {
            if (CollectionServices.Count == 0)
                throw new Exception("No services in collection");

            var toStart = CollectionServices.Where(s => !s.IsRunning).ToList();
            if (toStart.Count == 0)
            {
                System.Windows.MessageBox.Show(
                    "All services in collection are already running.",
                    "Collection Status", 
                    System.Windows.MessageBoxButton.OK, 
                    System.Windows.MessageBoxImage.Information);
                return;
            }

            foreach (var service in toStart)
            {
                service.IsStarting = true;
            }

            // Categorize services by startup priority
            var gateway = toStart.FirstOrDefault(s => s.Name?.Contains("OcelotApiGw", StringComparison.OrdinalIgnoreCase) == true);

            var necessary = toStart.Where(s => s != gateway && NecessaryServiceKeywords.Any(k => 
                s.Name?.Contains(k, StringComparison.OrdinalIgnoreCase) == true)).ToList();
            
            var others = toStart.Except(necessary).Where(s => s != gateway).ToList();

            var comm = others.Where(s => CommunicationKeywords.Any(k => 
                s.Name?.Contains(k, StringComparison.OrdinalIgnoreCase) == true)).ToList();
            var regular = others.Except(comm).ToList();

            var totalSteps = (gateway != null ? 1 : 0) + (necessary.Count > 0 ? 1 : 0) + (regular.Count > 0 ? 1 : 0) + (comm.Count > 0 ? 1 : 0);
            var currentStep = 0;

            // 1. Start Gateway first (critical infrastructure)
            if (gateway != null)
            {
                currentStep++;
                Debug.WriteLine($"[RunCollection] Step {currentStep}/{totalSteps}: Starting Gateway ({gateway.Name})");
                await _processManager.RunServiceAsync(gateway, CheckSqlServerHealthAsync);
            }

            // 2. Start necessary services in PARALLEL (Identity, Locations, Notifications)
            if (necessary.Count > 0)
            {
                currentStep++;
                Debug.WriteLine($"[RunCollection] Step {currentStep}/{totalSteps}: Starting {necessary.Count} necessary services in parallel");
                await Task.WhenAll(necessary.Select(s =>
                    _processManager.RunServiceAsync(s, CheckSqlServerHealthAsync)));
            }

            // 3. Start regular services in PARALLEL
            if (regular.Count > 0)
            {
                currentStep++;
                Debug.WriteLine($"[RunCollection] Step {currentStep}/{totalSteps}: Starting {regular.Count} regular services in parallel");
                await Task.WhenAll(regular.Select(s =>
                    _processManager.RunServiceAsync(s, CheckSqlServerHealthAsync)));
            }

            // 4. Start communication services in PARALLEL (Chat, Messaging, SignalR)
            if (comm.Count > 0)
            {
                currentStep++;
                Debug.WriteLine($"[RunCollection] Step {currentStep}/{totalSteps}: Starting {comm.Count} communication services in parallel");
                await Task.WhenAll(comm.Select(s => 
                    _processManager.RunServiceAsync(s, CheckSqlServerHealthAsync)));
            }

            RefreshViews();

            // Verify all services started successfully
            var notRunning = CollectionServices.Where(s => !s.IsRunning).ToList();
            if (notRunning.Count > 0)
            {
                var failedNames = string.Join(", ", notRunning.Select(s => s.Name));
                System.Windows.MessageBox.Show(
                    $"Failed to start: {failedNames}",
                    "Collection Start Warning", 
                    System.Windows.MessageBoxButton.OK, 
                    System.Windows.MessageBoxImage.Warning);
            }
            else
            {
                Debug.WriteLine($"[RunCollection] All {toStart.Count} services started successfully");
            }
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(
                $"Error in RunCollectionAsync:\n\n{ex.GetType().Name}: {ex.Message}\n\nStack Trace:\n{ex.StackTrace}",
                "Run Collection Error", 
                System.Windows.MessageBoxButton.OK, 
                System.Windows.MessageBoxImage.Error);
        }
        finally
        {
            // Notify StopCollection command to update its CanExecute state
            StopCollectionCommand.NotifyCanExecuteChanged();
        }
    }

    [RelayCommand(CanExecute = nameof(CanStopCollection))]
    private void StopCollection()
    {
        if (CollectionServices.Count == 0)
            return;

        var running = CollectionServices.Where(s => s.IsRunning).ToList();
        if (running.Count == 0)
            return;

        foreach (var service in running)
            _processManager.Stop(service);

        // Notify command to update CanExecute state
        StopCollectionCommand.NotifyCanExecuteChanged();
    }

    private bool CanStopCollection()
    {
        return CollectionServices.Any(s => s.IsRunning);
    }

    [RelayCommand]
    private async Task AddServiceToGroupAsync(Microservice? service)
    {
        if (service == null) return;
        if (!CollectionServices.Contains(service))
        {
            CollectionServices.Add(service);
            service.IsInCollection = true;
            await SaveGroupAsync();
            
            // Re-sort both views to show collection services on top
            SortStoppedServices(ListSortDirection.Ascending);
            SortRunningServices(ListSortDirection.Ascending);
        }
    }

    [RelayCommand]
    private async Task RemoveServiceFromGroupAsync(Microservice? service)
    {
        if (service == null) return;
        CollectionServices.Remove(service);
        service.IsInCollection = false;
        await SaveGroupAsync();
        
        // Re-sort both views to show collection services on top
        SortStoppedServices(ListSortDirection.Ascending);
        SortRunningServices(ListSortDirection.Ascending);
    }

    private async Task SaveGroupAsync()
        => await _settings.SaveGroupAsync(CollectionServices.Select(s => s.Name ?? ""));

    private void LoadGroup(List<Microservice> necessaryServices)
    {
        var savedNames = _settings.LoadGroup();
        var orderedNames = necessaryServices.Select(s => s.Name)
            .Concat(savedNames)
            .Distinct()
            .ToList();

        CollectionServices.Clear();
        foreach (var name in orderedNames)
        {
            var svc = Services.FirstOrDefault(s => s.Name == name);
            if (svc != null)
            {
                CollectionServices.Add(svc);
                svc.IsInCollection = true;
            }
        }
    }

    #endregion

    #region Open Web

    [RelayCommand]
    private static void OpenWeb(Microservice? service)
    {
        if (service == null || service.ProcessId == 0)
        {
            System.Windows.MessageBox.Show("Service is not running.", "Error",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
            return;
        }

        var port = ProcessManager.GetPortFromLaunchSettings(service.ProjectPath);
        var url = CheckType(service) switch
        {
            ServiceType.Web or ServiceType.Gateway => $"https://localhost:{port}",
            ServiceType.Api or ServiceType.SignalR => $"https://localhost:{port}/swagger/index.html",
            _ => $"https://localhost:{port}"
        };

        Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
    }

    #endregion

    #region Helpers

    private enum ServiceType { Web, Api, Gateway, SignalR }

    private static ServiceType CheckType(Microservice service) =>
        service.Name switch
        {
            var n when n?.Contains("Web", StringComparison.OrdinalIgnoreCase) == true => ServiceType.Web,
            var n when n?.Contains("Ocelot", StringComparison.OrdinalIgnoreCase) == true => ServiceType.Gateway,
            var n when n?.Contains("SignalR", StringComparison.OrdinalIgnoreCase) == true => ServiceType.SignalR,
            _ => ServiceType.Api
        };

    private static readonly HashSet<string> NecessaryServiceKeywords =
        ["Identity", "Locations", "Notifications"];

    private static readonly HashSet<string> CommunicationKeywords =
        ["Chat", "Messaging", "SignalR"];

    private static List<Microservice> GetNecessaryServices(List<Microservice> services) =>
        [.. services.Where(s => NecessaryServiceKeywords.Any(k =>
            s.Name?.Contains(k, StringComparison.OrdinalIgnoreCase) == true))];

    public void SortStoppedServices(ListSortDirection nameDirection)
    {
        _stoppedServicesSource.SortDescriptions.Clear();
        _stoppedServicesSource.SortDescriptions.Add(
            new SortDescription(nameof(Microservice.IsInCollection), ListSortDirection.Descending));
        _stoppedServicesSource.SortDescriptions.Add(
            new SortDescription(nameof(Microservice.Name), nameDirection));
        _stoppedServicesSource.View.Refresh();
    }

    public void SortRunningServices(ListSortDirection nameDirection)
    {
        _runningServicesSource.SortDescriptions.Clear();
        _runningServicesSource.SortDescriptions.Add(
            new SortDescription(nameof(Microservice.IsInCollection), ListSortDirection.Descending));
        _runningServicesSource.SortDescriptions.Add(
            new SortDescription(nameof(Microservice.Name), nameDirection));
        _runningServicesSource.View.Refresh();
    }

    #endregion
}