using Avalonia.Controls;
using Avalonia.Input;

namespace PathwayDevTool.Views;

/// <summary>
/// A <see cref="ComboBox"/> whose selection the mouse wheel cannot change while its list is closed. A plain ComboBox that
/// has the keyboard focus (it keeps it after a choice) takes every wheel notch over it as "next item", so scrolling the
/// page with the pointer on it silently changed the choice: one notch turned a frontend's build environment from Zurich
/// into Grau and saved it. Closed, the wheel is left to the page's ScrollViewer; open, the list behaves as usual.
/// Styled as a ComboBox (<c>ComboBox.env-pick</c> matches it).
/// </summary>
public class WheelSafeComboBox : ComboBox
{
    protected override Type StyleKeyOverride => typeof(ComboBox);

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        if (IsDropDownOpen) base.OnPointerWheelChanged(e);
    }
}
