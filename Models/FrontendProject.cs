using CommunityToolkit.Mvvm.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace PathwayDevTool.Models
{
    public partial class FrontendProject : ObservableObject
    {
        [ObservableProperty] private string? name;
        [ObservableProperty] private string? projectPath;
        [ObservableProperty] private bool isBuilding = false;
        [ObservableProperty] private string buildStatus = "Ready";
        [ObservableProperty] private string buildOutput = "";
        [ObservableProperty] private DateTime? lastBuildTime;
        [ObservableProperty] private TimeSpan? buildDuration;
        [ObservableProperty] private int buildProgress = 0;
        [ObservableProperty] private bool isConsoleVisible;

        public Process? BuildProcess { get; set; }
        public CancellationTokenSource? BuildCancellation { get; set; }
        public FileSystemWatcher? FileWatcher { get; set; }
        public string? RelativeProjectPath { get; set; }

        // Status helpers used by the UI
        public bool IsSuccess => string.Equals(BuildStatus, "Success", StringComparison.OrdinalIgnoreCase);
        public bool HasFailed => string.Equals(BuildStatus, "Failed", StringComparison.OrdinalIgnoreCase);
        public bool IsCancelled => string.Equals(BuildStatus, "Cancelled", StringComparison.OrdinalIgnoreCase);

        partial void OnBuildStatusChanged(string value)
        {
            OnPropertyChanged(nameof(IsSuccess));
            OnPropertyChanged(nameof(HasFailed));
            OnPropertyChanged(nameof(IsCancelled));
        }
    }
}
