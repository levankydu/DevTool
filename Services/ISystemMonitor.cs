namespace PathwayDevTool.Services;

public interface ISystemMonitor : IDisposable
{
    void Initialize();
    double GetSystemCpuPercent();
    double GetAvailableRamMb();
    double GetTotalRamMb();
}
