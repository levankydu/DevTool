using Microsoft.Extensions.DependencyInjection;
using PathwayDevTool.Services;
using PathwayDevTool.ViewModels;

namespace PathwayDevTool;
public partial class App : System.Windows.Application
{
    public IServiceProvider Services { get; private set; } = null!;

    protected override void OnStartup(System.Windows.StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (s, ex) =>
        {
            System.Windows.MessageBox.Show(ex.Exception.ToString(), "Startup Error");
            ex.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (s, ex) =>
        {
            System.Windows.MessageBox.Show(ex.ExceptionObject?.ToString(), "Fatal Error");
        };

        var services = new ServiceCollection();
        ConfigureServices(services);
        Services = services.BuildServiceProvider();

        var mainWindow = new MainWindow(Services.GetRequiredService<MainViewModel>());
        mainWindow.Show();
        mainWindow.Activate();
        mainWindow.WindowState = System.Windows.WindowState.Normal;
        mainWindow.Topmost = true;
        mainWindow.Topmost = false;
    }

    private static void ConfigureServices(IServiceCollection services)
    {
        // Services (singletons — stateless, shared across VMs)
        services.AddSingleton<IProjectDetector, MicroserviceDetector>();
        services.AddSingleton<SettingsService>();
        services.AddSingleton<ProcessManager>();

        // ViewModels (transient — one instance per window/dialog)
        services.AddTransient<MainViewModel>();
    }
}