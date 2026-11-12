using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Input;
using PathwayDevTool.Models;
using PathwayDevTool.ViewModels;

namespace PathwayDevTool.Views.Pages;

public partial class FrontendPage : UserControl
{
    // Drag-to-reorder of the cards and rows (Views/ReorderDrag.cs); the order is saved by MainViewModel.ReorderFrontendProject.
    private readonly ReorderDrag _drag;

    public FrontendPage()
    {
        InitializeComponent();

        _drag = new ReorderDrag(FrontendDropIndicator, (item, index) =>
        {
            if (item is FrontendProject project && DataContext is MainViewModel vm)
                vm.ReorderFrontendProject(project, index);
        });
    }

    /// <summary>
    /// A card's / row's Modules button: the module picker in a window of its own (modal over the app). It only chooses the
    /// modules (Save / Cancel); the build is started with the card's Build button.
    /// </summary>
    private async void ModulePicker_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not FrontendProject project) return;
        if (TopLevel.GetTopLevel(this) is not Window owner) return;

        try { await new ModulePickerWindow(project).ShowDialog(owner); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[ModulePicker] {ex.Message}"); }
    }

    private void FrontendCard_PointerPressed(object? sender, PointerPressedEventArgs e) => _drag.Pressed(sender, e);

    private void FrontendCard_PointerMoved(object? sender, PointerEventArgs e) => _drag.Moved(sender, e);

    private void FrontendCard_PointerReleased(object? sender, PointerReleasedEventArgs e) => _drag.Released(sender, e);

    private void FrontendCard_PointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) => _drag.CaptureLost(sender, e);
}
