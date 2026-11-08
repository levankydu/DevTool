using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace PathwayDevTool.Infrastructure;

/// <summary>
/// Writes a whole file so that a reader (or the next start) sees either the previous content or the new
/// content, never a truncated mix. State the tool persists (settings, groups, remote profiles) goes through
/// here; <b>log files do not</b>: they are append-only because a terminal follows them while they grow.
/// </summary>
/// <remarks>
/// <para>The text is written to <c>&lt;path&gt;.tmp</c>, flushed to disk, then moved over the target
/// (<c>MoveFileEx</c> replace on Windows, <c>rename</c> on Linux). A crash or kill in the middle leaves the old
/// file intact; flushing before the move keeps the rename from reaching disk ahead of the data on power loss.</para>
/// <para>Every save is a full snapshot, so writes to one path are serialized and the newest request wins: each
/// call takes a version number when it is made, and a queued write is skipped once a newer one has been written.
/// Callers must build the content (serialize) before calling, on their own thread, so "newest" means the
/// newest state.</para>
/// <para>Failures are logged with <see cref="Debug.WriteLine(string)"/> and never thrown: a settings file that
/// cannot be written must not crash this tool.</para>
/// </remarks>
public static class AtomicFile
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private static readonly ConcurrentDictionary<string, Slot> Slots = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private sealed class Slot
    {
        /// <summary>Mutual exclusion only; it says nothing about the order waiters get in.</summary>
        public readonly SemaphoreSlim Gate = new(1, 1);

        /// <summary>Newest version handed out (updated with <see cref="Interlocked"/>).</summary>
        public long Requested;

        /// <summary>Newest version written to disk. Only touched while holding <see cref="Gate"/>.</summary>
        public long Written;
    }

    public static async Task WriteAllTextAsync(string path, string content)
    {
        // Both lines run on the caller's thread before the first await, so the version order is call order.
        var slot = Slots.GetOrAdd(Path.GetFullPath(path), _ => new Slot());
        long version = Interlocked.Increment(ref slot.Requested);

        await slot.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            // A newer snapshot got in first and is already on disk: this one is obsolete.
            if (version <= slot.Written) return;

            await Task.Run(() => WriteCore(path, content)).ConfigureAwait(false);
            slot.Written = version;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[AtomicFile] Cannot write {path}: {ex.Message}");
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    private static void WriteCore(string path, string content)
    {
        string tmp = path + ".tmp";
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);

        // FileMode.Create also clears a leftover .tmp from an earlier crash.
        // UnixCreateMode: the file may hold a stored password, so on Linux it is created readable by its owner only
        // (it replaces the target below, so the saved file keeps that mode). Ignored on Windows.
        var options = new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            Share = FileShare.None
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var stream = new FileStream(tmp, options))
        {
            stream.Write(Utf8NoBom.GetBytes(content));
            stream.Flush(flushToDisk: true);
        }

        try
        {
            Replace(tmp, path);
        }
        catch
        {
            TryDelete(tmp);
            throw;
        }
    }

    /// <summary>
    /// Moves <paramref name="tmp"/> over <paramref name="path"/>. On Windows the replace can fail for a moment
    /// (access denied / sharing violation) while Defender or the search indexer has the target open, so it is
    /// tried once more after a short pause.
    /// </summary>
    private static void Replace(string tmp, string path)
    {
        try
        {
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Thread.Sleep(50);
            File.Move(tmp, path, overwrite: true);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            // The next write truncates it anyway.
        }
    }
}
