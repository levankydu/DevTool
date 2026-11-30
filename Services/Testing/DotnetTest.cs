using PathwayDevTool.Models;
using PathwayDevTool.Services.Processes;
using System.Diagnostics;
using System.Text;

namespace PathwayDevTool.Services.Testing;

/// <summary>
/// The <c>dotnet test</c> command of the Tests page and the reading of its console output. The results (TRX) go to a folder
/// of this tool, never into the solution: without <c>--results-directory</c> VSTest writes a <c>TestResults</c> folder in
/// the project.
/// </summary>
public static class DotnetTest
{
    /// <summary>What a line of <c>dotnet test</c> output says, for the live state of a run.</summary>
    public enum LineKind
    {
        Other,
        /// <summary><c>Test run for …dll (.NETCoreApp,Version=…)</c>: the build is done, the tests start.</summary>
        TestRunStarted,
        /// <summary>A compiler or MSBuild error (<c>… : error CS0103: …</c>).</summary>
        BuildError
    }

    public static string ResultsRoot => Path.Combine(SettingsService.AppDataDirectory, "test-results");

    /// <summary>The folder of one test project's last results (one TRX per target framework).</summary>
    public static string ResultsDirectoryFor(string fileStem) => Path.Combine(ResultsRoot, fileStem);

    /// <summary>
    /// <c>dotnet test &lt;project&gt; --logger trx --logger console;verbosity=normal --results-directory &lt;dir&gt;</c>, run in the
    /// project's folder. The console logger at "normal" prints one <c>Passed</c> / <c>Failed</c> / <c>Skipped</c> line per
    /// test, which is what the live counts are read from; the final counts come from the TRX files.
    /// </summary>
    public static ProcessStartInfo CreateStartInfo(string dotnetPath, string projectPath, string resultsDirectory, string? filter = null)
    {
        var startInfo = CreateBaseStartInfo(dotnetPath, projectPath);
        if (!string.IsNullOrEmpty(filter))
        {
            startInfo.ArgumentList.Add("--filter");
            startInfo.ArgumentList.Add(filter);
        }
        startInfo.ArgumentList.Add("--logger");
        startInfo.ArgumentList.Add("trx");
        startInfo.ArgumentList.Add("--logger");
        startInfo.ArgumentList.Add("console;verbosity=normal");
        startInfo.ArgumentList.Add("--results-directory");
        startInfo.ArgumentList.Add(resultsDirectory);
        return startInfo;
    }

    /// <summary>
    /// <c>dotnet test &lt;project&gt; --list-tests</c> (Find tests): builds the project and prints the display name of every test
    /// case under "The following Tests are available:", one per line indented by four spaces. Runs no test.
    /// </summary>
    /// <remarks>With <paramref name="noBuild"/> it lists what the last build produced and builds nothing (Find tests of every
    /// project: they are built together first, see <see cref="CreateBuildStartInfo"/>), so several can run at once.</remarks>
    public static ProcessStartInfo CreateListStartInfo(string dotnetPath, string projectPath, bool noBuild = false)
    {
        var startInfo = CreateBaseStartInfo(dotnetPath, projectPath);
        if (noBuild) startInfo.ArgumentList.Add("--no-build");
        startInfo.ArgumentList.Add("--list-tests");
        return startInfo;
    }

    /// <summary>The folder of the generated solution that builds every test project at once (app data, never the solution).</summary>
    public static string BuildDirectory => Path.Combine(SettingsService.AppDataDirectory, "test-build");

    /// <summary>
    /// A solution (<c>.slnx</c>) that lists the given projects by their full paths. It lives in the tool's app data: the managed
    /// solution is never written to, and a path relative to another drive does not exist (checked: absolute paths across drives
    /// build with SDK 11).
    /// </summary>
    public static string BatchSolutionText(IEnumerable<string> projectPaths)
    {
        var builder = new StringBuilder("<Solution>\n");
        foreach (var path in projectPaths)
            builder.Append("  <Project Path=\"").Append(System.Security.SecurityElement.Escape(path)).Append("\" />\n");
        return builder.Append("</Solution>\n").ToString();
    }

    /// <summary>
    /// <c>dotnet build &lt;solution&gt; -m</c>: every test project and what it references, built by one MSBuild with its own parallel
    /// nodes, so a project shared by several (Shared.csproj, the Infrastructure projects) is built once and never by two builds at the
    /// same time. A project that fails does not stop the others.
    /// </summary>
    public static ProcessStartInfo CreateBuildStartInfo(string dotnetPath, string solutionPath)
    {
        var startInfo = CreateBaseStartInfo(dotnetPath, solutionPath, "build");
        startInfo.ArgumentList.Add("-m");
        startInfo.ArgumentList.Add("-nologo");
        startInfo.ArgumentList.Add("-v:m");
        return startInfo;
    }

    /// <summary>The project an MSBuild error line belongs to: the <c>[…\X.csproj]</c> at its end, or null.</summary>
    public static string? ErrorProjectPath(string line)
    {
        var text = line.TrimEnd();
        if (!text.EndsWith(".csproj]", StringComparison.OrdinalIgnoreCase)) return null;
        int open = text.LastIndexOf(" [", StringComparison.Ordinal);
        return open < 0 ? null : text[(open + 2)..^1];
    }

    /// <summary>
    /// Longest <c>--filter</c> passed as one: <c>dotnet test</c> hands it to MSBuild as a property, and the whole command line of a
    /// Windows process is limited to 32 767 characters.
    /// </summary>
    private const int MaxFilterLength = 16_000;

    /// <summary>The line VSTest prints when a filter matched no test (the exit code is still 0).</summary>
    public const string NoTestMatchesLine = "No test matches the given testcase filter";

    /// <summary>
    /// The <c>--filter</c> that runs <paramref name="selected"/> out of <paramref name="all"/>. Checked with xUnit 2.4 on
    /// netcoreapp2.2 and net8.0: <c>FullyQualifiedName=Ns.Class.Method</c> runs one test, and every row of a theory (a single row
    /// cannot be picked reliably: <c>DisplayName=</c> breaks on a quote in the arguments, which MSBuild takes as the end of the
    /// property, and never matches a row of data xUnit cannot list); <c>FullyQualifiedName~Ns.Class.</c> runs a class. A class whose
    /// every test is selected becomes one <c>~</c> clause; a test whose method is unknown (a custom display name that never ran) uses
    /// <c>DisplayName=</c>. Too long a filter is cut down to whole classes; still too long, or nothing to filter by, returns null:
    /// the caller runs the whole project.
    /// </summary>
    public static string? BuildFilter(IReadOnlyCollection<TestCase> selected, IReadOnlyCollection<TestCase> all)
    {
        if (selected.Count == 0) return null;

        var totalByClass = all.Where(c => c.ClassName.Length > 0).GroupBy(c => c.ClassName).ToDictionary(g => g.Key, g => g.Count());
        var clauses = new List<string>();
        foreach (var group in selected.GroupBy(c => c.ClassName))
        {
            if (group.Key.Length > 0 && totalByClass.TryGetValue(group.Key, out var total) && group.Count() >= total)
            {
                clauses.Add($"FullyQualifiedName~{Escape(group.Key)}.");
                continue;
            }
            foreach (var test in group)
            {
                if (test.FullyQualifiedName is { } fqn) clauses.Add($"FullyQualifiedName={Escape(fqn)}");
                else if (!test.Name.Contains('"')) clauses.Add($"DisplayName={Escape(test.Name)}");
            }
        }

        var filter = string.Join("|", clauses.Distinct(StringComparer.Ordinal));
        if (filter.Length > MaxFilterLength)
        {
            // Whole classes instead of single tests: a superset of the selection, in far fewer characters.
            filter = string.Join("|", selected.Where(c => c.ClassName.Length > 0).Select(c => c.ClassName).Distinct()
                .Select(cls => $"FullyQualifiedName~{Escape(cls)}."));
        }
        return filter.Length == 0 || filter.Length > MaxFilterLength ? null : filter;
    }

    /// <summary>A value in a VSTest filter: its operator characters are escaped with a backslash.</summary>
    private static string Escape(string value)
    {
        var builder = new StringBuilder(value.Length + 8);
        foreach (char c in value)
        {
            if (c is '\\' or '(' or ')' or '&' or '|' or '=' or '!' or '~') builder.Append('\\');
            builder.Append(c);
        }
        return builder.ToString();
    }

    /// <summary>The header <c>--list-tests</c> prints before the names (once per target framework).</summary>
    public const string ListHeader = "The following Tests are available:";

    /// <summary>A listed test name (four spaces of indent) after <see cref="ListHeader"/>, or null.</summary>
    public static string? ParseListedTest(string line) =>
        line.StartsWith("    ", StringComparison.Ordinal) && line.Trim() is { Length: > 0 } name ? name : null;

    /// <summary>
    /// A per-test line of the console logger: <c>  Passed Ns.Class.Test(x: 1) [3 ms]</c> → (Passed, the display name). The
    /// display name is the one the TRX file and <c>--list-tests</c> use.
    /// </summary>
    public static bool TryParseResultLine(string line, out Models.TestOutcome outcome, out string name)
    {
        outcome = Models.TestOutcome.NotRun;
        name = "";
        string rest;
        if (line.StartsWith("  Passed ", StringComparison.Ordinal)) { outcome = Models.TestOutcome.Passed; rest = line[9..]; }
        else if (line.StartsWith("  Failed ", StringComparison.Ordinal)) { outcome = Models.TestOutcome.Failed; rest = line[9..]; }
        else if (line.StartsWith("  Skipped ", StringComparison.Ordinal)) { outcome = Models.TestOutcome.Skipped; rest = line[10..]; }
        else return false;

        // The duration in brackets at the end: " [3 ms]", " [< 1 ms]", " [1 s]".
        if (rest.EndsWith(']'))
        {
            int open = rest.LastIndexOf(" [", StringComparison.Ordinal);
            if (open > 0) rest = rest[..open];
        }
        name = rest.Trim();
        return name.Length > 0;
    }

    private static ProcessStartInfo CreateBaseStartInfo(string dotnetPath, string projectPath, string verb = "test")
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = dotnetPath,
            WorkingDirectory = Path.GetDirectoryName(projectPath) ?? "",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        ProcessManager.RemoveInheritedWatchEnvironment(startInfo);

        // CLI only (banner, telemetry, first-run work); English output so the lines below can be recognized.
        startInfo.EnvironmentVariables["DOTNET_NOLOGO"] = "1";
        startInfo.EnvironmentVariables["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        startInfo.EnvironmentVariables["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
        startInfo.EnvironmentVariables["DOTNET_CLI_UI_LANGUAGE"] = "en";

        startInfo.ArgumentList.Add(verb);
        startInfo.ArgumentList.Add(projectPath);
        return startInfo;
    }

    /// <summary>Empties a project's results folder before a run, so only this run's TRX files are read afterwards.</summary>
    public static void PrepareResultsDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex)
        {
            // A file still open somewhere: the reader also ignores TRX files older than the run.
            Debug.WriteLine($"[Tests] Cannot empty {directory}: {ex.Message}");
        }
        Directory.CreateDirectory(directory);
    }

    /// <summary>
    /// What a line says beside a per-test result (<see cref="TryParseResultLine"/>). The console logger indents its per-test
    /// lines by two spaces ("  Passed Ns.Class.Test [3 ms]"); the summary at the end ("     Passed: 3") is indented further
    /// and has a colon, so it never reads as a test.
    /// </summary>
    public static LineKind Classify(string line)
    {
        if (line.StartsWith("Test run for ", StringComparison.Ordinal)) return LineKind.TestRunStarted;
        if (line.Contains(": error ", StringComparison.Ordinal)) return LineKind.BuildError;
        return LineKind.Other;
    }

    /// <summary>
    /// The build could not write its output because a file is in use (MSB3021 / MSB3027): typically the service under test is
    /// running, and its own <c>bin</c> folder is locked.
    /// </summary>
    public static bool IsFileLockError(string line) =>
        line.Contains("MSB3027", StringComparison.Ordinal)
        || line.Contains("MSB3021", StringComparison.Ordinal)
        || line.Contains("being used by another process", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A build error line without the project suffix MSBuild appends (<c>[D:\…\X.UnitTests.csproj]</c>) and with the path made
    /// relative to <paramref name="root"/>, for the inspector.
    /// </summary>
    public static string ShortenErrorLine(string line, string? root)
    {
        var text = line.Trim();
        if (text.EndsWith(']'))
        {
            int open = text.LastIndexOf(" [", StringComparison.Ordinal);
            if (open > 0) text = text[..open];
        }
        if (!string.IsNullOrEmpty(root))
        {
            var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
            if (text.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                text = text[prefix.Length..];
        }
        return text;
    }
}
