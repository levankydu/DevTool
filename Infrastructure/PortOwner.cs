using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;

namespace PathwayDevTool.Infrastructure;

/// <summary>
/// Resolves which process is listening on a TCP port. On Windows the listener table is read in-process with
/// <c>GetExtendedTcpTable</c> (microseconds, no child process); <c>netstat</c> is only the fallback when that call
/// fails, and <c>ss</c> is used on Linux. Only listening sockets count: established / TIME_WAIT rows carry client
/// PIDs or PID 0 and would point a service at the wrong process.
/// </summary>
public static partial class PortOwner
{
    private const int CommandTimeoutMs = 4000;

    // "TCP    0.0.0.0:5001    0.0.0.0:0    LISTENING    1234" (also "[::]:5001 [::]:0 ..."). A listening
    // socket always has a foreign endpoint ending in ":0", which avoids depending on the localized
    // state text.
    [GeneratedRegex(@"^TCP\s+\S+:(\d+)\s+\S+:0\s+\S+\s+(\d+)\s*$")]
    private static partial Regex WindowsListenerRegex();

    // "LISTEN 0 512 127.0.0.1:5001 0.0.0.0:* users:(("dotnet",pid=123,fd=8))"
    [GeneratedRegex(@"^LISTEN\s+\d+\s+\d+\s+\S+:(\d+)\s+.*?pid=(\d+)")]
    private static partial Regex UnixListenerRegex();

    /// <summary>Maps every listening TCP port to the PID that owns it. Empty when the lookup fails.</summary>
    public static Dictionary<int, int> GetListeningPorts()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var native = WindowsTcpTable.ReadListeners();
                if (native != null) return native;
                Debug.WriteLine("[PortOwner] GetExtendedTcpTable failed, falling back to netstat");
            }
            return ParseCommandOutput();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[PortOwner] {ex.Message}");
            return new Dictionary<int, int>();
        }
    }

    /// <summary>Process id listening on <paramref name="port"/>, or null when unknown.</summary>
    public static int? FindProcessId(int port)
        => GetListeningPorts().TryGetValue(port, out int pid) ? pid : null;

    /// <summary>
    /// Whether any TCP socket listens on <paramref name="port"/>, where that can be read in-process in a fraction of a
    /// millisecond (the Windows listener table). Null when it cannot: on other hosts, or when a table could not be
    /// read; the caller then has to find out by connecting.
    /// </summary>
    public static bool? IsListening(int port)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            return WindowsTcpTable.HasListener(port);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[PortOwner] {ex.Message}");
            return null;
        }
    }

    /// <summary>"name (PID 123)" of whatever listens on the port, for messages.</summary>
    public static string Describe(int port)
    {
        int? pid = FindProcessId(port);
        if (pid is not int id) return "another process";

        try
        {
            using var process = Process.GetProcessById(id);
            return $"{process.ProcessName} (PID {id})";
        }
        catch
        {
            return $"PID {id}";
        }
    }

    /// <summary>
    /// The <c>netstat</c> (Windows fallback) or <c>ss</c> (Linux) path. On Linux a host without <c>ss</c> (a minimal install
    /// without iproute2) is read from <c>/proc</c> instead, so the owner of a port is still found.
    /// </summary>
    private static Dictionary<int, int> ParseCommandOutput()
    {
        var map = new Dictionary<int, int>();
        bool windows = OperatingSystem.IsWindows();
        string output;
        if (windows)
        {
            output = RunAndCapture("netstat", "-ano");
        }
        else
        {
            try
            {
                output = RunAndCapture("ss", "-tlnp");
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                // "No such file or directory": ss is not installed.
                Debug.WriteLine($"[PortOwner] ss cannot be started ({ex.Message}), reading /proc");
                return LinuxProcNet.ReadListeners();
            }
        }
        var regex = windows ? WindowsListenerRegex() : UnixListenerRegex();

        foreach (string raw in output.Split('\n'))
        {
            var match = regex.Match(raw.Trim());
            if (!match.Success) continue;

            if (int.TryParse(match.Groups[1].Value, out int port)
                && int.TryParse(match.Groups[2].Value, out int pid)
                && pid > 0)
            {
                map.TryAdd(port, pid);
            }
        }
        return map;
    }

    private static string RunAndCapture(string fileName, string arguments)
    {
        var startInfo = new ProcessStartInfo(fileName, arguments)
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var process = Process.Start(startInfo);
        if (process == null) return "";

        // ReadToEnd alone would block forever on a hung tool, so read asynchronously and bound the wait.
        var read = process.StandardOutput.ReadToEndAsync();
        if (read.Wait(CommandTimeoutMs))
            return read.Result;

        try
        {
            process.Kill();
        }
        catch
        {
            // Already exited.
        }
        return "";
    }

    /// <summary>
    /// <c>/proc/net/tcp</c> + <c>/proc/net/tcp6</c> list the listening sockets with their inode; the process that owns a socket
    /// is the one with a <c>socket:[inode]</c> link in <c>/proc/&lt;pid&gt;/fd</c>. Only processes of the same user can be looked
    /// into, which is every service this tool starts (and what <c>ss -p</c> shows without root too).
    /// </summary>
    private static class LinuxProcNet
    {
        public static Dictionary<int, int> ReadListeners()
        {
            var map = new Dictionary<int, int>();

            var wanted = new List<(int Port, long Inode)>();
            foreach (string table in new[] { "/proc/net/tcp", "/proc/net/tcp6" })
            {
                try
                {
                    wanted.AddRange(ParseProcNetTcp(File.ReadLines(table)));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Debug.WriteLine($"[PortOwner] {table}: {ex.Message}");
                }
            }
            if (wanted.Count == 0) return map;

            // inode -> first port listening on it (a socket listens on one port)
            var ports = new Dictionary<long, int>();
            foreach (var (port, inode) in wanted)
                ports.TryAdd(inode, port);

            int distinctPorts = wanted.Select(w => w.Port).Distinct().Count();
            foreach (string processDirectory in Directory.EnumerateDirectories("/proc"))
            {
                if (!int.TryParse(Path.GetFileName(processDirectory), out int pid) || pid <= 0) continue;
                try
                {
                    foreach (string fd in Directory.EnumerateFileSystemEntries(Path.Combine(processDirectory, "fd")))
                    {
                        if (ParseSocketInode(new FileInfo(fd).LinkTarget) is long inode && ports.TryGetValue(inode, out int port))
                            map.TryAdd(port, pid);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Another user's process, or one that exited while it was being read.
                }
                if (map.Count >= distinctPorts) break; // every listening port has its owner
            }
            return map;
        }
    }

    /// <summary>
    /// Listening sockets of a <c>/proc/net/tcp</c> / <c>tcp6</c> table: "sl local_address rem_address st tx:rx tr:when retrnsmt
    /// uid timeout inode ...", with <c>st</c> = <c>0A</c> for LISTEN and the port as the hex after the last ':' of the local address.
    /// </summary>
    internal static List<(int Port, long Inode)> ParseProcNetTcp(IEnumerable<string> lines)
    {
        var result = new List<(int, long)>();
        foreach (string line in lines)
        {
            string[] f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 10 || f[3] != "0A") continue;

            int colon = f[1].LastIndexOf(':');
            if (colon < 0
                || !int.TryParse(f[1][(colon + 1)..], System.Globalization.NumberStyles.HexNumber, null, out int port)
                || !long.TryParse(f[9], out long inode)
                || inode <= 0)
                continue;
            result.Add((port, inode));
        }
        return result;
    }

    /// <summary>The inode of a "socket:[12345]" link target, or null for any other target.</summary>
    internal static long? ParseSocketInode(string? linkTarget)
    {
        const string prefix = "socket:[";
        if (linkTarget is null || !linkTarget.StartsWith(prefix, StringComparison.Ordinal) || !linkTarget.EndsWith(']'))
            return null;
        return long.TryParse(linkTarget.AsSpan(prefix.Length, linkTarget.Length - prefix.Length - 1), out long inode) ? inode : null;
    }

    /// <summary>
    /// The Windows listener table (<c>TCP_TABLE_OWNER_PID_LISTENER</c>), IPv4 then IPv6, which is the order
    /// <c>netstat</c> prints them in, so with <see cref="Dictionary{TKey,TValue}.TryAdd"/> the first owner of a
    /// port wins exactly as it did when the output was parsed.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static class WindowsTcpTable
    {
        private const int AfInet = 2;
        private const int AfInet6 = 23;
        private const int TcpTableOwnerPidListener = 3;
        private const uint NoError = 0;
        private const uint InsufficientBuffer = 122;
        private const int MaxAttempts = 5;
        private const int BufferSlack = 4096;

        // MIB_TCPROW_OWNER_PID: state, localAddr, localPort, remoteAddr, remotePort, owningPid (6 x DWORD).
        private const int V4RowSize = 24;
        private const int V4PortOffset = 8;
        private const int V4PidOffset = 20;

        // MIB_TCP6ROW_OWNER_PID: localAddr[16], localScopeId, localPort, remoteAddr[16], remoteScopeId,
        // remotePort, state, owningPid.
        private const int V6RowSize = 56;
        private const int V6PortOffset = 20;
        private const int V6PidOffset = 52;

        /// <summary>The port → PID map, or null when the IPv4 table could not be read (use the fallback).</summary>
        public static Dictionary<int, int>? ReadListeners()
        {
            var map = new Dictionary<int, int>();
            void Add(int port, int pid)
            {
                if (pid > 0)
                    map.TryAdd(port, pid);
            }

            if (!Read(AfInet, V4RowSize, V4PortOffset, V4PidOffset, Add))
                return null;

            // A host with IPv6 turned off may refuse the IPv6 table; the IPv4 listeners are still complete.
            Read(AfInet6, V6RowSize, V6PortOffset, V6PidOffset, Add);
            return map;
        }

        /// <summary>
        /// Whether a socket of either family listens on the port; null when one of the two tables could not be read.
        /// Stricter than <see cref="ReadListeners"/> on purpose: "nobody listens" is only said when both tables were
        /// seen, because the caller skips its connect probe on that answer.
        /// </summary>
        public static bool? HasListener(int port)
        {
            bool found = false;
            void Check(int rowPort, int pid)
            {
                if (rowPort == port)
                    found = true;
            }

            if (!Read(AfInet, V4RowSize, V4PortOffset, V4PidOffset, Check)) return null;
            if (found) return true;
            if (!Read(AfInet6, V6RowSize, V6PortOffset, V6PidOffset, Check)) return null;
            return found;
        }

        /// <summary>Calls <paramref name="row"/> with the port and owning PID of every row of one family's table.</summary>
        private static bool Read(int family, int rowSize, int portOffset, int pidOffset, Action<int, int> row)
        {
            IntPtr buffer = IntPtr.Zero;
            try
            {
                int size = 0;
                uint result = GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, TcpTableOwnerPidListener, 0);

                // The table can grow between the size query and the read, so allocate some slack and retry.
                for (int attempt = 0; attempt < MaxAttempts && result == InsufficientBuffer; attempt++)
                {
                    if (buffer != IntPtr.Zero)
                        Marshal.FreeHGlobal(buffer);

                    size += BufferSlack;
                    buffer = Marshal.AllocHGlobal(size);
                    result = GetExtendedTcpTable(buffer, ref size, false, family, TcpTableOwnerPidListener, 0);
                }

                if (result != NoError || buffer == IntPtr.Zero)
                    return false;

                int count = Marshal.ReadInt32(buffer);
                for (int i = 0; i < count; i++)
                {
                    int rowStart = sizeof(int) + i * rowSize;
                    if (rowStart + rowSize > size) break;

                    // dwLocalPort holds the port in network byte order in its low 16 bits.
                    int rawPort = Marshal.ReadInt32(buffer, rowStart + portOffset);
                    int pid = Marshal.ReadInt32(buffer, rowStart + pidOffset);
                    int port = BinaryPrimitives.ReverseEndianness((ushort)(rawPort & 0xFFFF));
                    row(port, pid);
                }
                return true;
            }
            finally
            {
                if (buffer != IntPtr.Zero)
                    Marshal.FreeHGlobal(buffer);
            }
        }

        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern uint GetExtendedTcpTable(
            IntPtr table,
            ref int size,
            [MarshalAs(UnmanagedType.Bool)] bool order,
            int addressFamily,
            int tableClass,
            uint reserved);
    }
}
