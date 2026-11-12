using Avalonia.Controls;
using Avalonia.Input;
using PathwayDevTool.Models;
using PathwayDevTool.ViewModels;

namespace PathwayDevTool.Views.Pages;

public partial class RemotePage : UserControl
{
    // Drag-to-reorder of the cards and rows: the geometry and the pointer handling are shared with the Services and
    // Frontend pages (Views/ReorderDrag.cs). The templates call the four handlers below.
    private readonly ReorderDrag _drag;

    public RemotePage()
    {
        InitializeComponent();

        _drag = new ReorderDrag(RemoteDropIndicator, (item, index) =>
        {
            if (item is RemoteProfile profile && DataContext is MainViewModel vm)
                vm.ReorderRemoteProfile(profile, index);
        });
    }

    private void RemoteCard_PointerPressed(object? sender, PointerPressedEventArgs e) => _drag.Pressed(sender, e);

    private void RemoteCard_PointerMoved(object? sender, PointerEventArgs e) => _drag.Moved(sender, e);

    private void RemoteCard_PointerReleased(object? sender, PointerReleasedEventArgs e) => _drag.Released(sender, e);

    private void RemoteCard_PointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) => _drag.CaptureLost(sender, e);
}
