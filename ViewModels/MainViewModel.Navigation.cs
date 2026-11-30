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
        OnPropertyChanged(nameof(IsTestsPage));
        OnPropertyChanged(nameof(IsFrontendPage));
        OnPropertyChanged(nameof(IsRemotePage));
        OnPropertyChanged(nameof(IsSettingsPage));
        OnPropertyChanged(nameof(IsNotSettingsPage));
        OnPropertyChanged(nameof(PageTitle));
        OnPropertyChanged(nameof(PageSummaryText));
        // The status bar shows the counter of the page (services, builds or tests).
        UpdateStatusBar();
        // The inspector's output is only polled while the Services page is shown.
        UpdateOutputPolling();
    }

    partial void OnIsSidebarCollapsedChanged(bool value) => _ = _settings.SaveSidebarCollapsedAsync(value);

    public string SidebarToggleTooltip => IsSidebarCollapsed
        ? "Expand sidebar (Ctrl+B)"
        : "Collapse sidebar (Ctrl+B)";

    [RelayCommand]
    private void ToggleSidebar() => IsSidebarCollapsed = !IsSidebarCollapsed;

    // Nav order: 0 Services, 1 Tests, 2 Frontend, 3 Remote servers, 4 Settings. Running services have no page of their own:
    // their state, metrics and Stop button are on their card in Services. The order of the ListBoxItems in MainView must match.
    public bool IsServicesPage => SelectedTabIndex == 0;
    public bool IsTestsPage => SelectedTabIndex == 1;
    public bool IsFrontendPage => SelectedTabIndex == 2;
    public bool IsRemotePage => SelectedTabIndex == 3;
    public bool IsSettingsPage => SelectedTabIndex == 4;
    public bool IsNotSettingsPage => !IsSettingsPage;

    public string PageTitle => SelectedTabIndex switch
    {
        0 => "Services",
        1 => "Tests",
        2 => "Frontend builds",
        3 => "Remote servers",
        _ => "Settings"
    };

    /// <summary>The line under the page title in the top bar: what the page holds.</summary>
    public string PageSummaryText => SelectedTabIndex switch
    {
        0 => IsLoaded
            ? $"{Plural(TotalServicesCount, "service")} · {CollectionServices.Count} in the collection"
            : "No solution loaded. Load one in Settings or with Ctrl+O.",
        1 => TestsSummaryText,
        2 => IsLoaded ? $"{Plural(FrontendProjects.Count, "frontend project")} · build everything or chosen modules" : "No solution loaded.",
        3 => $"{Plural(RemoteCategoryProfiles.Count, "profile")} · open a shell or a remote desktop",
        _ => "Workspace, appearance, shortcuts and development options"
    };

    private static string Plural(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";
}
