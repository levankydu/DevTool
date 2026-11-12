namespace PathwayDevTool.Infrastructure;

/// <summary>
/// Resolves a path whose folder names may differ in case from the ones this tool expects. Windows file systems ignore case
/// already; on Linux <c>src/Services</c> and <c>src/services</c> are different folders, and a solution authored on Windows
/// (where git does not track a case-only rename) can easily carry the "wrong" spelling.
/// </summary>
internal static class PathCase
{
    /// <summary>
    /// <see cref="Path.Combine(string[])"/> of <paramref name="root"/> and <paramref name="segments"/>, except that a segment
    /// with no exact match on disk is replaced by the entry of that folder that differs from it in case only.
    /// Without any such entry the exact spelling is kept, so the caller sees "not found" as before.
    /// </summary>
    public static string Combine(string root, params string[] segments)
    {
        string current = root;
        foreach (string segment in segments)
        {
            string exact = Path.Combine(current, segment);
            if (OperatingSystem.IsWindows() || Exists(exact) || !Directory.Exists(current))
            {
                current = exact;
                continue;
            }

            string? match = null;
            try
            {
                match = Directory.EnumerateFileSystemEntries(current)
                    .FirstOrDefault(entry => string.Equals(Path.GetFileName(entry), segment, StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // An unreadable folder: keep the exact spelling.
            }
            current = match ?? exact;
        }
        return current;
    }

    private static bool Exists(string path) => Directory.Exists(path) || File.Exists(path);
}
