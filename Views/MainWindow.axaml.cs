using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using PathwayDevTool.Services.Ui;
using PathwayDevTool.ViewModels;

namespace PathwayDevTool.Views;

public partial class MainWindow : Window
{
    private MainViewModel? _viewModel;
    private bool _isClosing;

    public MainWindow() { InitializeComponent(); }

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = _viewModel;

        Closing += MainWindow_Closing;
        KeyDown += MainWindow_KeyDown;
    }

    private void MainWindow_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.O && e.KeyModifiers == KeyModifiers.Control)
            _viewModel?.LoadCommand.Execute(null);
        else if (e.Key == Key.B && e.KeyModifiers == KeyModifiers.Control)
            _viewModel?.ToggleSidebarCommand.Execute(null);
        else if (e.Key == Key.Escape && _viewModel is { IsServicesPage: true, HasSelectedService: true })
        {
            // Esc closes the inspector (the service details). Handled here, on the window, and not in MainView: a click on a
            // card does not move the focus, so with nothing focused the key never reaches MainView. An Esc that a control
            // used first (the search box clears itself, an open drop-down closes) arrives handled and does not get here.
            _viewModel.ClearSelectedServiceCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _viewModel is { IsTestsPage: true, HasSelectedTestProject: true })
        {
            // The same for the Tests page's inspector.
            _viewModel.ClearSelectedTestProjectCommand.Execute(null);
            e.Handled = true;
        }
    }

    // The inspector's output is not polled while the window is minimized.
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WindowStateProperty && _viewModel != null)
            _viewModel.IsWindowMinimized = WindowState == WindowState.Minimized;
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        WindowChrome.ApplyTitleBar(this);
    }

    private async void MainWindow_Closing(object? sender, WindowClosingEventArgs e)
    {
        if (_isClosing || _viewModel == null) return;

        // A service that is still starting already owns a process, so it counts like a running one.
        var running = _viewModel.Services.Count(s => s.IsRunning || s.IsStarting);
        if (running > 0)
        {
            e.Cancel = true;
            var confirmed = await _viewModel.DialogService.ConfirmAsync(
                $"There are {running} service(s) still running or starting.\n\nStop them before closing?",
                "Confirm Exit");
            if (confirmed)
            {
                _viewModel.Cleanup();
                _isClosing = true;
                Close();
            }
        }
        else
        {
            _viewModel.Cleanup();
        }
    }
}
