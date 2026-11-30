using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PathwayDevTool.Models;
using PathwayDevTool.Services.Remote;
using PathwayDevTool.Services.Ui;

namespace PathwayDevTool.ViewModels;

public partial class MainViewModel
{
    // ----- Remote servers -----

    [ObservableProperty]
    private RemoteProfile? editingRemoteProfile;

    private RemoteProfile? _editingRemoteOriginal;

    [ObservableProperty]
    private int remoteProfilesCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRemoteCategoryAll))]
    [NotifyPropertyChangedFor(nameof(IsRemoteCategoryWindows))]
    [NotifyPropertyChangedFor(nameof(IsRemoteCategoryLinux))]
    private string remoteCategoryFilter = "All";

    partial void OnRemoteCategoryFilterChanged(string value) => RebuildRemoteCategoryProfiles();

    public bool IsEditingRemote => EditingRemoteProfile != null;
    public string RemoteEditorTitle => _editingRemoteOriginal == null ? "New profile" : "Edit profile";
    public string RemoteEmptyText => "No profiles yet. Create one with the button above.";

    public bool IsRemoteCategoryAll => RemoteCategoryFilter == "All";
    public bool IsRemoteCategoryWindows => RemoteCategoryFilter == "Windows";
    public bool IsRemoteCategoryLinux => RemoteCategoryFilter == "Linux";
    public bool HasRemoteCategoryProfiles => RemoteCategoryProfiles.Count > 0;
    public bool ShowRemoteCategoryEmpty => RemoteProfilesCount > 0 && !HasRemoteCategoryProfiles;

    public string RemoteCategoryEmptyText => RemoteCategoryFilter switch
    {
        "Windows" => "No Windows profiles yet.",
        "Linux" => "No Linux profiles yet.",
        _ => "No profiles yet."
    };

    public bool HasRemoteProfiles => RemoteProfilesCount > 0;

    #region Remote Servers

    private void RemoteProfiles_CollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        RemoteProfilesCount = RemoteProfiles.Count;
        OnPropertyChanged(nameof(HasRemoteProfiles));
        OnPropertyChanged(nameof(PageSummaryText));
        RebuildRemoteCategoryProfiles();
    }

    [RelayCommand]
    private void SetRemoteCategory(string? category)
    {
        RemoteCategoryFilter = string.Equals(category, "Windows", StringComparison.Ordinal)
            ? "Windows"
            : string.Equals(category, "Linux", StringComparison.Ordinal) ? "Linux" : "All";
    }

    private void RebuildRemoteCategoryProfiles()
    {
        RemoteCategoryProfiles.Clear();
        foreach (var profile in RemoteProfiles)
        {
            if (RemoteCategoryFilter == "All" || profile.OsType == RemoteCategoryFilter)
                RemoteCategoryProfiles.Add(profile);
        }

        OnPropertyChanged(nameof(HasRemoteCategoryProfiles));
        OnPropertyChanged(nameof(ShowRemoteCategoryEmpty));
        OnPropertyChanged(nameof(RemoteCategoryEmptyText));
        OnPropertyChanged(nameof(PageSummaryText));
    }

    public void ReorderRemoteProfile(RemoteProfile? profile, int filteredTarget)
    {
        if (profile == null) return;

        var from = RemoteProfiles.IndexOf(profile);
        if (from < 0) return;

        var others = RemoteCategoryProfiles.Where(p => p != profile).ToList();
        filteredTarget = Math.Clamp(filteredTarget, 0, others.Count);

        int target;
        if (filteredTarget < others.Count)
        {
            target = RemoteProfiles.IndexOf(others[filteredTarget]);
            if (target > from) target--;
        }
        else
        {
            if (others.Count == 0) return;
            target = RemoteProfiles.IndexOf(others[^1]);
            if (target > from) target--;
            target++;
        }

        if (target != from && target >= 0 && target < RemoteProfiles.Count)
        {
            RemoteProfiles.Move(from, target);
            _ = _remoteStore.SaveAllAsync(RemoteProfiles);
        }
    }

    [RelayCommand]
    private void NewRemoteProfile()
    {
        _editingRemoteOriginal = null;
        EditingRemoteProfile = new RemoteProfile
        {
            Name = "",
            OsType = "Windows",
            Port = 3389
        };
        OnPropertyChanged(nameof(RemoteEditorTitle));
        OnPropertyChanged(nameof(IsEditingRemote));
    }

    [RelayCommand]
    private void EditRemoteProfile(RemoteProfile? profile)
    {
        if (profile == null) return;

        _editingRemoteOriginal = profile;
        EditingRemoteProfile = profile.Clone();
        OnPropertyChanged(nameof(RemoteEditorTitle));
        OnPropertyChanged(nameof(IsEditingRemote));
    }

    [RelayCommand]
    private void CancelRemoteProfile()
    {
        _editingRemoteOriginal = null;
        EditingRemoteProfile = null;
        OnPropertyChanged(nameof(RemoteEditorTitle));
        OnPropertyChanged(nameof(IsEditingRemote));
    }

    [RelayCommand]
    private async Task SaveRemoteProfileAsync()
    {
        var editor = EditingRemoteProfile;
        if (editor == null) return;

        try
        {
            var error = RemoteLauncher.Validate(editor);
            if (!string.IsNullOrEmpty(error))
            {
                await _dialog.ShowMessageAsync(error, "Save profile", MessageIcon.Warning);
                return;
            }

            if (_editingRemoteOriginal != null)
                _editingRemoteOriginal.CopyFrom(editor);
            else
                RemoteProfiles.Add(editor.Clone());

            EditingRemoteProfile = null;
            _editingRemoteOriginal = null;
            OnPropertyChanged(nameof(RemoteEditorTitle));
            OnPropertyChanged(nameof(IsEditingRemote));
            await _remoteStore.SaveAllAsync(RemoteProfiles);
        }
        catch (Exception ex)
        {
            await _dialog.ShowMessageAsync("Could not save the profile: " + ex.Message, "Save profile", MessageIcon.Error);
        }
    }

    [RelayCommand]
    private async Task DeleteRemoteProfileAsync(RemoteProfile? profile)
    {
        if (profile == null) return;
        if (!await _dialog.ConfirmAsync($"Delete profile \u201c{profile.Name}\u201d?", "Delete profile")) return;

        RemoteProfiles.Remove(profile);
        await _remoteStore.SaveAllAsync(RemoteProfiles);
    }

    [RelayCommand]
    private async Task ConnectRemoteProfile(RemoteProfile? profile)
    {
        if (profile == null) return;

        try
        {
            await RemoteLauncher.LaunchAsync(profile);
        }
        catch (Exception ex)
        {
            _ = _dialog.ShowMessageAsync(ex.Message, "Connect", MessageIcon.Error);
        }
    }

    [RelayCommand]
    private void SetRemoteOs(string? osType)
    {
        if (EditingRemoteProfile != null && !string.IsNullOrEmpty(osType))
            EditingRemoteProfile.OsType = osType;
    }

    [RelayCommand]
    private void SetRdpBuiltIn()
    {
        if (EditingRemoteProfile != null)
            EditingRemoteProfile.UseBuiltinRdp = true;
    }

    [RelayCommand]
    private void SetRdpCustom()
    {
        if (EditingRemoteProfile != null)
            EditingRemoteProfile.UseBuiltinRdp = false;
    }

    [RelayCommand]
    private async Task BrowsePemFileAsync()
    {
        var editor = EditingRemoteProfile;
        if (editor == null) return;

        var file = await _dialog.OpenFileAsync("Select SSH key (PEM)", "Key files", "*.pem|*.key|*.ppk|*.*", editor.PemPath ?? "");
        if (!string.IsNullOrEmpty(file))
        {
            editor.PemPath = file;
            editor.PasswordPlain = "";
        }
    }

    [RelayCommand]
    private async Task BrowseRdpClientAsync()
    {
        var editor = EditingRemoteProfile;
        if (editor == null) return;

        // A Linux executable has no extension, so "*.exe" would hide every program there.
        var patterns = OperatingSystem.IsWindows() ? "*.exe" : "*";
        var file = await _dialog.OpenFileAsync("Select the remote application", "Applications", patterns, editor.RdpClientPath ?? "");
        if (!string.IsNullOrEmpty(file))
            editor.RdpClientPath = file;
    }

    #endregion
}
