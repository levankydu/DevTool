using System.Diagnostics;
using System.Text;

namespace PathwayDevTool.Services.Logging;

/// <summary>
/// Log files that back the "open the log in a terminal" buttons. Services and frontend builds write every
/// output line to <c>%APPDATA%\PathwayDevTool\logs\&lt;name&gt;.log</c> (append-only, one header per run) and an
/// external terminal follows that file. Services write to pipes the tool owns, so a terminal cannot attach to
/// them directly; the file is what it can follow.
/// </summary>
public static class LogFiles
{
    /// <summary>A file larger than this is moved to <c>&lt;name&gt;.1.log</c> when the next run starts.</summary>
    public const long MaxFileBytes = 10 * 1024 * 1024;

    public static string Directory => Path.Combine(SettingsService.AppDataDirectory, "logs");

    public static string PathForService(string? name) => Combine(Sanitize(name));

    public static string PathForFrontend(string? name) => Combine("frontend-" + Sanitize(name));

    /// <summary>The log of a test project's runs; <paramref name="stem"/> is its <c>TestProject.FileStem</c> (unique).</summary>
    public static string PathForTests(string? stem) => Combine("test-" + Sanitize(stem));

    /// <summary>Creates the folder and an empty file so a terminal can open it before the first run.</summary>
    public static void EnsureFile(string path)
    {
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!File.Exists(path))
            File.WriteAllText(path, "", new UTF8Encoding(false));
    }

    /// <summary>Opens the log for one run (rotating an oversized file first) and writes the run header.</summary>
    /// <param name="autoFlush">Flush after every line (for short, low-volume logs a terminal follows live);
    /// otherwise the owner flushes on its own schedule.</param>
    public static RunLogWriter Open(string path, string title, bool autoFlush = false) => new(path, title, autoFlush);

    /// <summary>
    /// Appends one timestamped line without keeping the file open. Only for a file that no <see cref="RunLogWriter"/>
    /// has open: .NET does not append atomically on Windows, so a second handle can be overwritten by the
    /// writer's pending data (see <c>ProcessManager.AppendNote</c>).
    /// </summary>
    public static void AppendNote(string path, string line)
    {
        try
        {
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            writer.WriteLine($"[{DateTime.Now:HH:mm:ss}] {line}");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[LogFiles] {ex.Message}");
        }
    }

    /// <summary>
    /// The last run recorded in a log file: the lines after its final <c>===== … started … =====</c> header (the header
    /// included), at most <paramref name="maxLines"/>, read from the file's last 256 KB with shared access. Empty when
    /// the file does not exist or cannot be read. Call it off the UI thread.
    /// </summary>
    public static string ReadLastRun(string path, int maxLines, int maxLineLength)
    {
        try
        {
            if (!File.Exists(path)) return "";

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            const int window = 256 * 1024;
            if (stream.Length > window) stream.Seek(-window, SeekOrigin.End);
            using var reader = new StreamReader(stream, new UTF8Encoding(false));
            var lines = reader.ReadToEnd().Replace("\r", "").Split('\n').ToList();

            // The window may start mid-line; that partial first line is dropped unless the window covers the whole file.
            if (stream.Length > window && lines.Count > 0) lines.RemoveAt(0);

            int header = lines.FindLastIndex(l => l.StartsWith("===== ", StringComparison.Ordinal) && l.Contains(" started ", StringComparison.Ordinal));
            var run = header >= 0 ? lines.Skip(header) : lines;
            var kept = run.ToList();
            while (kept.Count > 0 && kept[^1].Length == 0) kept.RemoveAt(kept.Count - 1);

            return string.Join('\n', kept
                .Skip(Math.Max(0, kept.Count - maxLines))
                .Select(l => l.Length > maxLineLength ? l[..maxLineLength] + "…" : l));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[LogFiles] Cannot read {path}: {ex.Message}");
            return "";
        }
    }

    internal static string BackupPathFor(string path) => Path.ChangeExtension(path, ".1.log");

    private static string Combine(string fileName) => Path.Combine(Directory, fileName + ".log");

    private static string Sanitize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "unnamed";

        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(name.Length);
        foreach (char c in name.Trim())
            builder.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        return builder.ToString();
    }
}

/// <summary>
/// Thread-safe writer for one run's log file. Output callbacks arrive on several thread-pool threads, and a
/// terminal reads the file while it is written, so it is opened with shared access. A log that cannot be
/// opened or written never breaks the run: the writer just stays silent.
/// </summary>
public sealed class RunLogWriter : IDisposable
{
    private readonly object _gate = new();
    private StreamWriter? _writer;

    internal RunLogWriter(string path, string title, bool autoFlush)
    {
        Path = path;
        try
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            Rotate(path);

            var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            _writer = new StreamWriter(stream, new UTF8Encoding(false));

            // A blank line keeps runs apart without cutting the file (a followed file must only ever grow).
            if (stream.Length > 0) _writer.WriteLine();
            _writer.WriteLine($"===== {title} started {DateTime.Now:yyyy-MM-dd HH:mm:ss} =====");
            _writer.Flush();
            _writer.AutoFlush = autoFlush;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[LogFiles] Cannot open {path}: {ex.Message}");
            _writer?.Dispose();
            _writer = null;
        }
    }

    public string Path { get; }

    public void WriteLine(string line)
    {
        lock (_gate)
        {
            try
            {
                _writer?.WriteLine(line);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[LogFiles] {ex.Message}");
            }
        }
    }

    public void Flush()
    {
        lock (_gate)
        {
            try
            {
                _writer?.Flush();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[LogFiles] {ex.Message}");
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            try
            {
                _writer?.Dispose();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[LogFiles] {ex.Message}");
            }
            _writer = null;
        }
    }

    private static void Rotate(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= LogFiles.MaxFileBytes) return;

            // A terminal that is following the file may hold it open; then the move fails and the log just
            // keeps growing until the next run.
            File.Move(path, LogFiles.BackupPathFor(path), overwrite: true);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[LogFiles] Rotate skipped: {ex.Message}");
        }
    }
}
