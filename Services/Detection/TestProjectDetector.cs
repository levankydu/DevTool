using PathwayDevTool.Infrastructure;
using PathwayDevTool.Models;
using System.Diagnostics;
using System.Xml.Linq;

namespace PathwayDevTool.Services.Detection;

/// <summary>
/// Finds the test projects of a solution (every project under <c>src/</c> that references the test SDK, see
/// <see cref="ProjectFiles.IsTestProject"/>) and the service each one tests.
/// </summary>
/// <remarks>
/// The service is the one the test project references (<c>ProjectReference</c> to the service's <c>.csproj</c>). A test
/// project that references none (the solution's <c>Events/tests/Jobs.UnitTests</c>) gets the service whose component
/// folder holds it: the folder above the service's project folder (<c>src/Services/Events</c> for
/// <c>src/Services/Events/Events.API/Events.API.csproj</c>), the deepest one when several do. A test project that matches
/// nothing is still listed, without a service.
/// </remarks>
public static class TestProjectDetector
{
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>The test projects under <c>&lt;root&gt;/src</c>, A→Z by name then folder. Call it off the UI thread.</summary>
    public static List<TestProject> Detect(string rootPath, IReadOnlyList<Microservice> services)
    {
        var src = PathCase.Combine(rootPath, "src");
        if (!Directory.Exists(src)) return [];

        var byPath = new Dictionary<string, Microservice>(PathComparer);
        foreach (var service in services)
        {
            if (!string.IsNullOrEmpty(service.ProjectPath))
                byPath.TryAdd(Path.GetFullPath(service.ProjectPath), service);
        }

        var projects = ProjectFiles.Find(src)
            .AsParallel()
            .Select(path => Read(path, byPath, services))
            .Where(p => p != null)
            .Select(p => p!)
            .ToList();

        foreach (var project in projects)
        {
            project.RelativeProjectPath = Path.GetRelativePath(rootPath, project.ProjectPath);
            project.RelativeFolderPath = Path.GetDirectoryName(project.RelativeProjectPath);
        }

        // Two test projects may share a name (Events/tests/Jobs.UnitTests and Jobs/tests/Jobs.UnitTests): their log files and
        // result folders are then named after the relative folder instead.
        foreach (var group in projects.GroupBy(p => p.Name, PathComparer))
        {
            bool shared = group.Count() > 1;
            foreach (var project in group)
            {
                project.FileStem = shared && project.RelativeFolderPath is { Length: > 0 } folder
                    ? folder.Replace(Path.DirectorySeparatorChar, '-').Replace(Path.AltDirectorySeparatorChar, '-')
                    : project.Name;
            }
        }

        return [.. projects
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.RelativeProjectPath, StringComparer.OrdinalIgnoreCase)];
    }

    private static TestProject? Read(string path, Dictionary<string, Microservice> servicesByPath, IReadOnlyList<Microservice> services)
    {
        string text;
        try { text = File.ReadAllText(path); }
        catch (Exception ex)
        {
            Debug.WriteLine($"[TestDetector] Cannot read {path}: {ex.Message}");
            return null;
        }
        if (!ProjectFiles.IsTestProject(text)) return null;

        string fullPath = Path.GetFullPath(path);
        string directory = Path.GetDirectoryName(fullPath) ?? "";
        var (references, framework) = ParseProject(text, directory);

        return new TestProject
        {
            Name = Path.GetFileNameWithoutExtension(fullPath),
            ProjectPath = fullPath,
            Key = fullPath,
            TargetFramework = framework,
            References = references,
            Service =ServiceByReference(fullPath, references, servicesByPath) ?? ServiceByFolder(fullPath, services)
        };
    }

    /// <summary>The full paths of the project's <c>ProjectReference</c>s and its target framework(s), from the project file.</summary>
    private static (List<string> References, string? Framework) ParseProject(string text, string directory)
    {
        var references = new List<string>();
        string? framework = null;
        try
        {
            var document = XDocument.Parse(text);
            foreach (var element in document.Descendants())
            {
                switch (element.Name.LocalName)
                {
                    case "ProjectReference" when element.Attribute("Include")?.Value is { Length: > 0 } include:
                        // A project written on Windows uses backslashes; on Linux they have to become separators first.
                        var relative = include.Replace('\\', Path.DirectorySeparatorChar);
                        try { references.Add(Path.GetFullPath(Path.Combine(directory, relative))); }
                        catch (Exception ex) { Debug.WriteLine($"[TestDetector] Bad reference {include}: {ex.Message}"); }
                        break;
                    case "TargetFramework" or "TargetFrameworks" when framework == null && element.Value.Trim().Length > 0:
                        framework = element.Value.Trim();
                        break;
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[TestDetector] Cannot parse a project in {directory}: {ex.Message}");
        }
        return (references, framework);
    }

    /// <summary>The referenced service; with several, the one that shares the longest folder with the test project.</summary>
    private static Microservice? ServiceByReference(string testPath, List<string> references, Dictionary<string, Microservice> servicesByPath)
    {
        Microservice? best = null;
        int bestShared = -1;
        foreach (var reference in references)
        {
            if (!servicesByPath.TryGetValue(reference, out var service)) continue;
            int shared = SharedPrefixLength(testPath, reference);
            if (shared > bestShared)
            {
                best = service;
                bestShared = shared;
            }
        }
        return best;
    }

    /// <summary>The service whose component folder (the folder above its project folder) holds the test project, the deepest.</summary>
    private static Microservice? ServiceByFolder(string testPath, IReadOnlyList<Microservice> services)
    {
        Microservice? best = null;
        int bestLength = -1;
        foreach (var service in services)
        {
            if (string.IsNullOrEmpty(service.ProjectPath)) continue;
            var projectFolder = Path.GetDirectoryName(Path.GetFullPath(service.ProjectPath));
            var component = projectFolder == null ? null : Path.GetDirectoryName(projectFolder);
            if (string.IsNullOrEmpty(component) || IsCategoryFolder(component)) continue;

            var prefix = component.EndsWith(Path.DirectorySeparatorChar) ? component : component + Path.DirectorySeparatorChar;
            if (testPath.StartsWith(prefix, PathComparison) && prefix.Length > bestLength)
            {
                best = service;
                bestLength = prefix.Length;
            }
        }
        return best;
    }

    /// <summary>
    /// <c>src</c> or <c>src/Services</c>: a service whose project sits right in it (no folder of its own) would otherwise
    /// claim every test project of the solution.
    /// </summary>
    private static bool IsCategoryFolder(string folder)
    {
        var name = Path.GetFileName(folder);
        if (name.Equals("src", PathComparison)) return true;
        return name.Equals("Services", PathComparison)
            && Path.GetFileName(Path.GetDirectoryName(folder) ?? "").Equals("src", PathComparison);
    }

    private static int SharedPrefixLength(string a, string b)
    {
        int length = Math.Min(a.Length, b.Length);
        int i = 0;
        bool ignoreCase = OperatingSystem.IsWindows();
        while (i < length && (ignoreCase ? char.ToUpperInvariant(a[i]) == char.ToUpperInvariant(b[i]) : a[i] == b[i])) i++;
        return i;
    }
}
