using Newtonsoft.Json;
using System.IO;
using PathwayDevTool.Infrastructure;

namespace PathwayDevTool.Services;

public class SettingsService
{
    /// <summary>Folder that holds every file the tool persists (settings, profiles, logs).</summary>
    public static string AppDataDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "PathwayDevTool");

    private readonly string _appDataPath;

    public SettingsService()
    {
        _appDataPath = AppDataDirectory;
        Directory.CreateDirectory(_appDataPath);

        // On Linux the folder is created world-readable (0755) and holds the remote profiles (passwords are only base64
        // there, see SecretProtector) and the service logs: keep it to the current user. Windows folders inherit the
        // user profile's access rights already.
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(_appDataPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch
            {
                // A folder we do not own (or a file system without modes): nothing more can be done.
            }
        }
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
            await AtomicFile.WriteAllTextAsync(Path.Combine(_appDataPath, "last-path.txt"), path ?? "");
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
            await AtomicFile.WriteAllTextAsync(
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
            await AtomicFile.WriteAllTextAsync(Path.Combine(_appDataPath, "group.json"), json);
        }
        catch { }
    }

    public bool LoadApplyHotReload()
    {
        try
        {
            string path = Path.Combine(_appDataPath, "hot-reload.txt");
            bool result = default(bool);
            return (File.Exists(path) && bool.TryParse(File.ReadAllText(path).Trim(), out result)) & result;
        }
        catch { return false; }
    }

    public async Task SaveApplyHotReloadAsync(bool enabled)
    {
        try
        {
            await AtomicFile.WriteAllTextAsync(Path.Combine(_appDataPath, "hot-reload.txt"), enabled.ToString());
        }
        catch { }
    }

    public bool LoadExposeProcessId()
    {
        try
        {
            string path = Path.Combine(_appDataPath, "expose-process-id.txt");
            bool result = default(bool);
            return (File.Exists(path) && bool.TryParse(File.ReadAllText(path).Trim(), out result)) & result;
        }
        catch { return false; }
    }

    public async Task SaveExposeProcessIdAsync(bool enabled)
    {
        try
        {
            await AtomicFile.WriteAllTextAsync(Path.Combine(_appDataPath, "expose-process-id.txt"), enabled.ToString());
        }
        catch { }
    }

    /// <summary>Dark is the default theme: it is used when no preference has been saved yet.</summary>
    public bool LoadIsDarkMode()
    {
        try
        {
            string path = Path.Combine(_appDataPath, "dark-mode.txt");
            if (File.Exists(path) && bool.TryParse(File.ReadAllText(path).Trim(), out bool dark))
                return dark;
            return true;
        }
        catch { return true; }
    }

    public async Task SaveIsDarkModeAsync(bool enabled)
    {
        try
        {
            await AtomicFile.WriteAllTextAsync(Path.Combine(_appDataPath, "dark-mode.txt"), enabled.ToString());
        }
        catch { }
    }

    /// <summary>The sidebar starts expanded when no preference has been saved yet.</summary>
    public bool LoadSidebarCollapsed()
    {
        try
        {
            string path = Path.Combine(_appDataPath, "sidebar-collapsed.txt");
            return File.Exists(path) && bool.TryParse(File.ReadAllText(path).Trim(), out bool collapsed) && collapsed;
        }
        catch { return false; }
    }

    public async Task SaveSidebarCollapsedAsync(bool collapsed)
    {
        try
        {
            await AtomicFile.WriteAllTextAsync(Path.Combine(_appDataPath, "sidebar-collapsed.txt"), collapsed.ToString());
        }
        catch { }
    }

    public string AppDataPath => _appDataPath;
}
