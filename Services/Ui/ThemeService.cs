using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;

namespace PathwayDevTool.Services.Ui;

/// <summary>
/// Switches the application between the Dark and Light theme variants and keeps the
/// native Windows title bar of every open window in sync.
/// </summary>
public static class ThemeService
{
    /// <summary>Theme currently applied; windows opened later read this to style their title bar.</summary>
    public static bool IsDark { get; private set; } = true;

    public static void Apply(bool dark)
    {
        IsDark = dark;

        if (Application.Current is not { } app) return;
        app.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;

        if (app.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            foreach (var window in desktop.Windows)
                WindowChrome.ApplyTitleBar(window, dark);
        }
    }
}
