using System.Text.RegularExpressions;

namespace PathwayDevTool.Infrastructure;

/// <summary>
/// Finds <c>npm</c> when it is not on this tool's PATH. A tool started from a desktop launcher gets the session's PATH, not
/// the one a terminal builds from <c>~/.bashrc</c>, and Node version managers (nvm, fnm, Volta, asdf, mise) put their
/// <c>bin</c> folder on PATH only there. Without this, every frontend build on Linux fails with "npm is not installed".
/// Windows needs nothing: its installers and nvm-windows write the system PATH.
/// </summary>
internal static partial class NodeToolchain
{
    [GeneratedRegex(@"^v?(\d+(?:\.\d+){0,2})$")]
    private static partial Regex VersionRegex();

    /// <summary>
    /// The folder to put in front of PATH for npm, or null when npm is on PATH already (or this is Windows, or nothing was
    /// found; the build then reports the missing npm as before).
    /// </summary>
    public static string? FindBinDirectoryToAdd()
    {
        if (OperatingSystem.IsWindows() || TerminalTools.FindOnPath("npm") != null) return null;

        return FindIn(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetEnvironmentVariable("NVM_DIR"),
            Environment.GetEnvironmentVariable("FNM_DIR"),
            Environment.GetEnvironmentVariable("XDG_CONFIG_HOME"),
            Environment.GetEnvironmentVariable("XDG_DATA_HOME"));
    }

    /// <summary>Puts <see cref="FindBinDirectoryToAdd"/> in front of the PATH of a child about to be started.</summary>
    public static void AddToPath(System.Diagnostics.ProcessStartInfo startInfo)
    {
        if (FindBinDirectoryToAdd() is not { } directory) return;

        string current = startInfo.Environment.TryGetValue("PATH", out string? path) ? path ?? "" : "";
        startInfo.Environment["PATH"] = current.Length == 0 ? directory : directory + Path.PathSeparator + current;
    }

    /// <summary>The lookup itself, with every location passed in so it can be run against a scratch folder.</summary>
    internal static string? FindIn(string home, string? nvmDir, string? fnmDir, string? xdgConfigHome, string? xdgDataHome)
    {
        string configHome = string.IsNullOrEmpty(xdgConfigHome) ? Path.Combine(home, ".config") : xdgConfigHome;
        string dataHome = string.IsNullOrEmpty(xdgDataHome) ? Path.Combine(home, ".local", "share") : xdgDataHome;

        // nvm: $NVM_DIR, else ~/.nvm, else ~/.config/nvm (the XDG location newer installers pick when it exists)
        foreach (string nvm in new[] { nvmDir ?? "", Path.Combine(home, ".nvm"), Path.Combine(configHome, "nvm") })
        {
            if (nvm.Length == 0) continue;
            string versions = Path.Combine(nvm, "versions", "node");
            if (PickVersion(versions, ReadFirstLine(Path.Combine(nvm, "alias", "default")), "bin") is { } bin)
                return bin;
        }

        // fnm: $FNM_DIR, else ~/.local/share/fnm (and the older ~/.fnm)
        foreach (string fnm in new[] { fnmDir ?? "", Path.Combine(dataHome, "fnm"), Path.Combine(home, ".fnm") })
        {
            if (fnm.Length == 0) continue;
            if (PickVersion(Path.Combine(fnm, "node-versions"), null, Path.Combine("installation", "bin")) is { } bin)
                return bin;
        }

        // Version managers that keep one folder of shims / links that is already the right one.
        foreach (string shims in new[]
        {
            Path.Combine(home, ".volta", "bin"),
            Path.Combine(home, ".asdf", "shims"),
            Path.Combine(dataHome, "mise", "shims"),
            "/usr/local/bin",
            "/opt/node/bin",
            "/snap/bin",
        })
        {
            if (File.Exists(Path.Combine(shims, "npm"))) return shims;
        }
        return null;
    }

    /// <summary>
    /// The <paramref name="binSubPath"/> folder of the installed version to use, in a folder of "v20.11.1" style
    /// directories. A default alias that names a version ("20", "v20.11") wins; anything else ("lts/*", "node", none) takes
    /// the highest installed one. Only a version that really holds an npm counts.
    /// </summary>
    private static string? PickVersion(string versionsDirectory, string? defaultAlias, string binSubPath)
    {
        if (!Directory.Exists(versionsDirectory)) return null;

        var candidates = new List<(Version Version, string Bin)>();
        foreach (string directory in Directory.EnumerateDirectories(versionsDirectory))
        {
            var match = VersionRegex().Match(Path.GetFileName(directory));
            string bin = Path.Combine(directory, binSubPath);
            if (match.Success && Version.TryParse(Pad(match.Groups[1].Value), out var version) && File.Exists(Path.Combine(bin, "npm")))
                candidates.Add((version, bin));
        }
        if (candidates.Count == 0) return null;

        var wanted = defaultAlias is null ? null : VersionRegex().Match(defaultAlias.Trim());
        if (wanted is { Success: true })
        {
            string prefix = wanted.Groups[1].Value;
            var named = candidates
                .Where(c => c.Version.ToString().Equals(Pad(prefix)) || c.Version.ToString().StartsWith(prefix + ".", StringComparison.Ordinal))
                .OrderByDescending(c => c.Version)
                .ToList();
            if (named.Count > 0) return named[0].Bin;
        }
        return candidates.OrderByDescending(c => c.Version).First().Bin;
    }

    /// <summary>"20" -> "20.0.0" so <see cref="Version"/> can read it ("20.11" -> "20.11.0").</summary>
    private static string Pad(string version) => version.Count(c => c == '.') switch
    {
        0 => version + ".0.0",
        1 => version + ".0",
        _ => version
    };

    private static string? ReadFirstLine(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadLines(path).FirstOrDefault() : null;
        }
        catch (IOException)
        {
            return null;
        }
    }
}
