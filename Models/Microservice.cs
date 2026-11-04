using CommunityToolkit.Mvvm.ComponentModel;
using System.Diagnostics;

namespace PathwayDevTool.Models
{
    public partial class Microservice : ObservableObject
    {
        [ObservableProperty] private string? name;
        [ObservableProperty] private string? projectPath;
        [ObservableProperty] private int processId = 0;
        [ObservableProperty] private bool isRunning = false;
        [ObservableProperty] private bool isStarting = false;
        [ObservableProperty] private string consoleOutput = "Waiting for output...";
        [ObservableProperty] private bool isConsoleVisible;
        [ObservableProperty] private bool isInCollection = false;
        [ObservableProperty] private double cpuUsage = 0.0;
        [ObservableProperty] private double ramUsageMB = 0.0;
        [ObservableProperty] private int port = 0;

        /// <summary>Port declared in launchSettings.json (available even while stopped).</summary>
        public int ConfiguredPort { get; set; }

        /// <summary>Project path relative to the solution root, for compact display.</summary>
        public string? RelativeProjectPath { get; set; }
        public string? RelativeFolderPath { get; set; }

        public Process? Process { get; set; }

        // Computed display properties
        public string RunButtonText => IsStarting ? "Starting..." : (IsRunning ? "Stop" : "Run");
        public string CollectionButtonText => IsInCollection ? "Remove" : "Add to Collection";
        public string CollectionActionText => IsInCollection ? "Remove" : "Add";
        public string CollectionActionTooltip => IsInCollection ? "Remove from collection" : "Add to collection";
        public string StatusText => IsRunning ? "Running" : "Stopped";
        public bool CanToggle => !IsStarting;

        partial void OnIsRunningChanged(bool value) => NotifyComputedProperties();
        partial void OnIsStartingChanged(bool value) => NotifyComputedProperties();
        partial void OnIsInCollectionChanged(bool value)
        {
            OnPropertyChanged(nameof(CollectionButtonText));
            OnPropertyChanged(nameof(CollectionActionText));
            OnPropertyChanged(nameof(CollectionActionTooltip));
        }

        private void NotifyComputedProperties()
        {
            OnPropertyChanged(nameof(RunButtonText));
            OnPropertyChanged(nameof(CanToggle));
            OnPropertyChanged(nameof(StatusText));
        }
    }
}
