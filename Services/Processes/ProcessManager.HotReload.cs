using System.Diagnostics;
using System.Globalization;
using Avalonia.Threading;
using PathwayDevTool.Models;

namespace PathwayDevTool.Services.Processes;

public partial class ProcessManager
{
    private void HandleWatchLine(Microservice svc, int runId, string line)
    {
        if (svc.CurrentRunId != runId) return;

        if (line.Contains("File changed:", StringComparison.OrdinalIgnoreCase))
        {
            BeginHotReload(svc);
        }
        else if (line.Contains("Exited with error code", StringComparison.OrdinalIgnoreCase)
                 || line.Contains("The build failed", StringComparison.OrdinalIgnoreCase))
        {
            if (svc.IsStarting)
                _watchBuildFailures[svc.Name ?? ""] = true;
            FailHotReload(svc);
        }
        else if (line.Contains("Application started", StringComparison.OrdinalIgnoreCase)
                 || line.Contains("Now listening on:", StringComparison.OrdinalIgnoreCase))
        {
            CompleteHotReload(svc);
        }
    }

    private void BeginHotReload(Microservice svc)
    {
        if (!svc.IsWatchManaged || !svc.IsRunning) return;

        int port = svc.ConfiguredPort > 0 ? svc.ConfiguredPort : svc.Port;
        if (port <= 0) return;

        string key = svc.Name ?? "";

        // Several "File changed:" lines can belong to one restart; the first one starts the clock.
        _reloadStartedAt.TryAdd(key, Stopwatch.GetTimestamp());

        if (_reloadMonitors.TryRemove(key, out var previous))
            TryCancel(previous);

        var monitor = new CancellationTokenSource();
        _reloadMonitors[key] = monitor;

        Dispatcher.UIThread.Post(() =>
        {
            if (!svc.IsRunning) return;
            svc.HotReloadFailed = false;
            svc.IsHotReloading = true;
        });

        _ = MonitorHotReloadAsync(svc, port, monitor);
    }

    /// <summary>Watches the service port: it should close (restart) and open again; otherwise the reload failed.</summary>
    private async Task MonitorHotReloadAsync(Microservice svc, int port, CancellationTokenSource monitor)
    {
        try
        {
            bool closed = await WaitForPortStateAsync(
                port, expectedOpen: false, TimeSpan.FromSeconds(HotReloadRestartTimeoutSeconds), monitor.Token);
            if (monitor.IsCancellationRequested) return;

            if (!closed)
            {
                // The port never went down: either the change needed no restart or the watcher is stuck.
                if (await IsPortOpenAsync(port, PortProbeTimeoutMs))
                    CompleteHotReload(svc);
                else
                    FailHotReload(svc);
                return;
            }

            bool started = await WaitForPortStateAsync(
                port, expectedOpen: true, TimeSpan.FromSeconds(HotReloadStartTimeoutSeconds), monitor.Token);
            if (monitor.IsCancellationRequested) return;

            if (started)
                CompleteHotReload(svc);
            else
                FailHotReload(svc);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Debug.WriteLine("[HotReload] " + ex.Message);
            FailHotReload(svc);
        }
    }

    private void CompleteHotReload(Microservice svc) => FinishHotReload(svc, failed: false);

    private void FailHotReload(Microservice svc) => FinishHotReload(svc, failed: true);

    private void FinishHotReload(Microservice svc, bool failed)
    {
        string key = svc.Name ?? "";
        bool hadMonitor = _reloadMonitors.TryRemove(key, out var monitor);
        if (hadMonitor)
            TryCancel(monitor!);

        if (_reloadStartedAt.TryRemove(key, out long startedAt))
        {
            string seconds = Stopwatch.GetElapsedTime(startedAt).TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture);
            AppendNote(svc, $"[Timing] hot reload {(failed ? "failed" : "restarted")} after {seconds} s");
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (!svc.IsRunning || !svc.IsWatchManaged) return;

            if (failed)
            {
                // Also covers a crash that no file change preceded (no monitor was running).
                svc.IsHotReloading = false;
                svc.HotReloadFailed = true;
            }
            else if (hadMonitor || svc.HotReloadFailed)
            {
                svc.IsHotReloading = false;
                svc.HotReloadFailed = false;

                // The watcher started a new app process, so the old PID is dead: pick the new one up now instead
                // of at the next monitor tick (which would first have to notice the old one is gone).
                RefreshListenerProcessId(svc, replaceExisting: true);
            }
        });
    }

    private void CancelReloadMonitor(Microservice svc)
    {
        if (_reloadMonitors.TryRemove(svc.Name ?? "", out var monitor))
            TryCancel(monitor);
    }

    private static void TryCancel(CancellationTokenSource cts)
    {
        try
        {
            cts.Cancel();
        }
        catch
        {
            // Already disposed or cancelled; nothing left to stop.
        }
    }

    private static async Task<bool> WaitForPortStateAsync(int port, bool expectedOpen, TimeSpan timeout, CancellationToken token)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            token.ThrowIfCancellationRequested();
            if (await IsPortOpenAsync(port, PortProbeTimeoutMs) == expectedOpen)
                return true;
            await Task.Delay(PortPollIntervalMs, token);
        }
        return false;
    }
}
