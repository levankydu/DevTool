using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PathwayDevTool.Models;
using PathwayDevTool.Services.Logging;
using System.ComponentModel;
using System.Diagnostics;

namespace PathwayDevTool.ViewModels;

public partial class MainViewModel
{
    // ----- Inspector (Services page): every detail of the selected service and its recent output -----

    // The panel's whole text is laid out again on every update (one SelectableTextBlock, so a selection can span lines). With
    // 200 lines a service printing 20 lines/s cost the UI thread ~45 ms per update, twice a second (~10 % of a core, measured
    // 2026-11-25); the user chose the latest 100 lines. "Open in terminal" follows the whole log. Lines are cut at 600
    // characters: a stack trace line or a JSON dump can run to many KB.
    private const int InspectorOutputLines = 100;
    private const int InspectorOutputLineLength = 600;

    /// <summary>The service shown in the inspector; null closes the inspector (the list takes the whole page).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedService))]
    [NotifyPropertyChangedFor(nameof(SelectedServiceUrl))]
    [NotifyPropertyChangedFor(nameof(SelectedServiceTestProjects))]
    [NotifyPropertyChangedFor(nameof(HasSelectedServiceTests))]
    private Microservice? selectedService;

    public bool HasSelectedService => SelectedService != null;

    /// <summary>The page "Open in browser" opens for the selected service (its swagger for an API).</summary>
    public string SelectedServiceUrl => SelectedService is { } svc ? ServiceUrl(svc) : "";

    /// <summary>The latest output lines of the selected service (one string: the panel is one text block, not a list).</summary>
    [ObservableProperty]
    private string selectedServiceOutput = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoSelectedServiceOutput))]
    private bool hasSelectedServiceOutput;

    public bool HasNoSelectedServiceOutput => !HasSelectedServiceOutput;

    /// <summary>Where the output comes from: "Current run", "Last run" (this session) or "Last run · log file".</summary>
    [ObservableProperty]
    private string selectedServiceOutputSource = "";

    /// <summary>What the empty output panel says.</summary>
    [ObservableProperty]
    private string selectedServiceOutputEmptyText = "";

    /// <summary>Set by the main window: nothing is polled while it is minimized.</summary>
    [ObservableProperty]
    private bool isWindowMinimized;

    /// <summary>
    /// Set by the Services page while text is selected in the output panel: the output is not replaced then (a new text
    /// would drop the selection the user is about to copy); the newest lines appear once the selection is cleared.
    /// </summary>
    [ObservableProperty]
    private bool isOutputSelectionActive;

    partial void OnIsOutputSelectionActiveChanged(bool value)
    {
        if (SelectedService is { } svc) UpdateOutputSource(svc);
        if (!value) PollOutput();
    }

    private DispatcherTimer? _outputTimer;
    private long _outputVersion = long.MinValue;
    private bool _outputFromMemory;
    private bool _outputFileRequested;
    private int _outputRequest;

    partial void OnSelectedServiceChanged(Microservice? oldValue, Microservice? newValue)
    {
        if (oldValue != null)
        {
            oldValue.IsSelected = false;
            oldValue.PropertyChanged -= SelectedService_PropertyChanged;
        }
        if (newValue != null)
        {
            newValue.IsSelected = true;
            newValue.PropertyChanged += SelectedService_PropertyChanged;
        }

        // A selection in the previous service's output does not pause the new one (the page clears it with the text).
        IsOutputSelectionActive = false;
        ResetOutput();
        UpdateOutputPolling();
    }

    partial void OnIsWindowMinimizedChanged(bool value) => UpdateOutputPolling();

    private void SelectedService_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not Microservice svc) return;
        if (e.PropertyName is nameof(Microservice.IsRunning) or nameof(Microservice.IsStarting))
            UpdateOutputSource(svc);
        else if (e.PropertyName == nameof(Microservice.DisplayPort))
            OnPropertyChanged(nameof(SelectedServiceUrl));
    }

    /// <summary>Shows a service in the inspector (a click on its card or row).</summary>
    [RelayCommand]
    private void SelectService(Microservice? service)
    {
        if (service != null && Services.Contains(service))
            SelectedService = service;
    }

    /// <summary>Closes the inspector (its ✕ button, Esc).</summary>
    [RelayCommand]
    private void ClearSelectedService() => SelectedService = null;

    /// <summary>
    /// The output is polled, never pushed: every 500 ms, only while a service is selected, the Services page is shown and
    /// the window is not minimized, and the text is replaced only when the service's log has new lines (a version
    /// check). A chatty service therefore costs at most two text updates a second, and an idle one nothing.
    /// </summary>
    private void UpdateOutputPolling()
    {
        bool wanted = SelectedService != null && IsServicesPage && !IsWindowMinimized && !_monitoringStopped;
        if (!wanted)
        {
            _outputTimer?.Stop();
            return;
        }

        if (_outputTimer == null)
        {
            _outputTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(500) };
            _outputTimer.Tick += (_, _) => PollOutput();
        }

        if (!_outputTimer.IsEnabled)
        {
            _outputTimer.Start();
            PollOutput();
        }
    }

    private void ResetOutput()
    {
        _outputVersion = long.MinValue;
        _outputFromMemory = false;
        _outputFileRequested = false;
        _outputRequest++;
        SetOutput("");
        if (SelectedService is { } svc) UpdateOutputSource(svc);
    }

    private void PollOutput()
    {
        var svc = SelectedService;
        if (svc == null) return;

        try
        {
            // While the user selects text in the panel, nothing is replaced (the version is kept, so the next poll after the
            // selection catches up).
            if (IsOutputSelectionActive && HasSelectedServiceOutput) return;

            if (_processManager.TryGetOutput(svc, _outputVersion, InspectorOutputLines, InspectorOutputLineLength, out var version, out var text))
            {
                // This instance ran the service: its in-memory tail is the newest there is (it also wins over a file read
                // still on its way).
                _outputFromMemory = true;
                _outputRequest++;
                if (text != null)
                {
                    _outputVersion = version;
                    SetOutput(text);
                }
                UpdateOutputSource(svc);
            }
            else if (!_outputFileRequested)
            {
                // Never started by this instance: show the last run from its log file, read once, off the UI thread.
                _outputFileRequested = true;
                _ = LoadOutputFromFileAsync(svc, ++_outputRequest);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Inspector] Output poll failed: {ex.Message}");
        }
    }

    private async Task LoadOutputFromFileAsync(Microservice svc, int request)
    {
        try
        {
            var path = LogFiles.PathForService(svc.Name);
            var text = await Task.Run(() => LogFiles.ReadLastRun(path, InspectorOutputLines, InspectorOutputLineLength));
            if (request != _outputRequest || !ReferenceEquals(SelectedService, svc) || _outputFromMemory) return;

            SetOutput(text);
            UpdateOutputSource(svc);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Inspector] Log read failed: {ex.Message}");
        }
    }

    private void SetOutput(string text)
    {
        if (SelectedServiceOutput != text) SelectedServiceOutput = text;
        HasSelectedServiceOutput = text.Length > 0;
    }

    private void UpdateOutputSource(Microservice svc)
    {
        bool live = svc.IsRunning || svc.IsStarting;
        if (_outputFromMemory)
        {
            SelectedServiceOutputSource = (live ? "Current run" : "Last run")
                + (live && IsOutputSelectionActive ? " · paused while text is selected" : "");
            SelectedServiceOutputEmptyText = live ? "Waiting for output…" : "The last run printed nothing.";
        }
        else
        {
            SelectedServiceOutputSource = HasSelectedServiceOutput ? "Last run · log file" : "";
            SelectedServiceOutputEmptyText = svc.IsRunning
                ? "Started outside this tool: its output is not captured. Restart it here to follow it."
                : "No run recorded yet. Run the service to follow its output here.";
        }
    }

}
