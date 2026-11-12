using Avalonia;
using PathwayDevTool.Infrastructure;

namespace PathwayDevTool;

class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // Non-Windows: stop the launched services when the tool is killed (Windows does this with a job object).
        ProcessJob.RegisterShutdownHooks();
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
