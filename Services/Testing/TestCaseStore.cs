using Newtonsoft.Json;
using PathwayDevTool.Infrastructure;
using PathwayDevTool.Models;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace PathwayDevTool.Services.Testing;

/// <summary>
/// The test cases of each test project (names, classes, outcomes, failure messages), one JSON file per project under
/// <c>%APPDATA%\PathwayDevTool\test-cases</c>. The file is named after the project and a hash of its full path, so two
/// checkouts of the solution (or two projects with one name) never share a file. Written through <see cref="AtomicFile"/>.
/// </summary>
public static class TestCaseStore
{
    public static string Directory => Path.Combine(SettingsService.AppDataDirectory, "test-cases");

    public static string PathFor(string key, string name)
    {
        var normalized = OperatingSystem.IsWindows() ? key.ToUpperInvariant() : key;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..10].ToLowerInvariant();
        var safe = new string([.. name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)]);
        return Path.Combine(Directory, $"{safe}-{hash}.json");
    }

    /// <summary>The saved cases, or null when there are none (never listed or run) or the file cannot be read. Off the UI thread.</summary>
    public static List<TestCase>? Load(string key, string name)
    {
        try
        {
            var path = PathFor(key, name);
            if (!File.Exists(path)) return null;
            var records = JsonConvert.DeserializeObject<List<TestCaseRecord?>>(File.ReadAllText(path));
            return records?.Where(r => !string.IsNullOrEmpty(r?.Name)).Select(r => TestCase.FromRecord(r!)).ToList();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Tests] Cannot read the test cases of {name}: {ex.Message}");
            return null;
        }
    }

    public static async Task SaveAsync(string key, string name, IEnumerable<TestCase> cases)
    {
        try
        {
            // Serialized before the first await, on the caller's thread: outcomes changing later cannot race with the write.
            var json = JsonConvert.SerializeObject(cases.Select(c => c.ToRecord()).ToList(), Formatting.None,
                new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore });
            System.IO.Directory.CreateDirectory(Directory);
            await AtomicFile.WriteAllTextAsync(PathFor(key, name), json);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Tests] Cannot save the test cases of {name}: {ex.Message}");
        }
    }
}
