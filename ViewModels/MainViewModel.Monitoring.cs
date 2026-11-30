using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using PathwayDevTool.Infrastructure;
using PathwayDevTool.Models;
using System.Diagnostics;

namespace PathwayDevTool.ViewModels;

public partial class MainViewModel
{
    // ----- System monitor -----

    /// <summary>Services CPU: the running services' CPU, their dotnet run / dotnet watch processes (with the build of a
    /// starting service) and, while a service builds, the shared .NET build servers (this tool itself is not counted).</summary>
    [ObservableProperty]
    private double cpuUsage;

    /// <summary>Services RAM in MB: the private working sets of the running services and their dotnet run / dotnet watch
    /// processes (the shared build servers and this tool are not counted).</summary>
    [ObservableProperty]
    private double ramUsage;

    [ObservableProperty]
    private string ramUsageText = "0 MB";

    /// <summary>Tooltip of Services CPU: what is measured, and this tool's own CPU (not counted).</summary>
    [ObservableProperty]
    private string servicesCpuDetail = "";

    /// <summary>Tooltip of Services RAM: what is measured, and this tool's own memory (not counted).</summary>
    [ObservableProperty]
    private string servicesRamDetail = "";

    [ObservableProperty]
    private double systemCpuUsage;

    /// <summary>Share of the machine's physical memory in use (0-100), shown like System CPU.</summary>
    [ObservableProperty]
    private double systemRamUsage;

    /// <summary>Tooltip of the System RAM card: used / total / available in GB.</summary>
    [ObservableProperty]
    private string systemRamDetail = "";

    /// <summary>Running services in the whole solution (search ignored), for the status bar.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RunningSummaryText))]
    [NotifyPropertyChangedFor(nameof(HasRunningServices))]
    private int runningServicesCount;

    /// <summary>Tooltip of the running count in the status bar.</summary>
    public string RunningSummaryText => $"{RunningServicesCount} of {TotalServicesCount} services running";

    /// <summary>The status bar's dot is green while any service runs.</summary>
    public bool HasRunningServices => RunningServicesCount > 0;

    partial void OnRunningServicesCountChanged(int value) => UpdateStatusBar();

    // ----- Status bar: the counter of the page shown -----
    // Services, Frontend = its builds, Tests = its dotnet test / build processes; none on Remote and Settings (the user had it
    // removed there: they have nothing of their own to count). Set by UpdateStatusBar from the totals of the last monitor tick
    // and the page's state.

    /// <summary>False on Remote and Settings: the status bar then shows only the machine's CPU / RAM.</summary>
    [ObservableProperty] private bool hasStatusCounter = true;
    [ObservableProperty] private string statusActivityText = "0 running";
    [ObservableProperty] private string statusActivityDetail = "";
    /// <summary>The activity dot: green while a service runs (Services scope).</summary>
    [ObservableProperty] private bool statusActivityOk;
    /// <summary>The activity dot: amber while a build or a test job runs (Frontend / Tests scope).</summary>
    [ObservableProperty] private bool statusActivityBusy;
    [ObservableProperty] private string statusCpuLabel = "Services CPU";
    [ObservableProperty] private string statusCpuText = "0.0%";
    [ObservableProperty] private string statusCpuDetail = "";
    [ObservableProperty] private string statusRamText = "0 MB";
    [ObservableProperty] private string statusRamDetail = "";

    // Totals of the last tick for the frontend builds and the test jobs (the services' are CpuUsage / RamUsage).
    private double _buildsCpu, _testsCpu;
    private long _buildsRamBytes, _testsRamBytes;
    private int _measuredBuilds, _measuredTestProcesses;
    // The shared .NET build servers read during a test job: their CPU is inside _testsCpu, their memory is only reported.
    private long _buildServersRamBytes;
    private int _buildServerCount;

    /// <summary>The root process of every frontend build step running now (npm install, then the build), by PID. Recorded when
    /// the step starts and removed when it ends, never read from <c>FrontendProject.BuildProcess</c>: that keeps pointing at the
    /// disposed npm install process until the build process replaces it. UI thread only.</summary>
    private readonly HashSet<int> _buildProcessIds = [];

    /// <summary>The root process of every <c>dotnet test</c> / <c>dotnet build</c> of a test job running now. Find tests runs
    /// several at once, so it is concurrent; written by <c>RunDotnetTestAsync</c>, read by the monitor tick.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, byte> _testProcessIds = new();

    #region System Monitoring

    private const double BytesPerMb = 1024.0 * 1024.0;

    private DispatcherTimer? _systemTimer;

    /// <summary>The previous reading of every measured process, keyed by PID (checked against its creation stamp).</summary>
    private readonly Dictionary<int, CpuBaseline> _cpuBaselines = new();
    private readonly record struct CpuBaseline(long CreationTime, long CpuTime, long Timestamp);

    // When the previous tick ran: on the Stopwatch clock (intervals) and on the process-creation clock (to recognise a
    // process that started since then, whose whole CPU time falls in this interval).
    private long _lastTickTimestamp;
    private long _lastTickCreationClock = long.MaxValue;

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

    /// <summary>Whose process tree a target is: a running service (Services page), a frontend build (Frontend page) or a test
    /// job (Tests page). <c>ServiceHost</c>: the <c>dotnet run</c> / <c>dotnet watch</c> process the tool started for a running
    /// or starting service, with what it started (its build), minus the service's own tree; it adds to the Services total
    /// only, never to the service's card. <c>BuildServer</c>: one shared .NET build server (MSBuild server / node, compiler
    /// server), read while a service or a test job builds; its CPU goes to the page whose build is running (both when both
    /// are), its memory only into the tooltips.</summary>
    private enum MetricsGroup { Service, Build, Test, ServiceHost, BuildServer }

    /// <summary>One process tree to measure: its root and, for a service, the service it belongs to.</summary>
    private readonly record struct MetricsTarget(MetricsGroup Group, Microservice? Service, int ProcessId);

    /// <summary>What <see cref="ReadMetrics"/> read for one <see cref="MetricsTarget"/> (the root first in <c>Tree</c>).</summary>
    private readonly record struct TargetReading(
        MetricsTarget Target, ProcessUsage.Status Status, List<(int Pid, ProcessUsage.Sample Sample)> Tree);

    /// <summary>The raw readings of one monitor tick. The two flags say, as of the start of the tick, whose build the shared
    /// build servers were doing: a service's (starting or hot reload) and / or a test job's.</summary>
    private sealed record MetricsReading(
        long Timestamp, long CreationClock, List<TargetReading> Targets, bool HasSelf, ProcessUsage.Sample Self,
        bool ServersForServices, bool ServersForTests);

    // UI thread only. While a reading is in flight the next tick waits for it instead of starting a second one.
    private bool _metricsReadingInFlight;
    private bool _monitoringStopped;

    /// <summary>
    /// Every 2 s: CPU and RAM of each running service, measured on its process (the port listener, i.e. the real app,
    /// not the dotnet run / dotnet watch host) plus every process it started. CPU is the share of all logical processors
    /// over the interval, from two readings of the processes' user + kernel time; RAM is the private working set (Task
    /// Manager's "Memory" column). The totals add the services up; this tool's own usage is only shown in the tooltips.
    /// The frontend builds and the test jobs are measured the same way (their root process plus every process it started)
    /// into totals of their own, which the status bar shows on the Frontend and the Tests page.
    /// <para>
    /// A tick has three steps. On the UI thread it notes which process each running service is measured on. Those
    /// processes are read on a thread-pool thread (<see cref="ReadMetrics"/>): the snapshot of every process's parent
    /// alone takes about 25 ms, which used to stall the UI every 2 s. The figures are applied back on the UI thread
    /// (<see cref="ApplyMetrics"/>), skipping a service that stopped or changed process in between.
    /// </para>
    /// </summary>
    private void UpdateServiceMetrics(object? sender, EventArgs e)
    {
        try
        {
            if (_metricsReadingInFlight || _monitoringStopped) return;

            var targets = new List<MetricsTarget>();
            foreach (var service in Services.Where(s => s.IsRunning).ToList())
            {
                // ProcessId is only set when "Expose Process ID" is on (or the service was detected already running),
                // so fall back to the port listener resolved for monitoring.
                int pid = MonitoredProcessId(service);
                if (pid <= 0)
                {
                    service.HasCpuSample = false;
                    QueueMetricsProcessIdLookup(service);
                    continue;
                }
                targets.Add(new MetricsTarget(MetricsGroup.Service, service, pid));
            }
            foreach (int pid in _buildProcessIds)
                targets.Add(new MetricsTarget(MetricsGroup.Build, null, pid));
            foreach (int pid in _testProcessIds.Keys)
                targets.Add(new MetricsTarget(MetricsGroup.Test, null, pid));
            // After every service tree: a host's tree holds its service's, which is skipped there (counted once).
            foreach (var service in Services.Where(s => s.IsRunning || s.IsStarting).ToList())
            {
                int hostPid = HostProcessId(service);
                if (hostPid > 0 && hostPid != MonitoredProcessId(service))
                    targets.Add(new MetricsTarget(MetricsGroup.ServiceHost, service, hostPid));
            }

            // A build of a starting service (dotnet run / watch) or of a test job runs in the shared .NET build servers, outside
            // its own tree: read them too while one runs.
            bool serversForServices = Services.Any(s => s.IsStartingUp);
            bool serversForTests = !_testProcessIds.IsEmpty;

            if (targets.Count == 0)
            {
                // No process tree to walk: reading this tool alone takes microseconds, so it stays on this thread.
                ApplyMetrics(ReadMetrics(targets, false, false));
                return;
            }

            _metricsReadingInFlight = true;
            _ = ReadAndApplyMetricsAsync(targets, serversForServices, serversForTests);
        }
        catch (Exception ex) { Debug.WriteLine($"[Monitor] UpdateMetrics: {ex.Message}"); }
    }

    /// <summary>The PID of the <c>dotnet run</c> / <c>dotnet watch</c> process the tool started for <paramref name="service"/>
    /// (for an adopted service, the adopted process), or 0 when it has exited or cannot be read.</summary>
    private static int HostProcessId(Microservice service)
    {
        try
        {
            var process = service.Process;
            return process is null || process.HasExited ? 0 : process.Id;
        }
        catch (Exception)
        {
            return 0; // disposed, or another user's process
        }
    }

    private async Task ReadAndApplyMetricsAsync(List<MetricsTarget> targets, bool serversForServices, bool serversForTests)
    {
        try
        {
            var reading = await Task.Run(() => ReadMetrics(targets, serversForServices, serversForTests));
            if (!_monitoringStopped)
                ApplyMetrics(reading);
        }
        catch (Exception ex) { Debug.WriteLine($"[Monitor] UpdateMetrics: {ex.Message}"); }
        finally
        {
            _metricsReadingInFlight = false;
        }
    }

    /// <summary>
    /// Reads the processes of one tick. It touches no view-model state (the services are only carried along to
    /// <see cref="ApplyMetrics"/>), so it can run on any thread. While a service or a test job builds the shared .NET build
    /// servers are read too, after the trees (<see cref="ProcessUsage.FindBuildServers"/>; read only, never acted on).
    /// </summary>
    private static MetricsReading ReadMetrics(List<MetricsTarget> targets, bool serversForServices, bool serversForTests)
    {
        bool includeBuildServers = serversForServices || serversForTests;
        long now = Stopwatch.GetTimestamp();
        long creationClockNow = ProcessUsage.CreationClockNow();

        var snapshot = targets.Count > 0 ? ProcessUsage.SnapshotProcesses() : new ProcessUsage.Snapshot();
        var readings = new List<TargetReading>(targets.Count);
        foreach (var target in targets)
        {
            var tree = new List<(int Pid, ProcessUsage.Sample Sample)>();
            var status = ProcessUsage.SampleTree(target.ProcessId, snapshot, tree);
            readings.Add(new TargetReading(target, status, tree));
        }

        if (includeBuildServers)
        {
            foreach (int pid in ProcessUsage.FindBuildServers(snapshot))
            {
                if (ProcessUsage.TrySample(pid, out var sample) != ProcessUsage.Status.Ok) continue;
                readings.Add(new TargetReading(new MetricsTarget(MetricsGroup.BuildServer, null, pid), ProcessUsage.Status.Ok,
                    [(pid, sample)]));
            }
        }

        // This tool, for the tooltips only.
        bool hasSelf = ProcessUsage.TrySample(Environment.ProcessId, out var self) == ProcessUsage.Status.Ok;
        return new MetricsReading(now, creationClockNow, readings, hasSelf, self, serversForServices, serversForTests);
    }

    /// <summary>CPU (share of all logical processors, null until the root has two readings) and private bytes of one tree;
    /// every PID of it is added to <paramref name="measured"/> so its CPU baseline is kept for the next tick. With
    /// <paramref name="skipMeasured"/> a PID already measured in this tick (inside another tree) is left out, so nothing is
    /// counted twice and no baseline is read twice.</summary>
    private (double Cpu, bool RootHasCpu, long RamBytes) SumTree(
        int rootPid, List<(int Pid, ProcessUsage.Sample Sample)> tree, long now, HashSet<int> measured, bool skipMeasured = false)
    {
        double cpu = 0;
        long ramBytes = 0;
        bool rootHasCpu = false;
        foreach (var (p, sample) in tree)
        {
            if (!measured.Add(p) && skipMeasured) continue;
            ramBytes += sample.PrivateBytes;
            if (CpuShare(p, sample, now) is double share)
            {
                cpu += share;
                if (p == rootPid) rootHasCpu = true;
            }
        }
        return (cpu, rootHasCpu, ramBytes);
    }

    /// <summary>Puts the readings of one tick on the services and the totals. UI thread only.</summary>
    private void ApplyMetrics(MetricsReading reading)
    {
        try
        {
            long now = reading.Timestamp;
            var measured = new HashSet<int>();
            double totalCpu = 0;
            long totalRamBytes = 0;
            int measuredServices = 0;
            double buildsCpu = 0, testsCpu = 0;
            long buildsRamBytes = 0, testsRamBytes = 0, buildServersRamBytes = 0;
            int measuredBuilds = 0, measuredTestProcesses = 0, buildServerCount = 0, measuredHosts = 0;

            foreach (var (target, status, tree) in reading.Targets)
            {
                if (target.Group == MetricsGroup.BuildServer)
                {
                    // Read after every tree: a server a service's or a test job's first build started is already counted there.
                    if (measured.Contains(target.ProcessId)) continue;
                    var (serverCpu, _, serverRam) = SumTree(target.ProcessId, tree, now, measured);
                    if (reading.ServersForTests) testsCpu += serverCpu;
                    if (reading.ServersForServices) totalCpu += serverCpu;
                    buildServersRamBytes += serverRam;
                    buildServerCount++;
                    continue;
                }

                if (target.Group == MetricsGroup.ServiceHost)
                {
                    // The dotnet run / watch process of a service (and its build while it starts). Its service's own tree is
                    // inside it and was measured above, so it is skipped here: the card's figure stays the app's alone.
                    if (status != ProcessUsage.Status.Ok) continue;
                    var (hostCpu, _, hostRam) = SumTree(target.ProcessId, tree, now, measured, skipMeasured: true);
                    totalCpu += hostCpu;
                    totalRamBytes += hostRam;
                    measuredHosts++;
                    continue;
                }

                if (target.Group != MetricsGroup.Service)
                {
                    // A build or test process that ended while the tick ran is simply gone: nothing to put back.
                    if (status != ProcessUsage.Status.Ok) continue;
                    var (groupCpu, _, groupRam) = SumTree(target.ProcessId, tree, now, measured);
                    if (target.Group == MetricsGroup.Build)
                    {
                        buildsCpu += groupCpu; buildsRamBytes += groupRam; measuredBuilds++;
                    }
                    else
                    {
                        testsCpu += groupCpu; testsRamBytes += groupRam; measuredTestProcesses++;
                    }
                    continue;
                }

                var service = target.Service!;
                int pid = target.ProcessId;
                // While the processes were being read the service stopped, or its process was replaced (a hot-reload
                // restart, a listener lookup that just answered): this is a reading of a process it is no longer
                // measured on, and the next tick reads the right one.
                if (!service.IsRunning || MonitoredProcessId(service) != pid) continue;

                if (status == ProcessUsage.Status.NotFound)
                {
                    service.HasCpuSample = false;
                    service.CpuUsage = 0;
                    service.RamUsageMB = 0;

                    if (service.IsWatchManaged || service.ProcessId == 0)
                    {
                        // The watcher restarted the app, so the old listener is gone but the service is not:
                        // forget the stale ids and look the new listener up again on the next tick.
                        service.MetricsProcessId = 0;
                        if (service.IsWatchManaged)
                            service.ProcessId = 0;
                    }
                    else
                    {
                        service.IsRunning = false;
                        service.ProcessId = 0;
                    }
                    continue;
                }
                if (status != ProcessUsage.Status.Ok)
                {
                    // Could not be read this time (access): keep the last figures rather than show a wrong one.
                    continue;
                }

                var (cpu, rootHasCpu, ramBytes) = SumTree(pid, tree, now, measured);

                service.RamUsageMB = Math.Round(ramBytes / BytesPerMb, 1);
                service.CpuUsage = Math.Round(Math.Min(100, cpu), 1);
                service.HasCpuSample = rootHasCpu;
                totalRamBytes += ramBytes;
                if (rootHasCpu) totalCpu += cpu;
                measuredServices++;
            }

            // This tool, for the tooltips only.
            int self = Environment.ProcessId;
            double? selfCpu = null;
            long selfRamBytes = 0;
            if (reading.HasSelf)
            {
                measured.Add(self);
                selfCpu = CpuShare(self, reading.Self, now);
                selfRamBytes = reading.Self.PrivateBytes;
            }

            foreach (int gone in _cpuBaselines.Keys.Where(k => !measured.Contains(k)).ToList())
                _cpuBaselines.Remove(gone);
            _lastTickTimestamp = now;
            _lastTickCreationClock = reading.CreationClock;

            CpuUsage = Math.Round(Math.Min(100, totalCpu), 1);
            RamUsage = Math.Round(totalRamBytes / BytesPerMb, 1);
            RamUsageText = $"{totalRamBytes / BytesPerMb:F0} MB";

            string scope = measuredServices == 1 ? "1 running service" : $"{measuredServices} running services";
            string memoryKind = ProcessUsage.HasPrivateWorkingSet ? "Private working set (Task Manager's Memory column)" : "Working set";
            string hosts = measuredHosts == 1 ? "1 dotnet run / dotnet watch process" : $"{measuredHosts} dotnet run / dotnet watch processes";
            bool serversCounted = reading.ServersForServices && buildServerCount > 0;
            ServicesCpuDetail = $"Services CPU {CpuUsage:F1}%: {scope} and their child processes, plus {hosts} (the build of a "
                + "starting service runs there)"
                + (serversCounted
                    ? $" and the shared .NET build servers while a service builds ({buildServerCount} processes; they also serve "
                      + "any other build running at the same time, so this part is an approximation)"
                    : "")
                + $", as a share of all {ProcessUsage.LogicalProcessorCount} logical processors over the last 2 s. The CPU of "
                + "a service's card is its app alone."
                + (selfCpu is double c ? $" This tool: {c:F1}%, not counted." : "");
            ServicesRamDetail = $"Services RAM {RamUsageText}: {memoryKind} of {scope}, their child processes and {hosts}."
                + (serversCounted
                    ? $" The shared .NET build servers hold {buildServersRamBytes / BytesPerMb:F0} MB, not counted: they stay "
                      + "after the build and serve every build."
                    : "")
                + (selfRamBytes > 0 ? $" This tool: {selfRamBytes / BytesPerMb:F0} MB, not counted." : "");

            _buildsCpu = Math.Round(Math.Min(100, buildsCpu), 1);
            _buildsRamBytes = buildsRamBytes;
            _measuredBuilds = measuredBuilds;
            _testsCpu = Math.Round(Math.Min(100, testsCpu), 1);
            _testsRamBytes = testsRamBytes;
            _measuredTestProcesses = measuredTestProcesses;
            _buildServersRamBytes = buildServersRamBytes;
            _buildServerCount = buildServerCount;
            UpdateStatusBar();

            SystemCpuUsage = Math.Round(_sysMonitor.GetSystemCpuPercent(), 1);
            var availMb = _sysMonitor.GetAvailableRamMb();
            var totalMb = _sysMonitor.GetTotalRamMb();
            if (availMb <= 0 || totalMb <= 0)
            {
                // The monitor reports 0 when the memory lookup fails; "all of it used" would be a wrong reading.
                SystemRamUsage = 0;
                SystemRamDetail = "Memory info unavailable";
            }
            else
            {
                var usedMb = Math.Max(0, totalMb - availMb);
                SystemRamUsage = Math.Round(Math.Min(100, usedMb / totalMb * 100.0), 1);
                SystemRamDetail = $"{usedMb / 1024.0:F1} GB used of {totalMb / 1024.0:F0} GB ({availMb / 1024.0:F1} GB available)";
            }
        }
        catch (Exception ex) { Debug.WriteLine($"[Monitor] UpdateMetrics: {ex.Message}"); }
    }

    /// <summary>
    /// Puts the counter of the page shown in the status bar (user request 2026-11-30: "each view has its own counter, not a
    /// hard-coded one"). Frontend: the running builds (npm, node, Vite and their children); Tests: the dotnet test / dotnet
    /// build processes of the test jobs (with their test hosts) and the shared build servers while one runs; Services: the
    /// running services, their dotnet run / watch processes and the shared build servers while one builds; Remote and
    /// Settings: none (<see cref="HasStatusCounter"/> false).
    /// Called at the end of every monitor tick and when the page or a page's activity changes, so the label and the activity
    /// count switch at once; the figures are those of the last tick. UI thread only.
    /// </summary>
    private void UpdateStatusBar()
    {
        string cpuScope = $"as a share of all {ProcessUsage.LogicalProcessorCount} logical processors over the last 2 s";
        string memoryKind = ProcessUsage.HasPrivateWorkingSet ? "Private working set (Task Manager's Memory column)" : "Working set";

        HasStatusCounter = !IsRemotePage && !IsSettingsPage;
        if (!HasStatusCounter) return;

        if (IsFrontendPage)
        {
            var building = FrontendProjects.Where(p => p.IsBuilding).Select(p => p.Name ?? "?").ToList();
            bool any = building.Count > 0;
            double cpu = any ? _buildsCpu : 0;
            long ram = any ? _buildsRamBytes : 0;
            StatusActivityText = $"{building.Count} building";
            StatusActivityDetail = any ? $"Building: {string.Join(", ", building)}" : "No frontend build is running.";
            StatusActivityOk = false;
            StatusActivityBusy = any;
            StatusCpuLabel = "Builds CPU";
            StatusCpuText = $"{cpu:F1}%";
            StatusRamText = $"{ram / BytesPerMb:F0} MB";
            StatusCpuDetail = any
                ? $"Builds CPU {cpu:F1}%: the frontend builds (npm, node, Vite) and their child processes, {cpuScope}."
                : "Builds CPU: no frontend build is running.";
            StatusRamDetail = any
                ? $"Builds RAM {ram / BytesPerMb:F0} MB: {memoryKind} of the frontend builds and their child processes."
                : "Builds RAM: no frontend build is running.";
        }
        else if (IsTestsPage)
        {
            int active = TestProjects.Count(p => p.IsActive);
            int queued = TestProjects.Count(p => p.IsQueued);
            bool any = _testProcessIds.Count > 0 || active > 0;
            double cpu = any ? _testsCpu : 0;
            long ram = any ? _testsRamBytes : 0;
            StatusActivityText = $"{active} running";
            StatusActivityDetail = active + queued == 0
                ? "No test job is running."
                : $"{Plural(active, "test project")} running or finding tests, {queued} queued";
            StatusActivityOk = false;
            StatusActivityBusy = active + queued > 0;
            StatusCpuLabel = "Tests CPU";
            StatusCpuText = $"{cpu:F1}%";
            StatusRamText = $"{ram / BytesPerMb:F0} MB";
            string servers = _buildServerCount == 1 ? "1 process" : $"{_buildServerCount} processes";
            StatusCpuDetail = any
                ? $"Tests CPU {cpu:F1}%: the dotnet test / dotnet build processes of the test jobs and their child processes "
                  + "(test hosts), plus the shared .NET build servers that do their build (MSBuild server and nodes, compiler "
                  + $"server: {servers}), {cpuScope}. The build servers also serve any other build running at the same time "
                  + "(a service starting, a build in a terminal or an IDE other than Visual Studio), so this is an approximation."
                : "Tests CPU: no test job is running.";
            StatusRamDetail = any
                ? $"Tests RAM {ram / BytesPerMb:F0} MB: {memoryKind} of the test jobs' processes and their child processes. "
                  + $"The shared .NET build servers hold {_buildServersRamBytes / BytesPerMb:F0} MB, not counted: they stay "
                  + "after the job and serve every build."
                : "Tests RAM: no test job is running.";
        }
        else
        {
            StatusActivityText = $"{RunningServicesCount} running";
            StatusActivityDetail = RunningSummaryText;
            StatusActivityOk = RunningServicesCount > 0;
            StatusActivityBusy = false;
            StatusCpuLabel = "Services CPU";
            StatusCpuText = $"{CpuUsage:F1}%";
            StatusRamText = RamUsageText;
            StatusCpuDetail = ServicesCpuDetail.Length > 0 ? ServicesCpuDetail : "Services CPU: no service is running.";
            StatusRamDetail = ServicesRamDetail.Length > 0 ? ServicesRamDetail : "Services RAM: no service is running.";
        }
    }

    /// <summary>
    /// CPU of one process since its previous reading, as a percentage of all logical processors, and records this
    /// reading as the next baseline. Null when there is nothing to compare with yet. A process that started after the
    /// previous tick gets all of its CPU time (it all falls in this interval); a reused PID (other creation stamp)
    /// starts over.
    /// </summary>
    private double? CpuShare(int pid, ProcessUsage.Sample sample, long now)
    {
        double? share = null;
        long since = 0;
        long cpuDelta = 0;

        if (_cpuBaselines.TryGetValue(pid, out var baseline) && baseline.CreationTime == sample.CreationTime)
        {
            since = baseline.Timestamp;
            cpuDelta = sample.CpuTime - baseline.CpuTime;
        }
        else if (_lastTickTimestamp > 0 && sample.CreationTime > _lastTickCreationClock)
        {
            since = _lastTickTimestamp;
            cpuDelta = sample.CpuTime;
        }

        if (since > 0)
        {
            double elapsed100ns = (now - since) * (10_000_000.0 / Stopwatch.Frequency);
            if (elapsed100ns > 0)
                share = Math.Clamp(cpuDelta / elapsed100ns / ProcessUsage.LogicalProcessorCount * 100.0, 0, 100);
        }

        _cpuBaselines[pid] = new CpuBaseline(sample.CreationTime, sample.CpuTime, now);
        return share;
    }

    private static int MonitoredProcessId(Microservice service)
        => service.ProcessId > 0 ? service.ProcessId : service.MetricsProcessId;

    /// <summary>
    /// Resolves the process listening on the service's port off the UI thread; the next monitor tick then
    /// measures it. One lookup per service at a time (the same writer the hot-reload restart uses).
    /// </summary>
    private void QueueMetricsProcessIdLookup(Microservice service)
        => _processManager.RefreshListenerProcessId(service);

    #endregion
}
