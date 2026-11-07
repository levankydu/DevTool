using System.Diagnostics;
using PathwayDevTool.Models;

namespace PathwayDevTool.Services.Processes;

public partial class ProcessManager
{
    /// <summary>Stops a running or starting service. The process tree is killed off the calling thread.</summary>
    public void Stop(Microservice service)
    {
        Process? process = Detach(service);
        if (process != null)
            _ = Task.Run(() => SafeKill(process));
    }

    /// <summary>Stops everything and waits for the processes to die (used when the tool closes).</summary>
    public void StopAll(IEnumerable<Microservice> services)
    {
        var processes = new List<Process>();
        foreach (var service in services.ToList())
        {
            Process? process = Detach(service);
            if (process != null)
                processes.Add(process);
        }
        Parallel.ForEach(processes, SafeKill);

        foreach (var cts in _cancellations.Values)
            TryCancel(cts);
        _cancellations.Clear();

        foreach (var monitor in _reloadMonitors.Values)
            TryCancel(monitor);
        _reloadMonitors.Clear();
        _reloadStartedAt.Clear();
    }

    /// <summary>Resets the service to "stopped", cancels its start and returns the process left to kill.</summary>
    private Process? Detach(Microservice service)
    {
        if (!service.IsRunning && !service.IsStarting && service.Process == null) return null;

        string key = service.Name ?? "";
        CancelReloadMonitor(service);
        _reloadStartedAt.TryRemove(key, out _);
        _watchBuildFailures.TryRemove(key, out _);
        if (_cancellations.TryRemove(key, out var cts))
            TryCancel(cts);

        Process? process = service.Process;
        service.IsWatchManaged = false;
        service.IsRunning = false;
        service.IsStarting = false;
        service.IsHotReloading = false;
        service.HotReloadFailed = false;
        service.ProcessId = 0;
        service.Process = null;
        service.Port = 0;
        return process;
    }
}
