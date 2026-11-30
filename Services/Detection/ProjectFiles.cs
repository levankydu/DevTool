using System.IO.Enumeration;
using System.Text.RegularExpressions;

namespace PathwayDevTool.Services.Detection;

/// <summary>The project-file search shared by the service and test-project detectors.</summary>
internal static partial class ProjectFiles
{
    // Folders that never hold a project of the solution and are large: npm packages, build output, repository data.
    // The search used to walk them all: src/Web alone has the node_modules of three apps, which took 1.7 s of the
    // 1.9 s a load spent searching the real solution (0.2 s with them left out, same 34 projects; measured).
    private static readonly string[] SkippedFolders = ["node_modules", "bin", "obj", ".git", ".vs"];

    // File systems that ignore case are compared that way; on Linux "Bin" is a folder of its own and is searched.
    private static readonly StringComparison NameComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// Every <c>*.csproj</c> under <paramref name="root"/>, like
    /// <c>Directory.GetFiles(root, "*.csproj", SearchOption.AllDirectories)</c> (hidden entries included, an unreadable
    /// folder is an error) except that <see cref="SkippedFolders"/> are not entered.
    /// </summary>
    public static List<string> Find(string root)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = 0,
            IgnoreInaccessible = false
        };

        var files = new FileSystemEnumerable<string>(root, (ref FileSystemEntry entry) => entry.ToFullPath(), options)
        {
            ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                !entry.IsDirectory && entry.FileName.EndsWith(".csproj", NameComparison),
            ShouldRecursePredicate = (ref FileSystemEntry entry) => !IsSkippedFolder(entry.FileName)
        };
        return [.. files];
    }

    /// <summary>
    /// A test project: it references the test SDK (<c>Microsoft.NET.Test.Sdk</c>, what <c>dotnet test</c> needs for VSTest),
    /// uses <c>MSTest.Sdk</c>, or says <c>&lt;IsTestProject&gt;true</c>. Decided by content, never by name: the solution's
    /// names vary (<c>Complaints.UnitTest</c>, <c>Locations.Tests/Locations.UnitTests.csproj</c>).
    /// </summary>
    public static bool IsTestProject(string projectText) =>
        projectText.Contains("Microsoft.NET.Test.Sdk", StringComparison.OrdinalIgnoreCase)
        || projectText.Contains("Sdk=\"MSTest.Sdk", StringComparison.OrdinalIgnoreCase)
        || IsTestProjectProperty().IsMatch(projectText);

    /// <summary>
    /// The project's <c>TargetFramework</c> (or <c>TargetFrameworks</c>, as written: <c>net8.0</c>, <c>netcoreapp2.2</c>); null when the
    /// project file does not set it (a <c>Directory.Build.props</c> may).
    /// </summary>
    public static string? TargetFramework(string projectText) =>
        TargetFrameworkElement().Match(projectText) is { Success: true } match ? match.Groups[1].Value.Trim() : null;

    private static bool IsSkippedFolder(ReadOnlySpan<char> name)
    {
        foreach (string skipped in SkippedFolders)
        {
            if (name.Equals(skipped, NameComparison))
                return true;
        }
        return false;
    }

    [GeneratedRegex(@"<IsTestProject>\s*true\s*</IsTestProject>", RegexOptions.IgnoreCase)]
    private static partial Regex IsTestProjectProperty();

    [GeneratedRegex(@"<TargetFrameworks?>\s*([^<]+?)\s*</TargetFrameworks?>", RegexOptions.IgnoreCase)]
    private static partial Regex TargetFrameworkElement();
}
