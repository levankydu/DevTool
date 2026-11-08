using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using PathwayDevTool.Models;
using PathwayDevTool.ViewModels;

namespace PathwayDevTool.Views.Pages;

public partial class RemotePage : UserControl
{
    public RemotePage()
    {
        InitializeComponent();
    }


    // The card sits in its list slot with Margin="0,4,12,8" (room above it for the hover lift), so a slot starts 4 px above the
    // card: the drop bar begins 4 px below the card's top edge, i.e. 8 px below the slot's.
    private const double CardTopInset = 8;

    private Border? _remoteDragCard;
    private RemoteProfile? _remoteDragProfile;
    private Control? _remoteDragHost;
    private Point _remoteDragPressPoint;
    private bool _remoteDragActive;

    private void RemoteCard_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border { DataContext: RemoteProfile profile } border) return;

        var currentPoint = e.GetCurrentPoint(null);
        if (!currentPoint.Properties.IsLeftButtonPressed) return;

        // Let buttons inside the card handle their own clicks.
        if (e.Source is Visual source)
        {
            foreach (var ancestor in source.GetVisualAncestors())
            {
                if (ancestor == border) break;
                if (ancestor is Button) return;
            }
        }

        _remoteDragCard = border;
        _remoteDragProfile = profile;
        _remoteDragPressPoint = currentPoint.Position;
        _remoteDragActive = false;
        e.Pointer.Capture(border);
    }

    private void RemoteCard_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_remoteDragCard is null) return;

        var delta = e.GetPosition(null) - _remoteDragPressPoint;
        if (!_remoteDragActive)
        {
            if (Math.Abs(delta.X) < 6 && Math.Abs(delta.Y) < 6) return;

            _remoteDragActive = true;
            // "dragging" first: it drops the hover-lift transform transition, so the card follows the pointer at once.
            _remoteDragCard.Classes.Add("dragging");
            _remoteDragCard.Opacity = 0.55;
            _remoteDragCard.RenderTransform = new TranslateTransform(delta.X, delta.Y);

            if (_remoteDragCard.GetVisualAncestors().FirstOrDefault() is Control host)
            {
                _remoteDragHost = host;
                host.ZIndex = 10;
            }
        }
        else
        {
            if (_remoteDragCard.RenderTransform is TranslateTransform transform)
            {
                transform.X = delta.X;
                transform.Y = delta.Y;
            }

            UpdateRemoteDropIndicator(e.GetPosition((RemoteDropIndicator.Parent as Visual) ?? _remoteDragCard));
        }
    }

    private void RemoteCard_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        var card = _remoteDragCard;
        var profile = _remoteDragProfile;
        if (card is null || profile is null) return;

        if (!_remoteDragActive)
        {
            ResetRemoteCardDrag();
            return;
        }

        Panel? panel = null;
        foreach (var ancestor in card.GetVisualAncestors())
        {
            if (ancestor is Panel p)
            {
                panel = p;
                break;
            }
        }

        var index = panel is null ? -1 : ComputeRemoteDropIndex(profile, panel, e.GetPosition(panel));

        ResetRemoteCardDrag();

        if (index >= 0 && DataContext is MainViewModel vm)
            vm.ReorderRemoteProfile(profile, index);

        e.Handled = true;
    }

    private void RemoteCard_PointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) => ResetRemoteCardDrag();

    private static int ComputeRemoteDropIndex(RemoteProfile profile, Panel panel, Point pointer)
    {
        var index = 0;
        foreach (var child in panel.Children)
        {
            if (child.DataContext == profile) continue;

            var bounds = child.Bounds;
            if (pointer.Y >= bounds.Bottom || (pointer.Y >= bounds.Y && bounds.X + bounds.Width / 2 <= pointer.X))
                index++;
        }
        return index;
    }

    private void UpdateRemoteDropIndicator(Point pointerHost)
    {
        var card = _remoteDragCard;
        var profile = _remoteDragProfile;
        if (card is null || profile is null || RemoteDropIndicator.Parent is not Grid grid) return;

        Panel? panel = null;
        foreach (var ancestor in card.GetVisualAncestors())
        {
            if (ancestor is Panel p)
            {
                panel = p;
                break;
            }
        }
        if (panel is null) return;

        var pointerInPanel = grid.TranslatePoint(pointerHost, panel);
        if (!pointerInPanel.HasValue)
        {
            RemoteDropIndicator.IsVisible = false;
            return;
        }

        var index = ComputeRemoteDropIndex(profile, panel, pointerInPanel.Value);
        var others = new List<Control>();
        foreach (var child in panel.Children)
        {
            if (child.DataContext != profile)
                others.Add(child);
        }

        if (others.Count == 0 || index < 0)
        {
            RemoteDropIndicator.IsVisible = false;
            return;
        }

        var panelOrigin = panel.TranslatePoint(new Point(0, 0), grid);
        if (!panelOrigin.HasValue)
        {
            RemoteDropIndicator.IsVisible = false;
            return;
        }

        Rect bounds;
        double left;
        double top;
        if (index < others.Count)
        {
            bounds = others[index].Bounds;
            left = bounds.X - 7;
            top = panelOrigin.Value.Y + bounds.Y + CardTopInset;
        }
        else
        {
            bounds = others[^1].Bounds;
            var after = bounds.X + bounds.Width + 5;
            if (after + 3 <= panel.Bounds.Width)
            {
                left = after;
                top = panelOrigin.Value.Y + bounds.Y + CardTopInset;
            }
            else
            {
                left = 4;
                top = panelOrigin.Value.Y + bounds.Bottom + CardTopInset + 5;
            }
        }

        RemoteDropIndicator.Margin = new Thickness(panelOrigin.Value.X + Math.Max(left, 2), top, 0, 0);
        RemoteDropIndicator.Height = Math.Max(bounds.Height - 8, 24);
        RemoteDropIndicator.IsVisible = true;
    }

    private void ResetRemoteCardDrag()
    {
        RemoteDropIndicator.IsVisible = false;

        if (_remoteDragCard is not null)
        {
            // Clear, not reset: a local value (even null / 1) would keep overriding the hover-lift style afterwards.
            _remoteDragCard.ClearValue(Visual.OpacityProperty);
            _remoteDragCard.ClearValue(Visual.RenderTransformProperty);
            _remoteDragCard.Classes.Remove("dragging");
        }

        if (_remoteDragHost is not null)
            _remoteDragHost.ZIndex = 0;

        _remoteDragCard = null;
        _remoteDragProfile = null;
        _remoteDragHost = null;
        _remoteDragActive = false;
    }
}
