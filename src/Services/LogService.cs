using System.Collections.Concurrent;

namespace Matddns.Services;

// order = severity (for the minimum-level filter): Debug < Info < Update < Warn < Error
public enum LogLevel { Debug, Info, Update, Warn, Error }

public record LogEntry(DateTime Timestamp, LogLevel Level, string Source, string Message);

/// <summary>
/// The application log: one line per entry in <c>/data/log.txt</c> (tab separated, UTC; rotates to <c>log.txt.1</c> at 5 MB), the newest
/// <see cref="RingMax"/> entries in memory for the Log page, and the errors of the last day for the dashboard and the platform tiles, so no request reads
/// the file. Switched off (<see cref="Models.AppSettings.LogEnabled"/>) it writes, keeps and streams nothing.
/// </summary>
public class LogService
{
    private const int RingMax = 1000;
    private const long RotateAtBytes = 5_000_000;

    private readonly PathOptions _paths;
    private readonly ConfigService _config;
    private readonly LiveFeed? _live;
    private readonly ConcurrentQueue<LogEntry> _ring = new();
    private readonly object _fileLock = new();

    // The errors of the last 24 hours (their times, oldest first) and the newest error: what the dashboard and /api/state show.
    private readonly Queue<DateTime> _recentErrors = new();
    private LogEntry? _lastError;

    public LogService(PathOptions paths, ConfigService config, LiveFeed? live = null)
    {
        _paths = paths;
        _config = config;
        _live = live;
        if (!File.Exists(paths.LogFile)) return;

        // One pass at the start: the newest entries for the page and the errors of the last day.
        try
        {
            var since = DateTime.UtcNow.AddHours(-24);
            foreach (var line in File.ReadLines(paths.LogFile))
            {
                var entry = Parse(line);
                if (entry == null) continue;
                _ring.Enqueue(entry);
                if (_ring.Count > RingMax) _ring.TryDequeue(out _);
                if (entry.Level == LogLevel.Error) NoteError(entry, since);
            }
        }
        catch (IOException) { /* start empty */ }
    }

    /// <summary>Whether entries are written at all (<see cref="Models.AppSettings.LogEnabled"/>).</summary>
    public bool Enabled
    {
        get
        {
            try { return _config.Read(c => c.Settings.LogEnabled); }
            catch { return true; }
        }
    }

    private LogLevel MinLevel()
    {
        try { return _config.Read(c => c.Settings.MinLogLevel); }
        catch { return LogLevel.Info; }
    }

    public void Log(LogLevel level, string source, string message)
    {
        // Off writes nothing; below the minimum level nothing is recorded either (no spam).
        if (!Enabled || (int)level < (int)MinLevel()) return;

        var e = new LogEntry(DateTime.UtcNow, level, source, message.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' '));
        _ring.Enqueue(e);
        while (_ring.Count > RingMax && _ring.TryDequeue(out _)) { }

        lock (_fileLock)
        {
            if (level == LogLevel.Error) NoteError(e, e.Timestamp.AddHours(-24));
            try
            {
                File.AppendAllText(_paths.LogFile, Format(e) + Environment.NewLine);
                var info = new FileInfo(_paths.LogFile);
                if (info.Length > RotateAtBytes)
                {
                    var backup = _paths.LogFile + ".1";
                    if (File.Exists(backup)) File.Delete(backup);
                    File.Move(_paths.LogFile, backup);
                }
            }
            catch { /* logging must not throw */ }
        }

        _live?.PublishLog(e);
    }

    private static string Format(LogEntry e) => $"{e.Timestamp:yyyy-MM-ddTHH:mm:ssZ}\t{e.Level}\t{e.Source}\t{e.Message}";

    // under _fileLock (or in the constructor)
    private void NoteError(LogEntry entry, DateTime since)
    {
        if (_lastError == null || entry.Timestamp >= _lastError.Timestamp) _lastError = entry;
        if (entry.Timestamp >= since) _recentErrors.Enqueue(entry.Timestamp);
        while (_recentErrors.Count > 0 && _recentErrors.Peek() < since) _recentErrors.Dequeue();
        while (_recentErrors.Count > 10_000) _recentErrors.Dequeue();
    }

    /// <summary>How many errors were logged since <paramref name="since"/> (at most the last 24 hours are known).</summary>
    public int ErrorsSince(DateTime since)
    {
        lock (_fileLock) return _recentErrors.Count(t => t >= since);
    }

    /// <summary>The newest error in the log, or null.</summary>
    public LogEntry? LastError
    {
        get { lock (_fileLock) return _lastError; }
    }

    /// <summary>Removes file entries older than the configured retention (days). 0 = unlimited.</summary>
    public void ApplyRetention()
    {
        int days;
        try { days = _config.Read(c => c.Settings.LogRetentionDays); }
        catch { return; }
        if (days <= 0) return;

        var cutoff = DateTime.UtcNow.AddDays(-days);
        lock (_fileLock)
        {
            try
            {
                if (!File.Exists(_paths.LogFile)) return;
                // nothing to cut: leave the file alone (no rewrite every hour)
                if (File.ReadLines(_paths.LogFile).Select(Parse).FirstOrDefault(e => e != null) is not { } oldest || oldest.Timestamp >= cutoff) return;

                var kept = new List<string>();
                foreach (var line in File.ReadLines(_paths.LogFile))
                {
                    var e = Parse(line);
                    if (e == null || e.Timestamp >= cutoff) kept.Add(line);
                }
                var tmp = _paths.LogFile + ".tmp";
                File.WriteAllLines(tmp, kept);
                File.Move(tmp, _paths.LogFile, true);
                if (_lastError != null && _lastError.Timestamp < cutoff) _lastError = null;
            }
            catch { /* best effort */ }
        }
    }

    public long LogFileBytes()
    {
        try { return File.Exists(_paths.LogFile) ? new FileInfo(_paths.LogFile).Length : 0; }
        catch { return 0; }
    }

    /// <summary>Empties the log: the file, its rotated copy, the entries in memory and the error counts.</summary>
    public void Clear()
    {
        while (_ring.TryDequeue(out _)) { }
        lock (_fileLock)
        {
            _recentErrors.Clear();
            _lastError = null;
            try
            {
                File.WriteAllText(_paths.LogFile, "");
                if (File.Exists(_paths.LogFile + ".1")) File.Delete(_paths.LogFile + ".1");
            }
            catch { /* best effort */ }
        }
    }

    /// <summary>All entries of exactly one level from the retained log file, newest first (read once at the start, to fill an empty history).</summary>
    public IReadOnlyList<LogEntry> EntriesOfLevel(LogLevel level, int max = 1000)
    {
        var list = new List<LogEntry>();
        lock (_fileLock)
        {
            try
            {
                if (File.Exists(_paths.LogFile))
                    foreach (var line in File.ReadLines(_paths.LogFile))
                    {
                        var e = Parse(line);
                        if (e != null && e.Level == level) list.Add(e);
                    }
            }
            catch { /* best effort */ }
        }
        list.Reverse();
        return list.Count > max ? list.Take(max).ToList() : list;
    }

    /// <summary>The newest entries in memory, newest first.</summary>
    public IReadOnlyList<LogEntry> Recent(int count = 500, LogLevel? min = null, int? withinDays = null)
    {
        IEnumerable<LogEntry> q = _ring.Reverse();
        if (min != null) q = q.Where(e => (int)e.Level >= (int)min.Value);
        if (withinDays is > 0)
        {
            var cutoff = DateTime.UtcNow.AddDays(-withinDays.Value);
            q = q.Where(e => e.Timestamp >= cutoff);
        }
        return q.Take(count).ToList();
    }

    private static LogEntry? Parse(string line)
    {
        var parts = line.Split('\t', 4);
        if (parts.Length < 4) return null;
        if (!DateTime.TryParse(parts[0], null, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var ts)) return null;
        if (!Enum.TryParse<LogLevel>(parts[1], out var level)) level = LogLevel.Info;
        return new LogEntry(ts, level, parts[2], parts[3]);
    }
}
