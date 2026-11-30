using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Data.SqlClient;
using PathwayDevTool.Infrastructure;
using PathwayDevTool.Models;
using PathwayDevTool.Services.Detection;
using PathwayDevTool.Services.Logging;
using PathwayDevTool.Services.Processes;
using PathwayDevTool.Services.Testing;
using PathwayDevTool.Services.Ui;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;

namespace PathwayDevTool.ViewModels;

public partial class MainViewModel
{
    partial void OnSearchTextChanged(string value) => RefreshViews();

    public bool HasShownCollection => ShownCollectionServices.Count > 0;
    public bool HasShownOthers => ShownOtherServices.Count > 0;
    public bool HasShownServices => HasShownCollection || HasShownOthers;

    /// <summary>Header of the second section on the Services page; "Other" only makes sense next to a Collection section.</summary>
    public string ShownOthersTitle => HasShownCollection ? "OTHER SERVICES" : "SERVICES";

    public bool HasSearchText => !string.IsNullOrWhiteSpace(SearchText);
    public int TotalServicesCount => Services.Count;
    public bool HasAnyServices => Services.Count > 0;

    public string ShownEmptyText =>
        !IsLoaded ? "Load a solution folder to discover services."
        : !string.IsNullOrWhiteSpace(SearchText) ? $"No services match \u201c{SearchText}\u201d."
        : "This solution has no services under src/.";

    public string LoadActionText => IsLoaded ? "Unload solution" : "Load solution";

    #region Open log in a terminal

    /// <summary>
    /// Opens a terminal that follows a log file (PowerShell on Windows, the system terminal on Linux). It works
    /// for stopped services too: the log keeps the last output of a crash.
    /// </summary>
    private async Task OpenLogAsync(string title, string logPath)
    {
        try
        {
            await LogTerminal.OpenAsync(title, logPath);
        }
        catch (Exception ex)
        {
            await _dialog.ShowMessageAsync(ex.Message, "Open log", MessageIcon.Warning);
        }
    }

    private void OnProcessExited(Microservice svc) => RefreshViews();

    #endregion

    #region View refresh

    private void RefreshViews()
    {
        Dispatcher.UIThread.Post(() =>
        {
            var term = SearchText.Trim();

            bool Matches(Microservice svc) =>
                term.Length == 0
                || (svc.Name?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)
                || (svc.ProjectPath?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false);

            var visible = Services.Where(Matches).OrderBy(s => s.Name).ToList();

            // Every service has one card, running or not, so a card never leaves the page when its state changes.
            // Each section is A→Z until the user drags a card in it (ApplyOrder), then it follows the saved order, and
            // a service that is not in that order (new, or just moved into the section) comes after the listed ones.
            // The two sections are synced, not rebuilt: clearing them would reset the page's scroll position every
            // time a service starts, stops or is added to the collection.
            SyncList(ShownCollectionServices, ApplyOrder(visible.Where(s => s.IsInCollection), _itemOrder.Collection, s => s.Name));
            SyncList(ShownOtherServices, ApplyOrder(visible.Where(s => !s.IsInCollection), _itemOrder.Others, s => s.Name));

            RunningServicesCount = Services.Count(s => s.IsRunning);

            NotifyStateChanged();
        });
    }

    /// <summary>Makes <paramref name="target"/> equal to <paramref name="desired"/> with the fewest moves, keeping the items that stay.</summary>
    private static void SyncList(ObservableCollection<Microservice> target, List<Microservice> desired)
    {
        for (int i = target.Count - 1; i >= 0; i--)
            if (!desired.Contains(target[i])) target.RemoveAt(i);

        for (int i = 0; i < desired.Count; i++)
        {
            if (i < target.Count && ReferenceEquals(target[i], desired[i])) continue;
            int from = target.IndexOf(desired[i]);
            if (from >= 0) target.Move(from, i);
            else target.Insert(i, desired[i]);
        }
    }

    private void NotifyStateChanged()
    {
        OnPropertyChanged(nameof(HasShownServices));
        OnPropertyChanged(nameof(HasShownCollection));
        OnPropertyChanged(nameof(HasShownOthers));
        OnPropertyChanged(nameof(ShownOthersTitle));
        OnPropertyChanged(nameof(HasFrontendProjects));
        OnPropertyChanged(nameof(TotalServicesCount));
        OnPropertyChanged(nameof(RunningSummaryText));
        OnPropertyChanged(nameof(HasAnyServices));
        OnPropertyChanged(nameof(ShownEmptyText));
        OnPropertyChanged(nameof(PageSummaryText));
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
            NotifyRunCommandsChanged();
        }
        else if (e.PropertyName is nameof(Microservice.IsStarting) or nameof(Microservice.IsQueued))
        {
            // Starting and queued services count for "Stop all" and "Run collection".
            NotifyRunCommandsChanged();
        }
    }

    private void NotifyRunCommandsChanged()
    {
        StopAllCommand.NotifyCanExecuteChanged();
        RunCollectionCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void ClearSearch() => SearchText = string.Empty;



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
        NotifyRunCommandsChanged();
    }

    private async Task UnloadServicesAsync()
    {
        var running = Services.Where(s => s.IsRunning || s.IsStarting).ToList();
        if (running.Count != 0)
        {
            var confirmed = await _dialog.ConfirmAsync(
                $"There are {running.Count} service(s) still running or starting.\n\nDo you want to stop them and unload?",
                "Confirm Unload");
            if (!confirmed) return;
            foreach (var s in running) _processManager.Stop(s);
        }

        // A collection run still waiting for later groups must not start services of the solution being unloaded.
        ClearQueuedServices();

        foreach (var p in FrontendProjects.Where(p => p.IsBuilding).ToList())
            StopBuildFrontend(p);

        foreach (var p in FrontendProjects)
        {
            try { p.FileWatcher?.Dispose(); } catch { }
        }

        SelectedService = null;
        // Stops the test runs (queued and running) and empties the Tests page.
        ClearTestProjects();
        Services.Clear();
        CollectionServices.Clear();
        FrontendProjects.Clear();
        ShownCollectionServices.Clear();
        ShownOtherServices.Clear();
        RunningServicesCount = 0;
        SolutionPath = null;
        IsLoaded = false;
        LoadMenuText = "_Load Solution";
        NotifyStateChanged();
        NotifyRunCommandsChanged();
    }

    private async Task LoadServicesAsync()
    {
        try
        {
            SelectedService = null;
            Services.Clear();

            var (detected, testProjects) = await Task.Run(() =>
            {
                var groups = _detector.Detect(SolutionPath!);
                // Read every launchSettings.json here, off the UI thread: the loop below then finds the ports cached.
                foreach (var project in groups.SelectMany(g => g.Projects ?? []))
                    ProcessManager.GetPortFromLaunchSettings(project.ProjectPath);
                // The test projects, the service each one tests, and their saved test cases (Tests page).
                var tests = TestProjectDetector.Detect(SolutionPath!, [.. groups.SelectMany(g => g.Projects ?? [])]);
                foreach (var test in tests)
                {
                    if (TestCaseStore.Load(test.Key, test.Name) is { } cases) test.SetCases(cases);
                }
                return (groups, tests);
            });
            var allServices = detected.SelectMany(g => g.Projects ?? []).ToList();
            foreach (var svc in allServices)
            {
                svc.IsRunning = false;
                svc.ProcessId = 0;
                svc.ConfiguredPort = ProcessManager.GetPortFromLaunchSettings(svc.ProjectPath);
                svc.StartGroupText = GetStartGroupText(svc.Name);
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

            ShowTestProjects(testProjects);

            var frontendProjects = await Task.Run(() => FrontendDetector.DetectFrontendProjects(SolutionPath!));
            FrontendProjects.Clear();
            // Detection order until the user drags a card; a project that is not in the saved order comes last.
            foreach (var fp in ApplyOrder(frontendProjects, _itemOrder.Frontend, p => p.Name))
            {
                fp.RelativeProjectPath = SolutionPath is { Length: > 0 } root
                                         && !string.IsNullOrEmpty(fp.ProjectPath)
                    ? Path.GetRelativePath(root, fp.ProjectPath)
                    : fp.ProjectPath;
                RestoreModuleChoice(fp);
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

            _ = CheckRunningServicesAsync();
            await WarnAboutDuplicatePortsAsync();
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

    /// <summary>
    /// Adopts services that already listen on their configured port (started before the tool, or by a
    /// previous session) so they can be stopped and monitored. The owner comes from the listening-socket
    /// table only: guessing a process by name could attach a service to an unrelated process, and Stop
    /// would then kill that process tree.
    /// </summary>
    private async Task CheckRunningServicesAsync()
    {
        try
        {
            // Snapshot on the UI thread; the lookups run on the thread pool.
            var candidates = Services
                .Where(s => !s.IsRunning && !s.IsStarting)
                .Select(s => (Service: s, s.ConfiguredPort, RunId: s.CurrentRunId))
                .ToList();

            var detected = await Task.Run(() =>
            {
                var ports = PortOwner.GetListeningPorts();
                var found = new List<(Microservice Service, int Port, int RunId, Process Process, int Pid)>();

                foreach (var (service, port, runId) in candidates)
                {
                    if (!ports.TryGetValue(port, out var pid)) continue;

                    try
                    {
                        var process = Process.GetProcessById(pid);
                        if (!process.HasExited)
                            found.Add((service, port, runId, process, pid));
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[CheckRunning] {service.Name}: {ex.Message}");
                    }
                }
                return found;
            });

            // Back on the UI thread: service state is only touched here.
            foreach (var (service, port, runId, process, pid) in detected)
            {
                // The user may have started or stopped it while the lookup ran.
                if (service.IsRunning || service.IsStarting || service.CurrentRunId != runId) continue;

                try
                {
                    _processManager.AppendNote(service,
                        $"[Service detected running on port {port}; its output is not captured because this tool did not start it]");
                    _processManager.AttachExitHandlerToExistingProcess(process, service);
                    service.Process = process;
                    service.ProcessId = pid;
                    service.Port = port;
                    service.IsRunning = true;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[CheckRunning] {service.Name}: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[CheckRunning] {ex.Message}");
        }

        RefreshViews();
    }

    /// <summary>Two services on one port cannot run together, and a duplicate would be adopted as "running" by the other.</summary>
    private async Task WarnAboutDuplicatePortsAsync()
    {
        var duplicates = Services
            .GroupBy(s => s.ConfiguredPort)
            .Where(g => g.Count() > 1)
            .ToList();
        if (duplicates.Count == 0) return;

        var lines = duplicates.Select(g => $"• Port {g.Key}: {string.Join(", ", g.Select(s => s.Name))}");
        await _dialog.ShowMessageAsync(
            "Some services share a port and cannot run at the same time:\n\n"
            + string.Join('\n', lines)
            + "\n\nPorts come from Properties/launchSettings.json (sslPort, or the https applicationUrl); a service without one defaults to 5000.",
            "Duplicate ports", MessageIcon.Warning);
    }

    #endregion

    #region Run / Stop Services

    /// <summary>The one place that starts a service, so every entry point honors Hot reload and Expose Process ID.</summary>
    private Task<StartResult> StartServiceAsync(Microservice svc)
        => _processManager.RunServiceAsync(svc, CheckSqlServerHealthAsync, ApplyHotReload, ExposeProcessId);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ToggleAsync(Microservice svc)
    {
        if (svc.IsQueued)
        {
            // Waiting for its group in a running collection: Cancel only removes it from that run; the group
            // loop skips a service that is no longer queued. Nothing was started, so there is nothing to stop.
            svc.IsQueued = false;
        }
        else if (svc.IsRunning || svc.IsStarting)
        {
            // While starting, the button reads "Cancel" and ends the start.
            _processManager.Stop(svc);
        }
        else
        {
            var result = await StartServiceAsync(svc);
            if (!result.Success && !result.Cancelled)
            {
                await _dialog.ShowMessageAsync(
                    result.Reason ?? $"Service '{svc.Name}' failed to start.",
                    "Service Start Failed", MessageIcon.Warning);
            }
        }
        RefreshViews();
    }

    public void Cleanup()
    {
        // On Windows the job object would end a test run anyway; on Linux this is what stops it on a normal close.
        StopAllTestRuns();
        ClearQueuedServices();
        _processManager.StopAll(Services);
        _processManager.CloseLogs();
        _systemTimer?.Stop();
        _outputTimer?.Stop();
        // A reading still on its way back from the thread pool must not be applied to a view model that is closing.
        _monitoringStopped = true;

        foreach (var p in FrontendProjects)
            try { p.FileWatcher?.Dispose(); } catch { }

        _sysMonitor.Dispose();
    }

    #endregion

    /// <summary>
    /// Stops every service that is running or still starting, not only the ones in the collection, and
    /// drops the ones still queued in a running collection (the remaining groups then start nothing).
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanStopAll))]
    private void StopAll()
    {
        ClearQueuedServices();
        foreach (var s in Services.Where(s => s.IsRunning || s.IsStarting).ToList())
            _processManager.Stop(s);
        RefreshViews();
    }

    private bool CanStopAll() => Services.Any(s => s.IsRunning || s.IsStarting || s.IsQueued);

    private void ClearQueuedServices()
    {
        foreach (var s in Services.Where(s => s.IsQueued).ToList())
            s.IsQueued = false;
    }

    #region SQL Health Check

    /// <summary>
    /// Opens the same connection string the service is started with (see <see cref="ConnectionStringResolver"/>),
    /// so a passing check means the service can really connect. It reads the project's source settings, not the
    /// build output, so it also works for a service that has never been built.
    /// </summary>
    private static async Task CheckSqlServerHealthAsync(Microservice? svc, CancellationToken token)
    {
        if (svc == null || string.IsNullOrEmpty(svc.ProjectPath))
            throw new InvalidOperationException("Service not valid for SQL health check.");

        var connectionString = ConnectionStringResolver.Resolve(svc.ProjectPath)
            ?? throw new InvalidOperationException(
                "ConnectionStrings:DefaultConnection not found in appsettings.Development.json or appsettings.json.");

        await using var conn = new SqlConnection(connectionString);
        try
        {
            await conn.OpenAsync(token);
        }
        catch (SqlException ex) when (!OperatingSystem.IsWindows() && UsesWindowsAuthentication(connectionString))
        {
            // The resolver only forces Integrated Security on Windows; elsewhere it is left as written, and there it needs
            // Kerberos. The raw error ("Cannot authenticate using Kerberos...") does not say what to change.
            throw new InvalidOperationException(
                ex.Message + "\n\nThis connection string uses Windows authentication (Integrated Security), which on Linux needs a "
                + "Kerberos ticket. Put a SQL login (User ID / Password) in the project's appsettings.Development.json instead.", ex);
        }
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1";
        await cmd.ExecuteScalarAsync(token);
    }

    private static bool UsesWindowsAuthentication(string connectionString)
        => System.Text.RegularExpressions.Regex.IsMatch(
            connectionString,
            @"Integrated Security\s*=\s*(true|sspi|yes)|Trusted_Connection\s*=\s*(true|yes)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    #endregion

    #region Open Web

    [RelayCommand]
    private async Task OpenWebAsync(Microservice? service)
    {
        // ProcessId is only filled when "Expose Process ID" is on, so the running state decides, not the PID.
        if (service == null || !service.IsRunning)
        {
            await _dialog.ShowMessageAsync("Service is not running.", "Error", MessageIcon.Error);
            return;
        }

        var url = ServiceUrl(service);

        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            await _dialog.ShowMessageAsync($"Could not open {url}:\n\n{ex.Message}", "Open in browser", MessageIcon.Error);
        }
    }

    /// <summary>
    /// The page "Open in browser" opens: the site of a Web app or the gateway, the swagger page of an API. Uses the port the
    /// service listens on while it runs, otherwise the one from launchSettings.json (shown in the inspector while stopped).
    /// </summary>
    internal static string ServiceUrl(Microservice service)
    {
        var p = service.DisplayPort;
        return CheckType(service) switch
        {
            ServiceType.Api or ServiceType.SignalR => $"https://localhost:{p}/swagger/index.html",
            _ => $"https://localhost:{p}"
        };
    }

    #endregion

    #region Show Console Commands

    // The terminal shows the latest run only (see LogTerminal): the one in progress for a running or starting
    // service (Running view), the most recent finished one for a stopped service (Services view). The title says which.
    [RelayCommand]
    private Task OpenServiceLog(Microservice? s)
        => s == null
            ? Task.CompletedTask
            : OpenLogAsync(
                $"{s.Name} log ({(s.IsRunning || s.IsStarting ? "current run" : "last run")})",
                LogFiles.PathForService(s.Name));

    [RelayCommand]
    private Task OpenFrontendLog(FrontendProject? p)
        => p == null
            ? Task.CompletedTask
            : OpenLogAsync(
                $"{p.Name} build log ({(p.IsBuilding ? "current build" : "last build")})",
                LogFiles.PathForFrontend(p.Name));

    #endregion
}
