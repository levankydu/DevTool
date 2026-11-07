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
