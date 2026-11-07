using Newtonsoft.Json;
using PathwayDevTool.Infrastructure;
using PathwayDevTool.Models;
using System.Diagnostics;
using System.IO;

namespace PathwayDevTool.Services.Remote;

/// <summary>Persists remote-server profiles in `%AppData%\\PathwayDevTool\\remote-profiles.json`.
/// Passwords ride along inside the model in their stored (encrypted) form. Saves go through
/// <see cref="AtomicFile"/>, so a crash mid-write cannot leave a truncated file behind.</summary>
public class RemoteProfileStore
{
    private readonly string _appDataPath;
    private string FilePath => Path.Combine(_appDataPath, "remote-profiles.json");

    public RemoteProfileStore()
    {
        _appDataPath = SettingsService.AppDataDirectory;
        Directory.CreateDirectory(_appDataPath);
    }

    public List<RemoteProfile> LoadAll()
    {
        var file = FilePath;
        try
        {
            if (!File.Exists(file)) return [];
            return JsonConvert.DeserializeObject<List<RemoteProfile>>(File.ReadAllText(file)) ?? [];
        }
        catch (Exception ex)
        {
            // Returning an empty list is right for the UI, but the next save would then overwrite the
            // unreadable file with that empty list. Keep a copy so the profiles can still be recovered.
            Debug.WriteLine($"[RemoteProfileStore] Cannot read {file}: {ex.Message}");
            PreserveUnreadable(file);
            return [];
        }
    }

    public async Task SaveAllAsync(IEnumerable<RemoteProfile> profiles)
    {
        try
        {
            // Serialized here, on the caller's thread: the snapshot is the state at the time of the call.
            var json = JsonConvert.SerializeObject(profiles.ToList(), Formatting.Indented);
            await AtomicFile.WriteAllTextAsync(FilePath, json);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[RemoteProfileStore] Cannot save profiles: {ex.Message}");
        }
    }

    private static void PreserveUnreadable(string file)
    {
        try
        {
            if (File.Exists(file))
                File.Copy(file, file + ".corrupt", overwrite: true);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[RemoteProfileStore] Cannot keep a copy of {file}: {ex.Message}");
        }
    }
}
