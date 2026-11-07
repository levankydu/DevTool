using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;

namespace PathwayDevTool.Models
{
    public partial class FrontendProject : ObservableObject
    {
        [ObservableProperty]
        private string? name;

        [ObservableProperty]
        private string? projectPath;

        [ObservableProperty]
        private bool isBuilding;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsSuccess))]
        [NotifyPropertyChangedFor(nameof(HasFailed))]
        [NotifyPropertyChangedFor(nameof(IsCancelled))]
        private string buildStatus = "Ready";

        [ObservableProperty]
        private DateTime? lastBuildTime;

        [ObservableProperty]
        private TimeSpan? buildDuration;

        [ObservableProperty]
        private int buildProgress;

        public Process? BuildProcess { get; set; }
        public CancellationTokenSource? BuildCancellation { get; set; }
        public FileSystemWatcher? FileWatcher { get; set; }
        public string? RelativeProjectPath { get; set; }

        // Status helpers used by the UI
        public bool IsSuccess => string.Equals(BuildStatus, "Success", StringComparison.OrdinalIgnoreCase);
        public bool HasFailed => string.Equals(BuildStatus, "Failed", StringComparison.OrdinalIgnoreCase);
        public bool IsCancelled => string.Equals(BuildStatus, "Cancelled", StringComparison.OrdinalIgnoreCase);
    }
}
