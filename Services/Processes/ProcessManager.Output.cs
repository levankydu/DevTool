using System.Diagnostics;
using System.Globalization;
using PathwayDevTool.Models;
using PathwayDevTool.Services.Logging;

namespace PathwayDevTool.Services.Processes;

public partial class ProcessManager
{
    /// <summary>
    /// Output of one run: a short in-memory tail (for the failure dialog) plus the log file a terminal follows
    /// (<see cref="LogFiles"/>).
    /// </summary>
    private sealed class OutputLog(RunLogWriter file)
    {
        private readonly Queue<string> _lines = new();
        private readonly object _gate = new();

        /// <summary>1 while a file flush is scheduled (updated with <see cref="Interlocked"/>).</summary>
        public int FlushPending;

        /// <summary>Milestones of the run this log belongs to; the first output line marks one of them.</summary>
        public StartTimings? Timings { get; set; }

        // One sequence for every log: a new run's log never reuses a version an older run's log had, so a reader that
        // remembers the last version it saw notices the switch to a new run even when the line counts happen to match.
        private static long s_sequence;
        private long _version = Interlocked.Increment(ref s_sequence);

        /// <summary>Changes with every line added, so a reader can tell cheaply whether the tail changed.</summary>
        public long Version => Interlocked.Read(ref _version);

        /// <summary>True when one of the buffered (latest) lines contains any of the needles.</summary>
        public bool ContainsAny(string[] needles)
        {
            lock (_gate)
            {
                foreach (string line in _lines)
                {
                    foreach (string needle in needles)
                    {
                        if (line.Contains(needle, StringComparison.Ordinal))
                            return true;
                    }
                }
            }
            return false;
        }

        public void Add(string line)
        {
            lock (_gate)
            {
                _lines.Enqueue(line);
                while (_lines.Count > MaxTailLines)
                    _lines.Dequeue();
                Interlocked.Exchange(ref _version, Interlocked.Increment(ref s_sequence));
            }
            file.WriteLine(line);
        }

        public string Tail(int count, int maxLineLength)
        {
            string[] lines;
            lock (_gate)
            {
                lines = [.. _lines];
            }

            var tail = lines
                .Skip(Math.Max(0, lines.Length - count))
                .Select(l => l.Length > maxLineLength ? l[..maxLineLength] + "…" : l);
            return string.Join('\n', tail);
        }

        public void Flush() => file.Flush();

        public void Dispose() => file.Dispose();
    }

    /// <summary>Starts the log of a new run. The previous run's file handle is closed first (it may rotate the file).</summary>
    private OutputLog StartOutputLog(Microservice svc)
    {
        string key = svc.Name ?? "";
        if (_outputLogs.TryRemove(key, out var previous))
            previous.Dispose();

        var log = new OutputLog(LogFiles.Open(LogFiles.PathForService(svc.Name), svc.Name ?? "service"));
        _outputLogs[key] = log;
        return log;
    }

    /// <summary>
    /// Milestones of one start, measured from the moment it began. They are written to the run's log as a
    /// <c>[Timing]</c> line so it is visible where the time goes (restore + build before the first output, boot
    /// until the port opens) and whether a change helped.
    /// </summary>
    private sealed class StartTimings
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private long _launched = -1;
        private long _firstOutput = -1;
        private long _sqlOk = -1;
        private long _portOpen = -1;
        private long _pidResolved = -1;

        /// <summary>Why this start differs from a plain <c>dotnet run</c> (restore skipped / forced), if it does.</summary>
        public string? Note { get; set; }

        public void MarkLaunched() => Mark(ref _launched);

        public void MarkFirstOutput() => Mark(ref _firstOutput);

        public void MarkSqlOk() => Mark(ref _sqlOk);

        public void MarkPortOpen() => Mark(ref _portOpen);

        public void MarkPidResolved() => Mark(ref _pidResolved);

        private void Mark(ref long field)
            => Interlocked.CompareExchange(ref field, _clock.ElapsedMilliseconds, -1);

        public string Format()
        {
            var parts = new List<string>();
            Add(parts, "launched", _launched);
            Add(parts, "first output", _firstOutput);
            Add(parts, "SQL ok", _sqlOk);
            Add(parts, "port open", _portOpen);
            Add(parts, "PID resolved", _pidResolved);
            parts.Add($"total {Seconds(_clock.ElapsedMilliseconds)}");

            string text = "[Timing] " + string.Join(", ", parts);
            return Note == null ? text : $"{text} ({Note})";
        }

        private static void Add(List<string> parts, string label, long milliseconds)
        {
            if (milliseconds >= 0)
                parts.Add($"{label} {Seconds(milliseconds)}");
        }

        private static string Seconds(long milliseconds)
            => (milliseconds / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + " s";
    }

    /// <summary>Writes the <c>[Timing]</c> line, in the run's log when it exists, otherwise in the service's log file.</summary>
    private void NoteTimings(Microservice svc, OutputLog? log, StartTimings timings)
    {
        string line = timings.Format();
        if (log != null)
        {
            log.Add($"[{DateTime.Now:HH:mm:ss}] {line}");
            ScheduleFlush(log);
        }
        else
        {
            AppendNote(svc, line);
        }
    }

    /// <summary>Records why a start failed, in the run's log when it exists, otherwise in the service's log file.</summary>
    private void NoteStartFailure(Microservice svc, OutputLog? log, string reason)
    {
        // Only the cause, not the "Last output" excerpt the dialog adds (those lines are already in the log).
        string cause = reason.Split("\n\nLast output:")[0].Replace("\r", "").Replace("\n\n", " ").Replace('\n', ' ');
        string line = $"[Start failed] {cause}";

        if (log != null)
        {
            log.Add($"[{DateTime.Now:HH:mm:ss}] {line}");
            ScheduleFlush(log);
        }
        else
        {
            AppendNote(svc, line);
        }
    }

    /// <summary>
    /// Appends a timestamped line to the service's log file. It goes through the writer that is still open from
    /// the service's latest run when there is one: .NET does not append atomically on Windows (each writer tracks
    /// its own offset), so a second handle on the same file would be overwritten by that writer's pending data.
    /// </summary>
    public void AppendNote(Microservice svc, string line)
    {
        if (_outputLogs.TryGetValue(svc.Name ?? "", out var log))
        {
            log.Add($"[{DateTime.Now:HH:mm:ss}] {line}");
            ScheduleFlush(log);
        }
        else
        {
            LogFiles.AppendNote(LogFiles.PathForService(svc.Name), line);
        }
    }

    /// <summary>
    /// The latest output of the service's most recent run in this session (the last <paramref name="maxLines"/> lines, at
    /// most <see cref="MaxTailLines"/>, each cut at <paramref name="maxLineLength"/>), for the inspector of the Services page.
    /// Returns false when this instance has not run the service (no in-memory log; the caller then reads the log file), and
    /// leaves <paramref name="text"/> null when the log has not changed since <paramref name="knownVersion"/>, so a poll
    /// that finds nothing new costs one lookup.
    /// </summary>
    public bool TryGetOutput(Microservice svc, long knownVersion, int maxLines, int maxLineLength, out long version, out string? text)
    {
        text = null;
        version = -1;
        if (!_outputLogs.TryGetValue(svc.Name ?? "", out var log)) return false;

        version = log.Version;
        if (version != knownVersion)
            text = log.Tail(Math.Min(maxLines, MaxTailLines), maxLineLength);
        return true;
    }

    /// <summary>Flushes and closes every open log (called when the tool exits).</summary>
    public void CloseLogs()
    {
        foreach (var log in _outputLogs.Values)
            log.Dispose();
        _outputLogs.Clear();
    }

    private void AttachDataReceivedHandlers(Process process, Microservice svc, OutputLog log, int runId, bool watchMode)
    {
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null) return;

            log.Timings?.MarkFirstOutput();
            AppendOutput(svc, log, runId, $"[{DateTime.Now:HH:mm:ss}] {e.Data}");
            if (watchMode)
                HandleWatchLine(svc, runId, e.Data);
        };

        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;

            log.Timings?.MarkFirstOutput();

            // `dotnet watch` writes its own status lines to stderr; those are not errors.
            bool isWatchStatus = watchMode && e.Data.StartsWith("dotnet watch :", StringComparison.OrdinalIgnoreCase);
            string prefix = isWatchStatus ? "" : "[ERROR] ";
            AppendOutput(svc, log, runId, $"[{DateTime.Now:HH:mm:ss}] {prefix}{e.Data}");
            if (watchMode)
                HandleWatchLine(svc, runId, e.Data);
        };

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
    }

    private void AppendOutput(Microservice svc, OutputLog log, int runId, string line)
    {
        // A newer run has its own log; trailing lines of an older process must not leak into it.
        if (svc.CurrentRunId != runId) return;

        log.Add(line);
        ScheduleFlush(log);
    }

    /// <summary>
    /// Flushes the log file at most every <see cref="OutputFlushIntervalMs"/> ms instead of after every
    /// line: a chatty service would otherwise turn each line into a disk write.
    /// </summary>
    private static void ScheduleFlush(OutputLog log)
    {
        if (Interlocked.CompareExchange(ref log.FlushPending, 1, 0) != 0) return;

        _ = Task.Delay(OutputFlushIntervalMs).ContinueWith(_ =>
        {
            // Lines added from here on schedule the next flush.
            Volatile.Write(ref log.FlushPending, 0);
            log.Flush();
        }, TaskScheduler.Default);
    }
}
