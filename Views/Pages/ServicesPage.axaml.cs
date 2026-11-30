using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using PathwayDevTool.Models;
using PathwayDevTool.ViewModels;
using FluentIcons.Avalonia;
using System.ComponentModel;

namespace PathwayDevTool.Views.Pages;

public partial class ServicesPage : UserControl
{
    // Drag-to-reorder of the cards and rows (Views/ReorderDrag.cs). Each section (COLLECTION, OTHER SERVICES) is its own
    // ItemsControl, and the drop index is counted in the dragged card's own panel, so a card stays in its section.
    private readonly ReorderDrag _drag;

    public ServicesPage()
    {
        InitializeComponent();

        // A click on a card or row (no drag) shows the service in the inspector.
        _drag = new ReorderDrag(ServicesDropIndicator,
            (item, index) =>
            {
                if (item is Microservice service && DataContext is MainViewModel vm)
                    vm.ReorderService(service, index);
            },
            item =>
            {
                if (item is Microservice service && DataContext is MainViewModel vm)
                    vm.SelectServiceCommand.Execute(service);
            });

        OutputText.PropertyChanged += OutputText_PropertyChanged;
    }

    private MainViewModel? _vm;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm != null) _vm.PropertyChanged -= ViewModel_PropertyChanged;
        _vm = DataContext as MainViewModel;
        if (_vm != null) _vm.PropertyChanged += ViewModel_PropertyChanged;
        UpdateInspectorColumn();
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.HasSelectedService)) UpdateInspectorColumn();
    }

    /// <summary>
    /// The inspector only takes room while a service is selected: closed, its two columns are 0 wide and the list fills the
    /// page; open, a 12 px gap and a third of the page (0.5*, at least 340 px, no maximum: a fixed cap left the
    /// inspector narrow on a wide window while the list took all the rest). A hidden element in a star column would still keep
    /// the column's share, so the widths are switched here (a ColumnDefinition cannot be styled or bound).
    /// </summary>
    private void UpdateInspectorColumn()
    {
        bool open = _vm?.HasSelectedService == true;
        var columns = PageGrid.ColumnDefinitions;
        columns[1].Width = new GridLength(open ? 12 : 0);
        columns[2].MinWidth = open ? 340 : 0;
        columns[2].Width = open ? new GridLength(0.5, GridUnitType.Star) : new GridLength(0);
    }

    /// <summary>
    /// Keeps the output panel at its newest line while the user has not scrolled up: when the text changes and the view was
    /// at (or near) the bottom, or the text was replaced by another service's, it scrolls to the end once laid out.
    /// </summary>
    private void OutputText_PropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        // A selection in the panel pauses the output refresh, so the text the user is copying stays put.
        if (e.Property == SelectableTextBlock.SelectionStartProperty || e.Property == SelectableTextBlock.SelectionEndProperty)
        {
            if (DataContext is MainViewModel vm)
                vm.IsOutputSelectionActive = OutputText.SelectionStart != OutputText.SelectionEnd;
            return;
        }

        if (e.Property != TextBlock.TextProperty) return;

        var scroll = OutputScroll;
        var wasEmpty = string.IsNullOrEmpty(e.OldValue as string);
        if (wasEmpty || string.IsNullOrEmpty(e.NewValue as string))
            OutputText.ClearSelection();   // another service, or none: an old selection means nothing in the new text
        var atBottom = scroll.Offset.Y >= scroll.Extent.Height - scroll.Viewport.Height - 24;
        if (wasEmpty || atBottom)
            Dispatcher.UIThread.Post(() => scroll.ScrollToEnd(), DispatcherPriority.Background);
    }

    private void ServiceCard_PointerPressed(object? sender, PointerPressedEventArgs e) => _drag.Pressed(sender, e);

    private void ServiceCard_PointerMoved(object? sender, PointerEventArgs e) => _drag.Moved(sender, e);

    private void ServiceCard_PointerReleased(object? sender, PointerReleasedEventArgs e) => _drag.Released(sender, e);

    private void ServiceCard_PointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) => _drag.CaptureLost(sender, e);

    /// <summary>Copies the port, the PID or the URL shown in the inspector and briefly shows a check.</summary>
    private async void CopyValue_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.DataContext is not Microservice svc) return;

        string? value = (button.Tag as string) switch
        {
            "port" => svc.DisplayPort > 0 ? svc.DisplayPort.ToString() : null,
            "pid" => svc.ProcessId > 0 ? svc.ProcessId.ToString() : null,
            "url" => MainViewModel.ServiceUrl(svc),
            _ => null
        };
        if (string.IsNullOrEmpty(value)) return;

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return;
        await clipboard.SetTextAsync(value);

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
