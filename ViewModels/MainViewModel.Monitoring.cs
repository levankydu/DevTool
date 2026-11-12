using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using PathwayDevTool.Infrastructure;
using PathwayDevTool.Models;
using System.Diagnostics;

namespace PathwayDevTool.ViewModels;

public partial class MainViewModel
{
    // ----- System monitor -----

    /// <summary>Services CPU: the sum of the running services' CPU (this tool itself is not counted).</summary>
    [ObservableProperty]
    private double cpuUsage;

    /// <summary>Services RAM in MB: the sum of the running services' private working sets (this tool not counted).</summary>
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

    /// <summary>Running services in the whole solution (search ignored), for the Resources panel in the sidebar.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RunningSummaryText))]
    private int runningServicesCount;

    /// <summary>Tooltip of the Running row in the Resources panel.</summary>
    public string RunningSummaryText => $"{RunningServicesCount} of {TotalServicesCount} services running";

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

    /// <summary>One process tree to measure: a running service and the process it is monitored on.</summary>
    private readonly record struct MetricsTarget(Microservice Service, int ProcessId);

    /// <summary>What <see cref="ReadMetrics"/> read for one <see cref="MetricsTarget"/> (the root first in <c>Tree</c>).</summary>
    private readonly record struct ServiceReading(
        Microservice Service, int ProcessId, ProcessUsage.Status Status, List<(int Pid, ProcessUsage.Sample Sample)> Tree);

    /// <summary>The raw readings of one monitor tick.</summary>
    private sealed record MetricsReading(
        long Timestamp, long CreationClock, List<ServiceReading> Services, bool HasSelf, ProcessUsage.Sample Self);

    // UI thread only. While a reading is in flight the next tick waits for it instead of starting a second one.
    private bool _metricsReadingInFlight;
    private bool _monitoringStopped;

    /// <summary>
    /// Every 2 s: CPU and RAM of each running service, measured on its process (the port listener, i.e. the real app,
    /// not the dotnet run / dotnet watch host) plus every process it started. CPU is the share of all logical processors
    /// over the interval, from two readings of the processes' user + kernel time; RAM is the private working set (Task
    /// Manager's "Memory" column). The totals add the services up; this tool's own usage is only shown in the tooltips.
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
                targets.Add(new MetricsTarget(service, pid));
            }

            if (targets.Count == 0)
            {
                // No process tree to walk: reading this tool alone takes microseconds, so it stays on this thread.
                ApplyMetrics(ReadMetrics(targets));
                return;
            }

            _metricsReadingInFlight = true;
            _ = ReadAndApplyMetricsAsync(targets);
        }
        catch (Exception ex) { Debug.WriteLine($"[Monitor] UpdateMetrics: {ex.Message}"); }
    }

    private async Task ReadAndApplyMetricsAsync(List<MetricsTarget> targets)
    {
        try
        {
            var reading = await Task.Run(() => ReadMetrics(targets));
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
    /// <see cref="ApplyMetrics"/>), so it can run on any thread.
    /// </summary>
    private static MetricsReading ReadMetrics(List<MetricsTarget> targets)
    {
        long now = Stopwatch.GetTimestamp();
        long creationClockNow = ProcessUsage.CreationClockNow();

        var children = targets.Count > 0 ? ProcessUsage.SnapshotChildren() : [];
        var services = new List<ServiceReading>(targets.Count);
        foreach (var (service, pid) in targets)
        {
            var tree = new List<(int Pid, ProcessUsage.Sample Sample)>();
            var status = ProcessUsage.SampleTree(pid, children, tree);
            services.Add(new ServiceReading(service, pid, status, tree));
        }

        // This tool, for the tooltips only.
        bool hasSelf = ProcessUsage.TrySample(Environment.ProcessId, out var self) == ProcessUsage.Status.Ok;
        return new MetricsReading(now, creationClockNow, services, hasSelf, self);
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

            foreach (var (service, pid, status, tree) in reading.Services)
            {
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

                double cpu = 0;
                long ramBytes = 0;
                bool rootHasCpu = false;
                foreach (var (p, sample) in tree)
                {
                    measured.Add(p);
                    ramBytes += sample.PrivateBytes;
                    if (CpuShare(p, sample, now) is double share)
                    {
                        cpu += share;
                        if (p == pid) rootHasCpu = true;
                    }
                }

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
            ServicesCpuDetail = $"Services CPU {CpuUsage:F1}%: {scope} and their child processes, as a share of all "
                + $"{ProcessUsage.LogicalProcessorCount} logical processors over the last 2 s."
                + (selfCpu is double c ? $" This tool: {c:F1}%, not counted." : "");
            ServicesRamDetail = $"Services RAM {RamUsageText}: {memoryKind} of {scope} and their child processes."
                + (selfRamBytes > 0 ? $" This tool: {selfRamBytes / BytesPerMb:F0} MB, not counted." : "");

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
