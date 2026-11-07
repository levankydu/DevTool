namespace PathwayDevTool.Services.Processes;

/// <summary>
/// Outcome of <see cref="ProcessManager.RunServiceAsync"/>. The manager never shows dialogs itself: the
/// caller decides whether to report a failure on its own (single start) or to collect it into one
/// summary (starting a whole collection).
/// </summary>
/// <param name="Success">The service is running (or already was).</param>
/// <param name="Reason">Human-readable cause of a failure, possibly followed by the last output lines.</param>
/// <param name="Cancelled">The user stopped the service while it was starting; nothing to report.</param>
public sealed record StartResult(bool Success, string? Reason = null, bool Cancelled = false)
{
    /// <summary>
    /// The start failed because a skipped restore (<c>--no-restore</c>) turned out to be stale. Internal to
    /// <see cref="ProcessManager.RunServiceAsync"/>, which retries once with a normal restore and never returns it.
    /// </summary>
    public bool NeedsRestore { get; init; }

    public static StartResult Ok { get; } = new(true);

    public static StartResult Cancel { get; } = new(false, null, true);

    public static StartResult Fail(string reason) => new(false, reason);
}
