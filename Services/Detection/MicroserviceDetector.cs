using PathwayDevTool.Infrastructure;
using PathwayDevTool.Models;
using System.IO;

namespace PathwayDevTool.Services.Detection;

public class MicroserviceDetector : IProjectDetector
{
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

    /// <summary>
    /// A service: a web project (<c>Microsoft.NET.Sdk.Web</c>) or one named <c>*.Api.csproj</c>, and never a test project
    /// (an integration-test project may use the web SDK; it belongs on the Tests page, not in the list of services to run).
    /// </summary>
    private static bool IsApiProject(string csprojPath, string text)
    {
        if (ProjectFiles.IsTestProject(text)) return false;
        return text.Contains("Microsoft.NET.Sdk.Web")
            || csprojPath.EndsWith(".Api.csproj", StringComparison.OrdinalIgnoreCase);
    }

    private static ProjectGroup Create(ProjectType type, string root)
    {
        var projects = Directory.Exists(root)
            ? ProjectFiles.Find(root)
                       .AsParallel()
                       .Select(csproj => (Path: csproj, Text: File.ReadAllText(csproj)))
                       .Where(project => IsApiProject(project.Path, project.Text))
                       .Select(project => new Microservice
                       {
                           Name = Path.GetFileNameWithoutExtension(project.Path),
                           ProjectPath = project.Path,
                           ProcessId = 0,
                           // The inspector's framework tag (net8.0, netcoreapp2.2, …), read with the file the detection reads anyway.
                           TargetFramework = ProjectFiles.TargetFramework(project.Text)
                       })
                       .ToList()
            : [];

        return new ProjectGroup { Type = type, Projects = projects };
    }
}
