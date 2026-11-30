using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using PathwayDevTool.Infrastructure;
using PathwayDevTool.Models;
using PathwayDevTool.Services.Frontend;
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

    #region Frontend modules

    // The build choice of each frontend (modules, common-lib, environment), by project name; read once in LoadSettingsAsync,
    // saved on every change.
    private Dictionary<string, FrontendModuleChoice> _frontendModules = [];

    /// <summary>
    /// Puts the saved choice back on a freshly detected project (modules that no longer exist are dropped), then starts
    /// listening: the restore itself must not be saved again.
    /// </summary>
    private void RestoreModuleChoice(FrontendProject project)
    {
        if (!project.HasModules && !project.HasCommonLib && !project.HasEnvironments) return;

        if (_frontendModules.TryGetValue(project.Name ?? "", out var choice))
        {
            project.RestoreChoice(choice.All, choice.Modules, choice.CommonLib);
            project.RestoreEnvironment(choice.Environment, choice.CommonLibBuiltFor);
        }

        project.ModuleSelectionChanged += OnFrontendModulesChanged;
    }

    private void OnFrontendModulesChanged(FrontendProject project)
    {
        _frontendModules[project.Name ?? ""] = new FrontendModuleChoice
        {
            All = project.BuildAllModules,
            Modules = project.ChoiceModuleNames,
            CommonLib = project.ChoiceCommonLib,
            Environment = project.SelectedEnvironment?.Name,
            CommonLibBuiltFor = project.CommonLibBuiltFor
        };
        _ = _settings.SaveFrontendModulesAsync(_frontendModules);
    }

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

    /// <summary>
    /// Linux: when npm is not on this tool's PATH (a desktop launcher, an nvm / fnm / Volta install that only ~/.bashrc puts on
    /// PATH), the folder it is found in is added in front of the PATH of the build command, which also makes the same
    /// <c>node</c> the one the npm scripts run. Windows and an npm that is on PATH are left alone.
    /// </summary>
    private static ProcessStartInfo WithNodePath(ProcessStartInfo startInfo)
    {
        NodeToolchain.AddToPath(startInfo);
        return startInfo;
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

        // Only some modules: the names are fixed here, so a change in the picker during the build does not reach it.
        bool partial = project.IsPartialBuild && !string.IsNullOrEmpty(project.ViteConfigFile);
        var modules = partial ? project.SelectedModuleNames : [];
        var environment = project.SelectedEnvironment;
        if (partial && modules.Count == 0)
        {
            await _dialog.ShowMessageAsync(
                $"No module of {project.Name} is selected. Pick at least one module, or choose All modules.",
                "Nothing To Build");
            return;
        }

        project.IsBuilding = true;
        project.BuildStatus = "Building";
        project.BuildProgress = 0;
        project.BuildCancellation = new CancellationTokenSource();
        var buildStart = DateTime.Now;
        // The root process of each step (npm install, the build), measured for the Frontend page's counter in the status bar.
        var stepProcessIds = new List<int>();
        UpdateStatusBar();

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
            using (var checkProc = Process.Start(WithNodePath(new ProcessStartInfo
            {
                FileName = checkFile, Arguments = checkArgs,
                RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8
            })))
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
                // Through ProcessJob like the services: closing the tool must not leave an npm build running.
                using var install = ProcessJob.Start(WithNodePath(new ProcessStartInfo
                {
                    FileName = installFile, Arguments = installArgs,
                    WorkingDirectory = project.ProjectPath,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                    UseShellExecute = false, CreateNoWindow = true,
                    StandardOutputEncoding = System.Text.Encoding.UTF8,
                    StandardErrorEncoding = System.Text.Encoding.UTF8
                }));

                if (install != null)
                {
                    project.BuildProcess = install;
                    stepProcessIds.Add(install.Id);
                    _buildProcessIds.Add(install.Id);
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
                    // Ended: its PID must not be measured while the build runs (it could be reused by another process).
                    _buildProcessIds.Remove(install.Id);

                    if (install.ExitCode != 0)
                    {
                        Stamp("npm install failed");
                        project.BuildStatus = "Failed";
                        return;
                    }
                }
            }

            // A build of selected modules runs the same script; the generated config, which drops the other modules'
            // entries, is appended to its last command (vite build).
            string configArgument = "";
            if (partial)
            {
                var config = await ViteModuleBuild.WriteConfigAsync(project.ProjectPath, project.ViteConfigFile!);
                configArgument = $" -- --config {config}";
                Stamp($"Building {modules.Count} of {project.ModuleCount} modules: {string.Join(", ", modules)}");
            }
            else if (project.HasModules)
            {
                Stamp($"Building all {project.ModuleCount} modules");
            }

            // The shared library (Web Staff) is built first unless its check box is off. The modules import its output, so it
            // is built whatever the check box says when there is none yet (dist/pw-common), and when its last build by this
            // tool was for another environment: the client's theme is compiled into it.
            bool buildCommonLib = project.HasCommonLib;
            if (buildCommonLib && !project.BuildCommonLib)
            {
                if (!Directory.Exists(Path.Combine(project.ProjectPath, "dist", "pw-common")))
                {
                    Stamp("common-lib is not selected but was never built (dist/pw-common is missing): building it");
                }
                else if (environment != null && project.CommonLibBuiltFor is { } builtFor && builtFor != environment.Name)
                {
                    Stamp($"common-lib is not selected but its last build was for {builtFor}: building it for {environment.Name}");
                }
                else
                {
                    buildCommonLib = false;
                    Stamp("Skipping common-lib (not selected): the modules use its last build");
                }
            }

            string buildCommand;
            if (buildCommonLib)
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

            buildCommand += configArgument;
            Stamp("Running build...");

            var (buildFile, buildArgs) = GetShellCommand(buildCommand);
            var buildStartInfo = WithNodePath(new ProcessStartInfo
            {
                FileName = buildFile, Arguments = buildArgs,
                WorkingDirectory = project.ProjectPath,
                RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8
            });
            if (partial) buildStartInfo.Environment[ViteModuleBuild.ModulesVariable] = ViteModuleBuild.JoinModules(modules);

            // The client the app is built for: set on the process, where it wins over the app's .env (never edited).
            if (environment != null)
            {
                foreach (var (name, value) in environment.Variables) buildStartInfo.Environment[name] = value;
                Stamp($"Environment: {environment.Describe()}");
                if (environment.Note is { } note) Stamp($"Note: {note}");
            }

            // A "set NAME=VALUE &&" in the build script (Web Inmate's NODE_OPTIONS) works only where npm runs scripts through
            // cmd. Elsewhere sh ignores it, so it is set on the process here, after the environment above: on Windows the
            // script's own set wins over the process, and it does the same here.
            if (!OperatingSystem.IsWindows())
            {
                foreach (var (name, value) in project.ScriptSetVariables)
                {
                    buildStartInfo.Environment[name] = value;
                    Stamp($"{name}={value} (the build script sets it with cmd's set, which this shell ignores)");
                }
            }

            using var build = ProcessJob.Start(buildStartInfo);

            if (build != null)
            {
                project.BuildProcess = build;
                stepProcessIds.Add(build.Id);
                _buildProcessIds.Add(build.Id);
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
                    if (buildCommonLib && environment != null && project.CommonLibBuiltFor != environment.Name)
                    {
                        project.CommonLibBuiltFor = environment.Name;
                        OnFrontendModulesChanged(project);
                    }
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
            foreach (int id in stepProcessIds) _buildProcessIds.Remove(id);
            UpdateStatusBar();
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
