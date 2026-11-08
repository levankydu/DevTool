using PathwayDevTool.Models;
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
        var fePaths = new[]
        {
            new { Path = Path.Combine(rootPath, "src", "Web", "Staff"), App = "NewApp", Name = "Web Staff" },
            new { Path = Path.Combine(rootPath, "src", "Web", "Inmate"), App = "NewApp", Name = "Web Inmate" },
            new { Path = Path.Combine(rootPath, "src", "Web", "External", "Web.External"), App = "NewApp", Name = "Web External" },
            new { Path = Path.Combine(rootPath, "src", "WebConfig", "WebConfig"), App = "App", Name = "WebConfig" }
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
                var newAppPath = Path.Combine(feProject.Path, feProject.App);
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
                if (jsonDoc.RootElement.TryGetProperty("scripts", out var scriptsElement))
                {
                    hasBuildScript = scriptsElement.TryGetProperty("build", out _);
                    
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

                projects.Add(new FrontendProject
                {
                    Name = feProject.Name,
                    ProjectPath = newAppPath, // the app folder is where the build commands run
                    BuildStatus = "Ready"
                });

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
