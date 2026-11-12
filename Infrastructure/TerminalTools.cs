using System.Diagnostics;

namespace PathwayDevTool.Infrastructure;

/// <summary>Helpers shared by everything that opens a terminal or an external program
/// (<see cref="RemoteLauncher"/>, <see cref="LogTerminal"/>).</summary>
internal static class TerminalTools
{
    /// <summary>The emulators <see cref="FindTerminalEmulator"/> looks for, in order, for the "none found" messages.</summary>
    public const string SupportedTerminals =
        "x-terminal-emulator, gnome-terminal, ptyxis, konsole, xfce4-terminal, mate-terminal, tilix, xterm, alacritty, kitty";

    /// <summary>Full path of <paramref name="name"/> found on PATH, or null.</summary>
    public static string? FindOnPath(string name)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        var separator = OperatingSystem.IsWindows() ? ';' : ':';
        foreach (var raw in pathEnv.Split(separator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(raw.Trim().Trim('"'), name);
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }
        return null;
    }

    /// <summary>First terminal emulator found on a Linux host and the switch that makes it run a command.</summary>
    public static (string? exe, string prefix) FindTerminalEmulator()
    {
        var candidates = new (string exe, string prefix)[]
        {
            ("x-terminal-emulator", "-e"),   // Debian/Ubuntu wrapper (Debian policy: -e takes the command and its arguments)
            ("gnome-terminal", "--"),
            ("ptyxis", "--"),                // GNOME's newer terminal (default on Fedora 41+)
            ("konsole", "-e"),               // KDE
            ("xfce4-terminal", "-x"),        // XFCE
            ("mate-terminal", "-x"),         // MATE
            ("tilix", "-e"),                 // takes ONE string after -e, see StartInfoFor
            ("xterm", "-e"),
            ("alacritty", "-e"),
            ("kitty", ""),
        };
        foreach (var (exe, prefix) in candidates)
        {
            var path = FindOnPath(exe);
            if (path is not null) return (path, prefix);
        }
        return (null, "");
    }

    /// <summary>
    /// Start info that runs <paramref name="command"/> (the program first, then its arguments) inside the terminal emulator
    /// found by <see cref="FindTerminalEmulator"/>. The arguments go through <see cref="ProcessStartInfo.ArgumentList"/>, so no
    /// shell parses them and a password or path needs no quoting. Tilix is the exception: its <c>-e</c> takes the whole
    /// command as a single string, so the command is quoted into one.
    /// </summary>
    public static ProcessStartInfo StartInfoFor(string exe, string prefix, IReadOnlyList<string> command)
    {
        var startInfo = new ProcessStartInfo { FileName = exe, UseShellExecute = false };
        foreach (string token in prefix.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            startInfo.ArgumentList.Add(token);

        if (string.Equals(Path.GetFileName(exe), "tilix", StringComparison.Ordinal))
        {
            startInfo.ArgumentList.Add(string.Join(' ', command.Select(CommandLine.ShellQuote)));
        }
        else
        {
            foreach (string token in command)
                startInfo.ArgumentList.Add(token);
        }
        return startInfo;
    }
}
