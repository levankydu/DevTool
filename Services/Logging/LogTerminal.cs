using System.Diagnostics;
using System.Text;
using PathwayDevTool.Infrastructure;

namespace PathwayDevTool.Services.Logging;

/// <summary>
/// Opens a terminal of the host system that follows a log file: PowerShell (<c>pwsh</c> when installed,
/// otherwise Windows PowerShell) running <c>Get-Content -Wait</c> on Windows, the first terminal emulator found
/// running <c>tail -F</c> on Linux. The terminal only reads the file, so closing it or pressing Ctrl+C never
/// touches the service, and it is deliberately not part of the process job: it stays open after the tool
/// closes so the last output can still be read.
/// </summary>
public static class LogTerminal
{
    // How far back from the end of the file the start of the latest run is searched for. A run longer than this
    // shows its last RunSearchWindow lines instead of all of them.
    private const int RunSearchWindow = 5000;

    /// <summary>Opens the terminal. Throws <see cref="InvalidOperationException"/> (message includes the log path) when it cannot.</summary>
    public static void Open(string title, string logPath)
    {
        // Get-Content / tail fail on a file that does not exist yet (a service that never ran).
        LogFiles.EnsureFile(logPath);

        ProcessStartInfo startInfo;
        if (OperatingSystem.IsWindows())
            startInfo = WindowsStartInfo(title, logPath);
        else if (OperatingSystem.IsLinux())
            startInfo = LinuxStartInfo(logPath);
        else
            throw new InvalidOperationException($"Opening a terminal is only supported on Windows and Linux.\n\nLog file: {logPath}");

        try
        {
            Process.Start(startInfo);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Could not open a terminal: {ex.Message}\n\nLog file: {logPath}", ex);
        }
    }

    private static ProcessStartInfo WindowsStartInfo(string title, string logPath)
    {
        string shell = TerminalTools.FindOnPath("pwsh.exe")
            ?? Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

        return new ProcessStartInfo
        {
            FileName = shell,
            Arguments = BuildWindowsArguments(title, logPath),
            // A shell-executed console program gets its own new window (the tool itself has no console).
            UseShellExecute = true
        };
    }

    /// <summary>
    /// The command line for PowerShell. The script travels as <c>-EncodedCommand</c> (UTF-16 base64), which
    /// sidesteps every quoting problem a path with spaces, apostrophes or non-ASCII characters would cause.
    /// </summary>
    internal static string BuildWindowsArguments(string title, string logPath)
    {
        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(BuildPowerShellScript(title, logPath)));
        return $"-NoLogo -NoProfile -NoExit -EncodedCommand {encoded}";
    }

    /// <summary>
    /// Shows the latest run only (the file holds every run, each starting with a <c>===== name started time =====</c>
    /// header): it finds the last header among the final <see cref="RunSearchWindow"/> lines, prints from there and
    /// keeps following the file. For a stopped service that is its last run, for a running one the current run.
    /// </summary>
    internal static string BuildPowerShellScript(string title, string logPath)
        // OutputEncoding: the log is UTF-8; without this the console prints non-ASCII text through its OEM code page.
        => "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; "
         + $"$Host.UI.RawUI.WindowTitle = {PowerShellQuote(title)}; "
         + $"$f = {PowerShellQuote(logPath)}; "
         + $"$recent = @(Get-Content -LiteralPath $f -Tail {RunSearchWindow} -Encoding UTF8); "
         + "$n = $recent.Count; "
         + "for ($i = $recent.Count - 1; $i -ge 0; $i--) { if ($recent[$i] -like '===== * started *') { $n = $recent.Count - $i; break } }; "
         + "Get-Content -LiteralPath $f -Tail $n -Wait -Encoding UTF8";

    /// <summary>
    /// A PowerShell single-quoted literal. Besides <c>'</c>, PowerShell also treats the typographic single
    /// quotes as quote characters; a quote character is written literally by doubling it.
    /// </summary>
    internal static string PowerShellQuote(string value)
    {
        const string quoteChars = "'‘’‚‛";
        var builder = new StringBuilder(value.Length + 2).Append('\'');
        foreach (char c in value)
        {
            builder.Append(c);
            if (quoteChars.Contains(c)) builder.Append(c);
        }
        return builder.Append('\'').ToString();
    }

    private static ProcessStartInfo LinuxStartInfo(string logPath)
    {
        var (exe, prefix) = TerminalTools.FindTerminalEmulator();
        if (exe is null)
        {
            throw new InvalidOperationException(
                "No terminal emulator found (looked for x-terminal-emulator, gnome-terminal, konsole, xfce4-terminal, "
                + $"mate-terminal, tilix, xterm, alacritty, kitty).\n\nLog file: {logPath}");
        }

        // Same idea as the PowerShell script: start at the last run header (searched in the final lines), then follow.
        // -F follows the file by name, so it keeps working across a rotation. The arguments go through ArgumentList
        // (no shell parses them), so the script and the path need no quoting.
        string script =
            $"f=\"$1\"; total=$(tail -n {RunSearchWindow} \"$f\" | wc -l); "
            + $"last=$(tail -n {RunSearchWindow} \"$f\" | grep -n '^===== .* started ' | tail -n 1 | cut -d: -f1); "
            + "if [ -n \"$last\" ]; then n=$((total - last + 1)); else n=$total; fi; "
            + "exec tail -n \"$n\" -F \"$f\"";

        var startInfo = new ProcessStartInfo { FileName = exe, UseShellExecute = false };
        foreach (string token in prefix.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            startInfo.ArgumentList.Add(token);
        foreach (string token in new[] { "sh", "-c", script, "sh", logPath })
            startInfo.ArgumentList.Add(token);
        return startInfo;
    }
}
