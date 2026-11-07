using System.Diagnostics;
using Avalonia.Threading;
using PathwayDevTool.Infrastructure;
using PathwayDevTool.Models;

namespace PathwayDevTool.Services.Processes;

public partial class ProcessManager
{
    private void AttachProcessExitHandler(
        Process process, Microservice svc, CancellationTokenSource cts, int runId, OutputLog log)
    {
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) => _ = HandleProcessExitedAsync(process, svc, cts, runId, log);
    }

    private async Task HandleProcessExitedAsync(
        Process process, Microservice svc, CancellationTokenSource cts, int runId, OutputLog log)
    {
        try
        {
            string key = svc.Name ?? "";
            bool stoppedByUser = cts.IsCancellationRequested;

            // Exited can fire before the redirected pipes are drained; wait so the final lines
            // (an unhandled exception, build errors) are not lost.
            await DrainOutputAsync(process);

            bool current = svc.CurrentRunId == runId;
            if (current)
            {
                int? code = TryGetExitCode(process);
                string what = stoppedByUser ? "stopped"
                    : code is int c ? $"exited with code {c}" : "exited";
                AppendOutput(svc, log, runId, $"[{DateTime.Now:HH:mm:ss}] [Process {what}]");

                _watchBuildFailures.TryRemove(key, out _);
                _reloadStartedAt.TryRemove(key, out _);
                CancelReloadMonitor(svc);
            }

            // Only drop the registration. Cancelling `cts` here would be read by RunServiceAsync as "the user
            // cancelled", turning every start that dies on its own (build error, crash) into a silent Cancel
            // and losing the reason; `cts` is cancelled by Stop alone.
            _cancellations.TryRemove(new KeyValuePair<string, CancellationTokenSource>(key, cts));

            if (current)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    // A newer start owns the service now; leave its state alone.
                    if (svc.CurrentRunId != runId) return;

                    svc.IsWatchManaged = false;
                    svc.IsRunning = false;
                    svc.IsStarting = false;
                    svc.IsHotReloading = false;
                    svc.HotReloadFailed = false;
                    svc.ProcessId = 0;
                    svc.Port = 0;
                    svc.Process = null;
                });
            }
            ProcessExited?.Invoke(svc);
        }
        catch (Exception ex)
        {
            Debug.WriteLine("[ProcessExited] " + ex.Message);
        }
    }

    /// <summary>Hooks the exit of a service that was already running when the tool started.</summary>
    public void AttachExitHandlerToExistingProcess(Process process, Microservice service)
    {
        int runId = service.CurrentRunId;
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (service.CurrentRunId != runId) return;

                service.IsWatchManaged = false;
                service.IsRunning = false;
                service.IsHotReloading = false;
                service.HotReloadFailed = false;
                service.ProcessId = 0;
                service.Port = 0;
                service.Process = null;
            });
            ProcessExited?.Invoke(service);
        };
    }

    /// <summary>
    /// Resolves the process listening on the service's port off the UI thread and records it as the process whose
    /// CPU/RAM is monitored and, with Expose Process ID on, as the PID shown. The one writer of these two ids
    /// besides the start itself, so a stale answer can be told apart: every lookup carries a generation, and only
    /// the newest one may write.
    /// </summary>
    /// <param name="service">A running service (its <see cref="Microservice.Port"/> is the port to look up).</param>
    /// <param name="replaceExisting">
    /// The app was just restarted (hot reload): always look up, supersede a lookup still in flight (it may have
    /// seen the old process) and overwrite the PID shown. Otherwise one lookup per service at a time, and the PID
    /// shown is only filled when it is empty.
    /// </param>
    public void RefreshListenerProcessId(Microservice service, bool replaceExisting = false)
    {
        int port = service.Port;
        if (port <= 0) return;

        string key = service.Name ?? "";
        if (!replaceExisting && _pidLookupsInFlight.ContainsKey(key)) return;

        int generation = _pidLookupGeneration.AddOrUpdate(key, 1, (_, current) => current + 1);
        _pidLookupsInFlight[key] = 0;
        int runId = service.CurrentRunId;

        _ = Task.Run(() => PortOwner.FindProcessId(port)).ContinueWith(t =>
            Dispatcher.UIThread.Post(() =>
            {
                // A newer lookup owns the slot now; its answer is the one to trust.
                if (_pidLookupGeneration.TryGetValue(key, out int latest) && latest != generation) return;
                _pidLookupsInFlight.TryRemove(key, out _);

                if (!service.IsRunning || service.Port != port || service.CurrentRunId != runId
                    || !t.IsCompletedSuccessfully || t.Result is not int pid)
                    return;

                service.MetricsProcessId = pid;
                // With Expose Process ID the PID column shows the real app process, which also changes when the
                // watcher restarts it or when it could not be resolved at start.
                if (service.ExposeProcessId && (replaceExisting || service.ProcessId == 0))
                    service.ProcessId = pid;
            }));
    }

    private static async Task DrainOutputAsync(Process process)
    {
        try
        {
            // The parameterless WaitForExit also waits for the asynchronous output readers to finish. It is
            // bounded because a grandchild holding the pipe open would keep it waiting.
            Task drain = Task.Run(() => process.WaitForExit());
            await Task.WhenAny(drain, Task.Delay(OutputDrainTimeoutMs));
        }
        catch (Exception ex)
        {
            Debug.WriteLine("[Drain] " + ex.Message);
        }
    }

    private static int? TryGetExitCode(Process process)
    {
        try
        {
            return process.HasExited ? process.ExitCode : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool HasExited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch
        {
            return true;
        }
    }

    private static void SafeKill(Process? process)
    {
        try
        {
            if (process != null && !process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
            // The process may have exited between the check and the kill.
        }
    }
}
