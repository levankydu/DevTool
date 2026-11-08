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

    public static void Launch(RemoteProfile profile)
    {
        var error = Validate(profile);
        if (!string.IsNullOrEmpty(error)) throw new InvalidOperationException(error);

        // A user-chosen client application is honoured on every platform.
        if (!profile.UseBuiltinRdp)
        {
            Start(new ProcessStartInfo
            {
                FileName = profile.RdpClientPath!,
                Arguments = RenderArgs(profile.RdpClientArgs, profile),
                UseShellExecute = true
            });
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
            else if (OperatingSystem.IsLinux()) LaunchLinuxSshFromLinux(profile);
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
            Start(new ProcessStartInfo
            {
                FileName = cmdkey,
                Arguments = $"/generic:{target} /user:{p.UserName} /pass:{p.PasswordPlain}",
                CreateNoWindow = true,
                UseShellExecute = false
            });
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(60));
                    Start(new ProcessStartInfo
                    {
                        FileName = cmdkey,
                        Arguments = $"/delete:{target}",
                        CreateNoWindow = true,
                        UseShellExecute = false
                    });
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
            Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                // The password is quoted for cmd as well as for plink: an unquoted & | < > ^ ( ) in it would be read by cmd as
                // a command separator or redirection and the login would fail (or run something else).
                Arguments = $"/k \"\"{plink}\" -ssh -P {port} -pw {CmdQuote(p.PasswordPlain)} {host}\"",
                UseShellExecute = true
            });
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

    // ============ Linux app host ============

    private static void LaunchRdpFromLinux(RemoteProfile p)
    {
        var tokens = new List<string> { $"/v:{p.Host}:{PortOf(p)}", "/cert-ignore" };
        if (!string.IsNullOrWhiteSpace(p.UserName))
        {
            tokens.Add($"/u:{p.UserName}");
            tokens.Add($"/p:{p.PasswordPlain}");
        }

        foreach (var exe in new[] { "xfreerdp", "wlfreerdp", "freerdp" })
        {
            var path = TerminalTools.FindOnPath(exe);
            if (path is null) continue;

            // ArgumentList, not a joined string: the arguments reach the program exactly as they are, so a password
            // with a quote or a backslash needs no escaping (a string is split again by .NET with Windows rules).
            var startInfo = new ProcessStartInfo { FileName = path, UseShellExecute = false };
            foreach (var token in tokens)
                startInfo.ArgumentList.Add(token);
            Start(startInfo);
            return;
        }

        throw new InvalidOperationException(
            "No FreeRDP client found (looked for xfreerdp / wlfreerdp). Install freerdp or pick a custom remote application in the profile.");
    }

    private static void LaunchLinuxSshFromLinux(RemoteProfile p)
    {
        // OpenSSH needs a TTY for password prompts, so the session runs in the
        // user's terminal emulator. Token list starts with the program to open.
        var tokens = SshTokens(p);

        var (exe, prefix) = TerminalTools.FindTerminalEmulator();
        if (exe is not null)
        {
            // ArgumentList for the same reason as above: no quoting to get wrong for a password or a key path.
            var startInfo = new ProcessStartInfo { FileName = exe, UseShellExecute = false };
            foreach (var token in prefix.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                startInfo.ArgumentList.Add(token);
            foreach (var token in tokens)
                startInfo.ArgumentList.Add(token);
            Start(startInfo);
            return;
        }

        throw new InvalidOperationException(
            "No terminal emulator found (looked for x-terminal-emulator, gnome-terminal, konsole, xfce4-terminal, mate-terminal, xterm, alacritty, kitty). Install one or run ssh manually.");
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

    /// <summary>Replaces {host} {port} {user} {password} tokens in a custom client's arguments.</summary>
    private static string RenderArgs(string? template, RemoteProfile p) => template?
        .Replace("{host}", p.Host ?? "")
        .Replace("{port}", p.Port.ToString())
        .Replace("{user}", p.UserName ?? "")
        .Replace("{password}", p.PasswordPlain) ?? "";
}
