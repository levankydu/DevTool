using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using PathwayDevTool.Models;

namespace PathwayDevTool.Services.Processes;

/// <summary>
/// Starts, stops and monitors the child processes of the managed microservices: port discovery,
/// process launch (<c>dotnet run</c> or <c>dotnet watch</c>), output buffering and the connection
/// string handed to each service. It reports failures through <see cref="StartResult"/> and never
/// shows dialogs itself.
/// </summary>
public partial class ProcessManager
{
    private const int DefaultPort = 5000;

    // `dotnet run` compiles before it listens, so a cold start of a large service easily takes a minute.
    private const int WaitForPortTimeoutSeconds = 120;
    private const int WatchStartTimeoutSeconds = 180;
    private const int PortCheckIntervalMs = 100;
    private const int PortPollIntervalMs = 250;
    private const int PortProbeTimeoutMs = 250;
    private const int ConnectAnywayEveryPolls = 20;
    private const int HotReloadRestartTimeoutSeconds = 300;
    private const int HotReloadStartTimeoutSeconds = 120;
    private const int OutputFlushIntervalMs = 200;
    private const int OutputDrainTimeoutMs = 3000;
    private const int MaxTailLines = 200;
    private const int FailureTailLines = 12;
    private const int FailureTailLineLength = 180;

    [GeneratedRegex("\"sslPort\"\\s*:\\s*(\\d+)")]
    private static partial Regex SslPortRegex();

    // First https URL of an "applicationUrl" such as "https://localhost:44384;http://localhost:9443".
    [GeneratedRegex("\"applicationUrl\"\\s*:\\s*\"[^\"]*?https://[^:/\";]+:(\\d+)")]
    private static partial Regex HttpsApplicationUrlRegex();

    private static readonly string[] NoSqlKeywords = ["SignalR", "Ocelot", "Gateway", "Web"];
    private static readonly ConcurrentDictionary<string, int> PortCache = new();

    // Build errors that mean "the restore output is stale" (assets file missing / outdated, package gone).
    private static readonly string[] StaleRestoreCodes = ["NETSDK1004", "NETSDK1005", "NETSDK1047", "NETSDK1064"];

    private readonly ConcurrentDictionary<string, CancellationTokenSource> _cancellations = new();
    private readonly ConcurrentDictionary<string, OutputLog> _outputLogs = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _reloadMonitors = new();
    private readonly ConcurrentDictionary<string, bool> _watchBuildFailures = new();

    /// <summary>When the current hot-reload restart of a service began (<see cref="Stopwatch.GetTimestamp"/>).</summary>
    private readonly ConcurrentDictionary<string, long> _reloadStartedAt = new();

    /// <summary>Projects whose skipped restore turned out to be stale: they restore normally from now on.</summary>
    private readonly ConcurrentDictionary<string, byte> _needsRestore = new(StringComparer.OrdinalIgnoreCase);

    // Listener-PID lookups: a counter per service lets a newer lookup supersede an older one still in flight.
    private readonly ConcurrentDictionary<string, int> _pidLookupGeneration = new();
    private readonly ConcurrentDictionary<string, byte> _pidLookupsInFlight = new();

    public event Action<Microservice>? ProcessExited;

    private enum PortWait
    {
        Opened,
        ProcessExited,
        BuildFailed,
        TimedOut,
        Cancelled
    }
}
