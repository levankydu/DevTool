using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PathwayDevTool.Infrastructure;

/// <summary>
/// Starts child processes inside a Windows Job Object flagged <c>KILL_ON_JOB_CLOSE</c>: when the tool exits
/// or crashes, Windows closes the job handle and kills every service it launched, so no orphaned
/// <c>dotnet</c> processes keep ports busy. On other platforms this is a plain <see cref="Process.Start(ProcessStartInfo)"/>
/// and the services are stopped by <c>MainViewModel.Cleanup</c> instead.
/// </summary>
public static class ProcessJob
{
    public static Process? Start(ProcessStartInfo startInfo)
    {
        var process = Process.Start(startInfo);
        if (process != null && OperatingSystem.IsWindows())
            WindowsJob.TryAssign(process);
        return process;
    }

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
