using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace WinBar;

/// <summary>One in-memory index per WinBar process. Only numeric snapshots and file positions survive a read.</summary>
internal sealed partial class CodexQuotaReader
{
    internal static readonly CodexQuotaReader Shared = new(cache: () => App.Config?.CacheQuota == true);
    private const int Tail = 32 * 1024, Block = 256 * 1024;
    private readonly string _root;
    private readonly string _archive;
    private readonly SemaphoreSlim _gate = new(1);
    private readonly Dictionary<string, Log> _logs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (DateTime Created, DateTime Written, long Length)> _cold = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _changedDays = new(StringComparer.OrdinalIgnoreCase);
    private CancellationToken _watching;
    private int _rescan;
    private DateTimeOffset _nextDiscovery;
    private QuotaPoint[] _points = [];
    private TokenDay[] _days = [];
    private bool _archiveIncluded, _archiveUnavailable, _tokensChanged, _month;
    private DateTimeOffset _tokenCutoff;
    private bool _changed;
    internal long BytesRead { get; private set; }
    internal int FilesRead { get; private set; }

    private sealed class Log
    {
        public DateTime Created, Written;
        public long Length = -1, Split;
        public readonly Cursor Recent = new(), History = new();
        public readonly List<QuotaPoint> Points = new();
        public readonly List<CodexTokens> Tokens = new();
        public bool Archived;
        public QuotaPoint? FiveHour;
    }

    private sealed class Cursor
    {
        public long Offset;
        public bool Skip;
    }

    internal CodexQuotaReader(string? sessions = null, Func<bool>? cache = null)
    {
        _cache = cache;
        string? home = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (string.IsNullOrWhiteSpace(home) || !Path.IsPathFullyQualified(home))
            home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        _root = sessions ?? Path.Combine(home, "sessions");
        _archive = Path.Combine(Path.GetDirectoryName(_root) ?? home, "archived_sessions");
    }

    // Entry is serialized across UI unload/reload, including a cancellation still winding down.
    internal async Task<QuotaSnapshot> ReadAsync(DateTimeOffset now, Action<QuotaSnapshot>? preview, CancellationToken token,
        bool includeArchived = false, bool includeMonth = false, bool forceDiscovery = false)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                _archiveIncluded |= includeArchived || includeMonth;
                if (forceDiscovery) _nextDiscovery = default;
                if (includeMonth && !_month)
                {
                    _month = true;
                    _cold.Clear();
                    _nextDiscovery = default;
                }
                return Read(now.ToUniversalTime(), preview, token);
            }, token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private static bool Inaccessible(Exception e) => e is IOException or UnauthorizedAccessException or System.Security.SecurityException;
    private static bool Link(FileSystemInfo f) => (f.Attributes & FileAttributes.ReparsePoint) != 0;
    private static readonly EnumerationOptions Options = new()
    {
        AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true
    };

    private static IEnumerable<DirectoryInfo> Digits(DirectoryInfo parent, int count) =>
        parent.EnumerateDirectories(new string('?', count), Options)
              .Where(d => d.Name.Length == count && d.Name.All(char.IsAsciiDigit));

    // A resumed session may be under a date we stopped scanning months ago. Watch only while
    // expanded. The callback just marks a directory; it never opens a log or triggers a refresh.
    private void Observe(CancellationToken session)
    {
        if (!session.CanBeCanceled || session == _watching) return;
        _watching = session;
        _nextDiscovery = default; // Catch changes made while folded in one metadata pass.
        _changedDays.Clear();
        void Mark(object sender, FileSystemEventArgs e)
        {
            if (Path.GetDirectoryName(e.FullPath) is { } day) _changedDays.TryAdd(day, 0);
        }
        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher(_root, "rollout-*.jsonl")
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName
            };
            watcher.Changed += Mark;
            watcher.Created += Mark;
            watcher.Renamed += Mark;
            watcher.Error += (_, _) => Interlocked.Exchange(ref _rescan, 1);
            watcher.EnableRaisingEvents = true;
            session.Register(static state => ((FileSystemWatcher)state!).Dispose(), watcher);
        }
        catch (Exception e) when (Inaccessible(e) || e is ArgumentException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            watcher?.Dispose(); // Fall back to ordinary polling on unsupported file systems.
        }
    }

    // LastWriteTime can remain frozen while a writer holds the file. Probe a bounded tail
    // once, then compare metadata only. A size change always wins over an old stamp.
    private bool Recent(FileInfo file, DateTime cutoff)
    {
        var key = file.FullName;
        if (file.LastWriteTimeUtc >= cutoff) return true;
        if (_logs.TryGetValue(key, out var known) && (known.Length != file.Length ||
            known.Points.Any(p => p.Time >= cutoff) || known.Tokens.Any(t => t.Time >= cutoff))) return true;
        var stamp = (file.CreationTimeUtc, file.LastWriteTimeUtc, file.Length);
        if (_cold.TryGetValue(key, out var old))
        {
            if (old == stamp) return false;
            _cold.Remove(key);
            return true;
        }
        try
        {
            using var stream = new FileStream(key, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            int n = (int)Math.Min(Tail, file.Length);
            var scratch = ArrayPool<byte>.Shared.Rent(Tail);
            try
            {
                stream.Position = file.Length - n;
                stream.ReadExactly(scratch.AsSpan(0, n));
                BytesRead += n;
                ReadOnlySpan<byte> bytes = scratch.AsSpan(0, n);
                foreach (var range in bytes.Split((byte)'\n'))
                {
                    var line = scratch.AsSpan(0, n)[range];
                    if (line.IndexOf("\"timestamp\""u8) < 0) continue;
                    try
                    {
                        var json = new System.Text.Json.Utf8JsonReader(line);
                        while (json.Read())
                            if (json.CurrentDepth == 1 && json.TokenType == System.Text.Json.JsonTokenType.PropertyName &&
                                json.ValueTextEquals("timestamp"u8) && json.Read() && json.TokenType == System.Text.Json.JsonTokenType.String)
                            {
                                if (json.TryGetDateTimeOffset(out var at) && at >= cutoff) return true;
                                break;
                            }
                    }
                    catch (System.Text.Json.JsonException) { }
                }
            }
            finally { ArrayPool<byte>.Shared.Return(scratch, clearArray: true); }
        }
        catch (Exception ex) when (Inaccessible(ex)) { return true; }
        _cold[key] = stamp;
        return false;
    }

    private IEnumerable<FileInfo> Discover(DateTimeOffset now, DateTime cutoff, CancellationToken token)
    {
        var root = new DirectoryInfo(_root);
        if (Link(root)) yield break;
        Observe(token);
        // A resumed conversation can still live under the day it was originally created.
        // Look for these at startup and occasionally thereafter. Check known older files every poll.
        bool full = Interlocked.Exchange(ref _rescan, 0) != 0 || now >= _nextDiscovery;
        var older = full ? null : _logs.Where(p => !p.Value.Archived).Select(p => p.Key).Concat(_cold.Keys).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = full ? _cold.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        foreach (var y in Digits(root, 4))
        foreach (var m in Digits(y, 2))
        foreach (var d in Digits(m, 2))
        {
            token.ThrowIfCancellationRequested();
            if (!DateTime.TryParseExact(y.Name + m.Name + d.Name, "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var date)) continue;
            bool changed = _changedDays.TryRemove(d.FullName, out _);
            if (!full && !changed && date < cutoff.Date.AddDays(-1)) continue;
            foreach (var file in d.EnumerateFiles("rollout-*.jsonl", Options))
            {
                older?.Remove(file.FullName);
                missing?.Remove(file.FullName);
                if (date >= cutoff.Date || Recent(file, cutoff))
                    yield return file;
            }
        }
        if (older != null)
            foreach (var path in older)
            {
                var file = new FileInfo(path);
                if (!file.Exists || Link(file) || Link(file.Directory!) || Link(file.Directory!.Parent!) || Link(file.Directory!.Parent!.Parent!))
                { _cold.Remove(path); continue; }
                if (Recent(file, cutoff)) yield return file;
            }
        if (missing != null) foreach (var path in missing) _cold.Remove(path);
        if (full) _nextDiscovery = now.AddMinutes(30);
    }

    private QuotaSnapshot Read(DateTimeOffset now, Action<QuotaSnapshot>? preview, CancellationToken token)
    {
        BytesRead = 0;
        FilesRead = 0;
        var since = now.AddDays(-7);
        // Keep numeric token rows from files already open so extending the
        // range never rereads a long conversation that started weeks ago.
        _tokenCutoff = TokenDay.MonthStart(now);
        var fileCutoff = (_month ? _tokenCutoff : since).UtcDateTime;
        var root = new DirectoryInfo(_root);
        if (!root.Exists)
        {
            _logs.Clear();
            _cold.Clear();
            _points = [];
            _days = [];
            _nextDiscovery = default;
            return new([], Missing: true);
        }

        FileInfo[] files;
        try
        {
            files = Discover(now, fileCutoff, token).OrderByDescending(f => f.LastWriteTimeUtc).ToArray();
        }
        catch (Exception e) when (Inaccessible(e)) { return new(_points, Unavailable: true); }

        _archiveUnavailable = false;
        if (_archiveIncluded)
        {
            // The archive is flat. Look back further only on the first switch
            // to the heatmap. The balance chart always stays on its 7-day window.
            try
            {
                var dir = new DirectoryInfo(_archive);
                if (dir.Exists && !Link(dir))
                    files = files.Concat(dir.EnumerateFiles("rollout-*.jsonl", Options)
                        .Where(f => f.LastWriteTimeUtc >= fileCutoff)).ToArray();
            }
            catch (Exception ex) when (Inaccessible(ex)) { _archiveUnavailable = true; }
        }
        LoadIndex(now);
        var active = new HashSet<string>(files.Select(f => f.FullName), StringComparer.OrdinalIgnoreCase);
        foreach (string key in _logs.Keys.Where(k => !active.Contains(k)).ToArray())
        {
            _logs.Remove(key);
            _changed = _tokensChanged = true;
        }
        bool unavailable = false;
        var backlog = new List<(FileInfo File, Log Index)>();
        byte[]? buffer = null;
        byte[] Buffer() => buffer ??= ArrayPool<byte>.Shared.Rent(Block);
        try
        {
            foreach (var file in files)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (!_logs.ContainsKey(file.FullName)) RestoreLog(file);
                    if (!_logs.TryGetValue(file.FullName, out var log) || file.CreationTimeUtc != log.Created ||
                        file.Length < log.Length || (file.Length == log.Length && file.LastWriteTimeUtc != log.Written))
                    {
                        _logs[file.FullName] = log = new Log
                        {
                            Created = file.CreationTimeUtc,
                            Archived = string.Equals(file.DirectoryName, _archive, StringComparison.OrdinalIgnoreCase)
                        };
                        _changed = _tokensChanged = true;
                    }
                    if (file.Length != log.Length)
                    {
                        using var stream = Open(file);
                        long end = Math.Min(stream.Length, file.Length);
                        Scan(stream, log, log.Recent, end, since, Buffer(), token);
                        log.Length = end;
                        log.Written = file.LastWriteTimeUtc;
                    }
                    if (log.History.Offset < log.Split) backlog.Add((file, log));
                }
                catch (Exception e) when (Inaccessible(e))
                {
                    if (string.Equals(file.DirectoryName, _archive, StringComparison.OrdinalIgnoreCase)) _archiveUnavailable = true;
                    else unavailable = true;
                }
            }

            if (backlog.Count != 0 && preview != null)
                preview(Snapshot(now, unavailable, loading: true));
            foreach (var (file, log) in backlog)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    using var stream = Open(file);
                    Scan(stream, log, log.History, log.Split, since, Buffer(), token);
                }
                catch (Exception e) when (Inaccessible(e))
                {
                    if (log.Archived) _archiveUnavailable = true;
                    else unavailable = true;
                }
            }
            var snapshot = Snapshot(now, unavailable, loading: false);
            token.ThrowIfCancellationRequested();
            if (!unavailable && !_archiveUnavailable) SaveIndex(now);
            return snapshot;
        }
        finally
        {
            if (buffer != null) ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private FileStream Open(FileInfo file)
    {
        FilesRead++;
        return new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 1, FileOptions.SequentialScan);
    }

    private void Scan(FileStream stream, Log log, Cursor cursor, long end, DateTimeOffset since,
        byte[] buffer, CancellationToken token)
    {
        bool tail = log.Length < 0 && cursor == log.Recent && end > Tail;
        if (tail) cursor.Offset = end - Tail;
        while (cursor.Offset < end)
        {
            token.ThrowIfCancellationRequested();
            stream.Position = cursor.Offset;
            int size = (int)Math.Min(Block, end - cursor.Offset);
            stream.ReadExactly(buffer.AsSpan(0, size));
            BytesRead += size;
            if (tail)
            {
                // The first line may start before the tail. Read it with the history, and
                // consume the remaining tail directly out of this buffer, without a second seek.
                log.Split = cursor.Offset + buffer.AsSpan(0, size).IndexOf((byte)'\n') + 1;
                cursor.Skip = true;
                tail = false;
            }
            int start = 0;
            while (start < size)
            {
                int len = buffer.AsSpan(start, size - start).IndexOf((byte)'\n');
                if (len < 0) break;
                if (!cursor.Skip) IndexLine(log, buffer.AsMemory(start, len), since);
                cursor.Skip = false;
                start += len + 1;
            }
            cursor.Offset += start;
            if (start == size) continue;
            // Leave an unfinished JSONL record on disk; the writer may still be appending to it.
            // Never retain arbitrary messages, including multi-megabyte lines, between reads.
            if (cursor.Skip || size - start > 32 * 1024)
            {
                cursor.Skip = true;
                cursor.Offset += size - start;
            }
            else if (stream.Position >= end)
            {
                // A final complete record need not have a trailing newline. A clipped history
                // prefix can only end in a non-event oversized line that crosses the tail.
                if (cursor == log.History) cursor.Offset = end;
                else if (IndexLine(log, buffer.AsMemory(start, size - start), since)) cursor.Offset = end;
                break;
            }
        }
    }

    private bool IndexLine(Log log, ReadOnlyMemory<byte> line, DateTimeOffset since)
    {
        if (CodexTokens.TryParse(line, out var tokens))
        {
            if (tokens.Time >= _tokenCutoff) { log.Tokens.Add(tokens); _tokensChanged = true; }
            return true;
        }
        if (log.Archived) return false;
        bool weekly = QuotaPoint.TryParse(line, out var point, out var five);
        if (five is { } shortPoint && (log.FiveHour == null || shortPoint.Time > log.FiveHour.Value.Time))
            log.FiveHour = shortPoint;
        if (!weekly) return five.HasValue;
        if (point.Time >= since) { log.Points.Add(point); _changed = true; }
        return true;
    }

    private QuotaSnapshot Snapshot(DateTimeOffset now, bool unavailable, bool loading)
    {
        if (_changed || (_points.Length > 0 && (_points[0].Time < now.AddDays(-7) || _points[^1].Time > now)))
        {
            var list = new List<QuotaPoint>();
            var cutoff = now.AddDays(-7);
            var future = now.AddMinutes(2);
            foreach (var file in _logs.Values)
            {
                file.Points.RemoveAll(p => p.Time < cutoff || p.Time > future);
                list.AddRange(file.Points);
            }
            _points = QuotaSnapshot.Compact(list, now);
            _changed = list.Exists(p => p.Time > now);
        }
        int count = _month ? TokenDay.Month : TokenDay.Week;
        if (!loading && _archiveIncluded && (_tokensChanged || _days.Length != count ||
            _days[^1].Day != DateOnly.FromDateTime(now.LocalDateTime)))
        {
            var future = now.AddMinutes(2);
            _tokensChanged = false;
            foreach (var file in _logs.Values)
            {
                file.Tokens.RemoveAll(p => p.Time < _tokenCutoff || p.Time > future);
                if (file.Tokens.Exists(p => p.Time > now)) _tokensChanged = true;
            }
            _days = TokenDay.Summarize(_logs.Values.SelectMany(f => f.Tokens), now, count);
        }
        return new(_points, Unavailable: unavailable, Loading: loading)
        {
            FiveHour = _logs.Values.Select(x => x.FiveHour).Where(x => x?.Time <= now && x?.Time > now.AddHours(-5))
                .MaxBy(x => x?.Time),
            Days = _days, ArchiveIncluded = _archiveIncluded, ArchiveUnavailable = _archiveUnavailable
        };
    }
}
