using System.Diagnostics;
using System.Xml.Linq;

namespace PathwayDevTool.Services.Processes;

/// <summary>
/// Decides whether <c>dotnet run</c> may skip its implicit NuGet restore (<c>--no-restore</c>). A restore that has
/// nothing to do still costs seconds per service, so it is skipped only when the restore output of the project and
/// of every project it references is provably newer than everything that can change it: the project files, the
/// <c>Directory.Build.*</c> / <c>Directory.Packages.props</c> / <c>nuget.config</c> / <c>global.json</c> files above
/// them and <c>packages.lock.json</c>. Whenever anything is unclear the answer is "restore", which is exactly what
/// a plain <c>dotnet run</c> does. The build itself still runs from the current source.
/// </summary>
public static class RestoreGuard
{
    private static readonly string[] DirectoryInputs =
    [
        "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props",
        "nuget.config", "NuGet.Config", "NuGet.config", "global.json"
    ];

    /// <summary>True when <c>--no-restore</c> is safe for this project right now.</summary>
    public static bool CanSkipRestore(string? projectPath)
    {
        try
        {
            if (string.IsNullOrEmpty(projectPath) || !File.Exists(projectPath)) return false;

            List<string>? projects = CollectProjectClosure(projectPath);
            if (projects == null) return false;

            // Restore writes the assets of the whole graph, and the build needs every one of them.
            DateTime rootStamp = RestoreStamp(projectPath);
            foreach (string project in projects)
            {
                if (!File.Exists(AssetsPath(project))) return false;

                DateTime newestInput = NewestInput(project);
                if (newestInput > RestoreStamp(project) || newestInput > rootStamp)
                    return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[RestoreGuard] {projectPath}: {ex.Message}");
            return false;
        }
    }

    /// <summary>The project and all projects it references, or null when a reference cannot be resolved.</summary>
    private static List<string>? CollectProjectClosure(string root)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();
        var queue = new Queue<string>();
        queue.Enqueue(Path.GetFullPath(root));

        while (queue.Count > 0)
        {
            string current = queue.Dequeue();
            if (!visited.Add(current)) continue;
            order.Add(current);

            string directory = Path.GetDirectoryName(current) ?? "";
            var document = XDocument.Load(current);
            foreach (var reference in document.Descendants().Where(e => e.Name.LocalName == "ProjectReference"))
            {
                string? include = (string?)reference.Attribute("Include");
                // A property in the path cannot be resolved here; let the real restore deal with it.
                if (string.IsNullOrWhiteSpace(include) || include.Contains("$(", StringComparison.Ordinal))
                    return null;

                string full = Path.GetFullPath(
                    Path.Combine(directory, include.Replace('\\', Path.DirectorySeparatorChar)));
                if (!File.Exists(full)) return null;
                queue.Enqueue(full);
            }
        }
        return order;
    }

    private static string AssetsPath(string project)
        => Path.Combine(Path.GetDirectoryName(project) ?? "", "obj", "project.assets.json");

    /// <summary>When the project was last restored: the newer of its assets file and NuGet's cache file.</summary>
    private static DateTime RestoreStamp(string project)
    {
        string obj = Path.Combine(Path.GetDirectoryName(project) ?? "", "obj");
        return Max(Stamp(Path.Combine(obj, "project.assets.json")), Stamp(Path.Combine(obj, "project.nuget.cache")));
    }

    /// <summary>Newest write time among the files that can change a project's restore result.</summary>
    private static DateTime NewestInput(string project)
    {
        DateTime newest = Stamp(project);
        string? directory = Path.GetDirectoryName(project);
        if (string.IsNullOrEmpty(directory)) return newest;

        newest = Max(newest, Stamp(Path.Combine(directory, "packages.lock.json")));
        for (string? dir = directory; !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
        {
            foreach (string name in DirectoryInputs)
                newest = Max(newest, Stamp(Path.Combine(dir, name)));
        }
        return newest;
    }

    private static DateTime Stamp(string path)
        => File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;

    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;
}
