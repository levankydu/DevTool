using System.Diagnostics;

namespace PathwayDevTool.Infrastructure;

/// <summary>Helpers shared by everything that opens a terminal or an external program
/// (<see cref="RemoteLauncher"/>, <see cref="LogTerminal"/>).</summary>
internal static class TerminalTools
{
    /// <summary>The emulators <see cref="FindTerminalEmulators"/> looks for, in order, for the "none found" messages.</summary>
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

    /// <summary>Every terminal emulator found on a Linux host, in the order of <see cref="SupportedTerminals"/>, each with the
    /// switch that makes it run a command.</summary>
    public static List<(string exe, string prefix)> FindTerminalEmulators()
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
        var found = new List<(string exe, string prefix)>();
        foreach (var (exe, prefix) in candidates)
        {
            var path = FindOnPath(exe);
            if (path is not null) found.Add((path, prefix));
        }
        return found;
    }

    // How long a terminal is watched after it starts. One that cannot open its window exits at once (on the user's Ubuntu the
    // gnome-terminal client and the command it should run were already gone a few seconds after the click); one that works
    // keeps running (Debian / Ubuntu's x-terminal-emulator runs gnome-terminal with --wait) or hands the window over and exits 0.
    private static readonly TimeSpan FailureWindow = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Opens <paramref name="command"/> (the program first, then its arguments) in the first terminal emulator that works
    /// (Linux). The terminals found are started in turn: one that exits with a non-zero code within <see cref="FailureWindow"/>
    /// failed, its error output is kept for the message and the next one is tried. One still running, or one that exited with 0
    /// (a launcher that handed the window to a running server), counts as open. Throws <see cref="InvalidOperationException"/>
    /// when none is installed or every one failed; the message lists each failure. Before this, a terminal that failed was
    /// never noticed: the click did nothing and said nothing.
    /// </summary>
    public static async Task StartInTerminalAsync(IReadOnlyList<string> command)
    {
        var terminals = FindTerminalEmulators();
        if (terminals.Count == 0)
            throw new InvalidOperationException($"No terminal emulator found (looked for {SupportedTerminals}).");

        var failures = new List<string>();
        foreach (var (exe, prefix) in terminals)
        {
            string? failure = await TryStartAsync(StartInfoFor(exe, prefix, command));
            if (failure is null) return;
            Debug.WriteLine($"[Terminal] {exe} failed: {failure}");
            failures.Add($"{Path.GetFileName(exe)}: {failure}");
        }
        throw new InvalidOperationException("No terminal could be opened.\n\n" + string.Join("\n\n", failures));
    }

    /// <summary>Starts one terminal and watches it for <see cref="FailureWindow"/>. Returns null when it is open, otherwise why not.</summary>
    private static async Task<string?> TryStartAsync(ProcessStartInfo terminal)
    {
        // The terminal's error output goes to a file through sh, never to a pipe: a pipe would have to be read for as long as
        // the terminal runs, and after this tool exits a write to it would kill the terminal (SIGPIPE). exec keeps the
        // terminal's own PID and exit code. The file is removed afterwards; a terminal still writing to it keeps its inode.
        string? errorFile = null;
        try { errorFile = Path.GetTempFileName(); } catch (Exception ex) { Debug.WriteLine($"[Terminal] no temp file: {ex.Message}"); }

        var startInfo = new ProcessStartInfo { FileName = "/bin/sh", UseShellExecute = false };
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("exec \"$@\" 2>\"$0\"");
        startInfo.ArgumentList.Add(errorFile ?? "/dev/null");
        startInfo.ArgumentList.Add(terminal.FileName);
        foreach (string argument in terminal.ArgumentList)
            startInfo.ArgumentList.Add(argument);

        try
        {
            using var process = Process.Start(startInfo);
            if (process is null) return "it did not start.";

            using var watch = new CancellationTokenSource(FailureWindow);
            try
            {
                await process.WaitForExitAsync(watch.Token);
            }
            catch (OperationCanceledException)
            {
                return null; // still running: its window is open
            }

            if (process.ExitCode == 0) return null;
            string errors = errorFile is null ? "" : ReadLastLines(errorFile, 15);
            return $"exited with code {process.ExitCode}" + (errors.Length > 0 ? $":\n{errors}" : " without an error message.");
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
        finally
        {
            if (errorFile is not null)
            {
                try { File.Delete(errorFile); } catch { }
            }
        }
    }

    private static string ReadLastLines(string path, int count)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var lines = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return string.Join('\n', lines.TakeLast(count));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Terminal] could not read {path}: {ex.Message}");
            return "";
        }
    }

    /// <summary>
    /// Start info that runs <paramref name="command"/> (the program first, then its arguments) inside a terminal emulator
    /// found by <see cref="FindTerminalEmulators"/>. The arguments go through <see cref="ProcessStartInfo.ArgumentList"/>, so no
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
