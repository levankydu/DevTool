using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using FluentIcons.Avalonia;
using PathwayDevTool.Models;
using PathwayDevTool.ViewModels;
using System.ComponentModel;

namespace PathwayDevTool.Views.Pages;

public partial class TestsPage : UserControl
{
    /// <summary>A press that moves further than this is not a click (the same threshold as a drag on the other pages).</summary>
    private const double ClickSlop = 6;

    private MainViewModel? _vm;
    private Control? _pressedItem;
    private Point _pressPoint;

    public TestsPage()
    {
        InitializeComponent();
    }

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
        if (e.PropertyName == nameof(MainViewModel.HasSelectedTestProject)) UpdateInspectorColumn();
    }

    /// <summary>
    /// The inspector only takes room while a test project is selected (see ServicesPage.UpdateInspectorColumn): a 12 px gap
    /// and half the list's width, at least 420 px, no maximum (it keeps its share of a wide window). It is wider than the Services inspector because it lists the test cases (names
    /// like <c>SendMessage_WhenTheRoomIsClosed_Throws</c>) and their stack traces; at the minimum window width the list keeps
    /// two card columns.
    /// </summary>
    private void UpdateInspectorColumn()
    {
        bool open = _vm?.HasSelectedTestProject == true;
        var columns = PageGrid.ColumnDefinitions;
        columns[1].Width = new GridLength(open ? 12 : 0);
        columns[2].MinWidth = open ? 420 : 0;
        columns[2].Width = open ? new GridLength(0.5, GridUnitType.Star) : new GridLength(0);
    }

    // A click on a card or row (no drag on this page: the list is A→Z) shows the project in the inspector. A press on the quick
    // Run / Stop button never gets here: the button handles it.
    private void TestCard_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control item || !e.GetCurrentPoint(item).Properties.IsLeftButtonPressed) return;
        _pressedItem = item;
        _pressPoint = e.GetPosition(item);
    }

    private void TestCard_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        var item = _pressedItem;
        _pressedItem = null;
        if (item == null || !ReferenceEquals(sender, item) || e.InitialPressMouseButton != MouseButton.Left) return;

        var delta = e.GetPosition(item) - _pressPoint;
        if (Math.Abs(delta.X) > ClickSlop || Math.Abs(delta.Y) > ClickSlop) return;

        if (item.DataContext is TestProject project && DataContext is MainViewModel vm)
            vm.SelectTestProjectCommand.Execute(project);
    }

    /// <summary>
    /// A press on a row of the test-case list selects it: alone, or with Ctrl added to / removed from the selection, or with
    /// Shift as a range from the last clicked row (MainViewModel.SelectTestRow). The chevron and the ▶ are buttons: they take
    /// their own press, so it never gets here.
    /// </summary>
    private void TestRow_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control row || DataContext is not MainViewModel vm) return;
        if (!e.GetCurrentPoint(row).Properties.IsLeftButtonPressed) return;

        bool toggle = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        bool range = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        vm.SelectTestRow(row.DataContext, toggle, range, e.ClickCount);
        e.Handled = true;
    }

    /// <summary>Copies a test's name, message and stack trace and briefly shows a check.</summary>
    private async void CopyCase_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.DataContext is not TestCase test) return;

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return;
        await clipboard.SetTextAsync(test.Details);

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
