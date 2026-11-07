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

    /// <summary>Children of every process at this moment (parent PID → child PIDs). Empty when the snapshot fails.</summary>
    public static Dictionary<int, List<int>> SnapshotChildren()
    {
        var children = new Dictionary<int, List<int>>();
        try
        {
            IEnumerable<(int Pid, int Parent)> pairs = OperatingSystem.IsWindows() ? Win.ReadParents() : Proc.ReadParents();
            foreach (var (pid, parent) in pairs)
            {
                if (pid <= 0 || parent <= 0 || pid == parent) continue;
                if (!children.TryGetValue(parent, out var list)) children[parent] = list = [];
                list.Add(pid);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ProcessUsage] snapshot: {ex.Message}");
        }
        return children;
    }

    /// <summary>
    /// Samples <paramref name="rootPid"/> and all of its descendants into <paramref name="into"/> (root first). A child only
    /// counts when it started after its parent, so a PID that was reused by an unrelated process is not pulled in.
    /// Returns the root's status; children that cannot be read are skipped.
    /// </summary>
    public static Status SampleTree(int rootPid, Dictionary<int, List<int>> children, List<(int Pid, Sample Sample)> into)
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
            if (!children.TryGetValue(pid, out var kids)) continue;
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
    /// Now, on the clock <see cref="Sample.CreationTime"/> uses, to tell a process that started after a given moment.
    /// <see cref="long.MaxValue"/> where that comparison is not reliable (Linux), which turns the check off.
    /// </summary>
    public static long CreationClockNow() => OperatingSystem.IsWindows() ? DateTime.UtcNow.ToFileTimeUtc() : long.MaxValue;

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

        public static IEnumerable<(int Pid, int Parent)> ReadParents()
        {
            nint snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
            if (snapshot == -1 || snapshot == 0) return [];

            var result = new List<(int, int)>(512);
            try
            {
                var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
                if (!Process32FirstW(snapshot, ref entry)) return result;
                do
                {
                    result.Add(((int)entry.th32ProcessID, (int)entry.th32ParentProcessID));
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
    }

    [UnsupportedOSPlatform("windows")]
    private static class Proc
    {
        // /proc reports times in USER_HZ, which the kernel fixes at 100 for user space on every architecture .NET runs
        // on (x64, arm, arm64, s390x, ppc64le). No P/Invoke: "libc" is a linker script on glibc and absent on musl.
        private const long ClockTicksPerSecond = 100;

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

        public static IEnumerable<(int Pid, int Parent)> ReadParents()
        {
            var result = new List<(int, int)>(512);
            foreach (string dir in Directory.EnumerateDirectories("/proc"))
            {
                if (!int.TryParse(Path.GetFileName(dir), out int pid)) continue;
                try
                {
                    var f = ReadStatFields(pid);
                    if (f != null && f.Length > 1 && int.TryParse(f[1], out int parent)) result.Add((pid, parent));
                }
                catch (Exception)
                {
                    // The process exited between the directory listing and the read.
                }
            }
            return result;
        }

        public static int CountLogicalProcessors()
            => File.ReadLines("/proc/stat").Count(l => l.Length > 3 && l.StartsWith("cpu", StringComparison.Ordinal) && char.IsDigit(l[3]));
    }
}
