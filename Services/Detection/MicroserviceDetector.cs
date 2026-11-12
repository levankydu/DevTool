using PathwayDevTool.Infrastructure;
using PathwayDevTool.Models;
using System.IO;
using System.IO.Enumeration;

namespace PathwayDevTool.Services.Detection;

public class MicroserviceDetector : IProjectDetector
{
    // Folders that never hold a project of the solution and are large: npm packages, build output, repository data.
    // The search used to walk them all: src/Web alone has the node_modules of three apps, which took 1.7 s of the
    // 1.9 s a load spent searching the real solution (0.2 s with them left out, same 34 projects; measured).
    private static readonly string[] SkippedFolders = ["node_modules", "bin", "obj", ".git", ".vs"];

    // File systems that ignore case are compared that way; on Linux "Bin" is a folder of its own and is searched.
    private static readonly StringComparison NameComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public List<ProjectGroup> Detect(string rootPath)
    {
        // PathCase: on Linux a folder spelled "services" instead of "Services" (a Windows-authored checkout) is still found.
        var src = PathCase.Combine(rootPath, "src");

        if (!Directory.Exists(src))
            throw new DirectoryNotFoundException($"Invalid structure: {src} not found");

        return
        [
            Create(ProjectType.Microservice, PathCase.Combine(src, "Services")),
            Create(ProjectType.Gateway,      PathCase.Combine(src, "ApiGateways")),
            Create(ProjectType.Web,          PathCase.Combine(src, "Web")),
            Create(ProjectType.WebConfig,    PathCase.Combine(src, "WebConfig"))
        ];
    }

    private static bool IsApiProject(string csprojPath)
    {
        var text = File.ReadAllText(csprojPath);
        return text.Contains("Microsoft.NET.Sdk.Web")
            || csprojPath.EndsWith(".Api.csproj", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Every <c>*.csproj</c> under <paramref name="root"/>, like
    /// <c>Directory.GetFiles(root, "*.csproj", SearchOption.AllDirectories)</c> (hidden entries included, an unreadable
    /// folder is an error) except that <see cref="SkippedFolders"/> are not entered.
    /// </summary>
    private static List<string> FindProjectFiles(string root)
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

    private static bool IsSkippedFolder(ReadOnlySpan<char> name)
    {
        foreach (string skipped in SkippedFolders)
        {
            if (name.Equals(skipped, NameComparison))
                return true;
        }
        return false;
    }

    private static ProjectGroup Create(ProjectType type, string root)
    {
        var projects = Directory.Exists(root)
            ? FindProjectFiles(root)
                       .AsParallel()
                       .Where(IsApiProject)
                       .Select(csproj => new Microservice
                       {
                           Name = Path.GetFileNameWithoutExtension(csproj),
                           ProjectPath = csproj,
                           ProcessId = 0
                       })
                       .ToList()
            : [];

        return new ProjectGroup { Type = type, Projects = projects };
    }
}
