using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PathwayDevTool.Infrastructure;

/// <summary>
/// Starts child processes inside a Windows Job Object flagged <c>KILL_ON_JOB_CLOSE</c>: when the tool exits
/// or crashes, Windows closes the job handle and kills every service it launched, so no orphaned
/// <c>dotnet</c> processes keep ports busy. Linux has no job object: there the processes are remembered, and
/// <see cref="RegisterShutdownHooks"/> kills them when the tool is asked to stop (SIGTERM / SIGINT / SIGHUP) or exits
/// without going through <c>MainViewModel.Cleanup</c>. Only SIGKILL (or a crash) can still leave them behind.
/// </summary>
public static class ProcessJob
{
    // Linux only: every process started here and not yet exited, by PID.
    private static readonly ConcurrentDictionary<int, Process> Tracked = new();
    private static readonly List<PosixSignalRegistration> SignalRegistrations = [];

    public static Process? Start(ProcessStartInfo startInfo)
    {
        var process = Process.Start(startInfo);
        if (process == null) return null;

        if (OperatingSystem.IsWindows())
            WindowsJob.TryAssign(process);
        else
            Track(process);
        return process;
    }

    private static void Track(Process process)
    {
        try
        {
            int pid = process.Id;
            Tracked[pid] = process;
            // Raised at once when the process already exited, so a short-lived one does not stay in the table.
            process.EnableRaisingEvents = true;
            process.Exited += (_, _) => Tracked.TryRemove(pid, out _);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ProcessJob] Track failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Kills the process tree of every service started through <see cref="Start"/> that is still alive. Callable from any
    /// thread (it touches no UI state), so it is what a signal handler uses. Windows: nothing to do, the job object does it.
    /// </summary>
    public static void KillAll()
    {
        foreach (var process in Tracked.Values.ToList())
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Exited between the check and the kill.
            }
        }
    }

    /// <summary>
    /// Non-Windows: makes SIGTERM, SIGINT and SIGHUP (kill, Ctrl+C or closing the launching terminal) and a plain process
    /// exit stop the services first, then the tool, so they do not keep their ports busy for the next start. Call once, at
    /// the start of <c>Main</c>.
    /// </summary>
    public static void RegisterShutdownHooks()
    {
        if (OperatingSystem.IsWindows()) return;

        AppDomain.CurrentDomain.ProcessExit += (_, _) => KillAll();

        foreach (var signal in new[] { PosixSignal.SIGTERM, PosixSignal.SIGINT, PosixSignal.SIGHUP })
        {
            try
            {
                // The registration must stay referenced, or it is collected and the handler silently stops working.
                SignalRegistrations.Add(PosixSignalRegistration.Create(signal, context =>
                {
                    // The default action ends the process at once; the tool exits itself once the services are gone.
                    context.Cancel = true;
                    KillAll();
                    Environment.Exit(ExitCodeFor(context.Signal));
                }));
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ProcessJob] Cannot hook {signal}: {ex.Message}");
            }
        }
    }

    /// <summary>The shell convention: 128 + the signal number.</summary>
    private static int ExitCodeFor(PosixSignal signal) => signal switch
    {
        PosixSignal.SIGHUP => 129,
        PosixSignal.SIGINT => 130,
        _ => 143
    };

    [SupportedOSPlatform("windows")]
    private static class WindowsJob
    {
        private const int JobObjectExtendedLimitInformation = 9;
        private const uint JobObjectLimitKillOnJobClose = 0x2000;

        // The handle is intentionally never closed: it lives as long as the tool, and Windows closes it
        // (killing the job's processes) when the tool exits.
        private static readonly Lazy<IntPtr> Handle = new(Create);

        public static void TryAssign(Process process)
        {
            try
            {
                IntPtr job = Handle.Value;
                if (job == IntPtr.Zero) return;

                if (!AssignProcessToJobObject(job, process.Handle))
                    Debug.WriteLine($"[ProcessJob] Assign failed: {Marshal.GetLastWin32Error()}");
            }
            catch (Exception ex)
            {
                // The process may have exited already; the service still runs, it just is not job-managed.
                Debug.WriteLine($"[ProcessJob] {ex.Message}");
            }
        }

        private static IntPtr Create()
        {
            IntPtr job = CreateJobObjectW(IntPtr.Zero, null);
            if (job == IntPtr.Zero) return IntPtr.Zero;

            var info = new JobObjectExtendedLimitInformationStruct();
            info.BasicLimitInformation.LimitFlags = JobObjectLimitKillOnJobClose;

            int length = Marshal.SizeOf<JobObjectExtendedLimitInformationStruct>();
            IntPtr buffer = Marshal.AllocHGlobal(length);
            try
            {
                Marshal.StructureToPtr(info, buffer, false);
                if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, buffer, (uint)length))
                {
                    Debug.WriteLine($"[ProcessJob] SetInformation failed: {Marshal.GetLastWin32Error()}");
                    return IntPtr.Zero;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
            return job;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectBasicLimitInformation
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public nuint MinimumWorkingSetSize;
            public nuint MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public nuint Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectExtendedLimitInformationStruct
        {
            public JobObjectBasicLimitInformation BasicLimitInformation;
            public IoCounters IoInfo;
            public nuint ProcessMemoryLimit;
            public nuint JobMemoryLimit;
            public nuint PeakProcessMemoryUsed;
            public nuint PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateJobObjectW(IntPtr attributes, string? name);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    }
}
