using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using PathwayDevTool.Models;
using PathwayDevTool.ViewModels;
using System.ComponentModel;
using ShapePath = Avalonia.Controls.Shapes.Path;

namespace PathwayDevTool.Views;

public partial class MainView : UserControl
{
    private ListSortDirection _servicesSortDir = ListSortDirection.Ascending;
    private ListSortDirection _runningSortDir = ListSortDirection.Ascending;

    public MainView()
    {
        InitializeComponent();
        KeyDown += MainView_KeyDown;
        NavList.SelectionChanged += NavList_SelectionChanged;
        AttachedToVisualTree += (_, _) => AnimatePage();
    }

    private void NavList_SelectionChanged(object? sender, SelectionChangedEventArgs e) => AnimatePage();

    /// <summary>Small fade + upward slide whenever the active page changes.</summary>
    private void AnimatePage()
    {
        if (PageHost is null) return;

        PageHost.Opacity = 0;
        PageHost.RenderTransform = new TranslateTransform(0, 8);

        var animation = new Animation
        {
            Duration = TimeSpan.FromMilliseconds(180),
            Easing = new CubicEaseOut(),
            FillMode = FillMode.Forward,
            Children =
            {
                new KeyFrame
                {
                    Cue = new Cue(0),
                    Setters =
                    {
                        new Setter(Visual.OpacityProperty, 0d),
                        new Setter(TranslateTransform.YProperty, 8d)
                    }
                },
                new KeyFrame
                {
                    Cue = new Cue(1),
                    Setters =
                    {
                        new Setter(Visual.OpacityProperty, 1d),
                        new Setter(TranslateTransform.YProperty, 0d)
                    }
                }
            }
        };

        _ = animation.RunAsync(PageHost);
    }

    /// <summary>Copies the PID or port of a running service and briefly shows a check.</summary>
    private async void CopyValue_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.DataContext is not Microservice svc) return;

        var isPort = string.Equals(button.Tag as string, "port", StringComparison.OrdinalIgnoreCase);
        var value = isPort ? svc.Port : svc.ProcessId;
        if (value <= 0) return;

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return;
        await clipboard.SetTextAsync(value.ToString());

        if (button.Content is not Panel panel) return;
        var copyGlyph = panel.Children.OfType<ShapePath>().FirstOrDefault(p => p.Name == "CopyGlyph");
        var checkGlyph = panel.Children.OfType<ShapePath>().FirstOrDefault(p => p.Name == "CheckGlyph");
        if (copyGlyph is null || checkGlyph is null) return;

        copyGlyph.IsVisible = false;
        checkGlyph.IsVisible = true;
        await Task.Delay(900);
        checkGlyph.IsVisible = false;
        copyGlyph.IsVisible = true;
    }

    private void MainView_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && SearchBox.IsFocused)
        {
            SearchBox.Text = string.Empty;
            e.Handled = true;
        }
    }

    private void ServicesDataGrid_Sorting(object? sender, DataGridColumnEventArgs e)
    {
        e.Handled = true;
        if (!string.Equals(e.Column.Header?.ToString(), "SERVICE", StringComparison.OrdinalIgnoreCase)) return;
        if (DataContext is not MainViewModel vm) return;

        _servicesSortDir = _servicesSortDir == ListSortDirection.Ascending
            ? ListSortDirection.Descending
            : ListSortDirection.Ascending;
        vm.SortStoppedServices(_servicesSortDir);
    }

    private void RunningDataGrid_Sorting(object? sender, DataGridColumnEventArgs e)
    {
        e.Handled = true;
        if (!string.Equals(e.Column.Header?.ToString(), "SERVICE", StringComparison.OrdinalIgnoreCase)) return;
        if (DataContext is not MainViewModel vm) return;

        _runningSortDir = _runningSortDir == ListSortDirection.Ascending
            ? ListSortDirection.Descending
            : ListSortDirection.Ascending;
        vm.SortRunningServices(_runningSortDir);
    }
}
