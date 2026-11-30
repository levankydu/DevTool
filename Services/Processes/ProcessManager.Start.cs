using System.Diagnostics;
using System.Text;
using PathwayDevTool.Infrastructure;
using PathwayDevTool.Models;

namespace PathwayDevTool.Services.Processes;

public partial class ProcessManager
{
    private static bool NeedsSqlCheck(Microservice svc)
        => !NoSqlKeywords.Any(k => svc.Name?.Contains(k, StringComparison.OrdinalIgnoreCase) ?? false);

    public async Task<StartResult> RunServiceAsync(
        Microservice svc,
        Func<Microservice, CancellationToken, Task>? sqlHealthCheck = null,
        bool hotReload = false,
        bool exposeProcessId = false)
    {
        StartResult result = await RunAttemptAsync(svc, sqlHealthCheck, hotReload, exposeProcessId, retriedRestore: false);

        // `--no-restore` was used and the build reports stale restore output (a cleared package cache, say). The
        // project is marked now, so one more attempt restores exactly like a plain `dotnet run`.
        return result.NeedsRestore
            ? await RunAttemptAsync(svc, sqlHealthCheck, hotReload, exposeProcessId, retriedRestore: true)
            : result;
    }

    private async Task<StartResult> RunAttemptAsync(
        Microservice svc,
        Func<Microservice, CancellationToken, Task>? sqlHealthCheck,
        bool hotReload,
        bool exposeProcessId,
        bool retriedRestore)
    {
        if (svc.IsRunning || svc.IsStarting) return StartResult.Ok;

        string? projectPath = svc.ProjectPath;
        if (string.IsNullOrWhiteSpace(projectPath))
            return StartResult.Fail($"Service '{svc.Name}' has no project path.");

        string key = svc.Name ?? "";
        int runId = svc.BeginRun();
        var cts = new CancellationTokenSource();
        _cancellations[key] = cts;
        Process? process = null;
        OutputLog? log = null;
        var timings = new StartTimings();
        bool skipRestore = false;

        // A failed start is recorded in the log too, so a terminal opened afterwards explains what happened.
        StartResult Failed(string reason)
        {
            NoteStartFailure(svc, log, reason);
            NoteTimings(svc, log, timings);
            return StartResult.Fail(reason);
        }

        try
        {
            _watchBuildFailures.TryRemove(key, out _);
            svc.IsWatchManaged = hotReload;
            svc.ExposeProcessId = exposeProcessId;
            svc.IsHotReloading = false;
            svc.HotReloadFailed = false;
            svc.IsStarting = true;

            int port = GetPortFromLaunchSettings(projectPath);
            // Off the UI thread like the rest of the start: a collection puts a whole group through here at once.
            if (await Task.Run(() => IsPortOpenAsync(port, 400)))
            {
                string owner = await Task.Run(() => PortOwner.Describe(port));
                return Failed($"Port {port} is already in use by {owner}.");
            }
            if (cts.IsCancellationRequested) return StartResult.Cancel;

            // File reads and Process.Start stay off the UI thread: starting a whole collection would stall it.
            // `dotnet watch` keeps its arguments for the whole session (a package added later would break its
            // next rebuild), so only a plain `dotnet run` may skip the restore.
            var (connectionString, canSkipRestore) = await Task.Run(() => (
                ConnectionStringResolver.Resolve(projectPath),
                !hotReload && !_needsRestore.ContainsKey(projectPath) && RestoreGuard.CanSkipRestore(projectPath)));
            skipRestore = canSkipRestore;
            timings.Note = skipRestore ? "restore skipped"
                : retriedRestore ? "restore forced: the skipped one was stale"
                : null;

            process = await Task.Run(() => LaunchService(projectPath, port, connectionString, hotReload, skipRestore));
            if (process == null)
                return Failed("Could not start the 'dotnet' process. Is the .NET SDK installed and on PATH?");
            timings.MarkLaunched();

            // The start was cancelled (or superseded by a newer start) while the process was launching:
            // it must not be recorded on the service, or it would overwrite the newer run's process.
            if (cts.IsCancellationRequested || svc.CurrentRunId != runId)
            {
                SafeKill(process);
                return StartResult.Cancel;
            }

            // Track the process from the moment it exists so Stop / Cancel / closing the tool can reach it.
            svc.Process = process;

            // Read output from the first moment: an unread pipe stalls a chatty child.
            log = StartOutputLog(svc);
            log.Timings = timings;
            AttachDataReceivedHandlers(process, svc, log, runId, hotReload);
            AttachProcessExitHandler(process, svc, cts, runId, log);

            // The SQL check and the port wait run together so a failure of either is reported immediately.
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            Task sqlTask = sqlHealthCheck != null && NeedsSqlCheck(svc)
                ? Task.Run(async () =>
                {
                    await sqlHealthCheck(svc, attempt.Token);
                    timings.MarkSqlOk();
                }, attempt.Token)
                : Task.CompletedTask;
            // Observe a fault we may never await (the port wait can fail first) so it is not reported as unobserved.
            _ = sqlTask.ContinueWith(
                static t => { _ = t.Exception; },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            // The wait polls ten times a second per starting service, so it runs on the thread pool: it only reads
            // the process, the token and a concurrent dictionary.
            int timeoutSeconds = hotReload ? WatchStartTimeoutSeconds : WaitForPortTimeoutSeconds;
            Func<bool>? buildFailed = hotReload ? () => _watchBuildFailures.ContainsKey(key) : null;
            // Read the token here: by the time a busy thread pool runs the delegate, `attempt` may be disposed.
            CancellationToken attemptToken = attempt.Token;
            Task<PortWait> portTask = Task.Run(
                () => WaitForPortAsync(process, port, attemptToken, timeoutSeconds, buildFailed));

            PortWait portResult;
            try
            {
                Task first = await Task.WhenAny(sqlTask, portTask);
                if (first == sqlTask)
                {
                    await sqlTask;
                    portResult = await portTask;
                }
                else
                {
                    portResult = await portTask;
                    if (portResult == PortWait.Opened)
                        await sqlTask;
                }
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                SafeKill(process);
                return StartResult.Cancel;
            }
            catch (Exception sqlEx)
            {
                SafeKill(process);
                return Failed($"Failed to connect to SQL for '{svc.Name}':\n\n{sqlEx.Message}");
            }
            finally
            {
                attempt.Cancel();
            }

            if (cts.IsCancellationRequested)
            {
                SafeKill(process);
                return StartResult.Cancel;
            }

            if (portResult != PortWait.Opened)
            {
                string reason = await DescribePortFailureAsync(process, svc, port, portResult, timeoutSeconds);
                bool staleRestore = skipRestore && log.ContainsAny(StaleRestoreCodes);
                SafeKill(process);
                if (staleRestore)
                {
                    _needsRestore[projectPath] = 0;
                    return Failed(reason) with { NeedsRestore = true };
                }
                return Failed(reason);
            }

            timings.MarkPortOpen();
            svc.Port = port;
            svc.IsRunning = true;
            svc.IsStarting = false;

            if (exposeProcessId)
            {
                // `dotnet run` / `dotnet watch` are only parents; the debuggable process is the port listener.
                int? listenerPid = await Task.Run(() => PortOwner.FindProcessId(port));
                if (listenerPid.HasValue && svc.IsRunning && svc.CurrentRunId == runId)
                    svc.ProcessId = listenerPid.Value;
                timings.MarkPidResolved();
            }
            NoteTimings(svc, log, timings);
            return StartResult.Ok;
        }
        catch (OperationCanceledException)
        {
            SafeKill(process);
            return StartResult.Cancel;
        }
        catch (Exception ex)
        {
            SafeKill(process);
            return Failed(ex.Message);
        }
        finally
        {
            // A newer run owns the state now; only clean up after our own run.
            if (svc.CurrentRunId == runId)
            {
                svc.IsStarting = false;
                if (!svc.IsRunning)
                {
                    svc.IsWatchManaged = false;
                    svc.IsHotReloading = false;
                    svc.HotReloadFailed = false;
                    svc.Process = null;
                    _cancellations.TryRemove(new KeyValuePair<string, CancellationTokenSource>(key, cts));
                }
            }
        }
    }

    private async Task<string> DescribePortFailureAsync(
        Process process, Microservice svc, int port, PortWait result, int timeoutSeconds)
    {
        string headline;
        switch (result)
        {
            case PortWait.ProcessExited:
                // Let the last lines (the exception, the compiler errors) arrive before quoting them.
                await DrainOutputAsync(process);
                int? code = TryGetExitCode(process);
                headline = code is int c
                    ? $"Service '{svc.Name}' exited with code {c} before port {port} opened."
                    : $"Service '{svc.Name}' exited before port {port} opened.";
                break;
            case PortWait.BuildFailed:
                headline = $"Service '{svc.Name}' failed to build or start (dotnet watch reported an error).";
                break;
            default:
                headline = $"Service '{svc.Name}' did not open port {port} within {timeoutSeconds} s.";
                break;
        }

        string tail = RecentOutput(svc, FailureTailLines);
        return tail.Length == 0 ? headline : $"{headline}\n\nLast output:\n{tail}";
    }

    /// <summary>Last output lines of the latest run, trimmed for display in a dialog.</summary>
    public string RecentOutput(Microservice svc, int lines)
        => _outputLogs.TryGetValue(svc.Name ?? "", out var log) ? log.Tail(lines, FailureTailLineLength) : "";

    private static Process? LaunchService(
        string projectPath, int port, string? connectionString, bool hotReload, bool skipRestore)
    {
        // Thrown (and shown as the start failure) rather than letting Process.Start report "No such file or directory".
        var dotnet = DotnetHost.Resolve() ?? throw new InvalidOperationException(DotnetHost.NotFoundMessage);

        string projectDir = Path.GetDirectoryName(projectPath) ?? "";
        var startInfo = CreateStartInfo(projectDir, port, connectionString);
        startInfo.FileName = dotnet.Path;
        if (DotnetHost.RootFor(dotnet) is { } dotnetRoot)
            startInfo.EnvironmentVariables["DOTNET_ROOT"] = dotnetRoot;

        if (hotReload)
        {
            startInfo.EnvironmentVariables["DOTNET_WATCH_SUPPRESS_EMOJIS"] = "1";
            startInfo.EnvironmentVariables["DOTNET_WATCH_SUPPRESS_LAUNCH_BROWSER"] = "1";
            startInfo.EnvironmentVariables["DOTNET_WATCH_SUPPRESS_BROWSER_REFRESH"] = "1";
            startInfo.EnvironmentVariables["DOTNET_CLI_UI_LANGUAGE"] = "en";

            // --no-hot-reload forces a real restart so every edit (including rude edits) takes effect.
            startInfo.ArgumentList.Add("watch");
            startInfo.ArgumentList.Add("--project");
            startInfo.ArgumentList.Add(projectPath);
            startInfo.ArgumentList.Add("--no-hot-reload");
            startInfo.ArgumentList.Add("run");
            startInfo.ArgumentList.Add("--no-launch-profile");
        }
        else
        {
            startInfo.ArgumentList.Add("run");
            startInfo.ArgumentList.Add("--project");
            startInfo.ArgumentList.Add(projectPath);
            startInfo.ArgumentList.Add("--no-launch-profile");

            // Only when RestoreGuard proved the restore output current; the build still runs from the source.
            if (skipRestore)
                startInfo.ArgumentList.Add("--no-restore");
        }

        return ProcessJob.Start(startInfo);
    }

    /// <summary>Redirected, windowless start info with the ASP.NET environment shared by every launch mode.</summary>
    private static ProcessStartInfo CreateStartInfo(string workingDirectory, int port, string? connectionString)
    {
        var startInfo = new ProcessStartInfo
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        RemoveInheritedWatchEnvironment(startInfo);

        // These only silence the dotnet CLI itself (banner, telemetry, first-run work on every launch); none of
        // them changes how the service behaves. Runtime/JIT switches are deliberately not set.
        startInfo.EnvironmentVariables["DOTNET_NOLOGO"] = "1";
        startInfo.EnvironmentVariables["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        startInfo.EnvironmentVariables["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";

        startInfo.EnvironmentVariables["ASPNETCORE_ENVIRONMENT"] = "Development";
        startInfo.EnvironmentVariables["ASPNETCORE_URLS"] = $"https://localhost:{port}";
        if (!string.IsNullOrEmpty(connectionString))
            startInfo.EnvironmentVariables[ConnectionStringResolver.EnvironmentVariable] = connectionString;
        return startInfo;
    }

    /// <summary>
    /// When the tool itself runs under <c>dotnet watch</c> (the dev loop), its environment carries that
    /// watcher's hot-reload agent variables. They belong to the tool's process, not to the services it
    /// launches, so they are removed from the child environment. Also used for the <c>dotnet test</c> runs of the Tests page.
    /// </summary>
    internal static void RemoveInheritedWatchEnvironment(ProcessStartInfo startInfo)
    {
        var env = startInfo.Environment;
        if (!env.ContainsKey("DOTNET_WATCH")) return;

        foreach (string key in env.Keys.ToList())
        {
            if (key.StartsWith("DOTNET_WATCH", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("DOTNET_HOTRELOAD", StringComparison.OrdinalIgnoreCase))
                env.Remove(key);
        }
        env.Remove("DOTNET_MODIFIABLE_ASSEMBLIES");

        if (env.TryGetValue("DOTNET_STARTUP_HOOKS", out string? hooks) && hooks != null)
        {
            string[] kept = [.. hooks
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Where(h => !h.Contains("DeltaApplier", StringComparison.OrdinalIgnoreCase))];
            if (kept.Length == 0)
                env.Remove("DOTNET_STARTUP_HOOKS");
            else
                env["DOTNET_STARTUP_HOOKS"] = string.Join(Path.PathSeparator, kept);
        }
    }
}
