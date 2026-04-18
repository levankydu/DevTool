using PathwayDevTool.Models;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PathwayDevTool.Services;

/// <summary>
/// Owns the lifecycle of running processes: build, start, stop, monitor output.
/// All state is private; callers only interact via async methods/events.
/// </summary>
public class ProcessManager
{
    // One CancellationTokenSource per service name
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _cancellations = new();

    // One StringBuilder buffer per service for thread-safe output accumulation
    private readonly ConcurrentDictionary<string, StringBuilder> _outputBuffers = new();

    private static readonly Regex SslPortRegex = new(@"""sslPort""\s*:\s*(\d+)", RegexOptions.Compiled);
    private static readonly Regex IntegratedSecurityRegex = new(@"Integrated Security=\w+", RegexOptions.Compiled);
    private static readonly Regex MaxPoolSizeRegex = new(@"Max Pool Size=\d+", RegexOptions.Compiled);
    private static readonly Regex UserIdRegex = new(@";?User ID=.*?;", RegexOptions.Compiled);
    private static readonly Regex PasswordRegex = new(@";?Password=.*?;", RegexOptions.Compiled);

    private const int DefaultPort = 5000;
    private const int WaitForPortTimeoutSeconds = 30;
    private const int PortCheckIntervalMs = 100;

    // ── Public API ─────────────────────────────────────────────────────────────

    public event Action<Microservice, string>? OutputReceived;
    public event Action<Microservice>? ProcessExited;

    public void Stop(Microservice service)
    {
        if (!service.IsRunning) return;

        try { service.Process?.Kill(true); }
        catch { }

        service.IsRunning = false;
        service.ProcessId = 0;
        service.Process = null;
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

    // Services không cần SQL check
    private static readonly HashSet<string> NoSqlKeywords =
        ["SignalR", "Ocelot", "Gateway", "Web"];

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
                ShowMessage($"Service '{svc.Name}' cannot start. Port {port} is already in use.",
                    "Service Start Failed", System.Windows.MessageBoxImage.Warning);
                return;
            }

            var buildTask = StartDotnetProcessAsync(svc, port, cts);
            var sqlTask = (sqlHealthCheck != null && NeedsSqlCheck(svc))
                ? Task.Run(() => sqlHealthCheck(svc, cts.Token))
                : Task.CompletedTask;

            var process = await buildTask;
            if (process == null)
            {
                ShowMessage($"Service '{svc.Name}' failed to build.", "Service Start Failed",
                    System.Windows.MessageBoxImage.Warning);
                return;
            }

            try { await sqlTask; }
            catch (Exception sqlEx)
            {
                SafeKill(process);
                ShowMessage($"Failed to connect to SQL for '{svc.Name}':\n\n{sqlEx.Message}",
                    "SQL Connection Failed", System.Windows.MessageBoxImage.Warning);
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
                ShowMessage($"Service '{svc.Name}' failed to start.", "Service Start Failed",
                    System.Windows.MessageBoxImage.Warning);
                return;
            }

            svc.IsRunning = true;
            svc.Process = process;
            svc.ProcessId = process.Id;
        }
        catch (OperationCanceledException)
        {
            SafeKill(svc.Process);
        }
        catch (Exception ex)
        {
            SafeKill(svc.Process);
            ShowMessage(ex.Message, "Service Start Failed", System.Windows.MessageBoxImage.Warning);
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
        process.OutputDataReceived += (sender, e) =>
        {
            if (cts.Token.IsCancellationRequested || e.Data == null) return;
            AppendOutput(svc, $"[{DateTime.Now:HH:mm:ss}] {e.Data}");
        };

        process.ErrorDataReceived += (sender, e) =>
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
                // Limit buffer size to prevent memory issues
                if (sb.Length > 1_000_000) // 1MB limit
                {
                    sb.Clear();
                    sb.AppendLine("[Buffer cleared - too large]");
                }
                sb.AppendLine(line);
            }

            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                try
                {
                    if (_outputBuffers.TryGetValue(name, out var buf))
                    {
                        string output;
                        lock (buf)
                        {
                            output = buf.ToString();

                            if (output.Length > 50_000)
                            {
                                output = output.Substring(output.Length - 50_000);
                                var firstNewline = output.IndexOf('\n');
                                if (firstNewline > 0)
                                    output = output.Substring(firstNewline + 1);
                                output = "[...truncated...]\n" + output;
                            }
                        }
                        OutputReceived?.Invoke(svc, output);
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[AppendOutput] Error invoking OutputReceived: {ex.Message}");
                }
            });
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[AppendOutput] Error: {ex.Message}");
        }
    }

    private Task<Process?> StartDotnetProcessAsync(Microservice svc, int port, CancellationTokenSource buildCts)
    {
        if (string.IsNullOrWhiteSpace(svc.ProjectPath)) return Task.FromResult<Process?>(null);

        var projectDir = Path.GetDirectoryName(svc.ProjectPath)!;
        var projectName = Path.GetFileNameWithoutExtension(svc.ProjectPath);
        var buildDir = Path.Combine(projectDir, "bin", "Debug");

        // Check if we can skip build and use existing binary
        if (BuildProjectAsync(svc.ProjectPath, buildDir, buildCts.Token))
        {
            var process = StartProcessWithBinary(projectDir, buildDir, projectName, port);
            if (process != null)
            {
                return Task.FromResult<Process?>(process);
            }
        }

        // Need to build - use dotnet run (auto build + start)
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

        // Update connection strings after build completes
        if (runProcess != null)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(3000); // Wait for build to complete
                UpdateConnectionStrings(buildDir);
            });
        }

        return Task.FromResult(runProcess);
    }

    private static bool BuildProjectAsync(string projectPath, string buildPath, CancellationToken token)
    {
        var projectFile = new FileInfo(projectPath);
        var projectDir = Path.GetDirectoryName(projectPath)!;
        var outputDll = Path.Combine(buildPath, Path.GetFileNameWithoutExtension(projectPath) + ".dll");

        if (File.Exists(outputDll))
        {
            var dllInfo = new FileInfo(outputDll);

            // Check if any source file is newer than the built DLL
            var sourceFiles = Directory.GetFiles(projectDir, "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.Contains("\\bin\\") && !f.Contains("\\obj\\")) // Exclude build artifacts
                .Select(f => new FileInfo(f));

            var newestSourceFile = sourceFiles
                .OrderByDescending(f => f.LastWriteTime)
                .FirstOrDefault();

            // If DLL is newer than all source files, skip build
            if (newestSourceFile != null && dllInfo.LastWriteTime > newestSourceFile.LastWriteTime.AddSeconds(2))
            {
                UpdateConnectionStrings(buildPath);
                return true;
            }
        }

        // Need to build
        return true; // Will be handled by dotnet run
    }

    private static Process? StartProcessWithBinary(string projectDir, string buildDir, string projectName, int port)
    {
        var exePath = Directory.EnumerateFiles(buildDir, $"{projectName}.exe", SearchOption.AllDirectories).FirstOrDefault();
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
        {
            psi.FileName = exePath;
        }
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

            System.Windows.Application.Current?.Dispatcher.Invoke(() =>
            {
                svc.IsRunning = false;
                svc.IsStarting = false;
                svc.ProcessId = 0;
                svc.Process = null;

                if (svc.ConsoleWindow != null)
                {
                    svc.ConsoleWindow.Close();
                    svc.ConsoleWindow = null;
                }
            });

            ProcessExited?.Invoke(svc);
        };
    }

    private static void SafeKill(Process? process)
    {
        try { if (process is { HasExited: false }) process.Kill(true); }
        catch { }
    }

    private static async Task<bool> WaitForPortAsync(
        Process process, string? serviceName, int port, CancellationToken token)
    {
        var startTime = DateTime.Now;

        while (!token.IsCancellationRequested)
        {
            if (process.HasExited)
            {
                Debug.WriteLine($"[{serviceName}] Process crashed (Exit code: {process.ExitCode})");
                return false;
            }

            if (await IsPortOpenAsync("localhost", port))
            {
                Debug.WriteLine($"[{serviceName}] Port {port} is now open!");
                return true;
            }

            try { await Task.Delay(PortCheckIntervalMs, token); }
            catch (OperationCanceledException) { return false; }

            if ((DateTime.Now - startTime).TotalSeconds >= WaitForPortTimeoutSeconds)
            {
                Debug.WriteLine($"[{serviceName}] Timeout waiting for port {port}");
                return false;
            }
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

        if (_portCache.TryGetValue(projectPath, out var cachedPort))
            return cachedPort;

        var launchSettingsPath = Path.Combine(
            Path.GetDirectoryName(projectPath)!, "Properties", "launchSettings.json");

        if (!File.Exists(launchSettingsPath))
        {
            _portCache[projectPath] = DefaultPort;
            return DefaultPort;
        }

        try
        {
            var json = File.ReadAllText(launchSettingsPath);
            var match = SslPortRegex.Match(json);
            if (match.Success && int.TryParse(match.Groups[1].Value, out var port))
            {
                _portCache[projectPath] = port;
                return port;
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
            Debug.WriteLine($"[UpdateConnectionStrings] Found {files.Length} files in {buildBasePath}");

            foreach (var filePath in files)
            {
                try
                {
                    Debug.WriteLine($"[UpdateConnectionStrings] Processing {filePath}");
                    var content = File.ReadAllText(filePath);

                    var options = new JsonDocumentOptions
                    {
                        CommentHandling = JsonCommentHandling.Skip,
                        AllowTrailingCommas = true
                    };

                    var doc = JsonDocument.Parse(content, options);
                    var root = doc.RootElement;

                    if (!root.TryGetProperty("ConnectionStrings", out var connStrings) ||
                        !connStrings.TryGetProperty("DefaultConnection", out var connStrProp))
                    {
                        Debug.WriteLine($"[UpdateConnectionStrings] No ConnectionStrings found in {filePath}");
                        continue;
                    }

                    var originalConnStr = connStrProp.GetString() ?? "";
                    Debug.WriteLine($"[UpdateConnectionStrings] Original: {originalConnStr}");

                    var connStr = originalConnStr;

                    // Remove User ID and Password
                    connStr = UserIdRegex.Replace(connStr, "");
                    connStr = PasswordRegex.Replace(connStr, "");

                    // Add/Update Integrated Security
                    if (!connStr.Contains("Integrated Security", StringComparison.OrdinalIgnoreCase))
                        connStr += ";Integrated Security=true";
                    else
                        connStr = IntegratedSecurityRegex.Replace(connStr, "Integrated Security=true");

                    // Add/Update Max Pool Size
                    if (!connStr.Contains("Max Pool Size", StringComparison.OrdinalIgnoreCase))
                        connStr += ";Max Pool Size=5";
                    else
                        connStr = MaxPoolSizeRegex.Replace(connStr, "Max Pool Size=5");

                    // Add TrustServerCertificate for SSL bypass
                    if (!connStr.Contains("TrustServerCertificate", StringComparison.OrdinalIgnoreCase))
                        connStr += ";TrustServerCertificate=true";

                    // Clean up multiple semicolons
                    connStr = Regex.Replace(connStr, ";+", ";").Trim(';');

                    Debug.WriteLine($"[UpdateConnectionStrings] Modified: {connStr}");

                    // Parse again with comments to preserve structure
                    var node = JsonNode.Parse(content, null, options)!;
                    node["ConnectionStrings"]!["DefaultConnection"] = connStr;

                    var jsonOutput = node.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
                    File.WriteAllText(filePath, jsonOutput);

                    Debug.WriteLine($"[UpdateConnectionStrings] Updated {filePath} successfully");
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[UpdateConnectionStrings] Error processing {filePath}: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[UpdateConnectionStrings] Error in {buildBasePath}: {ex.Message}");
        }
    }

    private static void ShowMessage(string message, string caption, System.Windows.MessageBoxImage icon)
        => System.Windows.MessageBox.Show(message, caption,
            System.Windows.MessageBoxButton.OK, icon);

    public static void AttachExitHandlerToExistingProcess(Process process, Microservice service, CancellationTokenSource cts)
    {
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) =>
        {
            cts.Cancel();
            System.Windows.Application.Current?.Dispatcher.Invoke(() =>
            {
                service.IsRunning = false;
                service.ProcessId = 0;
                service.Process = null;
                service.ConsoleWindow?.Close();
                service.ConsoleWindow = null;
            });
        };
    }
}
