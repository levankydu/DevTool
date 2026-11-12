using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using PathwayDevTool.Models;
using PathwayDevTool.ViewModels;
using FluentIcons.Avalonia;

namespace PathwayDevTool.Views.Pages;

public partial class ServicesPage : UserControl
{
    // Drag-to-reorder of the cards and rows (Views/ReorderDrag.cs). Each section (COLLECTION, OTHER SERVICES) is its own
    // ItemsControl, and the drop index is counted in the dragged card's own panel, so a card stays in its section.
    private readonly ReorderDrag _drag;

    public ServicesPage()
    {
        InitializeComponent();

        _drag = new ReorderDrag(ServicesDropIndicator, (item, index) =>
        {
            if (item is Microservice service && DataContext is MainViewModel vm)
                vm.ReorderService(service, index);
        });
    }

    private void ServiceCard_PointerPressed(object? sender, PointerPressedEventArgs e) => _drag.Pressed(sender, e);

    private void ServiceCard_PointerMoved(object? sender, PointerEventArgs e) => _drag.Moved(sender, e);

    private void ServiceCard_PointerReleased(object? sender, PointerReleasedEventArgs e) => _drag.Released(sender, e);

    private void ServiceCard_PointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) => _drag.CaptureLost(sender, e);

    /// <summary>Copies the port or the PID shown on a service card and briefly shows a check.</summary>
    private async void CopyValue_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.DataContext is not Microservice svc) return;

        var isPort = string.Equals(button.Tag as string, "port", StringComparison.OrdinalIgnoreCase);
        var value = isPort ? svc.DisplayPort : svc.ProcessId;
        if (value <= 0) return;

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return;
        await clipboard.SetTextAsync(value.ToString());

        // The glyphs are found by class: a template cannot hold two elements with the same x:Name.
        if (button.Content is not Panel panel) return;
        var copyGlyph = panel.Children.OfType<FluentIcon>().FirstOrDefault(p => p.Classes.Contains("copy-glyph"));
        var checkGlyph = panel.Children.OfType<FluentIcon>().FirstOrDefault(p => p.Classes.Contains("check-glyph"));
        if (copyGlyph is null || checkGlyph is null) return;

        copyGlyph.IsVisible = false;
        checkGlyph.IsVisible = true;
        await Task.Delay(900);
        checkGlyph.IsVisible = false;
        copyGlyph.IsVisible = true;
    }
}
