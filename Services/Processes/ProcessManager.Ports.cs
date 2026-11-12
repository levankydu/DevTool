using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using PathwayDevTool.Infrastructure;

namespace PathwayDevTool.Services.Processes;

public partial class ProcessManager
{
    private static async Task<PortWait> WaitForPortAsync(
        Process process,
        int port,
        CancellationToken token,
        int timeoutSeconds,
        Func<bool>? buildFailed = null)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        for (int poll = 1; ; poll++)
        {
            if (token.IsCancellationRequested) return PortWait.Cancelled;
            if (HasExited(process)) return PortWait.ProcessExited;
            if (buildFailed?.Invoke() ?? false) return PortWait.BuildFailed;

            // About every 2 s the port is connected to whatever the listener table says, so a start can never hang on
            // a table that leaves a listener out: at worst it is noticed that much later.
            bool open = poll % ConnectAnywayEveryPolls == 0
                ? await CanConnectAsync(port, PortProbeTimeoutMs)
                : await IsPortOpenAsync(port);
            if (open) return PortWait.Opened;
            if (DateTime.UtcNow >= deadline) return PortWait.TimedOut;

            try
            {
                await Task.Delay(PortCheckIntervalMs, token);
            }
            catch (OperationCanceledException)
            {
                return PortWait.Cancelled;
            }
        }
    }

    /// <summary>
    /// True when something accepts connections on the port on either loopback address. "localhost" is not
    /// used: it resolves to <c>::1</c> first, and connecting to a closed <c>::1</c> port can stall until the
    /// timeout instead of being refused, so a listener bound to IPv4 only (not every service binds both)
    /// would look closed. Both loopbacks are probed at once and the first success wins.
    /// <para>
    /// Windows does not refuse a connect to a closed loopback port: it retries for about 2 s, so a probe of a closed
    /// port used to wait out its whole timeout (400 ms before every start, and a 1 s probe between two polls while a
    /// service was coming up; measured). The listener table says "nothing listens there" in about 0.2 ms, so the
    /// connect is only made when something does listen, or when the table cannot be read (other hosts, where a closed
    /// port is refused at once anyway).
    /// </para>
    /// </summary>
    private static Task<bool> IsPortOpenAsync(int port, int timeoutMs = 1000)
        => PortOwner.IsListening(port) == false ? Task.FromResult(false) : CanConnectAsync(port, timeoutMs);

    /// <summary>The connect probe itself: true when either loopback address accepts a connection within the timeout.</summary>
    private static async Task<bool> CanConnectAsync(int port, int timeoutMs)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        var attempts = new List<Task<bool>>
        {
            TryConnectAsync(IPAddress.Loopback, port, cts.Token),
            TryConnectAsync(IPAddress.IPv6Loopback, port, cts.Token)
        };

        while (attempts.Count > 0)
        {
            Task<bool> done = await Task.WhenAny(attempts);
            attempts.Remove(done);
            if (await done)
            {
                cts.Cancel();
                return true;
            }
        }
        return false;
    }

    private static async Task<bool> TryConnectAsync(IPAddress address, int port, CancellationToken token)
    {
        try
        {
            using var client = new TcpClient(address.AddressFamily);
            await client.ConnectAsync(address, port, token);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Port from <c>Properties/launchSettings.json</c>: <c>sslPort</c>, otherwise the first https
    /// <c>applicationUrl</c>, otherwise 5000. Results are cached per project for the lifetime of the app,
    /// so edits need a restart.
    /// </summary>
    public static int GetPortFromLaunchSettings(string? projectPath)
    {
        if (string.IsNullOrEmpty(projectPath)) return DefaultPort;
        return PortCache.GetOrAdd(projectPath, ReadPortFromLaunchSettings);
    }

    private static int ReadPortFromLaunchSettings(string projectPath)
    {
        string path = PathCase.Combine(Path.GetDirectoryName(projectPath) ?? "", "Properties", "launchSettings.json");
        if (!File.Exists(path)) return DefaultPort;

        try
        {
            string json = File.ReadAllText(path);

            // sslPort 0 is the template default for "no IIS Express port"; a port of 0 would never open.
            var ssl = SslPortRegex().Match(json);
            if (ssl.Success && int.TryParse(ssl.Groups[1].Value, out int sslPort) && sslPort > 0)
                return sslPort;

            var url = HttpsApplicationUrlRegex().Match(json);
            if (url.Success && int.TryParse(url.Groups[1].Value, out int urlPort) && urlPort > 0)
                return urlPort;
        }
        catch
        {
            // Unreadable launch settings: use the default port.
        }
        return DefaultPort;
    }
}
