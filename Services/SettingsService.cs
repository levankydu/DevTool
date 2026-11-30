using Newtonsoft.Json;
using System.IO;
using PathwayDevTool.Infrastructure;
using PathwayDevTool.Models;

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

    /// <summary>
    /// The order the user gave the Services and Frontend lists by dragging. Empty (A→Z / detection order) until the first
    /// drag, and also when the file cannot be read: it is only a display preference.
    /// </summary>
    public ItemOrder LoadItemOrder()
    {
        try
        {
            var filePath = Path.Combine(_appDataPath, "item-order.json");
            if (!File.Exists(filePath)) return new ItemOrder();

            var order = JsonConvert.DeserializeObject<ItemOrder>(File.ReadAllText(filePath)) ?? new ItemOrder();
            order.Collection ??= [];
            order.Others ??= [];
            order.Frontend ??= [];
            return order;
        }
        catch { return new ItemOrder(); }
    }

    public async Task SaveItemOrderAsync(ItemOrder order)
    {
        try
        {
            // Serialized before the first await, on the caller's thread: later edits of the lists cannot race with the write.
            var json = JsonConvert.SerializeObject(order, Formatting.Indented);
            await AtomicFile.WriteAllTextAsync(Path.Combine(_appDataPath, "item-order.json"), json);
        }
        catch { }
    }

    /// <summary>
    /// The modules chosen for each frontend build, by project name. Empty (every frontend builds all its modules) until a
    /// choice is made, and also when the file cannot be read.
    /// </summary>
    public Dictionary<string, FrontendModuleChoice> LoadFrontendModules()
    {
        try
        {
            var filePath = Path.Combine(_appDataPath, "frontend-modules.json");
            if (!File.Exists(filePath)) return [];

            var choices = JsonConvert.DeserializeObject<Dictionary<string, FrontendModuleChoice?>>(File.ReadAllText(filePath)) ?? [];
            var result = new Dictionary<string, FrontendModuleChoice>();
            foreach (var (name, choice) in choices)
            {
                if (choice == null) continue;
                choice.Modules ??= [];
                result[name] = choice;
            }
            return result;
        }
        catch { return []; }
    }

    public async Task SaveFrontendModulesAsync(Dictionary<string, FrontendModuleChoice> choices)
    {
        try
        {
            // Serialized before the first await, on the caller's thread: later changes of the choices cannot race with the write.
            var json = JsonConvert.SerializeObject(choices, Formatting.Indented);
            await AtomicFile.WriteAllTextAsync(Path.Combine(_appDataPath, "frontend-modules.json"), json);
        }
        catch { }
    }

    /// <summary>
    /// The last finished run of each test project, by the project's full path (Tests page). Empty when nothing has run yet or
    /// the file cannot be read.
    /// </summary>
    public Dictionary<string, TestResultSummary> LoadTestResults()
    {
        try
        {
            var filePath = Path.Combine(_appDataPath, "test-results.json");
            if (!File.Exists(filePath)) return [];

            var saved = JsonConvert.DeserializeObject<Dictionary<string, TestResultSummary?>>(File.ReadAllText(filePath)) ?? [];
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var result = new Dictionary<string, TestResultSummary>(comparer);
            foreach (var (key, summary) in saved)
            {
                if (summary != null) result[key] = summary;
            }
            return result;
        }
        catch { return []; }
    }

    public async Task SaveTestResultsAsync(Dictionary<string, TestResultSummary> results)
    {
        try
        {
            // Serialized before the first await, on the caller's thread: a run finishing meanwhile cannot race with the write.
            var json = JsonConvert.SerializeObject(results, Formatting.Indented);
            await AtomicFile.WriteAllTextAsync(Path.Combine(_appDataPath, "test-results.json"), json);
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

    /// <summary>Cards are the default layout of the list pages: List is used only once it has been chosen and saved.</summary>
    public bool LoadListView()
    {
        try
        {
            string path = Path.Combine(_appDataPath, "list-view.txt");
            return File.Exists(path) && bool.TryParse(File.ReadAllText(path).Trim(), out bool list) && list;
        }
        catch { return false; }
    }

    public async Task SaveListViewAsync(bool list)
    {
        try
        {
            await AtomicFile.WriteAllTextAsync(Path.Combine(_appDataPath, "list-view.txt"), list.ToString());
        }
        catch { }
    }

    public string AppDataPath => _appDataPath;
}
