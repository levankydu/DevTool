using System.Diagnostics;
using PathwayDevTool.Infrastructure;
using PathwayDevTool.Models;

namespace PathwayDevTool.Services.Remote;

/// <summary>Launches remote access for a saved profile on the HOST operating system the app
/// itself runs on (Windows or Linux):
/// • Windows target → RDP. On Windows: built-in <c>mstsc</c> with pre-staged credentials, or the
///   chosen custom client app. From a Linux app host: <c>xfreerdp</c> when installed.
/// • Linux target   → SSH shell. On Windows: a new cmd window running <c>ssh</c> (optionally with
///   a key file) or PuTTY <c>plink</c> when a saved password must be used. From a Linux app host:
///   the system terminal emulator running <c>ssh</c>/<c>plink</c>.
/// A user-chosen custom client application (<see cref="RemoteProfile.UseBuiltinRdp"/> = false) is
/// always honoured, regardless of platform.</summary>
public static class RemoteLauncher
{
    /// <summary>Returns an error message, or empty string when ok.</summary>
    public static string Validate(RemoteProfile profile)
    {
        if (profile is null) return "No profile selected.";
        if (string.IsNullOrWhiteSpace(profile.Name)) return "Profile name is required.";
        if (string.IsNullOrWhiteSpace(profile.Host)) return "Host is required.";
        if (profile.Port is < 1 or > 65535) return "Port must be between 1 and 65535.";
        if (!profile.UseBuiltinRdp && profile.IsWindowsProfile &&
            (string.IsNullOrWhiteSpace(profile.RdpClientPath) || !File.Exists(profile.RdpClientPath)))
            return "Selected RDP application does not exist.";
        if (!profile.IsWindowsProfile && !string.IsNullOrWhiteSpace(profile.PemPath) && !File.Exists(profile.PemPath))
            return "The SSH key file could not be found.";
        return "";
    }

    /// <summary>Starts the session. Throws <see cref="InvalidOperationException"/> when it cannot. An SSH session from a
    /// Linux host completes once its terminal has been seen to stay open (up to 2 s, see
    /// <see cref="TerminalTools.StartInTerminalAsync"/>); everything else completes as soon as the client is started.</summary>
    public static async Task LaunchAsync(RemoteProfile profile)
    {
        var error = Validate(profile);
        if (!string.IsNullOrEmpty(error)) throw new InvalidOperationException(error);

        // A user-chosen client application is honoured on every platform. Only a Windows profile has the option (the editor
        // hides it for Linux profiles), so a stale UseBuiltinRdp = false left from before the profile was switched to Linux
        // must not start a hidden client: Validate does not check its path for a Linux profile either.
        if (profile.IsWindowsProfile && !profile.UseBuiltinRdp)
        {
            Start(BuildCustomClientStartInfo(profile));
            return;
        }

        if (profile.IsWindowsProfile)
        {
            if (OperatingSystem.IsWindows()) LaunchWindowsRdp(profile);
            else if (OperatingSystem.IsLinux()) LaunchRdpFromLinux(profile);
            else throw new InvalidOperationException("Launching an RDP session requires Windows or Linux.");
        }
        else
        {
            if (OperatingSystem.IsWindows()) LaunchLinuxSshFromWindows(profile);
            else if (OperatingSystem.IsLinux()) await LaunchLinuxSshFromLinuxAsync(profile);
            else throw new InvalidOperationException("Launching an SSH session requires Windows or Linux.");
        }
    }

    // ============ Windows app host ============

    private static void LaunchWindowsRdp(RemoteProfile p)
    {
        var mstsc = Path.Combine(Environment.SystemDirectory, "mstsc.exe");
        var cmdkey = Path.Combine(Environment.SystemDirectory, "cmdkey.exe");
        var target = $"TERMSRV/{p.Host}:{PortOf(p)}";

        // Pre-stage credentials so mstsc can log in automatically; the credential
        // manager entry is cleared again shortly after connect.
        if (!string.IsNullOrWhiteSpace(p.PasswordPlain))
        {
            Start(BuildCmdkeyStartInfo(cmdkey, $"/generic:{target}", $"/user:{p.UserName}", $"/pass:{p.PasswordPlain}"));
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(60));
                    Start(BuildCmdkeyStartInfo(cmdkey, $"/delete:{target}"));
                }
                catch { }
            });
        }

        Start(new ProcessStartInfo
        {
            FileName = mstsc,
            Arguments = $"/v:{p.Host}:{PortOf(p)}",
            UseShellExecute = true
        });
    }

    private static void LaunchLinuxSshFromWindows(RemoteProfile p)
    {
        var host = string.IsNullOrWhiteSpace(p.UserName) ? p.Host! : $"{p.UserName}@{p.Host}";
        var port = PortOf(p);

        // Password auth needs a tool that accepts it on the command line (plink);
        // native OpenSSH keeps the password prompt interactive.
        var plink = RequiresPlink(p) ? FindPlink() : null;
        if (plink is not null)
        {
            Start(BuildWindowsPlinkStartInfo(plink, port, host, p.PasswordPlain));
            return;
        }

        var keyArg = string.IsNullOrWhiteSpace(p.PemPath) ? "" : $" -i \"{p.PemPath}\"";
        Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/k \"ssh{keyArg} -p {port} -o StrictHostKeyChecking=accept-new {host}\"",
            UseShellExecute = true
        });
    }

    /// <summary>Environment variable that carries the plink password to cmd (see <see cref="BuildWindowsPlinkStartInfo"/>).</summary>
    internal const string PlinkPasswordVariable = "PATHWAY_PLINK_PASSWORD";

    /// <summary>
    /// <c>cmd /k plink ...</c> in a new console. The password never appears in the text cmd parses: it travels in an
    /// environment variable already quoted for plink (<see cref="CommandLine.QuoteArgument"/>) and is put into the command by <c>/v:on</c>
    /// delayed expansion (<c>!VAR!</c>), which happens <b>after</b> cmd has parsed the line. Putting it into the command
    /// text instead would let cmd read <c>%NAME%</c> as one of its variables and <c>&amp; | &lt; &gt; ^ ( )</c> as operators, even inside
    /// quotes (or, with <c>%VAR%</c> expansion, before the line is parsed at all). Host / user go through <see cref="CmdQuote"/>.
    /// </summary>
    internal static ProcessStartInfo BuildWindowsPlinkStartInfo(string plink, int port, string host, string password, bool keepOpen = true)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/v:on {(keepOpen ? "/k" : "/c")} \"\"{plink}\" -ssh -P {port} -pw !{PlinkPasswordVariable}! {CmdQuote(host)}\"",
            // false so the environment can be set; a console program started by this window-less tool still gets its own window.
            UseShellExecute = false
        };
        // cmd never parses this value (delayed expansion pastes it in afterwards), so it is quoted for plink alone: the
        // C runtime / PuTTY rules (\" and doubled backslashes), not cmd's doubled quotes.
        startInfo.EnvironmentVariables[PlinkPasswordVariable] = CommandLine.QuoteArgument(password);
        return startInfo;
    }

    // ============ Linux app host ============

    /// <summary>
    /// FreeRDP clients in the order they are tried, with the spelling of "accept the server certificate" each understands.
    /// FreeRDP 3 ships its binaries as <c>xfreerdp3</c> / <c>sdl-freerdp3</c> / <c>wlfreerdp3</c> on Debian and Ubuntu (the
    /// plain names there are FreeRDP 2) and replaced <c>/cert-ignore</c> with <c>/cert:ignore</c>; FreeRDP 2 only knows the
    /// old form, and a FreeRDP 3 build under a plain name still accepts it (deprecated).
    /// </summary>
    private static readonly (string Exe, string CertIgnore)[] FreeRdpClients =
    [
        ("xfreerdp3", "/cert:ignore"),
        ("sdl-freerdp3", "/cert:ignore"),
        ("wlfreerdp3", "/cert:ignore"),
        ("xfreerdp", "/cert-ignore"),
        ("wlfreerdp", "/cert-ignore"),
        ("freerdp", "/cert-ignore"),
    ];

    private static void LaunchRdpFromLinux(RemoteProfile p)
    {
        foreach (var (exe, certIgnore) in FreeRdpClients)
        {
            var path = TerminalTools.FindOnPath(exe);
            if (path is null) continue;

            // ArgumentList, not a joined string: the arguments reach the program exactly as they are, so a password
            // with a quote or a backslash needs no escaping (a string is split again by .NET with Windows rules).
            var startInfo = new ProcessStartInfo { FileName = path, UseShellExecute = false };
            foreach (var token in FreeRdpArguments(p, certIgnore))
                startInfo.ArgumentList.Add(token);
            Start(startInfo);
            return;
        }

        throw new InvalidOperationException(
            "No FreeRDP client found (looked for xfreerdp3 / sdl-freerdp3 / xfreerdp / wlfreerdp). Install freerdp or pick a custom remote application in the profile.");
    }

    internal static List<string> FreeRdpArguments(RemoteProfile p, string certIgnore)
    {
        var tokens = new List<string> { $"/v:{p.Host}:{PortOf(p)}", certIgnore };
        if (!string.IsNullOrWhiteSpace(p.UserName))
            tokens.Add($"/u:{p.UserName}");

        // No "/p:" with nothing after it: FreeRDP would try an empty password and fail, while without it the client asks.
        // That is also what a profile copied from Windows (its DPAPI password cannot be read here) gets.
        string password = p.PasswordPlain;
        if (!string.IsNullOrWhiteSpace(p.UserName) && password.Length > 0)
            tokens.Add($"/p:{password}");
        return tokens;
    }

    private static async Task LaunchLinuxSshFromLinuxAsync(RemoteProfile p)
    {
        // OpenSSH needs a TTY for password prompts, so the session runs in the user's terminal emulator (the first one that
        // opens; the arguments travel as an ArgumentList, so there is no quoting to get wrong for a password or a key path).
        // KeepOpenOnFailure keeps a failed login on screen, so a terminal that exits within the watch window really failed.
        var tokens = SshTokens(p);
        try
        {
            await TerminalTools.StartInTerminalAsync(KeepOpenOnFailure(tokens));
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException($"{ex.Message}\n\nRun ssh manually, or install another terminal emulator.", ex);
        }
    }

    /// <summary>
    /// Wraps a command so that, when it fails (host unreachable, wrong password, ...), the terminal waits for Enter instead
    /// of closing with the error. A terminal closes with the program it runs, and on Windows <c>cmd /k</c> already stays
    /// open; a session that ends normally still closes the window. The command travels as positional parameters of
    /// <c>sh</c>, so nothing in it (a password) is parsed by the shell.
    /// </summary>
    internal static List<string> KeepOpenOnFailure(IReadOnlyList<string> command)
    {
        const string script =
            "\"$@\"; rc=$?; "
            + "if [ \"$rc\" -ne 0 ]; then printf '\\n[%s exited with code %s] Press Enter to close...' \"$1\" \"$rc\"; read -r _; fi; "
            + "exit \"$rc\"";
        return ["sh", "-c", script, "sh", .. command];
    }

    // ============ shared helpers ============

    private static int PortOf(RemoteProfile p) => p.Port > 0 ? p.Port : (p.IsWindowsProfile ? 3389 : 22);

    private static bool RequiresPlink(RemoteProfile p)
        => string.IsNullOrWhiteSpace(p.PemPath) && !string.IsNullOrWhiteSpace(p.PasswordPlain);

    /// <summary>Command tokens for opening an SSH/plink session from a Linux host. The first
    /// token is the program to run inside the terminal emulator.</summary>
    private static List<string> SshTokens(RemoteProfile p)
    {
        var host = string.IsNullOrWhiteSpace(p.UserName) ? p.Host! : $"{p.UserName}@{p.Host}";
        var port = PortOf(p);

        if (RequiresPlink(p) && FindPlink() is { } plink)
            return [plink, "-ssh", "-P", port.ToString(), "-pw", p.PasswordPlain, host];

        var tokens = new List<string> { "ssh", "-p", port.ToString(), "-o", "StrictHostKeyChecking=accept-new" };
        if (!string.IsNullOrWhiteSpace(p.PemPath)) tokens.AddRange(["-i", p.PemPath]);
        tokens.Add(host);
        return tokens;
    }

    /// <summary>A command-line argument for cmd.exe and the program it starts: in double quotes (cmd then leaves & | < > ^ ( ) alone),
    /// an inner quote doubled, and backslashes before the closing quote doubled so they cannot escape it.</summary>
    internal static string CmdQuote(string value)
    {
        string escaped = value.Replace("\"", "\"\"");
        int trailing = escaped.Length - escaped.TrimEnd('\\').Length;
        return "\"" + escaped + new string('\\', trailing) + "\"";
    }

    private static string? FindPlink()
    {
        if (OperatingSystem.IsWindows())
        {
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            var candidates = new[]
            {
                Path.Combine(programFiles, "PuTTY", "plink.exe"),
                Path.Combine(programFilesX86, "PuTTY", "plink.exe")
            };
            if (candidates.FirstOrDefault(File.Exists) is { } found) return found;
        }
        return TerminalTools.FindOnPath(OperatingSystem.IsWindows() ? "plink.exe" : "plink");
    }

    private static void Start(ProcessStartInfo psi)
    {
        try
        {
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Could not start the remote connection: {ex.Message}", ex);
        }
    }

    /// <summary>cmdkey (Windows Credential Manager) with its arguments as an argument list: a user name or password with a
    /// space or a quote would be split or cut if the arguments were joined into one string first.</summary>
    internal static ProcessStartInfo BuildCmdkeyStartInfo(string cmdkey, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo { FileName = cmdkey, CreateNoWindow = true, UseShellExecute = false };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);
        return startInfo;
    }

    /// <summary>The user's own client application. Windows starts it through the shell (as before); on Linux it is executed
    /// directly, because <c>UseShellExecute</c> there would hand a file without the executable bit to <c>xdg-open</c>.</summary>
    internal static ProcessStartInfo BuildCustomClientStartInfo(RemoteProfile p)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = p.RdpClientPath!,
            UseShellExecute = OperatingSystem.IsWindows()
        };
        foreach (var argument in RenderArgs(p.RdpClientArgs, p))
            startInfo.ArgumentList.Add(argument);
        return startInfo;
    }

    /// <summary>
    /// A custom client's argument template with {host} {port} {user} {password} replaced. The template is cut into arguments
    /// first and the values go into the pieces, so a password with a space or a quote stays one argument whether or not the
    /// template put quotes around the token.
    /// </summary>
    internal static List<string> RenderArgs(string? template, RemoteProfile p) =>
        [.. CommandLine.Split(template).Select(token => token
            .Replace("{host}", p.Host ?? "")
            .Replace("{port}", p.Port.ToString())
            .Replace("{user}", p.UserName ?? "")
            .Replace("{password}", p.PasswordPlain))];
}
