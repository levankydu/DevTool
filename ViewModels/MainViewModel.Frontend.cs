using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using PathwayDevTool.Models;
using PathwayDevTool.Services.Logging;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PathwayDevTool.ViewModels;

public partial class MainViewModel
{
    public bool HasFrontendProjects => FrontendProjects.Count > 0;

    #region Frontend build logs

    /// <summary>Log writer of the build in progress, by project name (so Stop can note itself in the log).</summary>
    private readonly Dictionary<string, RunLogWriter> _buildLogs = new();

    #endregion

    #region Frontend File Watching

    private void SetupFileWatcher(FrontendProject project)
    {
        if (string.IsNullOrEmpty(project.ProjectPath) || !Directory.Exists(project.ProjectPath)) return;
        try
        {
            // Watch the sources, not the whole app folder: a recursive watcher on it would also cover node_modules (tens of
            // thousands of folders). On Linux every watched folder takes one inotify watch from the per-user limit
            // (fs.inotify.max_user_watches), which would starve the editor and the dev servers, and on every platform an
            // npm install would flood it with events.
            string src = Path.Combine(project.ProjectPath, "src");
            bool watchSources = Directory.Exists(src);

            var watcher = new FileSystemWatcher(watchSources ? src : project.ProjectPath)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.DirectoryName,
                IncludeSubdirectories = watchSources,
                EnableRaisingEvents = true
            };
            foreach (var ext in new[] { "*.ts", "*.tsx", "*.js", "*.jsx", "*.vue", "*.css", "*.scss", "*.sass", "*.less", "*.html" })
                watcher.Filters.Add(ext);

            // One timer per project, restarted on every change: a burst of saves marks the project once, after it settles.
            var debounce = new System.Timers.Timer(2000) { AutoReset = false };
            debounce.Elapsed += (_, _) =>
                Dispatcher.UIThread.Post(() =>
                {
                    if (!project.IsBuilding && project.BuildStatus != "Building")
                        project.BuildStatus = "Not Built";
                });
            watcher.Disposed += (_, _) => debounce.Dispose();

            void OnChanged(object _, FileSystemEventArgs e)
            {
                debounce.Stop();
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
        project.BuildCancellation = new CancellationTokenSource();
        var buildStart = DateTime.Now;

        // Everything the build prints goes to a log file; the Console button opens it in a terminal. It is
        // flushed per line because a terminal is usually following it while the build runs.
        var projectKey = project.Name ?? "";
        using var log = LogFiles.Open(LogFiles.PathForFrontend(project.Name), $"{project.Name} build", autoFlush: true);
        _buildLogs[projectKey] = log;
        void Stamp(string text) => log.WriteLine($"[{DateTime.Now:HH:mm:ss}] {text}");

        try
        {
            Stamp($"Starting build for {project.Name}...");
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
                        log.WriteLine("[ERROR] npm is not installed or not in PATH");
                        project.BuildStatus = "Failed";
                        return;
                    }
                }
            }

            var nodeModulesPath = Path.Combine(project.ProjectPath, "node_modules");
            if (!Directory.Exists(nodeModulesPath))
            {
                project.BuildProgress = 10;
                Stamp("Running npm install...");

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
                        if (!string.IsNullOrEmpty(e.Data)) log.WriteLine(e.Data);
                    };
                    install.ErrorDataReceived += (_, e) =>
                    {
                        if (!string.IsNullOrEmpty(e.Data)) log.WriteLine(e.Data);
                    };
                    install.BeginOutputReadLine();
                    install.BeginErrorReadLine();
                    await install.WaitForExitAsync(project.BuildCancellation.Token);

                    if (install.ExitCode != 0)
                    {
                        Stamp("npm install failed");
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

            Stamp("Running build...");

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
                    if (!string.IsNullOrEmpty(e.Data)) log.WriteLine(e.Data);
                };
                build.ErrorDataReceived += (_, e) =>
                {
                    if (!string.IsNullOrEmpty(e.Data)) log.WriteLine(e.Data);
                };
                build.BeginOutputReadLine();
                build.BeginErrorReadLine();
                await build.WaitForExitAsync(project.BuildCancellation.Token);

                if (build.ExitCode == 0)
                {
                    project.BuildProgress = 100;
                    Stamp("Build completed successfully!");
                    project.BuildStatus = "Success";
                    project.LastBuildTime = DateTime.Now;
                    project.BuildDuration = DateTime.Now - buildStart;
                }
                else
                {
                    Stamp($"Build failed with exit code {build.ExitCode}");
                    project.BuildStatus = "Failed";
                    project.BuildDuration = DateTime.Now - buildStart;
                }
            }
        }
        catch (OperationCanceledException)
        {
            Stamp("Build cancelled by user");
            project.BuildStatus = "Cancelled";
        }
        catch (Exception ex)
        {
            Stamp($"Exception: {ex.Message}");
            project.BuildStatus = "Failed";
        }
        finally
        {
            project.IsBuilding = false;
            project.BuildProcess = null;
            _buildLogs.Remove(projectKey);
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
            if (_buildLogs.TryGetValue(project.Name ?? "", out var log))
                log.WriteLine($"[{DateTime.Now:HH:mm:ss}] Build stopped by user");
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
}
