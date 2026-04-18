using Newtonsoft.Json;
using System.IO;

namespace PathwayDevTool.Services;

public class SettingsService
{
    private readonly string _appDataPath;

    public SettingsService()
    {
        _appDataPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "PathwayDevTool");
        Directory.CreateDirectory(_appDataPath);
    }

    public string? LoadLastPath()
    {
        try
        {
            var filePath = Path.Combine(_appDataPath, "last-path.txt");
            if (!File.Exists(filePath)) return null;

            var path = File.ReadAllText(filePath).Trim();
            return Directory.Exists(path) ? path : null;
        }
        catch { return null; }
    }

    public async Task SaveLastPathAsync(string? path)
    {
        try
        {
            await File.WriteAllTextAsync(Path.Combine(_appDataPath, "last-path.txt"), path ?? "");
        }
        catch { }
    }

    public bool LoadSaveRecentPaths()
    {
        try
        {
            var path = Path.Combine(_appDataPath, "settings.txt");
            return !File.Exists(path) || bool.Parse(File.ReadAllText(path).Trim());
        }
        catch { return true; }
    }

    public async Task SaveSettingsAsync(bool saveRecentPaths)
    {
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(_appDataPath, "settings.txt"),
                saveRecentPaths.ToString());
        }
        catch { }
    }

    public List<string> LoadGroup()
    {
        try
        {
            var filePath = Path.Combine(_appDataPath, "group.json");
            if (!File.Exists(filePath)) return [];
            return JsonConvert.DeserializeObject<List<string>>(File.ReadAllText(filePath)) ?? [];
        }
        catch { return []; }
    }

    public async Task SaveGroupAsync(IEnumerable<string> serviceNames)
    {
        try
        {
            var json = JsonConvert.SerializeObject(serviceNames.ToList(), Formatting.Indented);
            await File.WriteAllTextAsync(Path.Combine(_appDataPath, "group.json"), json);
        }
        catch { }
    }

    public string AppDataPath => _appDataPath;
}
