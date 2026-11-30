using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PathwayDevTool.Infrastructure;

/// <summary>
/// Reads a process's CPU time and private memory the way Task Manager does, and which processes are whose children, so
/// a service can be measured together with the processes it starts.
/// <list type="bullet">
/// <item>Windows: <c>GetProcessTimes</c> (user + kernel time) and <c>GetProcessMemoryInfo</c> with
/// <c>PROCESS_MEMORY_COUNTERS_EX2.PrivateWorkingSetSize</c>, the "Memory" column of Task Manager. The plain working set
/// also counts DLL pages shared with other processes, so it reads higher and double-counts when services are added up.
/// The parent of every process comes from one Toolhelp snapshot.</item>
/// <item>Linux: <c>/proc/&lt;pid&gt;/stat</c> (utime + stime, ppid, starttime) and <c>RssAnon</c> from
/// <c>/proc/&lt;pid&gt;/status</c> (anonymous resident memory, the counterpart of a private working set).</item>
/// </list>
/// Errors never throw: a process that cannot be read reports <see cref="Status.Failed"/>.
/// </summary>
public static class ProcessUsage
{
    /// <summary>One reading of one process.</summary>
    /// <param name="CreationTime">When the process started (an opaque stamp): PIDs are reused, so a reading only
    /// continues an earlier one with the same PID and the same stamp.</param>
    /// <param name="CpuTime">User + kernel time since the process started, in 100 ns units.</param>
    /// <param name="PrivateBytes">Private working set in bytes (Linux: RssAnon).</param>
    public readonly record struct Sample(long CreationTime, long CpuTime, long PrivateBytes);

    public enum Status { Ok, NotFound, Failed }

    /// <summary>
    /// Every logical processor of the machine, across processor groups: the 100 % of a CPU percentage, as in Task
    /// Manager. Not <see cref="Environment.ProcessorCount"/>, which only counts the processors this process may use.
    /// </summary>
    public static int LogicalProcessorCount { get; } = CountLogicalProcessors();

    /// <summary>
    /// False on a Windows build older than <c>PROCESS_MEMORY_COUNTERS_EX2</c>: readings then fall back to the whole working
    /// set, which includes shared pages.
    /// </summary>
    public static bool HasPrivateWorkingSet { get; private set; } = true;

    public static Status TrySample(int pid, out Sample sample)
    {
        sample = default;
        if (pid <= 0) return Status.NotFound;
        try
        {
            return OperatingSystem.IsWindows() ? Win.TrySample(pid, out sample) : Proc.TrySample(pid, out sample);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ProcessUsage] sample {pid}: {ex.Message}");
            return Status.Failed;
        }
    }

    /// <summary>Every process at one moment: who is whose child, and each one's image name (Windows: <c>dotnet.exe</c>;
    /// Linux: the command name of <c>/proc/&lt;pid&gt;/stat</c>, <c>dotnet</c>, at most 15 characters).</summary>
    public sealed class Snapshot
    {
        public Dictionary<int, List<int>> Children { get; } = [];
        public Dictionary<int, int> Parents { get; } = [];
        public Dictionary<int, string> Names { get; } = [];
    }

    /// <summary>Every process at this moment, from one Toolhelp snapshot (Windows) or one pass over /proc. Empty when it fails.</summary>
    public static Snapshot SnapshotProcesses()
    {
        var snapshot = new Snapshot();
        try
        {
            var entries = OperatingSystem.IsWindows() ? Win.ReadProcesses() : Proc.ReadProcesses();
            foreach (var (pid, parent, name) in entries)
            {
                if (pid <= 0) continue;
                snapshot.Names[pid] = name;
                if (parent <= 0 || pid == parent) continue;
                snapshot.Parents[pid] = parent;
                if (!snapshot.Children.TryGetValue(parent, out var list)) snapshot.Children[parent] = list = [];
                list.Add(pid);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ProcessUsage] snapshot: {ex.Message}");
        }
        return snapshot;
    }

    /// <summary>
    /// The shared .NET build servers running now: the .NET SDK's MSBuild server and worker nodes (<c>MSBuild.exe</c>; on Linux
    /// <c>dotnet …/MSBuild.dll</c>) and the C# / VB compiler server (<c>VBCSCompiler</c>). A <c>dotnet build</c> or <c>dotnet
    /// test</c> hands its build to them and they outlive it, so they are never in its process tree (checked 2026-11-30 with SDK 11:
    /// a clean build of one project did 3.3 s of CPU in the MSBuild server and 0.5 s in the compiler server, nothing in the build's
    /// own tree). The ones an IDE started (an IDE among its ancestors: Visual Studio, VS Code / C# Dev Kit, Cursor, Rider) are
    /// left out: they serve the IDE's own builds. <b>For measuring only</b>: a process found by name must never be stopped,
    /// killed or adopted.
    /// </summary>
    public static List<int> FindBuildServers(Snapshot snapshot)
    {
        var found = new List<int>();
        try
        {
            int self = Environment.ProcessId;
            foreach (var (pid, name) in snapshot.Names)
            {
                if (IsBuildServer(pid, name) && !HasIdeAncestor(snapshot, pid, self)) found.Add(pid);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ProcessUsage] build servers: {ex.Message}");
        }
        return found;
    }

    // The same rule on both systems: the servers' own apphost (SDK 11 starts them as MSBuild / VBCSCompiler), or the dotnet
    // host running MSBuild.dll / VBCSCompiler.dll (older SDKs, and Linux), told apart by its command line.
    private static readonly string[] BuildServerDlls = ["MSBuild.dll", "VBCSCompiler.dll"];

    private static bool IsBuildServer(int pid, string name)
    {
        if (OperatingSystem.IsWindows())
        {
            return name.Equals("MSBuild.exe", StringComparison.OrdinalIgnoreCase)
                || name.Equals("VBCSCompiler.exe", StringComparison.OrdinalIgnoreCase)
                || (name.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase) && Win.CommandLineContains(pid, BuildServerDlls));
        }
        if (name is "MSBuild" or "VBCSCompiler") return true;
        return name == "dotnet" && Proc.CommandLineContains(pid, BuildServerDlls);
    }

    /// <summary>
    /// The parent PID and the command name of one <c>/proc/&lt;pid&gt;/stat</c> line ("1234 (dotnet) S 1000 …"). The name sits
    /// between the first '(' and the last ')' and may itself hold spaces or parentheses. Platform-neutral so it can be checked
    /// anywhere.
    /// </summary>
    internal static bool TryParseStat(string stat, out int parent, out string name)
    {
        parent = 0;
        name = "";
        int open = stat.IndexOf('('), close = stat.LastIndexOf(')');
        if (open < 0 || close < open || close + 2 > stat.Length) return false;
        var fields = stat[(close + 2)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 2 || !int.TryParse(fields[1], out parent)) return false;
        name = stat[(open + 1)..close];
        return true;
    }

    // IDE processes whose build servers are left out (Windows image names and Linux command names; a Linux command name is cut
    // at 15 characters). Checked here: Visual Studio's MSBuild.exe and its compiler server have devenv.exe above them, the C#
    // Dev Kit's MSBuild node (dotnet.exe MSBuild.dll /nodemode) has Code.exe.
    private static readonly HashSet<string> IdeProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "devenv.exe", "Code.exe", "Code - Insiders.exe", "Cursor.exe", "rider64.exe", "Rider.Backend.exe",
        "code", "code-insiders", "cursor", "rider", "Rider.Backend",
    };

    /// <summary>
    /// True when an IDE is among the ancestors of <paramref name="pid"/>. The walk stops at this tool
    /// (<paramref name="self"/>): a build this tool started is its own even when the tool itself runs under an IDE (F5 in
    /// Visual Studio, <c>dotnet run</c> in a VS Code terminal).
    /// </summary>
    private static bool HasIdeAncestor(Snapshot snapshot, int pid, int self)
    {
        // Bounded: a reused PID could in theory close a loop of parents.
        for (int depth = 0; depth < 64 && snapshot.Parents.TryGetValue(pid, out int parent); depth++)
        {
            if (parent == self) return false;
            if (snapshot.Names.TryGetValue(parent, out var parentName) && IdeProcessNames.Contains(parentName)) return true;
            pid = parent;
        }
        return false;
    }

    /// <summary>
    /// Samples <paramref name="rootPid"/> and all of its descendants into <paramref name="into"/> (root first). A child only
    /// counts when it started after its parent, so a PID that was reused by an unrelated process is not pulled in.
    /// Returns the root's status; children that cannot be read are skipped.
    /// </summary>
    public static Status SampleTree(int rootPid, Snapshot snapshot, List<(int Pid, Sample Sample)> into)
    {
        var status = TrySample(rootPid, out var root);
        if (status != Status.Ok) return status;
        into.Add((rootPid, root));

        var visited = new HashSet<int> { rootPid };
        var queue = new Queue<(int Pid, long Created)>();
        queue.Enqueue((rootPid, root.CreationTime));
        while (queue.Count > 0)
        {
            var (pid, created) = queue.Dequeue();
            if (!snapshot.Children.TryGetValue(pid, out var kids)) continue;
            foreach (int kid in kids)
            {
                if (!visited.Add(kid)) continue;
                if (TrySample(kid, out var s) != Status.Ok || s.CreationTime < created) continue;
                into.Add((kid, s));
                queue.Enqueue((kid, s.CreationTime));
            }
        }
        return Status.Ok;
    }

    /// <summary>
    /// Now, on the clock <see cref="Sample.CreationTime"/> uses, to tell a process that started after a given moment: on
    /// Windows FILETIME, on Linux clock ticks since boot (<c>/proc/uptime</c> × USER_HZ, the clock of <c>starttime</c>), so a
    /// process that appeared between two ticks gets its CPU counted at its first reading on both systems (Linux used to skip
    /// it: a build's short-lived processes counted less there). <see cref="long.MaxValue"/> when it cannot be read, which
    /// turns the check off. If the two Linux clocks ever drifted apart (a kernel counting starttime without suspend time),
    /// starttime could only read earlier, so the check would fall back to "not new", never count an old process as new.
    /// </summary>
    public static long CreationClockNow()
    {
        if (OperatingSystem.IsWindows()) return DateTime.UtcNow.ToFileTimeUtc();
        try
        {
            string uptime = File.ReadAllText("/proc/uptime");
            int space = uptime.IndexOf(' ');
            return double.TryParse(space > 0 ? uptime[..space] : uptime, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double seconds)
                ? (long)(seconds * Proc.ClockTicksPerSecond)
                : long.MaxValue;
        }
        catch (Exception)
        {
            return long.MaxValue;
        }
    }

    private static int CountLogicalProcessors()
    {
        try
        {
            int count = OperatingSystem.IsWindows() ? Win.CountLogicalProcessors() : Proc.CountLogicalProcessors();
            if (count > 0) return count;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ProcessUsage] processor count: {ex.Message}");
        }
        return Environment.ProcessorCount;
    }

    [SupportedOSPlatform("windows")]
    private static class Win
    {
        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        private const uint PROCESS_VM_READ = 0x0010;
        private const uint SYNCHRONIZE = 0x00100000;
        private const int ERROR_INVALID_PARAMETER = 87;
        private const uint WAIT_OBJECT_0 = 0;
        private const uint TH32CS_SNAPPROCESS = 0x00000002;
        private const ushort ALL_PROCESSOR_GROUPS = 0xFFFF;

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_MEMORY_COUNTERS_EX2
        {
            public uint cb;
            public uint PageFaultCount;
            public nuint PeakWorkingSetSize;
            public nuint WorkingSetSize;
            public nuint QuotaPeakPagedPoolUsage;
            public nuint QuotaPagedPoolUsage;
            public nuint QuotaPeakNonPagedPoolUsage;
            public nuint QuotaNonPagedPoolUsage;
            public nuint PagefileUsage;
            public nuint PeakPagefileUsage;
            public nuint PrivateUsage;
            public nuint PrivateWorkingSetSize;
            public ulong SharedCommitUsage;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PROCESSENTRY32W
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public nint th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern nint OpenProcess(uint access, bool inheritHandle, int processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(nint handle);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(nint handle, uint milliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessTimes(nint process, out long creation, out long exit, out long kernel, out long user);

        [DllImport("psapi.dll", SetLastError = true)]
        private static extern bool GetProcessMemoryInfo(nint process, ref PROCESS_MEMORY_COUNTERS_EX2 counters, uint size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern nint CreateToolhelp32Snapshot(uint flags, uint processId);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool Process32FirstW(nint snapshot, ref PROCESSENTRY32W entry);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool Process32NextW(nint snapshot, ref PROCESSENTRY32W entry);

        [DllImport("kernel32.dll")]
        private static extern uint GetActiveProcessorCount(ushort groupNumber);

        public static Status TrySample(int pid, out Sample sample)
        {
            sample = default;
            nint handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_VM_READ | SYNCHRONIZE, false, pid);
            if (handle == 0)
                return Marshal.GetLastPInvokeError() == ERROR_INVALID_PARAMETER ? Status.NotFound : Status.Failed;

            try
            {
                // Signalled = exited; only an open handle somewhere still keeps the PID from being reused.
                if (WaitForSingleObject(handle, 0) == WAIT_OBJECT_0) return Status.NotFound;
                if (!GetProcessTimes(handle, out long created, out _, out long kernel, out long user)) return Status.Failed;

                var counters = new PROCESS_MEMORY_COUNTERS_EX2 { cb = (uint)Marshal.SizeOf<PROCESS_MEMORY_COUNTERS_EX2>() };
                if (!GetProcessMemoryInfo(handle, ref counters, counters.cb)) return Status.Failed;

                long privateBytes = (long)counters.PrivateWorkingSetSize;
                if (privateBytes == 0 && counters.WorkingSetSize != 0)
                {
                    // An older Windows leaves the EX2 field empty: the whole working set is the closest reading left.
                    HasPrivateWorkingSet = false;
                    privateBytes = (long)counters.WorkingSetSize;
                }

                sample = new Sample(created, kernel + user, privateBytes);
                return Status.Ok;
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        public static IEnumerable<(int Pid, int Parent, string Name)> ReadProcesses()
        {
            nint snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
            if (snapshot == -1 || snapshot == 0) return [];

            var result = new List<(int, int, string)>(512);
            try
            {
                var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
                if (!Process32FirstW(snapshot, ref entry)) return result;
                do
                {
                    result.Add(((int)entry.th32ProcessID, (int)entry.th32ParentProcessID, entry.szExeFile ?? ""));
                }
                while (Process32NextW(snapshot, ref entry));
            }
            finally
            {
                CloseHandle(snapshot);
            }
            return result;
        }

        public static int CountLogicalProcessors() => (int)GetActiveProcessorCount(ALL_PROCESSOR_GROUPS);

        [DllImport("ntdll.dll")]
        private static extern int NtQueryInformationProcess(nint process, int infoClass, nint info, int length, out int returnLength);

        // ProcessCommandLineInformation (Windows 8.1+): a UNICODE_STRING followed by the text it points to. Needs only
        // PROCESS_QUERY_LIMITED_INFORMATION, unlike reading the PEB.
        private const int ProcessCommandLineInformation = 60;

        /// <summary>True when the command line of <paramref name="pid"/> contains any of <paramref name="parts"/> (ignoring
        /// case); false when it cannot be read (an elevated process, or one that just exited).</summary>
        public static bool CommandLineContains(int pid, IReadOnlyList<string> parts)
        {
            nint handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (handle == 0) return false;
            try
            {
                NtQueryInformationProcess(handle, ProcessCommandLineInformation, 0, 0, out int size);
                if (size <= 0 || size > 1 << 20) return false;
                nint buffer = Marshal.AllocHGlobal(size);
                try
                {
                    if (NtQueryInformationProcess(handle, ProcessCommandLineInformation, buffer, size, out _) != 0) return false;
                    // UNICODE_STRING: USHORT Length (bytes), USHORT MaximumLength, then the pointer, aligned to its size.
                    int length = Marshal.ReadInt16(buffer) & 0xFFFF;
                    nint text = Marshal.ReadIntPtr(buffer, IntPtr.Size);
                    if (text == 0 || length == 0) return false;
                    string commandLine = Marshal.PtrToStringUni(text, length / 2);
                    return parts.Any(part => commandLine.Contains(part, StringComparison.OrdinalIgnoreCase));
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                CloseHandle(handle);
            }
        }
    }

    [UnsupportedOSPlatform("windows")]
    private static class Proc
    {
        // /proc reports times in USER_HZ, which the kernel fixes at 100 for user space on every architecture .NET runs
        // on (x64, arm, arm64, s390x, ppc64le). No P/Invoke: "libc" is a linker script on glibc and absent on musl.
        public const long ClockTicksPerSecond = 100;

        /// <summary>The fields of /proc/&lt;pid&gt;/stat after the command name (which may itself contain spaces).</summary>
        private static string[]? ReadStatFields(int pid)
        {
            string stat = File.ReadAllText($"/proc/{pid}/stat");
            int close = stat.LastIndexOf(')');
            if (close < 0 || close + 2 > stat.Length) return null;
            return stat[(close + 2)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        }

        public static Status TrySample(int pid, out Sample sample)
        {
            sample = default;
            string[]? f;
            try
            {
                f = ReadStatFields(pid);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return Status.NotFound;
            }
            // f[0] state, f[1] ppid, f[11] utime, f[12] stime, f[19] starttime (fields 3, 4, 14, 15 and 22 of proc(5)).
            if (f == null || f.Length < 20) return Status.Failed;
            if (f[0] is "Z" or "X") return Status.NotFound;

            long ticks = long.Parse(f[11]) + long.Parse(f[12]);
            long cpu100ns = ticks * 10_000_000 / ClockTicksPerSecond;
            long started = long.Parse(f[19]);

            long privateBytes = 0, rssBytes = 0;
            foreach (string line in File.ReadLines($"/proc/{pid}/status"))
            {
                if (line.StartsWith("RssAnon:", StringComparison.Ordinal)) privateBytes = ParseKb(line);
                else if (line.StartsWith("VmRSS:", StringComparison.Ordinal)) rssBytes = ParseKb(line);
            }

            sample = new Sample(started, cpu100ns, privateBytes > 0 ? privateBytes : rssBytes);
            return Status.Ok;
        }

        private static long ParseKb(string line)
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length >= 2 && long.TryParse(parts[1], out long kb) ? kb * 1024 : 0;
        }

        public static IEnumerable<(int Pid, int Parent, string Name)> ReadProcesses()
        {
            var result = new List<(int, int, string)>(512);
            foreach (string dir in Directory.EnumerateDirectories("/proc"))
            {
                if (!int.TryParse(Path.GetFileName(dir), out int pid)) continue;
                try
                {
                    if (TryParseStat(File.ReadAllText($"/proc/{pid}/stat"), out int parent, out string name))
                        result.Add((pid, parent, name));
                }
                catch (Exception)
                {
                    // The process exited between the directory listing and the read.
                }
            }
            return result;
        }

        /// <summary>True when the command line of <paramref name="pid"/> contains any of <paramref name="parts"/> (false when it
        /// cannot be read: another user's process, or one that just exited).</summary>
        public static bool CommandLineContains(int pid, IReadOnlyList<string> parts)
        {
            try
            {
                string commandLine = File.ReadAllText($"/proc/{pid}/cmdline");
                return parts.Any(part => commandLine.Contains(part, StringComparison.Ordinal));
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static int CountLogicalProcessors()
            => File.ReadLines("/proc/stat").Count(l => l.Length > 3 && l.StartsWith("cpu", StringComparison.Ordinal) && char.IsDigit(l[3]));
    }
}
