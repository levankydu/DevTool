using PathwayDevTool.Models;
using System.IO;

namespace PathwayDevTool.Services.Detection;

public class MicroserviceDetector : IProjectDetector
{
    public List<ProjectGroup> Detect(string rootPath)
    {
        var src = Path.Combine(rootPath, "src");

        if (!Directory.Exists(src))
            throw new DirectoryNotFoundException($"Invalid structure: {src} not found");

        return
        [
            Create(ProjectType.Microservice, Path.Combine(src, "Services")),
            Create(ProjectType.Gateway,      Path.Combine(src, "ApiGateways")),
            Create(ProjectType.Web,          Path.Combine(src, "Web")),
            Create(ProjectType.WebConfig,    Path.Combine(src, "WebConfig"))
        ];
    }

    private static bool IsApiProject(string csprojPath)
    {
        var text = File.ReadAllText(csprojPath);
        return text.Contains("Microsoft.NET.Sdk.Web")
            || csprojPath.EndsWith(".Api.csproj", StringComparison.OrdinalIgnoreCase);
    }

    private static ProjectGroup Create(ProjectType type, string root)
    {
        var projects = Directory.Exists(root)
            ? Directory.GetFiles(root, "*.csproj", SearchOption.AllDirectories)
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