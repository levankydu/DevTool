using PathwayDevTool.Infrastructure;

namespace PathwayDevTool.Services.Processes;

/// <summary>
/// Finds the <c>dotnet</c> executable the services are started with. PATH comes first, as for any command. A desktop
/// launcher (the Linux <c>.desktop</c> entry, a Windows shortcut started before the SDK was installed) often runs the tool with
/// a shorter PATH than the user's terminal: <c>dotnet-install</c> and the Microsoft packages put the SDK in a folder that only
/// the shell profile adds to PATH. The usual install locations are tried after it.
/// </summary>
internal static class DotnetHost
{
    private static string ExecutableName => OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";

    /// <summary>The <c>dotnet</c> executable and where it came from, or null when it cannot be found. Never cached: the SDK
    /// may be installed while the tool is open.</summary>
    public static (string Path, bool FromPath)? Resolve()
    {
        if (TerminalTools.FindOnPath(ExecutableName) is { } onPath)
            return (onPath, true);

        foreach (string directory in FallbackDirectories())
        {
            try
            {
                string candidate = Path.Combine(directory, ExecutableName);
                if (File.Exists(candidate)) return (candidate, false);
            }
            catch (ArgumentException)
            {
                // A malformed DOTNET_ROOT: skip it.
            }
        }
        return null;
    }

    /// <summary>
    /// <c>DOTNET_ROOT</c> for a child started with <paramref name="dotnet"/> that was found off PATH, so the apphost of the
    /// service (and the tools it runs) finds the same runtime. Null when the child needs no such variable.
    /// </summary>
    public static string? RootFor((string Path, bool FromPath) dotnet)
    {
        if (dotnet.FromPath || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_ROOT")))
            return null;

        try
        {
            // A link (/usr/local/bin/dotnet -> /usr/share/dotnet/dotnet): the root is the folder of the real file.
            string real = File.ResolveLinkTarget(dotnet.Path, returnFinalTarget: true)?.FullName ?? dotnet.Path;
            string? root = System.IO.Path.GetDirectoryName(real);

            // Only a folder that is really a .NET root (it holds host/fxr) may be exported: the snap command /snap/bin/dotnet
            // is a link to /usr/bin/snap, and DOTNET_ROOT=/usr/bin would make the apphost of the service fail to find a runtime.
            return root != null && Directory.Exists(System.IO.Path.Combine(root, "host", "fxr")) ? root : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>Text for the failure dialog when <see cref="Resolve"/> finds nothing.</summary>
    public static string NotFoundMessage =>
        "Could not find the 'dotnet' executable. Install the .NET SDK, or add its folder to the PATH of the session "
        + "this tool was started from (a desktop launcher does not read ~/.bashrc). Looked on PATH and in: "
        + string.Join(", ", FallbackDirectories()) + ".";

    private static IEnumerable<string> FallbackDirectories()
    {
        string? root = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrWhiteSpace(root)) yield return root;

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsWindows())
        {
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet");
            if (home.Length > 0) yield return Path.Combine(home, ".dotnet");
            yield break;
        }

        if (home.Length > 0) yield return Path.Combine(home, ".dotnet"); // dotnet-install.sh default
        yield return "/usr/share/dotnet";                                 // Microsoft package, Ubuntu / Debian
        yield return "/usr/lib/dotnet";                                   // Fedora, Arch, openSUSE
        yield return "/usr/lib64/dotnet";
        yield return "/usr/local/share/dotnet";
        yield return "/opt/dotnet";
        yield return "/snap/bin";
    }
}
