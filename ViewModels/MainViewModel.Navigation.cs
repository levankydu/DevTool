using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace PathwayDevTool.ViewModels;

public partial class MainViewModel
{
    // ----- Navigation -----

    [ObservableProperty]
    private int selectedTabIndex;

    // ----- Sidebar -----

    /// <summary>True when the sidebar shows only icons. Read in the constructor so the saved state is
    /// in place before the first frame (no collapse animation at startup).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SidebarToggleTooltip))]
    private bool isSidebarCollapsed;

    partial void OnSelectedTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsServicesPage));
        OnPropertyChanged(nameof(IsFrontendPage));
        OnPropertyChanged(nameof(IsRemotePage));
        OnPropertyChanged(nameof(IsSettingsPage));
        OnPropertyChanged(nameof(IsNotSettingsPage));
        OnPropertyChanged(nameof(PageTitle));
        OnPropertyChanged(nameof(PageSubtitle));
        OnPropertyChanged(nameof(PageCounterText));
        OnPropertyChanged(nameof(ShowPageCounter));
    }

    partial void OnIsSidebarCollapsedChanged(bool value) => _ = _settings.SaveSidebarCollapsedAsync(value);

    public string SidebarToggleTooltip => IsSidebarCollapsed
        ? "Expand sidebar (Ctrl+B)"
        : "Collapse sidebar (Ctrl+B)";

    [RelayCommand]
    private void ToggleSidebar() => IsSidebarCollapsed = !IsSidebarCollapsed;

    // Nav order: 0 Services, 1 Frontend, 2 Remote servers, 3 Settings. Running services have no page of their own:
    // their state, metrics and Stop button are on their card in Services.
    public bool IsServicesPage => SelectedTabIndex == 0;
    public bool IsFrontendPage => SelectedTabIndex == 1;
    public bool IsRemotePage => SelectedTabIndex == 2;
    public bool IsSettingsPage => SelectedTabIndex == 3;
    public bool IsNotSettingsPage => !IsSettingsPage;

    public string PageTitle => SelectedTabIndex switch
    {
        0 => "Services",
        1 => "Frontend builds",
        2 => "Remote servers",
        _ => "Settings"
    };

    public string PageSubtitle => SelectedTabIndex switch
    {
        0 => IsLoaded
            ? "Start, stop and monitor the services of the loaded solution."
            : "Load a solution to get started.",
        1 => "Build and watch the React frontends of the loaded solution.",
        2 => "Saved profiles to open shells or desktops.",
        _ => "Workspace preferences, shortcuts and application information."
    };

    public string PageCounterText => SelectedTabIndex switch
    {
        // Counted from the cards the page shows, so the search filter is reflected.
        0 => $"{_shownRunningCount} running \u00b7 {_shownStoppedCount} stopped",
        1 => $"{FrontendProjects.Count} projects",
        2 => RemoteCategoryProfiles.Count == 1 ? "1 profile" : $"{RemoteCategoryProfiles.Count} profiles",
        _ => string.Empty
    };

    public bool ShowPageCounter => !IsSettingsPage;
}
