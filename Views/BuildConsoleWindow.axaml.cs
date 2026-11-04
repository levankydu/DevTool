using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using PathwayDevTool.Services;
using System.Collections.ObjectModel;
using System.Text;

namespace PathwayDevTool.Views;

public partial class BuildConsoleWindow : Window
{
    private readonly StringBuilder _outputBuffer = new();
    private readonly DispatcherTimer _updateTimer;
    private readonly object _lock = new();
    private bool _hasNewOutput;
    private const int MaxLines = 500;

    public ObservableCollection<string> LogLines { get; } = [];
    public string ProjectName { get; private set; } = "Build output";

    public BuildConsoleWindow()
    {
        InitializeComponent();
        DataContext = this;
        _updateTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _updateTimer.Tick += FlushBuffer;
        _updateTimer.Start();
    }

    public BuildConsoleWindow(string projectName, string initialOutput)
    {
        InitializeComponent();
        DataContext = this;
        ProjectName = projectName;
        Title = $"Build Console - {projectName}";

        if (!string.IsNullOrEmpty(initialOutput))
            AddLines(initialOutput);

        _updateTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _updateTimer.Tick += FlushBuffer;
        _updateTimer.Start();
    }

    private void AddLines(string output)
    {
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Take(MaxLines))
            LogLines.Add(line);
    }

    private void FlushBuffer(object? sender, EventArgs e)
    {
        if (!_hasNewOutput) return;
        lock (_lock)
        {
            if (_outputBuffer.Length == 0) return;
            var text = _outputBuffer.ToString();
            _outputBuffer.Clear();
            _hasNewOutput = false;

            foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                LogLines.Add(line);
                if (LogLines.Count > MaxLines) LogLines.RemoveAt(0);
            }
            ScrollToEnd();
        }
    }

    private void ClearButton_Click(object? sender, RoutedEventArgs e)
    {
        LogLines.Clear();
        lock (_lock) { _outputBuffer.Clear(); _hasNewOutput = false; }
    }

    private async void CopyButton_Click(object? sender, RoutedEventArgs e)
    {
        if (LogLines.Count == 0) return;

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard != null)
            await clipboard.SetTextAsync(string.Join(Environment.NewLine, LogLines));
    }

    public void SetOutput(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        lock (_lock) { _outputBuffer.Clear(); _outputBuffer.Append(text); _hasNewOutput = true; }
    }

    public void ScrollToEnd()
    {
        try
        {
            if (LogListBox.ItemCount > 0)
                LogListBox.ScrollIntoView(LogListBox.Items[LogListBox.ItemCount - 1]!);
        }
        catch { }
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        WindowChrome.ApplyDarkTitleBar(this);
    }

    protected override void OnClosed(EventArgs e)
    {
        _updateTimer.Stop();
        base.OnClosed(e);
    }
}
