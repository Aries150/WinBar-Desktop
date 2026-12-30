using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WinBar;

// One local experiment tree, no startup walk. Changes are coalesced on the
// watcher thread and consumed on the feed's worker. Never open a path from a log.
internal sealed partial class TrainingActivity(string root, bool resume = false) : IDisposable
{
    private sealed class Cursor
    {
        internal DateTime Created;
        internal long Offset;
        internal DateTimeOffset Checked, Due = DateTimeOffset.MaxValue;
        internal string Id = Guid.NewGuid().ToString("N");
        internal bool Beginning, Evaluation;
    }

    private readonly Dictionary<string, Cursor> _logs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TrainingRun> _runs = new();
    private readonly Dictionary<string, int> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _order = new();
    private readonly Dictionary<string, string> _manifests = new();
    private bool _recover;
    internal long Dropped { get; private set; }
    private readonly object _gate = new();
    private FileSystemWatcher? _watch;
    private volatile bool _reset;
    private bool _disposed;
    private DateTimeOffset _retry;
    private DateTimeOffset _nextTail = DateTimeOffset.MaxValue;
    private bool _resume = resume;
    internal void SetResume(bool enabled)
    {
        if (enabled == _resume) return;
        _resume = enabled;
        _saveAt = default;
        _retry = default;
        // Switching this setting must not replay old runs or lose the live cursors.
        _restored = true;
        _restoreTimes.Clear();
    }
    internal bool Watching => _watch?.EnableRaisingEvents == true;

    internal bool TailDue(DateTimeOffset now) => !_disposed && now >= _nextTail;

    internal bool NeedsRead(DateTimeOffset now)
    {
        lock (_gate) return !_disposed && (_pending.Count > 0 || _recover || _reset || now >= _retry || now >= _nextTail);
    }

    private void Changed(object sender, FileSystemEventArgs e) => Notice(e.FullPath);
    private void Failed(object sender, ErrorEventArgs e) { lock (_gate) _reset = _recover = true; }
    internal void Notice(string path, int attempt = 0)
    {
        lock (_gate)
        {
            if (_disposed || _pending.ContainsKey(path)) return;
            if (_pending.Count >= 1024) { _recover = true; Dropped++; return; }
            _pending.Add(path, attempt);
            _order.Enqueue(path);
        }
    }

    private void Watch(DateTimeOffset now)
    {
        _retry = now.AddMinutes(2);
        bool reset;
        lock (_gate) { reset = _reset; _reset = false; }
        bool exists = DownloadActivity.LocalFolder(root);
        if (exists && !reset && Watching) return;
        _watch?.Dispose();
        _watch = null;
        if (!exists) return;
        _watch = new FileSystemWatcher(root)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
            Filters = { "run.json", "*.log", "*.out" }
        };
        _watch.Changed += Changed;
        _watch.Created += Changed;
        _watch.Renamed += Changed; // run.json is commonly replaced atomically.
        _watch.Error += Failed;
        _watch.EnableRaisingEvents = true;
    }

    private bool InFolder(string path) => InFolder(root, path);
    internal static bool InFolder(string root, string path)
    {
        string folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (!Path.GetFullPath(path).StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return false;
        // Reject links even in an intermediate directory below the selected tree.
        for (string? part = path; part != null; part = Path.GetDirectoryName(part))
        {
            if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0) return false;
            if (part.Equals(folder, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private TrainingRun Get(string id, TrainingRun? candidate = null)
    {
        if (_runs.TryGetValue(id, out var run)) return run;
        if (_runs.Count >= 48)
        {
            var oldest = _runs.MinBy(p => p.Value.Updated).Key;
            _runs.Remove(oldest);
            _manifests.Remove(oldest);
        }
        return _runs[id] = candidate ?? new TrainingRun(id);
    }

    private void Record(string path, FileStream input, DateTimeOffset now)
    {
        if (input.Length is <= 0 or > 524288 ||
            !Guid.TryParseExact(Path.GetFileName(Path.GetDirectoryName(path)), "N", out var guid)) return;
        var bytes = new byte[(int)input.Length];
        input.ReadExactly(bytes);
        using var doc = JsonDocument.Parse(bytes);
        string id = guid.ToString("N");
        var run = _runs.GetValueOrDefault(id) ?? new TrainingRun(id);
        string? stage = Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(path)));
        if (stage is "eval" or "test" || !run.Record(doc.RootElement, now, stage == "train")) return;
        Get(id, run);
        _manifests[id] = path;
    }

    private void Log(string path, FileStream input, DateTimeOffset now)
    {
        const int limit = 64 * 1024;
        var created = File.GetCreationTimeUtc(input.SafeFileHandle);
        long length = input.Length;
        if (!_logs.TryGetValue(path, out var cursor) || cursor.Created != created || length < cursor.Offset)
        {
            if (cursor != null && !_manifests.ContainsKey(cursor.Id)) _runs.Remove(cursor.Id);
            if (_logs.Count >= 64 && cursor == null)
            {
                // Keep the cursor of each recognized job, even through bursts of unrelated files.
                var victim = _logs.FirstOrDefault(p => !_runs.ContainsKey(p.Value.Id)).Key ?? _logs.Keys.First();
                _logs.Remove(victim);
            }
            cursor = new Cursor { Created = created };
            // A live append after a WinBar restart may be the first signal.
            // For a known train/<uuid>/train.log, validate its sibling directly
            // from the watched path. Do not follow a directory printed in the log.
            if (Path.GetFileName(path).Equals("train.log", StringComparison.OrdinalIgnoreCase) &&
                Path.GetDirectoryName(path) is { } folder && Path.GetFileName(Path.GetDirectoryName(folder)) == "train" &&
                Guid.TryParseExact(Path.GetFileName(folder), "N", out var runId))
            {
                string id = runId.ToString("N");
                var sibling = Path.Combine(folder, "run.json");
                if (!_manifests.ContainsKey(id) && File.Exists(sibling) && InFolder(sibling))
                {
                    using var manifest = new FileStream(sibling, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    Record(sibling, manifest, now);
                }
                if (_manifests.TryGetValue(id, out var source) && string.Equals(source, sibling, StringComparison.OrdinalIgnoreCase))
                    cursor.Id = id;
            }
            _logs[path] = cursor;
        }
        if (length == cursor.Offset) return;
        bool cut = length - cursor.Offset > limit;
        input.Position = cut ? length - limit : cursor.Offset;
        var data = new byte[(int)(length - input.Position)];
        input.ReadExactly(data);
        // Keep an incomplete UTF-8 line on disk until the next notification.
        int start = cut ? Array.IndexOf(data, (byte)'\n') + 1 : 0;
        int end = Array.LastIndexOf(data, (byte)'\n') + 1;
        if (end < data.Length && data.Length - end <= 4096)
        {
            // A final explicit marker is valid without LF. Never consume arbitrary
            // partial progress or split UTF-8, and wait for an open writer to close.
            var tail = Encoding.UTF8.GetString(data, end, data.Length - end).Trim();
            if (tail is "Training complete" or "Training completed" or "Training finished" or "训练完成" or "KeyboardInterrupt"
                || tail.StartsWith("torch.cuda.OutOfMemoryError:", StringComparison.Ordinal)
                || tail.StartsWith("RuntimeError: CUDA out of memory", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    using var stable = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    if (stable.Length == length) end = data.Length;
                }
                catch (IOException) { Notice(path); }
            }
        }
        if (end <= start) return;
        cursor.Offset = length - (data.Length - end);
        var lines = Encoding.UTF8.GetString(data, start, end - start).Split('\n');
        // Some tools append multiple experiments to the same log. An initial
        // tail read must not announce all of its historical completions.
        int first = Array.FindLastIndex(lines, line => line.StartsWith("运行目录 ", StringComparison.Ordinal));
        if (first > 0 && lines[first - 1].Length <= 4096)
        {
            cursor.Beginning = lines[first - 1].Contains("开始训练");
        }
        TrainingRun? run = null;
        for (int i = Math.Max(0, first); i < lines.Length; i++)
        {
            string line = lines[i].Trim();
            if (line.Length is 0 or > 4096) continue;
            if (line.StartsWith("运行目录 ", StringComparison.Ordinal))
            {
                if (line.Length >= 32 && Guid.TryParseExact(line.AsSpan()[^32..], "N", out var guid))
                    cursor.Id = guid.ToString("N");
                else cursor.Id = Guid.NewGuid().ToString("N");
                // Only classify the stage by a literal directory component, never follow
                // a path taken from the log. A train and its evaluation often share one file.
                var parent = line.Replace('/', '\\').Split('\\');
                cursor.Evaluation = parent.Length > 1 && parent[^2] is "eval" or "test";
                if (cursor.Evaluation) { cursor.Beginning = false; continue; }
                run = Get(cursor.Id);
                if (cursor.Beginning) run.Line("开始训练", now);
                cursor.Beginning = false;
                continue;
            }
            if (cursor.Evaluation) continue;
            if (line.Contains("开始训练"))
            {
                cursor.Beginning = true;
                continue;
            }
            run ??= _runs.GetValueOrDefault(cursor.Id) ?? new TrainingRun(cursor.Id);
            run.Line(line, now);
            if (run.Updated != default) Get(cursor.Id, run);
        }
    }

    private static bool Expected(Exception e) => e is IOException or UnauthorizedAccessException or ArgumentException
        or NotSupportedException or JsonException or RegexMatchTimeoutException or System.Security.SecurityException;

    // On Windows a writer can flush many lines before the next file-change
    // notification. Follow only logs already tied to a running job. Bound work
    // per poll, back off for quiet jobs and never scan for files on a timer.
    private void ScheduleTails(DateTimeOffset now)
    {
        _nextTail = DateTimeOffset.MaxValue;
        foreach (var cursor in _logs.Values)
        {
            cursor.Due = DateTimeOffset.MaxValue;
            if (cursor.Evaluation || !_runs.TryGetValue(cursor.Id, out var run) ||
                run.Phase != LivePhase.Running || now - run.Updated >= TimeSpan.FromMinutes(15)) continue;
            double age = (now - run.Updated).TotalSeconds;
            cursor.Due = cursor.Checked.AddMilliseconds(age < 4 ? 450 : age < 90 ? 900 : 10000);
            if (cursor.Due < _nextTail) _nextTail = cursor.Due;
        }
    }

    internal LiveActivity[] Read(DateTimeOffset now)
    {
        if (_disposed) return [];
        if (_retry <= now || _reset)
            try { Watch(now); }
            catch (Exception e) when (Expected(e)) { Config.Log("Training watcher: " + e.GetType().Name); }
        Restore(now);
        if (TailDue(now))
            foreach (var entry in _logs.Where(p => p.Value.Due <= now).OrderBy(p => p.Value.Due).Take(4))
                Notice(entry.Key);
        KeyValuePair<string, int>[] batch;
        lock (_gate)
        {
            if (_recover && _pending.Count <= 896)
            {
                _recover = false;
                foreach (var key in _logs.Keys.Concat(_manifests.Values)) Notice(key);
            }
            batch = new KeyValuePair<string, int>[Math.Min(32, _order.Count)];
            for (int i = 0; i < batch.Length; ++i)
            {
                var key = _order.Dequeue();
                _pending.Remove(key, out var attempt);
                batch[i] = new(key, attempt);
            }
        }
        foreach (var (path, attempt) in batch)
        {
            try
            {
                bool record = Path.GetFileName(path).Equals("run.json", StringComparison.OrdinalIgnoreCase);
                if (!record && Path.GetExtension(path).ToLowerInvariant() is not (".log" or ".out")) continue;
                if (!InFolder(path)) { _restoreTimes.Remove(path); continue; }
                using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var at = _restoreTimes.GetValueOrDefault(path, now);
                if (record) Record(path, input, at);
                else Log(path, input, at);
                _restoreTimes.Remove(path);
            }
            catch (Exception e) when (Expected(e))
            {
                if (attempt < 2 && e is IOException or JsonException) Notice(path, attempt + 1);
                else _restoreTimes.Remove(path);
            }
            finally
            {
                if (_logs.TryGetValue(path, out var cursor)) cursor.Checked = now;
            }
        }
        ScheduleTails(now);
        var results = new List<LiveActivity>();
        foreach (var (id, run) in _runs)
        {
            if (run.Snapshot() is not { } item) continue;
            string? log = _logs.FirstOrDefault(p => p.Value.Id == id).Key;
            var path = _manifests.GetValueOrDefault(id) ?? log;
            results.Add(path == null ? item : item with { Location = new TrainingLocation(root, path, log) });
        }
        Remember(results, now);
        return results.ToArray();
    }

    internal static LiveActivity? Current(LiveActivity row, DateTimeOffset now)
    {
        var age = now - row.Updated;
        if (row.Phase != LivePhase.Running) return age < TimeSpan.FromSeconds(10) ? row : null;
        if (age >= TimeSpan.FromHours(6)) return null;
        return age < TimeSpan.FromMinutes(15) ? row : row with { Phase = LivePhase.Stale, Indicator = null, Progress = null, Insight = null };
    }

    public void Dispose()
    {
        lock (_gate) { _disposed = true; _pending.Clear(); _order.Clear(); }
        _watch?.Dispose();
        _watch = null;
    }
}
