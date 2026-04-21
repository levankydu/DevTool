using CommunityToolkit.Mvvm.ComponentModel;
using PathwayDevTool.Views;
using System.Diagnostics;
using System.IO;

namespace PathwayDevTool.Models
{
    public partial class FrontendProject : ObservableObject
    {
        [ObservableProperty]
        private string? name;

        [ObservableProperty]
        private string? projectPath; // Path to folder containing package.json

        [ObservableProperty]
        private bool isBuilding = false;

        [ObservableProperty]
        private string buildStatus = "Ready"; // Ready, Building, Success, Failed, Not Built

        [ObservableProperty]
        private string buildOutput = "";

        [ObservableProperty]
        private DateTime? lastBuildTime;

        [ObservableProperty]
        private TimeSpan? buildDuration; // Duration of the build

        [ObservableProperty]
        private int buildProgress = 0; // 0-100%

        [ObservableProperty]
        private bool isConsoleVisible;

        public Process? BuildProcess { get; set; }
        public CancellationTokenSource? BuildCancellation { get; set; }
        public BuildConsoleWindow? BuildConsoleWindow { get; set; }
        public FileSystemWatcher? FileWatcher { get; set; }
    }
}
