using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Microsoft.Extensions.DependencyInjection;
using PathwayDevTool.Services;
using PathwayDevTool.Services.Detection;
using PathwayDevTool.Services.Monitoring;
using PathwayDevTool.Services.Processes;
using PathwayDevTool.Services.Ui;
using PathwayDevTool.ViewModels;
using PathwayDevTool.Views;

namespace PathwayDevTool;

public partial class App : Application
{
    public IServiceProvider Services { get; private set; } = null!;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        var services = new ServiceCollection();
        ConfigureServices(services);
        Services = services.BuildServiceProvider();

        // Apply the saved theme before any window exists so there is no flash of the wrong variant.
        ThemeService.Apply(Services.GetRequiredService<SettingsService>().LoadIsDarkMode());

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow(Services.GetRequiredService<MainViewModel>());
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<IProjectDetector, MicroserviceDetector>();
        services.AddSingleton<SettingsService>();
        services.AddSingleton<IDialogService, AvaloniaDialogService>();
        services.AddSingleton<ISystemMonitor, PlatformSystemMonitor>();
        services.AddSingleton<ProcessManager>();
        services.AddTransient<MainViewModel>();
    }
}
