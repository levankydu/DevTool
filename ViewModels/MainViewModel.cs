using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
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
using System.Windows.Data;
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

    public ObservableCollection<Microservice> Services { get; } = [];

    private readonly CollectionViewSource _runningServicesSource;
    private readonly CollectionViewSource _stoppedServicesSource;

    public ICollectionView RunningServicesView => _runningServicesSource.View;
    public ICollectionView StoppedServicesView => _stoppedServicesSource.View;

    public ICommand ShowConsoleCommand { get; }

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

        Services.Clear();
        CollectionServices.Clear();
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