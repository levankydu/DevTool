using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using PathwayDevTool.Models;
using ShapePath = Avalonia.Controls.Shapes.Path;

namespace PathwayDevTool.Views.Pages;

public partial class ServicesPage : UserControl
{
    public ServicesPage()
    {
        InitializeComponent();
    }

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
        var copyGlyph = panel.Children.OfType<ShapePath>().FirstOrDefault(p => p.Classes.Contains("copy-glyph"));
        var checkGlyph = panel.Children.OfType<ShapePath>().FirstOrDefault(p => p.Classes.Contains("check-glyph"));
        if (copyGlyph is null || checkGlyph is null) return;

        copyGlyph.IsVisible = false;
        checkGlyph.IsVisible = true;
        await Task.Delay(900);
        checkGlyph.IsVisible = false;
        copyGlyph.IsVisible = true;
    }
}
