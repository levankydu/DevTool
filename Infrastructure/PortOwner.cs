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

    /// <summary>The <c>netstat</c> (Windows fallback) or <c>ss</c> (Linux) path.</summary>
    private static Dictionary<int, int> ParseCommandOutput()
    {
        var map = new Dictionary<int, int>();
        bool windows = OperatingSystem.IsWindows();
        string output = windows
            ? RunAndCapture("netstat", "-ano")
            : RunAndCapture("ss", "-tlnp");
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
            if (!Append(map, AfInet, V4RowSize, V4PortOffset, V4PidOffset))
                return null;

            // A host with IPv6 turned off may refuse the IPv6 table; the IPv4 listeners are still complete.
            Append(map, AfInet6, V6RowSize, V6PortOffset, V6PidOffset);
            return map;
        }

        private static bool Append(Dictionary<int, int> map, int family, int rowSize, int portOffset, int pidOffset)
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
                    if (pid > 0)
                        map.TryAdd(port, pid);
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
