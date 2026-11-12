using PathwayDevTool.Infrastructure;
using PathwayDevTool.Models;
using PathwayDevTool.Services.Frontend;
using System.IO;
using System.Text.Json;

namespace PathwayDevTool.Services.Detection;

public class FrontendDetector
{
    public static List<FrontendProject> DetectFrontendProjects(string rootPath)
    {
        var projects = new List<FrontendProject>();

        if (!Directory.Exists(rootPath))
        {
            System.Diagnostics.Debug.WriteLine($"[FrontendDetector] Root path not found: {rootPath}");
            return projects;
        }

        // Define specific FE project paths: Web Staff / Inmate / External keep their app in NewApp, WebConfig (a Vue app
        // that builds into its own wwwroot/dist, which the backend only serves) keeps it in App.
        // Shared = the modules that are not a page of their own but are built to be embedded in the .cshtml pages; the
        // module picker lists them in their own section, beside common-lib. Display only.
        // Environments = the clients the app can be built for (the Environment column), in the order of its list. The three
        // Web apps read VITE_CLIENT_NAME; Luxembourg exists for Inmate only and also switches its legacy build on.
        string[] none = [];
        FrontendEnvironment[] clients = [FrontendEnvironment.Zurich, FrontendEnvironment.Grau, FrontendEnvironment.None];
        FrontendEnvironment[] inmateClients =
            [FrontendEnvironment.Zurich, FrontendEnvironment.Grau, FrontendEnvironment.Luxembourg, FrontendEnvironment.None];
        FrontendEnvironment[] noClients = [];
        var fePaths = new[]
        {
            new { Path = PathCase.Combine(rootPath, "src", "Web", "Staff"), App = "NewApp", Name = "Web Staff",
                  Shared = new[] { "groups", "select-current-locations", "select-language", "user" }, Environments = clients },
            new { Path = PathCase.Combine(rootPath, "src", "Web", "Inmate"), App = "NewApp", Name = "Web Inmate",
                  Shared = new[] { "complaints-status-filter", "file-viewer", "news-category-filter", "requests-status-filter" },
                  Environments = inmateClients },
            new { Path = PathCase.Combine(rootPath, "src", "Web", "External", "Web.External"), App = "NewApp", Name = "Web External",
                  Shared = none, Environments = clients },
            new { Path = PathCase.Combine(rootPath, "src", "WebConfig", "WebConfig"), App = "App", Name = "WebConfig",
                  Shared = none, Environments = noClients }
        };

        System.Diagnostics.Debug.WriteLine($"[FrontendDetector] Starting detection in: {rootPath}");

        foreach (var feProject in fePaths)
        {
            try
            {
                System.Diagnostics.Debug.WriteLine($"[FrontendDetector] Checking: {feProject.Name} at {feProject.Path}");

                if (!Directory.Exists(feProject.Path))
                {
                    System.Diagnostics.Debug.WriteLine($"[FrontendDetector] ❌ Path not found: {feProject.Path}");
                    
                    // Try to list what's in Web folder to help debug
                    var webFolder = Path.Combine(rootPath, "src", "Web");
                    if (Directory.Exists(webFolder))
                    {
                        var subfolders = Directory.GetDirectories(webFolder);
                        System.Diagnostics.Debug.WriteLine($"[FrontendDetector] Available folders in Web: {string.Join(", ", subfolders.Select(Path.GetFileName))}");
                    }
                    continue;
                }

                System.Diagnostics.Debug.WriteLine($"[FrontendDetector] ✓ Found {feProject.Name} folder");

                // Look for the app folder (NewApp, or App for WebConfig) inside
                var newAppPath = PathCase.Combine(feProject.Path, feProject.App);
                if (!Directory.Exists(newAppPath))
                {
                    System.Diagnostics.Debug.WriteLine($"[FrontendDetector] ❌ {feProject.App} folder not found in: {feProject.Path}");
                    
                    // List subfolders to help debug
                    var subfolders = Directory.GetDirectories(feProject.Path);
                    System.Diagnostics.Debug.WriteLine($"[FrontendDetector] Available subfolders: {string.Join(", ", subfolders.Select(Path.GetFileName))}");
                    continue;
                }

                System.Diagnostics.Debug.WriteLine($"[FrontendDetector] ✓ Found {feProject.App} folder: {newAppPath}");

                var packageJsonPath = Path.Combine(newAppPath, "package.json");
                if (!File.Exists(packageJsonPath))
                {
                    System.Diagnostics.Debug.WriteLine($"[FrontendDetector] ❌ package.json not found in: {newAppPath}");
                    continue;
                }

                System.Diagnostics.Debug.WriteLine($"[FrontendDetector] ✓ Found package.json");

                // Read package.json to check for build script
                var packageJson = File.ReadAllText(packageJsonPath);
                var jsonDoc = JsonDocument.Parse(packageJson);
                
                // Check if it has build script
                bool hasBuildScript = false;
                string? buildScript = null;
                if (jsonDoc.RootElement.TryGetProperty("scripts", out var scriptsElement))
                {
                    hasBuildScript = scriptsElement.TryGetProperty("build", out var buildElement);
                    if (hasBuildScript && buildElement.ValueKind == JsonValueKind.String)
                        buildScript = buildElement.GetString();
                    
                    if (!hasBuildScript)
                    {
                        System.Diagnostics.Debug.WriteLine($"[FrontendDetector] ❌ No 'build' script found in package.json");
                        // List available scripts
                        var scripts = new List<string>();
                        foreach (var prop in scriptsElement.EnumerateObject())
                        {
                            scripts.Add(prop.Name);
                        }
                        System.Diagnostics.Debug.WriteLine($"[FrontendDetector] Available scripts: {string.Join(", ", scripts)}");
                    }
                }
                else
                {
                    System.Diagnostics.Debug.WriteLine($"[FrontendDetector] ❌ No 'scripts' section found in package.json");
                }

                if (!hasBuildScript)
                {
                    continue;
                }

                System.Diagnostics.Debug.WriteLine($"[FrontendDetector] ✓ Found build script");

                var project = new FrontendProject
                {
                    Name = feProject.Name,
                    ProjectPath = newAppPath, // the app folder is where the build commands run
                    BuildStatus = "Ready",
                    // Web Staff builds its shared library (src/common) before the modules: build:common-lib.
                    HasCommonLib = feProject.Name.Contains("Staff", StringComparison.OrdinalIgnoreCase)
                };

                // Modules that can be built one by one (none for a single-entry app such as WebConfig).
                if (ViteModuleBuild.Detect(newAppPath, buildScript) is { } support)
                {
                    project.ViteConfigFile = support.ConfigFile;
                    project.HasFixedChunkNames = support.HasFixedChunkNames;
                    project.SetModules(support.Modules, feProject.Shared);
                }

                project.SetEnvironments(feProject.Environments);
                project.ScriptSetVariables = NpmScript.CmdSetVariables(buildScript);

                projects.Add(project);

                System.Diagnostics.Debug.WriteLine($"[FrontendDetector] ✅ Successfully added: {feProject.Name}");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[FrontendDetector] ❌ Error parsing {feProject.Path}: {ex.Message}");
                System.Diagnostics.Debug.WriteLine($"[FrontendDetector] Stack trace: {ex.StackTrace}");
            }
        }

        System.Diagnostics.Debug.WriteLine($"[FrontendDetector] Detection complete. Found {projects.Count} projects");
        return projects;
    }
}
