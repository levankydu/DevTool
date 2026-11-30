using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;

namespace PathwayDevTool.Views;

public partial class MainView : UserControl
{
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
        // Any other Esc reaches MainWindow, which closes the Services inspector.
    }
}
