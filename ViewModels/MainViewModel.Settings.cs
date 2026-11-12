using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PathwayDevTool.Services.Ui;
using System.Diagnostics;

namespace PathwayDevTool.ViewModels;

public partial class MainViewModel
{
    // ----- Settings (persisted by the OnXChanged hooks below) -----

    [ObservableProperty]
    private bool saveRecentPaths = true;

    [ObservableProperty]
    private bool applyHotReload;

    [ObservableProperty]
    private bool exposeProcessId;

    [ObservableProperty]
    private bool isDarkMode = true;

    /// <summary>
    /// Services, Frontend and Remote servers show their items as list rows instead of cards. Read in the constructor
    /// (field assignment) so the saved layout is in place before the first frame.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCardView))]
    private bool isListView;

    public bool IsCardView => !IsListView;

    partial void OnIsListViewChanged(bool value) => _ = _settings.SaveListViewAsync(value);

    [RelayCommand]
    private void SetViewMode(string? mode) => IsListView = string.Equals(mode, "List", StringComparison.OrdinalIgnoreCase);

    partial void OnSaveRecentPathsChanged(bool value)
    {
        _ = _settings.SaveSettingsAsync(value);
        if (!value)
        {
            LastPath = null;
            _ = _settings.SaveLastPathAsync(null);
        }
    }

    partial void OnApplyHotReloadChanged(bool value) => _ = _settings.SaveApplyHotReloadAsync(value);

    partial void OnExposeProcessIdChanged(bool value) => _ = _settings.SaveExposeProcessIdAsync(value);

    partial void OnIsDarkModeChanged(bool value)
    {
        _ = _settings.SaveIsDarkModeAsync(value);
        ThemeService.Apply(value);
    }

    public string AppDataPath => _settings.AppDataPath;
    public string AppVersion => typeof(MainViewModel).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    [RelayCommand]
    private static void Exit()
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow?.Close();
    }

    [RelayCommand]
    private async Task About()
        => await _dialog.ShowMessageAsync(
            "Pathway Dev Tool v1.0\n\nA tool for managing microservices during development.\n\n© 2026",
            "About Pathway Dev Tool");

    [RelayCommand]
    private void OpenAppDataFolder()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = _settings.AppDataPath,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[OpenAppDataFolder] {ex.Message}");
            _ = _dialog.ShowMessageAsync($"Could not open the folder:\n{_settings.AppDataPath}\n\n{ex.Message}", "Open folder", MessageIcon.Warning);
        }
    }
}
