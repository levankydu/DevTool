using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PathwayDevTool.Services.Monitoring;

public class PlatformSystemMonitor : ISystemMonitor
{
#if WINDOWS
    private ulong _lastIdle;
    private ulong _lastKernel;
    private ulong _lastUser;
    private double _cachedTotalRamMb = -1;
#else
    private long _lastCpuTotal;
    private long _lastCpuIdle;
#endif

    public void Initialize()
    {
#if WINDOWS
        ReadWindowsCpuTimes(out _lastIdle, out _lastKernel, out _lastUser);
#else
        ReadLinuxCpuStats(out _lastCpuTotal, out _lastCpuIdle);
#endif
    }

    public double GetSystemCpuPercent()
    {
#if WINDOWS
        try
        {
            ReadWindowsCpuTimes(out var idle, out var kernel, out var user);

            var idleDelta = idle - _lastIdle;
            var totalDelta = (kernel - _lastKernel) + (user - _lastUser);

            _lastIdle = idle;
            _lastKernel = kernel;
            _lastUser = user;

            if (totalDelta == 0) return 0;
            return Math.Round(Math.Max(0, Math.Min(100, (double)(totalDelta - idleDelta) / totalDelta * 100.0)), 1);
        }
        catch { return 0; }
#else
        return GetLinuxCpuPercent();
#endif
    }

    public double GetAvailableRamMb()
    {
#if WINDOWS
        try
        {
            if (TryGetWindowsMemory(out var totalMb, out var availableMb))
            {
                _cachedTotalRamMb = totalMb;
                return availableMb;
            }
        }
        catch { }
        return 0;
#else
        return GetLinuxAvailableRamMb();
#endif
    }

    public double GetTotalRamMb()
    {
#if WINDOWS
        if (_cachedTotalRamMb > 0) return _cachedTotalRamMb;
        try
        {
            if (TryGetWindowsMemory(out var totalMb, out _))
            {
                _cachedTotalRamMb = totalMb;
                return totalMb;
            }
        }
        catch { }
        return 8192;
#else
        return GetLinuxTotalRamMb();
#endif
    }

    public void Dispose() { }

#if WINDOWS
    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FILETIME idleTime, out FILETIME kernelTime, out FILETIME userTime);

    private static ulong ToUInt64(FILETIME ft) => ((ulong)ft.dwHighDateTime << 32) | ft.dwLowDateTime;

    private static void ReadWindowsCpuTimes(out ulong idle, out ulong kernel, out ulong user)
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

    private static bool TryGetWindowsMemory(out double totalMb, out double availableMb)
    {
        totalMb = 0;
        availableMb = 0;

        var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX)) };
        if (!GlobalMemoryStatusEx(status)) return false;

        totalMb = status.ullTotalPhys / (1024.0 * 1024.0);
        availableMb = status.ullAvailPhys / (1024.0 * 1024.0);
        return true;
    }
#endif

#if !WINDOWS
    private double GetLinuxCpuPercent()
    {
        try
        {
            ReadLinuxCpuStats(out var total, out var idle);
            var totalDelta = total - _lastCpuTotal;
            var idleDelta = idle - _lastCpuIdle;
            _lastCpuTotal = total;
            _lastCpuIdle = idle;
            if (totalDelta == 0) return 0;
            return Math.Max(0, Math.Min(100, (double)(totalDelta - idleDelta) / totalDelta * 100.0));
        }
        catch { return 0; }
    }

    private static void ReadLinuxCpuStats(out long total, out long idle)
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

    private static double GetLinuxAvailableRamMb()
    {
        try
        {
            foreach (var line in File.ReadLines("/proc/meminfo"))
            {
                if (!line.StartsWith("MemAvailable:")) continue;
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && double.TryParse(parts[1], out var kb))
                    return kb / 1024.0;
            }
        }
        catch { }
        return 0;
    }

    private static double GetLinuxTotalRamMb()
    {
        try
        {
            foreach (var line in File.ReadLines("/proc/meminfo"))
            {
                if (!line.StartsWith("MemTotal:")) continue;
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && double.TryParse(parts[1], out var kb))
                    return kb / 1024.0;
            }
        }
        catch { }
        return 8192;
    }
#endif
}
