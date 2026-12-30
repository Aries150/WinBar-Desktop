using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace WinBar;

// Explicit opt-in. The cache never supplies a filename to open. Match only files
// discovered by the normal reader and require an exact metadata match.
internal sealed partial class CodexQuotaReader
{
    private sealed record Entry(DateTime Created, DateTime Written, long Length, long Offset, bool Skip,
        bool Archived, QuotaPoint[] Points, QuotaPoint? Five, CodexTokens[] Tokens);
    private sealed record Index(int Version, DateTimeOffset Saved, Dictionary<Guid, Entry> Rows);
    private readonly Func<bool>? _cache;
    private Dictionary<Guid, Entry>? _saved;
    private DateTimeOffset _nextSave;
    private bool _savedArchive, _savedMonth, _dirtyIndex;
    internal static string CachePath => Path.Combine(Config.Dir, "quota-index-v1.json");
    internal int CacheHits { get; private set; }
    private static Guid Key(string file) => new(SHA256.HashData(Encoding.UTF8.GetBytes(file)).AsSpan(0, 16));
    private const int MaxBytes = 16 * 1024 * 1024;
    private static bool Expected(Exception ex) => ex is IOException or UnauthorizedAccessException or JsonException
        or ArgumentException or System.Security.SecurityException;

    private void LoadIndex(DateTimeOffset now)
    {
        CacheHits = 0;
        if (_cache?.Invoke() != true || _saved != null) return;
        _saved = [];
        _dirtyIndex |= _logs.Count != 0;
        try
        {
            var info = new FileInfo(CachePath);
            if (!info.Exists || info.Length is <= 0 or > MaxBytes || Link(info)) return;
            using var input = info.OpenRead();
            var index = JsonSerializer.Deserialize<Index>(input);
            if (index is not { Version: 1, Rows: { Count: <= 20000 } } || index.Saved > now ||
                now - index.Saved > TimeSpan.FromDays(7)) return;
            _saved = index.Rows;
        }
        catch (Exception ex) when (Expected(ex)) { Config.Log("Quota index read: " + ex.GetType().Name); }
    }

    private void RestoreLog(FileInfo file)
    {
        if (_saved is not { Count: > 0 } || !_saved.Remove(Key(file.FullName), out var entry) ||
            entry == null || entry.Created != file.CreationTimeUtc || entry.Written != file.LastWriteTimeUtc ||
            file.Length != entry.Length || entry.Offset < 0 || entry.Offset > file.Length ||
            entry.Archived != string.Equals(file.DirectoryName, _archive, StringComparison.OrdinalIgnoreCase) ||
            entry.Five is { Used: < 0 or > 100 } || entry.Points == null || entry.Tokens == null || entry.Points.Any(x => x.Used is < 0 or > 100) ||
            entry.Tokens.Any(t => t.Input is < 0 or > 1000000000000 || t.Output is < 0 or > 1000000000000 ||
                t.Total != t.Input + t.Output || t.Cached < 0 || t.Cached > t.Input)) return;
        var log = new Log { Created = entry.Created, Written = entry.Written, Length = entry.Length,
            Archived = entry.Archived, FiveHour = entry.Five };
        log.Recent.Offset = entry.Offset;
        log.Recent.Skip = entry.Skip;
        if (!entry.Archived) log.Points.AddRange(entry.Points);
        log.Tokens.AddRange(entry.Tokens);
        _logs[file.FullName] = log;
        _changed = _tokensChanged = true;
        CacheHits++;
    }

    private void SaveIndex(DateTimeOffset now)
    {
        if (_cache?.Invoke() != true) return;
        _dirtyIndex |= FilesRead > 0;
        if (!_dirtyIndex || now < _nextSave && (!_archiveIncluded || _savedArchive) && (!_month || _savedMonth)) return;
        _nextSave = now.AddMinutes(5);
        _savedArchive = _archiveIncluded;
        _savedMonth = _month;
        string temp = CachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var rows = new Dictionary<Guid, Entry>();
            foreach (var (path, log) in _logs)
            {
                if (log.Length < 0 || log.History.Offset < log.Split) continue;
                rows[Key(path)] = new(log.Created, log.Written, log.Length, log.Recent.Offset, log.Recent.Skip,
                    log.Archived, log.Points.ToArray(), log.FiveHour, log.Tokens.ToArray());
            }
            // Preserve not-yet-requested archive entries until that view is opened.
            if (!_archiveIncluded && _saved != null)
                foreach (var pair in _saved)
                    if (pair.Value is { Archived: true } a && a.Written >= _tokenCutoff.UtcDateTime)
                        rows.TryAdd(pair.Key, a);
            Directory.CreateDirectory(Config.Dir);
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
            {
                JsonSerializer.Serialize(output, new Index(1, now, rows));
                if (output.Length > MaxBytes) return;
            }
            if (_cache() && !App.Exiting) File.Move(temp, CachePath, true);
            _dirtyIndex = false;
        }
        catch (Exception ex) when (Expected(ex)) { Config.Log("Quota index save: " + ex.GetType().Name); }
        finally { try { File.Delete(temp); } catch (Exception e) when (Expected(e)) { } }
    }

    internal async Task<bool> ClearIndexAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _saved = null;
            _nextSave = default;
            _dirtyIndex = true;
            await Task.Run(() => File.Delete(CachePath)).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (Expected(ex)) { return false; }
        finally { _gate.Release(); }
    }
}
