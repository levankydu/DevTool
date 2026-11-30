using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;

namespace PathwayDevTool.Models
{
    public partial class Microservice : ObservableObject
    {
        [ObservableProperty]
        private string? name;

        [ObservableProperty]
        private string? projectPath;

        [ObservableProperty]
        private int processId;

        [ObservableProperty]
        private bool isRunning;

        [ObservableProperty]
        private bool isStarting;

        /// <summary>
        /// Part of a "Run collection" that has not reached this service's group yet. It has no process and no
        /// run id; it only shows the Cancel button so the whole collection looks started at once, and Cancel
        /// removes the service from that run. It becomes <see cref="IsStarting"/> when its group begins.
        /// </summary>
        [ObservableProperty]
        private bool isQueued;

        [ObservableProperty]
        private bool isHotReloading;

        [ObservableProperty]
        private bool hotReloadFailed;

        [ObservableProperty]
        private bool isWatchManaged;

        [ObservableProperty]
        private bool exposeProcessId;

        /// <summary>The service shown in the Services page's inspector (its card / row gets the "selected" look). UI state only.</summary>
        [ObservableProperty]
        private bool isSelected;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CollectionButtonText))]
        [NotifyPropertyChangedFor(nameof(CollectionActionText))]
        [NotifyPropertyChangedFor(nameof(CollectionActionTooltip))]
        private bool isInCollection;

        /// <summary>
        /// Share of all logical processors used by the service process and its child processes over the last monitor
        /// interval. Only meaningful while <see cref="HasCpuSample"/> is true.
        /// </summary>
        [ObservableProperty]
        private double cpuUsage;

        /// <summary>Private working set (Task Manager's "Memory" column) of the service process and its child processes.</summary>
        [ObservableProperty]
        private double ramUsageMB;

        /// <summary>
        /// A CPU percentage needs two readings of the same process; until the second one (2 s after the process was
        /// found, or after a hot-reload restart) the card shows a dash instead of a false 0.0 %.
        /// </summary>
        [ObservableProperty]
        private bool hasCpuSample;

        [ObservableProperty]
        private int port;

        /// <summary>Port declared in launchSettings.json (available even while stopped).</summary>
        public int ConfiguredPort { get; set; }

        /// <summary>From the project file (<c>TargetFramework</c> or <c>TargetFrameworks</c>); null when it is set elsewhere.</summary>
        public string? TargetFramework { get; init; }

        /// <summary>The inspector's framework tag: "net8.0", or a dash when the project file does not say.</summary>
        public string TargetFrameworkText => string.IsNullOrEmpty(TargetFramework) ? "–" : TargetFramework;

        /// <summary>Project path relative to the solution root, for compact display.</summary>
        public string? RelativeProjectPath { get; set; }

        public string? RelativeFolderPath { get; set; }

        /// <summary>
        /// Start-order stage shown as a pill on the service card (Gateway / Core / Service / Realtime). Display only:
        /// set once when the solution loads; the order a collection really starts in is decided by Run collection.
        /// </summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsGatewayGroup))]
        [NotifyPropertyChangedFor(nameof(IsCoreGroup))]
        [NotifyPropertyChangedFor(nameof(IsRealtimeGroup))]
        private string startGroupText = "Service";

        // The card's color follows its group (Service is the default, indigo); see the group-* styles in Styles/Surfaces.axaml.
        public bool IsGatewayGroup => StartGroupText == "Gateway";
        public bool IsCoreGroup => StartGroupText == "Core";
        public bool IsRealtimeGroup => StartGroupText == "Realtime";

        public Process? Process { get; set; }

        private int _runId;

        /// <summary>
        /// Identifies the latest start of this service. Every run captures its id, so late callbacks of an
        /// older run (an <c>Exited</c> event, trailing output) can tell they are stale and must not touch
        /// the state of a newer run.
        /// </summary>
        public int CurrentRunId => Volatile.Read(ref _runId);

        public int BeginRun() => Interlocked.Increment(ref _runId);

        /// <summary>
        /// Process whose CPU/RAM is shown for this service: the port listener, resolved by the
        /// monitor. Independent of <see cref="ProcessId"/>, which is only filled when
        /// "Expose Process ID" is on. Cleared when the service stops.
        /// </summary>
        public int MetricsProcessId { get; set; }

        /// <summary>False when "Expose Process ID" is off: the PID cell shows "–" and hides its copy button.</summary>
        public bool HasProcessId => ProcessId > 0;

        public string ProcessIdText => ProcessId > 0 ? ProcessId.ToString() : "–";

        // Computed display properties
        // A starting service can be cancelled, so its button reads "Cancel" instead of being disabled.
        public string RunButtonText => IsStartPending ? "Cancel" : (IsRunning ? "Stop" : "Run");
        public string RunButtonTooltip => IsStarting
            ? "Cancel the start and stop this service"
            : (IsQueued
                ? "Waiting for the services before it. Cancel removes it from this start"
                : (IsRunning ? "Stop this service" : "Start this service"));

        /// <summary>Starting, or queued behind the groups of a running collection: the Cancel state.</summary>
        public bool IsStartPending => IsStarting || IsQueued;
        public string CollectionButtonText => IsInCollection ? "Remove" : "Add to Collection";
        public string CollectionActionText => IsInCollection ? "Remove" : "Add";
        public string CollectionActionTooltip => IsInCollection ? "Remove from collection" : "Add to collection";
        public string StatusText => IsStarting ? "Starting" : (IsQueued ? "Queued" : (IsHotReloading ? "Hot reload" : (HotReloadFailed ? "Reload failed" : (IsRunning ? "Running" : "Stopped"))));
        public bool IsStatusRunning => IsRunning && !IsHotReloading && !HotReloadFailed;

        // ----- Service card (Services page) -----
        // The status dot follows the same precedence as StatusText: busy (starting / queued / hot reload) before failed.

        /// <summary>Amber dot: starting, queued or rebuilding under dotnet watch.</summary>
        public bool IsStatusBusy => IsStartPending || IsHotReloading;

        /// <summary>Red dot: the watcher's last rebuild failed and no restart has succeeded since.</summary>
        public bool IsStatusFailed => HotReloadFailed && !IsStatusBusy;

        /// <summary>
        /// The service is coming up: started and not listening yet, or restarting under dotnet watch. The card shows an
        /// indeterminate progress bar under the name. A queued service has not started, so it shows none.
        /// </summary>
        public bool IsStartingUp => IsStarting || IsHotReloading;

        /// <summary>The main card button starts the service (green Run).</summary>
        public bool IsRunAction => !IsRunning && !IsStartPending;

        /// <summary>The main card button stops the running service (red Stop).</summary>
        public bool IsStopAction => IsRunning && !IsStartPending;

        /// <summary>CPU and RAM in one line for a compact card ("2.1% · 88 MB"), or the state while not running.</summary>
        public string MetricsLine => IsRunning ? $"{CpuText} · {RamText}" : StatusText;

        // Metrics are only meaningful while the service runs; a stopped card shows dashes, never a stale reading.
        public string CpuText => IsRunning && HasCpuSample ? $"{CpuUsage:F1}%" : "–";
        public string RamText => IsRunning && RamUsageMB > 0 ? $"{RamUsageMB:F0} MB" : "–";

        /// <summary>The port the service listens on while running, otherwise the one from launchSettings.json.</summary>
        public int DisplayPort => IsRunning && Port > 0 ? Port : ConfiguredPort;

        partial void OnCpuUsageChanged(double value)
        {
            OnPropertyChanged(nameof(CpuText));
            OnPropertyChanged(nameof(MetricsLine));
        }

        partial void OnHasCpuSampleChanged(bool value)
        {
            OnPropertyChanged(nameof(CpuText));
            OnPropertyChanged(nameof(MetricsLine));
        }

        partial void OnRamUsageMBChanged(double value)
        {
            OnPropertyChanged(nameof(RamText));
            OnPropertyChanged(nameof(MetricsLine));
        }
        partial void OnPortChanged(int value) => OnPropertyChanged(nameof(DisplayPort));

        partial void OnProcessIdChanged(int value)
        {
            OnPropertyChanged(nameof(ProcessIdText));
            OnPropertyChanged(nameof(HasProcessId));
        }

        partial void OnIsRunningChanged(bool value)
        {
            // A stopped service can no longer be hot reloading or failed to reload.
            if (!value)
            {
                IsHotReloading = false;
                HotReloadFailed = false;
                MetricsProcessId = 0;
                // The next run starts from fresh readings, never from the last ones of this run.
                HasCpuSample = false;
                CpuUsage = 0;
                RamUsageMB = 0;
            }
            NotifyComputedProperties();
        }

        partial void OnIsStartingChanged(bool value) => NotifyComputedProperties();
        partial void OnIsQueuedChanged(bool value) => NotifyComputedProperties();
        partial void OnIsHotReloadingChanged(bool value) => NotifyComputedProperties();
        partial void OnHotReloadFailedChanged(bool value) => NotifyComputedProperties();
        partial void OnIsWatchManagedChanged(bool value) => NotifyComputedProperties();
        partial void OnExposeProcessIdChanged(bool value) => NotifyComputedProperties();

        private void NotifyComputedProperties()
        {
            OnPropertyChanged(nameof(IsStartPending));
            OnPropertyChanged(nameof(RunButtonText));
            OnPropertyChanged(nameof(RunButtonTooltip));
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(IsStatusRunning));
            OnPropertyChanged(nameof(ProcessIdText));
            OnPropertyChanged(nameof(IsStatusBusy));
            OnPropertyChanged(nameof(IsStatusFailed));
            OnPropertyChanged(nameof(IsStartingUp));
            OnPropertyChanged(nameof(IsRunAction));
            OnPropertyChanged(nameof(IsStopAction));
            OnPropertyChanged(nameof(CpuText));
            OnPropertyChanged(nameof(RamText));
            OnPropertyChanged(nameof(DisplayPort));
            OnPropertyChanged(nameof(MetricsLine));
        }
    }
}
