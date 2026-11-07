namespace PathwayDevTool.Infrastructure;

/// <summary>Helpers shared by everything that opens a terminal or an external program
/// (<see cref="RemoteLauncher"/>, <see cref="LogTerminal"/>).</summary>
internal static class TerminalTools
{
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
            ("x-terminal-emulator", "-e"),   // Debian/Ubuntu wrapper
            ("gnome-terminal", "--"),
            ("konsole", "-e"),               // KDE
            ("xfce4-terminal", "-x"),        // XFCE
            ("mate-terminal", "-x"),         // MATE
            ("tilix", ""),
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

    /// <summary>Joins tokens into a command line, quoting anything with spaces or quotes.</summary>
    public static string JoinArgs(IEnumerable<string> tokens) => string.Join(" ", tokens.Select(QuoteToken));

    private static string QuoteToken(string token)
        => token.Contains(' ') || token.Contains('"') || token.Contains('\\')
            ? "\"" + token.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\""
            : token;
}
