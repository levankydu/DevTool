using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PathwayDevTool.Services.Monitoring;

/// <summary>
/// System CPU and memory of the host. The host is decided at run time (<see cref="OperatingSystem.IsWindows"/>), not
/// when the tool is built: a Linux build published from a Windows machine must read <c>/proc</c>, and a compile-time
/// switch would have baked the Windows calls into it.
/// </summary>
public class PlatformSystemMonitor : ISystemMonitor
{
    // Windows: previous GetSystemTimes reading. Linux: previous /proc/stat reading (total and idle jiffies).
    private ulong _lastIdle;
    private ulong _lastKernel;
    private ulong _lastUser;
    private long _lastCpuTotal;
    private long _lastCpuIdle;
    private double _cachedTotalRamMb = -1;

    public void Initialize()
    {
        if (OperatingSystem.IsWindows())
            WindowsApi.ReadCpuTimes(out _lastIdle, out _lastKernel, out _lastUser);
        else
            LinuxProc.ReadCpuStats(out _lastCpuTotal, out _lastCpuIdle);
    }

    public double GetSystemCpuPercent()
    {
        try
        {
            return OperatingSystem.IsWindows() ? GetWindowsCpuPercent() : GetLinuxCpuPercent();
        }
        catch
        {
            return 0;
        }
    }

    public double GetAvailableRamMb()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                if (WindowsApi.TryGetMemory(out var totalMb, out var availableMb))
                {
                    _cachedTotalRamMb = totalMb;
                    return availableMb;
                }
                return 0;
            }
            return LinuxProc.ReadMemInfoMb("MemAvailable:");
        }
        catch
        {
            return 0;
        }
    }

    public double GetTotalRamMb()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                if (_cachedTotalRamMb > 0) return _cachedTotalRamMb;
                if (WindowsApi.TryGetMemory(out var totalMb, out _))
                {
                    _cachedTotalRamMb = totalMb;
                    return totalMb;
                }
                return 8192;
            }

            double total = LinuxProc.ReadMemInfoMb("MemTotal:");
            return total > 0 ? total : 8192;
        }
        catch
        {
            return 8192;
        }
    }

    public void Dispose() { }

    [SupportedOSPlatform("windows")]
    private double GetWindowsCpuPercent()
    {
        WindowsApi.ReadCpuTimes(out var idle, out var kernel, out var user);

        // GetSystemTimes counts idle time inside kernel time, so busy = (kernel + user) - idle.
        var idleDelta = idle - _lastIdle;
        var totalDelta = (kernel - _lastKernel) + (user - _lastUser);

        _lastIdle = idle;
        _lastKernel = kernel;
        _lastUser = user;

        if (totalDelta == 0) return 0;
        return Math.Round(Math.Max(0, Math.Min(100, (double)(totalDelta - idleDelta) / totalDelta * 100.0)), 1);
    }

    [UnsupportedOSPlatform("windows")]
    private double GetLinuxCpuPercent()
    {
        LinuxProc.ReadCpuStats(out var total, out var idle);
        var totalDelta = total - _lastCpuTotal;
        var idleDelta = idle - _lastCpuIdle;
        _lastCpuTotal = total;
        _lastCpuIdle = idle;
        if (totalDelta == 0) return 0;
        return Math.Max(0, Math.Min(100, (double)(totalDelta - idleDelta) / totalDelta * 100.0));
    }

    [SupportedOSPlatform("windows")]
    private static class WindowsApi
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct FILETIME
        {
            public uint dwLowDateTime;
            public uint dwHighDateTime;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetSystemTimes(out FILETIME idleTime, out FILETIME kernelTime, out FILETIME userTime);

        private static ulong ToUInt64(FILETIME ft) => ((ulong)ft.dwHighDateTime << 32) | ft.dwLowDateTime;

        public static void ReadCpuTimes(out ulong idle, out ulong kernel, out ulong user)
        {
            if (!GetSystemTimes(out var idleTime, out var kernelTime, out var userTime))
            {
                idle = kernel = user = 0;
                return;
            }

            idle = ToUInt64(idleTime);
            kernel = ToUInt64(kernelTime);
            user = ToUInt64(userTime);
        }

        [StructLayout(LayoutKind.Sequential)]
        private class MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX lpBuffer);

        public static bool TryGetMemory(out double totalMb, out double availableMb)
        {
            totalMb = 0;
            availableMb = 0;

            var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX)) };
            if (!GlobalMemoryStatusEx(status)) return false;

            totalMb = status.ullTotalPhys / (1024.0 * 1024.0);
            availableMb = status.ullAvailPhys / (1024.0 * 1024.0);
            return true;
        }
    }

    [UnsupportedOSPlatform("windows")]
    private static class LinuxProc
    {
        public static void ReadCpuStats(out long total, out long idle)
        {
            total = 0; idle = 0;
            var line = File.ReadLines("/proc/stat").FirstOrDefault();
            if (line == null) return;
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(long.Parse).ToArray();
            // user nice system idle iowait irq softirq steal guest guest_nice. guest and guest_nice are already counted in
            // user and nice (proc(5)), so only the first eight make up the total; adding them again would count them twice.
            idle = parts.Length > 3 ? parts[3] + (parts.Length > 4 ? parts[4] : 0) : 0;
            total = parts.Take(8).Sum();
        }

        /// <summary>A <c>/proc/meminfo</c> value in MB (the file reports kB), or 0 when the key is missing.</summary>
        public static double ReadMemInfoMb(string key)
        {
            foreach (var line in File.ReadLines("/proc/meminfo"))
            {
                if (!line.StartsWith(key, StringComparison.Ordinal)) continue;
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && double.TryParse(parts[1], out var kb))
                    return kb / 1024.0;
            }
            return 0;
        }
    }
}
