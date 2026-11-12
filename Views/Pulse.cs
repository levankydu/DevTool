using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace PathwayDevTool.Views;

/// <summary>
/// The slow "breathing" of a running status dot: opacity 1 → 0.45 → 1 every 2.4 s, sine eased. The style
/// <c>Ellipse.dot.running</c> (<c>Styles/Feedback.axaml</c>) turns it on with <c>Pulse.IsActive</c>.
/// <para>
/// It is stepped by one shared timer, ten times a second, instead of a XAML animation. An animation is advanced on
/// every display frame, and for each frame the compositor draws the changed area again and copies the whole window to
/// the screen: with ten services running that kept the render thread at about 60 % of a processor core for as long as
/// the window was visible (measured, 60 Hz display). Ten opacity steps a second look the same on an 8 px dot and cost
/// a sixth of that. Nothing is touched while the window is minimized or the dot is on a page that is not shown.
/// </para>
/// </summary>
public static class Pulse
{
    public static readonly AttachedProperty<bool> IsActiveProperty =
        AvaloniaProperty.RegisterAttached<Visual, bool>("IsActive", typeof(Pulse));

    private const double LowOpacity = 0.45;
    private static readonly TimeSpan Period = TimeSpan.FromSeconds(2.4);
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(100);

    // The dots that pulse now (active and in a window), each with the moment its own cycle began: a dot starts at
    // full opacity, like the animation it replaces, whenever its service starts running.
    private static readonly List<(Visual Visual, long StartedAt)> Dots = [];
    private static DispatcherTimer? _timer;

    static Pulse()
    {
        IsActiveProperty.Changed.AddClassHandler<Visual>((visual, _) => OnIsActiveChanged(visual, GetIsActive(visual)));
    }

    public static bool GetIsActive(Visual visual) => visual.GetValue(IsActiveProperty);

    public static void SetIsActive(Visual visual, bool value) => visual.SetValue(IsActiveProperty, value);

    /// <summary>Opacity of a dot whose cycle began <paramref name="elapsed"/> ago.</summary>
    internal static double OpacityAt(TimeSpan elapsed)
    {
        double progress = elapsed.Ticks % Period.Ticks / (double)Period.Ticks;
        double eased = (1 - Math.Cos(Math.PI * progress)) / 2;   // sine ease in-out over the whole cycle
        double depth = 1 - Math.Abs(2 * eased - 1);              // 0 at both ends of the cycle, 1 in the middle
        return 1 - (1 - LowOpacity) * depth;
    }

    private static void OnIsActiveChanged(Visual visual, bool active)
    {
        if (active)
        {
            // The style can apply before the dot is in a window (a card being built) and outlive it (a card of the
            // other layout that was just replaced): only a dot in a window pulses.
            visual.AttachedToVisualTree += OnAttached;
            visual.DetachedFromVisualTree += OnDetached;
            if (TopLevel.GetTopLevel(visual) != null) Add(visual);
        }
        else
        {
            visual.AttachedToVisualTree -= OnAttached;
            visual.DetachedFromVisualTree -= OnDetached;
            Remove(visual);
        }
    }

    private static void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is Visual visual) Add(visual);
    }

    private static void OnDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is Visual visual) Remove(visual);
    }

    private static void Add(Visual visual)
    {
        if (IndexOf(visual) >= 0) return;

        Dots.Add((visual, Stopwatch.GetTimestamp()));
        _timer ??= CreateTimer();
        _timer.Start();
    }

    private static void Remove(Visual visual)
    {
        int index = IndexOf(visual);
        if (index < 0) return;

        Dots.RemoveAt(index);
        // Cleared, not set to 1: a local value would stay on the dot and override any later style.
        visual.ClearValue(Visual.OpacityProperty);
        if (Dots.Count == 0) _timer?.Stop();
    }

    private static int IndexOf(Visual visual)
    {
        for (int i = 0; i < Dots.Count; i++)
            if (ReferenceEquals(Dots[i].Visual, visual)) return i;
        return -1;
    }

    private static DispatcherTimer CreateTimer()
    {
        var timer = new DispatcherTimer { Interval = Step };
        timer.Tick += OnTick;
        return timer;
    }

    private static void OnTick(object? sender, EventArgs e)
    {
        if (Dots.Count == 0) return;

        // A minimized window draws nothing, so its dots are left as they are (every dot lives in the main window).
        if (TopLevel.GetTopLevel(Dots[0].Visual) is Window { WindowState: WindowState.Minimized }) return;

        long now = Stopwatch.GetTimestamp();
        foreach (var (visual, startedAt) in Dots)
        {
            // A dot on a page that is not shown changes nothing on screen: setting it would only be work.
            if (visual.IsEffectivelyVisible)
                visual.Opacity = OpacityAt(Stopwatch.GetElapsedTime(startedAt, now));
        }
    }
}
