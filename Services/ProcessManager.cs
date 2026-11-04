using Avalonia.Threading;
using PathwayDevTool.Models;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PathwayDevTool.Services;

public class ProcessManager
{
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _cancellations = new();
    private readonly ConcurrentDictionary<string, StringBuilder> _outputBuffers = new();
    private readonly IDialogService _dialog;

    private static readonly Regex SslPortRegex = new(@"""sslPort""\s*:\s*(\d+)", RegexOptions.Compiled);
    private static readonly Regex IntegratedSecurityRegex = new(@"Integrated Security=\w+", RegexOptions.Compiled);
    private static readonly Regex MaxPoolSizeRegex = new(@"Max Pool Size=\d+", RegexOptions.Compiled);
    private static readonly Regex UserIdRegex = new(@";?User ID=.*?;", RegexOptions.Compiled);
    private static readonly Regex PasswordRegex = new(@";?Password=.*?;", RegexOptions.Compiled);

    private const int DefaultPort = 5000;
    private const int WaitForPortTimeoutSeconds = 30;
    private const int PortCheckIntervalMs = 100;

    public event Action<Microservice, string>? OutputReceived;
    public event Action<Microservice>? ProcessExited;

    public ProcessManager(IDialogService dialog)
    {
        _dialog = dialog;
    }

    public void Stop(Microservice service)
    {
        if (!service.IsRunning) return;
        try { service.Process?.Kill(true); } catch { }
        service.IsRunning = false;
        service.ProcessId = 0;
        service.Process = null;
        service.Port = 0;
        service.IsConsoleVisible = false;
        if (_cancellations.TryRemove(service.Name ?? "", out var cts))
            cts.Cancel();
    }

    public void StopAll(IEnumerable<Microservice> services)
    {
        foreach (var svc in services.Where(s => s.IsRunning).ToList())
            Stop(svc);
        foreach (var cts in _cancellations.Values)
            cts.Cancel();
        _cancellations.Clear();
    }

    private static readonly HashSet<string> NoSqlKeywords = ["SignalR", "Ocelot", "Gateway", "Web"];
    private static bool NeedsSqlCheck(Microservice svc) =>
        !NoSqlKeywords.Any(k => svc.Name?.Contains(k, StringComparison.OrdinalIgnoreCase) == true);

    public async Task RunServiceAsync(Microservice svc, Func<Microservice, CancellationToken, Task>? sqlHealthCheck = null)
    {
        var cts = new CancellationTokenSource();
        _cancellations[svc.Name ?? ""] = cts;

        try
        {
            if (svc.IsRunning) return;
            svc.IsStarting = true;

            var port = GetPortFromLaunchSettings(svc.ProjectPath);

            if (await IsPortOpenAsync("localhost", port, 200))
            {
                await _dialog.ShowMessageAsync(
                    $"Service '{svc.Name}' cannot start. Port {port} is already in use.",
                    "Service Start Failed", MessageIcon.Warning);
                return;
            }

            var buildTask = StartDotnetProcessAsync(svc, port, cts);
            var sqlTask = (sqlHealthCheck != null && NeedsSqlCheck(svc))
                ? Task.Run(() => sqlHealthCheck(svc, cts.Token))
                : Task.CompletedTask;

            var process = await buildTask;
            if (process == null)
            {
                await _dialog.ShowMessageAsync(
                    $"Service '{svc.Name}' failed to build.",
                    "Service Start Failed", MessageIcon.Warning);
                return;
            }

            try { await sqlTask; }
            catch (Exception sqlEx)
            {
                SafeKill(process);
                await _dialog.ShowMessageAsync(
                    $"Failed to connect to SQL for '{svc.Name}':\n\n{sqlEx.Message}",
                    "SQL Connection Failed", MessageIcon.Warning);
                return;
            }

            var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            _cancellations[svc.Name ?? ""] = linkedCts;

            InitializeOutputBuffer(svc);
            AttachDataReceivedHandlers(process, svc, linkedCts);
            AttachProcessExitHandler(process, svc, linkedCts);

            var started = await WaitForPortAsync(process, svc.Name, port, linkedCts.Token);

            if (!started)
            {
                SafeKill(process);
                await _dialog.ShowMessageAsync(
                    $"Service '{svc.Name}' failed to start.",
                    "Service Start Failed", MessageIcon.Warning);
                return;
            }

            svc.IsRunning = true;
            svc.Process = process;
            svc.ProcessId = process.Id;
            svc.Port = port;
        }
        catch (OperationCanceledException)
        {
            SafeKill(svc.Process);
        }
        catch (Exception ex)
        {
            SafeKill(svc.Process);
            await _dialog.ShowMessageAsync(ex.Message, "Service Start Failed", MessageIcon.Warning);
        }
        finally
        {
            svc.IsStarting = false;
        }
    }

    private void InitializeOutputBuffer(Microservice svc)
        => _outputBuffers[svc.Name ?? ""] = new StringBuilder();

    private void AttachDataReceivedHandlers(Process process, Microservice svc, CancellationTokenSource cts)
    {
        process.OutputDataReceived += (_, e) =>
        {
            if (cts.Token.IsCancellationRequested || e.Data == null) return;
            AppendOutput(svc, $"[{DateTime.Now:HH:mm:ss}] {e.Data}");
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (cts.Token.IsCancellationRequested || e.Data == null) return;
            AppendOutput(svc, $"[{DateTime.Now:HH:mm:ss}] [ERROR] {e.Data}");
        };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
    }

    private void AppendOutput(Microservice svc, string line)
    {
        try
        {
            var name = svc.Name ?? "";
            if (!_outputBuffers.TryGetValue(name, out var sb)) return;

            lock (sb)
            {
                if (sb.Length > 1_000_000) { sb.Clear(); sb.AppendLine("[Buffer cleared - too large]"); }
                sb.AppendLine(line);
            }

            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    if (!_outputBuffers.TryGetValue(name, out var buf)) return;
                    string output;
                    lock (buf)
                    {
                        output = buf.ToString();
                        if (output.Length > 50_000)
                        {
                            output = output[^50_000..];
                            var idx = output.IndexOf('\n');
                            if (idx > 0) output = output[(idx + 1)..];
                            output = "[...truncated...]\n" + output;
                        }
                    }
                    OutputReceived?.Invoke(svc, output);
                }
                catch (Exception ex) { Debug.WriteLine($"[AppendOutput] {ex.Message}"); }
            });
        }
        catch (Exception ex) { Debug.WriteLine($"[AppendOutput] Error: {ex.Message}"); }
    }

    private Task<Process?> StartDotnetProcessAsync(Microservice svc, int port, CancellationTokenSource buildCts)
    {
        if (string.IsNullOrWhiteSpace(svc.ProjectPath)) return Task.FromResult<Process?>(null);

        var projectDir = Path.GetDirectoryName(svc.ProjectPath)!;
        var projectName = Path.GetFileNameWithoutExtension(svc.ProjectPath);
        var buildDir = Path.Combine(projectDir, "bin", "Debug");

        if (BuildProjectAsync(svc.ProjectPath, buildDir, buildCts.Token))
        {
            var process = StartProcessWithBinary(projectDir, buildDir, projectName, port);
            if (process != null) return Task.FromResult<Process?>(process);
        }

        var psi = new ProcessStartInfo("dotnet", "run --no-launch-profile")
        {
            WorkingDirectory = projectDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            EnvironmentVariables =
            {
                ["ASPNETCORE_ENVIRONMENT"] = "Development",
                ["ASPNETCORE_URLS"] = $"https://localhost:{port}"
            }
        };

        var runProcess = Process.Start(psi);

        if (runProcess != null)
            _ = Task.Run(async () => { await Task.Delay(3000); UpdateConnectionStrings(buildDir); });

        return Task.FromResult(runProcess);
    }

    private static bool BuildProjectAsync(string projectPath, string buildPath, CancellationToken token)
    {
        var projectDir = Path.GetDirectoryName(projectPath)!;
        var outputDll = Path.Combine(buildPath, Path.GetFileNameWithoutExtension(projectPath) + ".dll");

        if (File.Exists(outputDll))
        {
            var dllInfo = new FileInfo(outputDll);
            var newestSource = Directory.GetFiles(projectDir, "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar)
                         && !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar))
                .Select(f => new FileInfo(f))
                .MaxBy(f => f.LastWriteTime);

            if (newestSource != null && dllInfo.LastWriteTime > newestSource.LastWriteTime.AddSeconds(2))
            {
                UpdateConnectionStrings(buildPath);
                return true;
            }
        }
        return true;
    }

    private static Process? StartProcessWithBinary(string projectDir, string buildDir, string projectName, int port)
    {
        var exeName = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? $"{projectName}.exe" : projectName;
        var exePath = Directory.EnumerateFiles(buildDir, exeName, SearchOption.AllDirectories).FirstOrDefault();
        var dllPath = Directory.EnumerateFiles(buildDir, $"{projectName}.dll", SearchOption.AllDirectories).FirstOrDefault();

        var psi = new ProcessStartInfo
        {
            WorkingDirectory = projectDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            EnvironmentVariables =
            {
                ["ASPNETCORE_ENVIRONMENT"] = "Development",
                ["ASPNETCORE_URLS"] = $"https://localhost:{port}"
            }
        };

        if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
            psi.FileName = exePath;
        else if (!string.IsNullOrEmpty(dllPath) && File.Exists(dllPath))
        {
            psi.FileName = "dotnet";
            psi.Arguments = $"\"{dllPath}\"";
        }
        else
        {
            psi.FileName = "dotnet";
            psi.Arguments = "run --no-launch-profile";
        }

        return Process.Start(psi);
    }

    private void AttachProcessExitHandler(Process process, Microservice svc, CancellationTokenSource cts)
    {
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) =>
        {
            cts.Cancel();
            _cancellations.TryRemove(svc.Name ?? "", out _);

            Dispatcher.UIThread.Post(() =>
            {
                svc.IsRunning = false;
                svc.IsStarting = false;
                svc.ProcessId = 0;
                svc.Port = 0;
                svc.Process = null;
            });

            ProcessExited?.Invoke(svc);
        };
    }

    private static void SafeKill(Process? process)
    {
        try { if (process is { HasExited: false }) process.Kill(true); } catch { }
    }

    private static async Task<bool> WaitForPortAsync(Process process, string? name, int port, CancellationToken token)
    {
        var start = DateTime.Now;
        while (!token.IsCancellationRequested)
        {
            if (process.HasExited) return false;
            if (await IsPortOpenAsync("localhost", port)) return true;
            try { await Task.Delay(PortCheckIntervalMs, token); }
            catch (OperationCanceledException) { return false; }
            if ((DateTime.Now - start).TotalSeconds >= WaitForPortTimeoutSeconds) return false;
        }
        return false;
    }

    private static async Task<bool> IsPortOpenAsync(string host, int port, int timeoutMs = 1000)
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

    private static readonly ConcurrentDictionary<string, int> _portCache = new();

    public static int GetPortFromLaunchSettings(string? projectPath)
    {
        if (string.IsNullOrEmpty(projectPath)) return DefaultPort;
        if (_portCache.TryGetValue(projectPath, out var cached)) return cached;

        var settingsPath = Path.Combine(Path.GetDirectoryName(projectPath)!, "Properties", "launchSettings.json");
        if (!File.Exists(settingsPath)) { _portCache[projectPath] = DefaultPort; return DefaultPort; }

        try
        {
            var json = File.ReadAllText(settingsPath);
            var match = SslPortRegex.Match(json);
            if (match.Success && int.TryParse(match.Groups[1].Value, out var p))
            {
                _portCache[projectPath] = p;
                return p;
            }
        }
        catch { }

        _portCache[projectPath] = DefaultPort;
        return DefaultPort;
    }

    public static void UpdateConnectionStrings(string buildBasePath)
    {
        try
        {
            var files = Directory.GetFiles(buildBasePath, "appsettings.Development.json", SearchOption.TopDirectoryOnly);
            foreach (var filePath in files)
            {
                try
                {
                    var content = File.ReadAllText(filePath);
                    var opts = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
                    var doc = JsonDocument.Parse(content, opts);

                    if (!doc.RootElement.TryGetProperty("ConnectionStrings", out var cs) ||
                        !cs.TryGetProperty("DefaultConnection", out var prop)) continue;

                    var connStr = prop.GetString() ?? "";
                    connStr = UserIdRegex.Replace(connStr, "");
                    connStr = PasswordRegex.Replace(connStr, "");
                    if (!connStr.Contains("Integrated Security", StringComparison.OrdinalIgnoreCase))
                        connStr += ";Integrated Security=true";
                    else
                        connStr = IntegratedSecurityRegex.Replace(connStr, "Integrated Security=true");
                    if (!connStr.Contains("Max Pool Size", StringComparison.OrdinalIgnoreCase))
                        connStr += ";Max Pool Size=5";
                    else
                        connStr = MaxPoolSizeRegex.Replace(connStr, "Max Pool Size=5");
                    if (!connStr.Contains("TrustServerCertificate", StringComparison.OrdinalIgnoreCase))
                        connStr += ";TrustServerCertificate=true";
                    connStr = Regex.Replace(connStr, ";+", ";").Trim(';');

                    var node = JsonNode.Parse(content, null, opts)!;
                    node["ConnectionStrings"]!["DefaultConnection"] = connStr;
                    File.WriteAllText(filePath, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                }
                catch (Exception ex) { Debug.WriteLine($"[UpdateConnectionStrings] {ex.Message}"); }
            }
        }
        catch (Exception ex) { Debug.WriteLine($"[UpdateConnectionStrings] {ex.Message}"); }
    }

    public static void AttachExitHandlerToExistingProcess(Process process, Microservice service, CancellationTokenSource cts)
    {
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) =>
        {
            cts.Cancel();
            Dispatcher.UIThread.Post(() =>
            {
                service.IsRunning = false;
                service.ProcessId = 0;
                service.Port = 0;
                service.Process = null;
            });
        };
    }
}
