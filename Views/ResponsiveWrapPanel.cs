using Avalonia;
using Avalonia.Controls;

namespace PathwayDevTool.Views;

/// <summary>
/// The panel of the Cards layout: a <see cref="WrapPanel"/> whose slots share the available width equally. It fits as many
/// slots of at least <see cref="MinItemWidth"/> (the card plus the 12 px gap on its right) as the width allows and
/// stretches them to fill it, so the cards reach the right edge instead of leaving an empty band there. The card templates
/// therefore set no Width. Views/ReorderDrag.cs treats it as wrapping cards (it is not a vertical StackPanel).
/// </summary>
public class ResponsiveWrapPanel : WrapPanel
{
    public static readonly StyledProperty<double> MinItemWidthProperty =
        AvaloniaProperty.Register<ResponsiveWrapPanel, double>(nameof(MinItemWidth), double.NaN);

    static ResponsiveWrapPanel()
    {
        AffectsMeasure<ResponsiveWrapPanel>(MinItemWidthProperty);
    }

    public double MinItemWidth
    {
        get => GetValue(MinItemWidthProperty);
        set => SetValue(MinItemWidthProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var min = MinItemWidth;
        var width = availableSize.Width;
        if (min > 0 && width > 0 && !double.IsInfinity(width))
        {
            var columns = Math.Max(1, (int)Math.Floor(width / min));
            var slot = Math.Floor(width / columns);
            // Only a change of the page's width changes the slot; setting it re-measures once with the same result.
            if (double.IsNaN(ItemWidth) || Math.Abs(ItemWidth - slot) > 0.5)
                ItemWidth = slot;
        }

        return base.MeasureOverride(availableSize);
    }
}
