using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using PathwayDevTool.Models;
using PathwayDevTool.Services;

namespace PathwayDevTool.Views;

public partial class ConsoleWindow : Window
{
    public ConsoleWindow() { InitializeComponent(); }

    public ConsoleWindow(Microservice service)
    {
        InitializeComponent();
        DataContext = service;
        Title = $"Console — {service.Name}";
    }

    private void ClearButton_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is Microservice svc)
            svc.ConsoleOutput = "";
    }

    private async void CopyButton_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not Microservice svc || string.IsNullOrEmpty(svc.ConsoleOutput)) return;

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard != null)
            await clipboard.SetTextAsync(svc.ConsoleOutput);
    }

    public void ScrollToEnd()
    {
        LogScrollViewer.ScrollToEnd();
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        WindowChrome.ApplyDarkTitleBar(this);
    }
}
