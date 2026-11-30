using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace PathwayDevTool.Views;

/// <summary>
/// Drag-to-reorder for the cards / rows of one list page (Remote servers, Services, Frontend). A page forwards the four
/// pointer events of its card and row templates to one instance, passes the drop indicator (a <see cref="Border"/> laid over
/// the page's <see cref="ScrollViewer"/> in the same panel) and receives the dragged item together with its new index
/// among the <b>other</b> items of the list the card sits in.
/// <para>
/// The index is counted in the card's own items panel only. A page with several lists (Services: Collection and Other
/// services) therefore never moves a card into another list: dropping over another list lands at the start or the end of the
/// card's own list. Moving between those lists stays the job of the collection toggle.
/// </para>
/// </summary>
internal sealed class ReorderDrag
{
    // A card sits in its list slot (a ResponsiveWrapPanel slot) with Margin="0,0,12,12": the gap to the
    // next card is on its right and below it. Keep these in step with the card templates' Margin.
    private const double SlotMarginLeft = 0;
    private const double SlotMarginTop = 0;
    private const double SlotMarginRight = 12;
    private const double SlotMarginBottom = 12;

    // The List layout: a row sits in a vertical StackPanel with Margin="0,0,12,4". Keep these in step with that Margin.
    private const double RowMarginLeft = 0;
    private const double RowMarginRight = 12;
    private const double RowMarginBottom = 4;
    private const double RowIndicatorThickness = 3;

    private const double DragThreshold = 6;

    // Auto-scroll: while the pointer is within EdgeZone of the list's top or bottom edge the list scrolls, faster the closer
    // the pointer gets (up to MaxScrollStep px every 30 ms), so a long Services list can be reordered end to end.
    private const double EdgeZone = 56;
    private const double MaxScrollStep = 22;

    private readonly Border _indicator;
    private readonly Action<object, int> _onDrop;
    private readonly Action<object>? _onClick;

    private Border? _card;
    private object? _item;
    private Point _pressPoint;      // window coordinates
    private Vector _pressOffset;    // the list's scroll offset at the press
    private Point _pointer;         // last pointer position, window coordinates
    private Point _pointerInHost;   // last pointer position, in the indicator's parent
    private bool _active;
    private ScrollViewer? _scroll;
    private DispatcherTimer? _timer;
    private Control? _slot;         // the list's container around the dragged card (it is the panel's child)

    /// <param name="indicator">The bar that shows where the card would land; its parent panel is the coordinate space it is placed in.</param>
    /// <param name="onDrop">Called on release with the dragged item and its index among the other items of its list.</param>
    /// <param name="onClick">Called when the card is pressed and released without moving past the drag threshold (a plain
    /// click on the card's body: a press on a button or a drop-down inside it never reaches this helper).</param>
    public ReorderDrag(Border indicator, Action<object, int> onDrop, Action<object>? onClick = null)
    {
        _indicator = indicator;
        _onDrop = onDrop;
        _onClick = onClick;
    }

    private Panel? Host => _indicator.Parent as Panel;

    /// <summary>The List layout stacks the rows in a vertical panel; the Cards layout wraps them.</summary>
    private static bool IsVerticalList(Panel panel) => panel is StackPanel { Orientation: Orientation.Vertical };

    public void Pressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border { DataContext: { } item } card) return;

        var point = e.GetCurrentPoint(null);
        if (!point.Properties.IsLeftButtonPressed) return;

        // Let buttons and drop-down lists inside the card handle their own clicks.
        if (e.Source is Visual source)
        {
            if (source is Button or ComboBox) return;
            foreach (var ancestor in source.GetVisualAncestors())
            {
                if (ancestor == card) break;
                if (ancestor is Button or ComboBox) return;
            }
        }

        Reset();

        _card = card;
        _item = item;
        _pressPoint = _pointer = point.Position;
        _scroll = card.FindAncestorOfType<ScrollViewer>();
        _pressOffset = _scroll?.Offset ?? default;
        _active = false;
        e.Pointer.Capture(card);
    }

    public void Moved(object? sender, PointerEventArgs e)
    {
        if (_card is null) return;

        _pointer = e.GetPosition(null);
        if (Host is { } host) _pointerInHost = e.GetPosition(host);

        if (!_active)
        {
            var delta = _pointer - _pressPoint;
            if (Math.Abs(delta.X) < DragThreshold && Math.Abs(delta.Y) < DragThreshold) return;
            Begin();
        }

        Refresh();
    }

    public void Released(object? sender, PointerReleasedEventArgs e)
    {
        var item = _item;
        if (_card is null || item is null) return;

        if (!_active)
        {
            Reset();
            if (_onClick is not null)
            {
                _onClick(item);
                e.Handled = true;
            }
            return;
        }

        var panel = ItemsPanel;
        var index = panel is null ? -1 : DropIndex(panel, e.GetPosition(panel));

        Reset();

        if (index >= 0) _onDrop(item, index);

        e.Handled = true;
    }

    public void CaptureLost(object? sender, PointerCaptureLostEventArgs e) => Reset();

    /// <summary>The panel that lays out the dragged card's list (the card's nearest panel ancestor; the container around it is no panel).</summary>
    private Panel? ItemsPanel => _card?.GetVisualAncestors().OfType<Panel>().FirstOrDefault();

    private void Begin()
    {
        if (_card is null) return;

        _active = true;
        // "dragging": the card floats above the list (a shadow, Styles/Surfaces.axaml) while it follows the pointer.
        _card.Classes.Add("dragging");
        _card.Opacity = 0.55;
        _card.RenderTransform = new TranslateTransform();

        // The container around the card is the panel's child: raise it above the neighbouring cards while it is dragged.
        if (_card.GetVisualAncestors().FirstOrDefault() is Control slot)
        {
            _slot = slot;
            slot.ZIndex = 10;
        }

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        _timer.Tick += OnTick;
        _timer.Start();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_card is null || !_active) return;

        if (_scroll is { } scroll && Host is { } host && host.TranslatePoint(_pointerInHost, scroll) is { } p)
        {
            var height = scroll.Bounds.Height;
            var step = 0.0;
            if (p.Y < EdgeZone)
                step = -MaxScrollStep * Math.Min(1, (EdgeZone - p.Y) / EdgeZone);
            else if (p.Y > height - EdgeZone)
                step = MaxScrollStep * Math.Min(1, (p.Y - (height - EdgeZone)) / EdgeZone);

            // The offset is coerced into the scrollable range, so an overshoot at either end is harmless.
            if (step != 0)
                scroll.Offset = new Vector(scroll.Offset.X, Math.Max(0, scroll.Offset.Y + step));
        }

        // Also follows the mouse wheel: the card and the bar are placed again from the list's current scroll offset.
        Refresh();
    }

    /// <summary>Puts the dragged card under the pointer and the drop bar where a release would land.</summary>
    private void Refresh()
    {
        if (_card is null || !_active) return;

        // The card keeps its slot in the scrolling list, so it has to follow the pointer's movement plus the list's own
        // scrolling since the press.
        var delta = _pointer - _pressPoint;
        var scrolled = _scroll is null ? default : _scroll.Offset - _pressOffset;
        var x = delta.X + scrolled.X;
        var y = delta.Y + scrolled.Y;

        // The card stays inside the list it belongs to: the pointer may leave it, the card does not. On the Services page
        // that is what keeps a card in its own section (COLLECTION or OTHER SERVICES), where a drop could not put it anyway.
        if (_slot is { } slot && ItemsPanel is { } panel)
        {
            var bounds = slot.Bounds;
            x = Math.Clamp(x, -bounds.X, Math.Max(-bounds.X, panel.Bounds.Width - bounds.Right));
            y = Math.Clamp(y, -bounds.Y, Math.Max(-bounds.Y, panel.Bounds.Height - bounds.Bottom));
        }

        if (_card.RenderTransform is TranslateTransform transform)
        {
            transform.X = x;
            transform.Y = y;
        }

        UpdateIndicator();
    }

    private int DropIndex(Panel panel, Point pointer)
    {
        var vertical = IsVerticalList(panel);
        var index = 0;
        foreach (var child in panel.Children)
        {
            if (child.DataContext == _item) continue;

            var bounds = child.Bounds;
            // A list row spans the whole width, so only the vertical position counts: past the row's middle = after it.
            // Wrapping cards also compare the horizontal position within a line.
            if (vertical
                    ? pointer.Y >= bounds.Y + bounds.Height / 2
                    : pointer.Y >= bounds.Bottom || (pointer.Y >= bounds.Y && bounds.X + bounds.Width / 2 <= pointer.X))
                index++;
        }
        return index;
    }

    private void UpdateIndicator()
    {
        var panel = ItemsPanel;
        if (panel is null || Host is not { } host) return;

        var pointerInPanel = host.TranslatePoint(_pointerInHost, panel);
        if (!pointerInPanel.HasValue)
        {
            _indicator.IsVisible = false;
            return;
        }

        var index = DropIndex(panel, pointerInPanel.Value);
        var others = new List<Control>();
        foreach (var child in panel.Children)
        {
            if (child.DataContext != _item)
                others.Add(child);
        }

        if (others.Count == 0)
        {
            _indicator.IsVisible = false;
            return;
        }

        var panelOrigin = panel.TranslatePoint(new Point(0, 0), host);
        if (!panelOrigin.HasValue)
        {
            _indicator.IsVisible = false;
            return;
        }

        if (IsVerticalList(panel))
        {
            // A horizontal bar in the gap the release would land in: the gap above the row that would follow the dragged one,
            // or below the last row. The gap is the rows' bottom margin; the bar is centred in it and as wide as a row.
            // At the very top the bar is kept inside the list instead of leaving it.
            var gapCentre = (index < others.Count ? others[index].Bounds.Y : others[^1].Bounds.Bottom) - RowMarginBottom / 2;
            var barTop = Math.Max(panelOrigin.Value.Y + gapCentre - RowIndicatorThickness / 2, panelOrigin.Value.Y);

            _indicator.Width = Math.Max(others[0].Bounds.Width - RowMarginLeft - RowMarginRight, 24);
            _indicator.Height = RowIndicatorThickness;
            _indicator.Margin = new Thickness(panelOrigin.Value.X + RowMarginLeft, barTop, 0, 0);
            _indicator.IsVisible = true;
            return;
        }

        // Cards: a vertical bar. The indicator is shared by both layouts, so its width is set here too.
        _indicator.Width = 3;

        Rect bounds;
        double left;
        double top;
        if (index < others.Count)
        {
            bounds = others[index].Bounds;
            // Centred in the gap before this card (the previous slot's right margin); the first card of a line has no gap
            // before it, so the bar sits on its left edge.
            left = bounds.X - (SlotMarginRight - SlotMarginLeft) / 2 - 1.5;
            top = panelOrigin.Value.Y + bounds.Y + SlotMarginTop;
        }
        else
        {
            bounds = others[^1].Bounds;
            // After the last card: in the gap on its right (inside its own slot).
            left = bounds.Right - SlotMarginRight / 2 - 1.5;
            top = panelOrigin.Value.Y + bounds.Y + SlotMarginTop;
        }

        _indicator.Margin = new Thickness(panelOrigin.Value.X + Math.Max(left, 0), top, 0, 0);
        _indicator.Height = Math.Max(bounds.Height - SlotMarginTop - SlotMarginBottom, 24);
        _indicator.IsVisible = true;
    }

    private void Reset()
    {
        if (_timer is not null)
        {
            _timer.Stop();
            _timer.Tick -= OnTick;
            _timer = null;
        }

        _indicator.IsVisible = false;

        if (_card is not null)
        {
            // Clear, not reset: a local value (even null / 1) would keep overriding the item styles afterwards.
            _card.ClearValue(Visual.OpacityProperty);
            _card.ClearValue(Visual.RenderTransformProperty);
            _card.Classes.Remove("dragging");
        }

        if (_slot is not null)
            _slot.ZIndex = 0;

        _card = null;
        _item = null;
        _scroll = null;
        _slot = null;
        _active = false;
    }
}
