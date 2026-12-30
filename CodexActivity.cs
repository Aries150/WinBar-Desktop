using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace WinBar;

// A live tail, separate from the week-quota reader. Only event metadata
// survives a line. Conversation display names come from the sidebar index.
internal sealed partial class CodexActivity : IDisposable
{
    private const int Prefix = 8192, Block = 64 * 1024, MaxLookback = 16 * 1024 * 1024;
    private readonly CodexNames _names;
    private readonly string _root;
    private readonly DateTimeOffset _since;
    private readonly ConcurrentDictionary<string, byte> _dirty = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Cursor> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _discovered = new();
    private readonly Dictionary<string, (DateTime Created, DateTime Written, long Length)> _stamps = new(StringComparer.OrdinalIgnoreCase);
    private FileSystemWatcher? _watch;
    private DateTimeOffset _scanAt;
    private int _rescan;
    internal long BytesRead { get; private set; }
    internal bool Watching => _watch != null;
    internal bool NeedsRead(DateTimeOffset now) => !_dirty.IsEmpty || _discovered.Count != 0 ||
        _rescan != 0 || now >= _scanAt || now >= _names.CheckAt;

    private enum Signal { None, Start, Activity, Complete, Stop, Ask, Answer, Request, Resolve }
    private readonly record struct Event(DateTimeOffset At, Signal Kind, string? Detail = null, DateTimeOffset? Started = null,
        string? Call = null, string[]? Answers = null);
    private sealed class Cursor
    {
        internal DateTime Created, Written;
        internal long Offset;
        internal bool Skip, Ignore, HeadChecked;
        internal Event Pending;
        internal LiveActivity? Current;
        internal string? Thread;
        internal readonly Dictionary<string, DateTimeOffset> Questions = new();
        internal readonly Dictionary<string, DateTimeOffset> Requests = new();
    }

    internal CodexActivity(DateTimeOffset now, string? root = null)
    {
        _since = now;
        var home = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (string.IsNullOrWhiteSpace(home) || !Path.IsPathFullyQualified(home))
            home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        _root = root ?? Path.Combine(home, "sessions");
        _names = new CodexNames(Path.GetDirectoryName(_root) ?? home);
    }

    private static bool Inaccessible(Exception e) => e is IOException or UnauthorizedAccessException or
        ArgumentException or NotSupportedException or System.Security.SecurityException or System.ComponentModel.Win32Exception;

    private void Changed(object sender, FileSystemEventArgs e) => Mark(e.FullPath);
    internal void Mark(string path)
    {
        if (_dirty.Count < 128) _dirty.TryAdd(path, 0);
        else Interlocked.Exchange(ref _rescan, 1);
    }

    private void Watch()
    {
        if (_watch != null) return;
        var watcher = new FileSystemWatcher(_root, "rollout-*.jsonl")
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName
        };
        try
        {
            watcher.Changed += Changed;
            watcher.Created += Changed;
            watcher.Deleted += Changed;
            watcher.Renamed += (_, e) => { Mark(e.OldFullPath); Mark(e.FullPath); };
            watcher.Error += (_, _) => Interlocked.Exchange(ref _rescan, 1);
            watcher.EnableRaisingEvents = true;
            _watch = watcher;
        }
        catch (Exception e) when (Inaccessible(e)) { watcher.Dispose(); }
    }

    private bool Allowed(FileInfo file)
    {
        if (!file.Name.StartsWith("rollout-", StringComparison.OrdinalIgnoreCase) ||
            !file.Name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) ||
            (file.Attributes & FileAttributes.ReparsePoint) != 0) return false;
        var dir = file.Directory;
        foreach (int n in new[] { 2, 2, 4 })
        {
            if (dir == null || dir.Name.Length != n || !dir.Name.All(char.IsAsciiDigit) ||
                (dir.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            dir = dir.Parent;
        }
        return dir != null && dir.FullName.Equals(_root, StringComparison.OrdinalIgnoreCase) &&
               (dir.Attributes & FileAttributes.ReparsePoint) == 0;
    }

    private void Scan(DateTimeOffset now)
    {
        _scanAt = now.AddSeconds(30);
        var root = new DirectoryInfo(_root);
        if (!root.Exists || (root.Attributes & FileAttributes.ReparsePoint) != 0) return;
        Watch();
        // A conversation resumed today can live in an older date directory.
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };
        // An open writer can leave LastWriteTime frozen for hours while the
        // JSONL grows. Use it for priority only. Check each tail once at startup,
        // then compare metadata to catch missed notifications without replaying
        // the archive. Live watcher events take priority over this backlog.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _discovered.Clear();
        foreach (var f in root.EnumerateFiles("rollout-*.jsonl", options).OrderByDescending(x => x.LastWriteTimeUtc))
        {
            var stamp = (f.CreationTimeUtc, f.LastWriteTimeUtc, f.Length);
            seen.Add(f.FullName);
            if (!_stamps.TryGetValue(f.FullName, out var old) || old != stamp)
                _discovered.Enqueue(f.FullName);
        }
        foreach (string path in _stamps.Keys.Where(path => !seen.Contains(path)).ToArray())
        {
            _stamps.Remove(path);
            if (_files.ContainsKey(path)) Mark(path);
        }
        _scanAt = now.AddSeconds(Watching ? 30 : 5);
    }

    internal LiveActivity[] Read(DateTimeOffset now)
    {
        if (Interlocked.Exchange(ref _rescan, 0) != 0 || now >= _scanAt)
        {
            try { Scan(now); }
            catch (Exception e) when (Inaccessible(e)) { }
        }
        byte[]? buffer = null;
        try
        {
            // Piggyback on the name refresh to verify open turns even when
            // Windows coalesces a write notification. Unchanged logs cost no I/O beyond stat.
            if (now >= _names.CheckAt)
                foreach (var pair in _files)
                    if (pair.Value.Current is { Ended: false } row && now - row.Updated < TimeSpan.FromHours(6))
                        Mark(pair.Key);
            var paths = _dirty.Keys.Take(32).ToHashSet(StringComparer.OrdinalIgnoreCase);
            while (paths.Count < 32 && _discovered.TryDequeue(out var candidate)) paths.Add(candidate);
            foreach (string path in paths)
            {
                _dirty.TryRemove(path, out _);
                try
                {
                    var file = new FileInfo(path);
                    if (!file.Exists || !Allowed(file))
                    {
                        _files.Remove(path);
                        _stamps.Remove(path);
                        continue;
                    }
                    _stamps[path] = (file.CreationTimeUtc, file.LastWriteTimeUtc, file.Length);
                    bool reset = !_files.TryGetValue(path, out var c) || c.Created != file.CreationTimeUtc ||
                        file.Length < c.Offset || file.Length == c.Offset && file.LastWriteTimeUtc != c.Written;
                    if (reset) _files[path] = c = new Cursor { Created = file.CreationTimeUtc, Thread = CodexNames.FromFilename(path) };
                    if (c!.Ignore || c.HeadChecked && file.Length == c.Offset && !reset) continue;
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                        bufferSize: 1, options: FileOptions.SequentialScan);
                    buffer ??= ArrayPool<byte>.Shared.Rent(Block + Prefix);
                    if (!c.HeadChecked)
                    {
                        int n = stream.Read(buffer, 0, 4096);
                        BytesRead += n;
                        var head = buffer.AsSpan(0, n);
                        int end = head.IndexOf((byte)'\n');
                        if (end < 0 && n < 4096) continue;
                        if (end >= 0) head = head[..end];
                        if (IsChild(head)) { c.Ignore = true; continue; }
                        Bootstrap(c, stream, file.Length, buffer, now);
                        c.HeadChecked = true;
                    }
                    else ReadLines(c, stream, file.Length, buffer, now);
                    c.Written = file.LastWriteTimeUtc;
                }
                catch (Exception e) when (Inaccessible(e)) { _stamps.Remove(path); _scanAt = now.AddSeconds(5); }
            }
        }
        finally { if (buffer != null) ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        if (_files.Count > 48)
            foreach (var old in _files.OrderByDescending(x => x.Value.Current is { Ended: false } row &&
                         now - row.Updated < TimeSpan.FromHours(6)).ThenByDescending(x => x.Value.Current?.Updated)
                         .ThenByDescending(x => x.Value.Written).Skip(48).ToArray()) _files.Remove(old.Key);
        var rows = _files.Values.Select(c => c.Current).OfType<LiveActivity>().Where(x => x.Ended ?
            now - x.Updated < TimeSpan.FromSeconds(10) : now - x.Updated < TimeSpan.FromHours(6)).ToArray();
        _names.Attach(rows, now);
        return rows;
    }

    // Start at the newest complete record and stop at the current turn boundary.
    // Old finished chats usually cost one block. A live chat may include several
    // megabytes of tool output since a question, so walking a fixed short tail
    // misses the question. Carry at most one line prefix across a block boundary.
    private void Bootstrap(Cursor c, FileStream stream, long length, byte[] buffer, DateTimeOffset now)
    {
        long limit = Math.Max(0, length - MaxLookback), position = length;
        int carry = 0;
        bool tail = true, done = false;
        var events = new List<Event>();
        c.Offset = length;
        while (!done && position > limit)
        {
            // Most idle sessions end in a short completion. Expand to full
            // blocks only if the boundary or last complete line lies farther back.
            int count = (int)Math.Min(position == length ? 4096 : Block, position - limit);
            position -= count;
            stream.Position = position;
            stream.ReadExactly(buffer.AsSpan(0, count));
            BytesRead += count;
            if (count < Block && carry > 0) buffer.AsSpan(Block, carry).CopyTo(buffer.AsSpan(count));
            int right = count;
            while (right >= 0)
            {
                int newline = buffer.AsSpan(0, right).LastIndexOf((byte)'\n');
                int start = newline + 1;
                int size = Math.Min(Prefix, right - start + carry);
                if (newline < 0 && position > 0)
                {
                    buffer.AsSpan(0, size).CopyTo(buffer.AsSpan(Block));
                    carry = size;
                    break;
                }
                var line = buffer.AsSpan(start, size);
                if (tail)
                {
                    tail = false;
                    // A writer can be part way through a record. Never acknowledge
                    // its event until the newline arrives in ReadLines.
                    if (size == Prefix) { c.Pending = Parse(line); c.Skip = true; }
                    else c.Offset -= size;
                }
                else
                {
                    var ev = Parse(line);
                    if (ev.Kind != Signal.None && ev.At <= now.AddMinutes(1))
                    {
                        if (ev.At < now.AddHours(-6)) { done = true; break; }
                        if (ev.Kind is Signal.Complete or Signal.Stop && ev.At < _since)
                        {
                            // After a terminal event a new task needs a start.
                            if (!events.Any(x => x.Kind is Signal.Complete or Signal.Stop)) events.Clear();
                            done = true;
                            break;
                        }
                        events.Add(ev);
                        if (ev.Kind == Signal.Start || events.Count >= 32768) { done = true; break; }
                    }
                }
                carry = 0;
                right = newline;
            }
        }
        if (tail) c.Skip = true; // a single unfinished record exceeds the lookback budget
        for (int i = events.Count - 1; i >= 0; i--) Apply(c, events[i]);
    }

    private void ReadLines(Cursor c, FileStream file, long length, byte[] buffer, DateTimeOffset now)
    {
        // Advance only after a newline. For huge messages retain just a parsed event
        // and skip the remainder, including a partial tail from a concurrent writer.
        while (c.Offset < length)
        {
            file.Position = c.Offset;
            int n = file.Read(buffer, 0, (int)Math.Min(Block, length - c.Offset));
            if (n == 0) return;
            BytesRead += n;
            ReadOnlySpan<byte> chunk = buffer.AsSpan(0, n);
            while (!chunk.IsEmpty)
            {
                int i = chunk.IndexOf((byte)'\n');
                if (i < 0)
                {
                    if (!c.Skip && chunk.Length < Prefix)
                    {
                        if (c.Offset + chunk.Length == length || chunk.Length == n) return;
                        break; // Re-read just the short fragment at the start of the next block.
                    }
                    if (!c.Skip) c.Pending = Parse(chunk[..Prefix]);
                    c.Skip = true;
                    c.Offset += chunk.Length;
                    break;
                }
                var ev = c.Skip ? c.Pending : Parse(chunk[..Math.Min(i, Prefix)]);
                c.Offset += i + 1;
                c.Skip = false;
                c.Pending = default;
                chunk = chunk[(i + 1)..];
                if (ev.Kind == Signal.None || ev.At > now.AddMinutes(1) || ev.At < now.AddHours(-6)) continue;
                Apply(c, ev);
            }
        }
    }

    private void Apply(Cursor c, Event ev)
    {
        var previous = c.Current;
        if (previous != null && ev.At < previous.Updated) return;
        if (ev.Kind is Signal.Start or Signal.Complete or Signal.Stop)
        {
            c.Questions.Clear();
            c.Requests.Clear();
            if (ev.Kind != Signal.Start && ev.At < _since) { c.Current = null; return; }
        }
        else if (previous?.Ended == true) return;

        switch (ev.Kind)
        {
            case Signal.Ask when ev.Call != null:
                c.Questions.TryAdd(ev.Call, ev.At);
                break;
            case Signal.Request when ev.Call != null:
                c.Requests.TryAdd(ev.Call, ev.At);
                break;
            case Signal.Answer:
                if (ev.Answers == null) return;
                foreach (var id in ev.Answers) c.Questions.Remove(id);
                break;
            case Signal.Resolve:
                if (ev.Call == null || !c.Requests.Remove(ev.Call)) return;
                break;
        }
        DateTimeOffset? start = ev.Started ?? (ev.Kind == Signal.Start ? ev.At :
            previous?.Ended == false ? previous.Started : null);
        var phase = ev.Kind switch
        {
            Signal.Complete => LivePhase.Complete,
            Signal.Stop => LivePhase.Stopped,
            _ when c.Questions.Count > 0 || c.Requests.Count > 0 => LivePhase.Waiting,
            _ => LivePhase.Running
        };
        var questionAt = phase == LivePhase.Waiting ? c.Questions.Values.Concat(c.Requests.Values).Max() : (DateTimeOffset?)null;
        string? detail = ev.Detail ?? (ev.Kind == Signal.Activity ? previous?.Detail : null);
        c.Current = new(LiveSource.Codex, phase, ev.At, start, Detail: detail, ThreadId: c.Thread, QuestionAt: questionAt);
    }

    // Inspect only structural type fields. A quoted event in a message, a tool
    // argument, a child agent or a nested response must never finish a parent.
    private static bool IsChild(ReadOnlySpan<byte> line)
    {
        try
        {
            var reader = new Utf8JsonReader(line, isFinalBlock: false, state: default);
            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName) continue;
                if (reader.CurrentDepth == 1 && reader.ValueTextEquals("type"u8) && reader.Read() &&
                    !reader.ValueTextEquals("session_meta"u8)) return false;
                if (reader.CurrentDepth == 2 && reader.TokenType == JsonTokenType.PropertyName && reader.ValueTextEquals("source"u8) && reader.Read())
                    return reader.TokenType == JsonTokenType.StartObject && reader.Read() &&
                           reader.TokenType == JsonTokenType.PropertyName && reader.ValueTextEquals("subagent"u8);
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { }
        return false;
    }

    private static Event Parse(ReadOnlySpan<byte> line)
    {
        var head = line[..Math.Min(300, line.Length)];
        if (head.IndexOf("\"response_item\""u8) >= 0)
            return ParseRequest(line);
        if (head.IndexOf("\"event_msg\""u8) < 0) return default;
        var r = new Utf8JsonReader(line, isFinalBlock: false, state: default);
        DateTimeOffset at = default;
        DateTimeOffset? start = null;
        Signal signal = Signal.None;
        bool envelope = false, payload = false, item = false;
        string? detail = null;
        try
        {
            while (r.Read())
            {
                if (r.TokenType == JsonTokenType.EndObject)
                {
                    if (r.CurrentDepth == 1) payload = false;
                    if (r.CurrentDepth == 2) item = false;
                }
                if (r.TokenType != JsonTokenType.PropertyName) continue;
                if (r.CurrentDepth == 1)
                {
                    if (r.ValueTextEquals("timestamp"u8))
                    {
                        if (!r.Read() || r.TokenType != JsonTokenType.String || !r.TryGetDateTimeOffset(out at)) return default;
                    }
                    else if (r.ValueTextEquals("type"u8))
                    {
                        if (!r.Read() || r.TokenType != JsonTokenType.String || !r.ValueTextEquals("event_msg"u8)) return default;
                        envelope = true;
                    }
                    else if (r.ValueTextEquals("payload"u8)) payload = r.Read() && r.TokenType == JsonTokenType.StartObject;
                }
                else if (payload && r.CurrentDepth == 2)
                {
                    if (r.ValueTextEquals("type"u8))
                    {
                        if (!r.Read() || r.TokenType != JsonTokenType.String) break;
                        if (r.ValueTextEquals("task_started"u8) || r.ValueTextEquals("turn_started"u8)) signal = Signal.Start;
                        else if (r.ValueTextEquals("task_complete"u8) || r.ValueTextEquals("turn_completed"u8)) signal = Signal.Complete;
                        else if (r.ValueTextEquals("turn_aborted"u8) || r.ValueTextEquals("turn_interrupted"u8)) signal = Signal.Stop;
                        else if (r.ValueTextEquals("item_completed"u8)) signal = Signal.Activity;
                        else return default;
                    }
                    else if (r.ValueTextEquals("started_at"u8) && r.Read() && r.TokenType == JsonTokenType.Number &&
                        r.TryGetInt64(out long seconds) && seconds is > 0 and <= 253402300799)
                        start = DateTimeOffset.FromUnixTimeSeconds(seconds);
                    else if (r.TokenType == JsonTokenType.PropertyName && r.ValueTextEquals("item"u8))
                        item = r.Read() && r.TokenType == JsonTokenType.StartObject;
                }
                else if (item && r.CurrentDepth == 3 && r.ValueTextEquals("type"u8) && r.Read() && r.TokenType == JsonTokenType.String)
                {
                    if (r.ValueTextEquals("AgentMessage"u8) && line.IndexOf("\"questions\""u8) >= 0 ||
                        r.ValueTextEquals("UserMessage"u8) && line.IndexOf("send_user_message_question_reply"u8) >= 0)
                    {
                        var interaction = ParseMessage(ref r, at);
                        if (interaction.Kind != Signal.None && envelope && signal == Signal.Activity && at != default)
                            return interaction;
                        break;
                    }
                    detail = r.ValueTextEquals("CommandExecution"u8) ? "最近执行了命令" :
                        r.ValueTextEquals("FileChange"u8) ? "最近更新了文件" :
                        r.ValueTextEquals("McpToolCall"u8) ? "最近调用了工具" :
                        r.ValueTextEquals("AgentMessage"u8) ? "最近发送了进展" :
                        r.ValueTextEquals("Reasoning"u8) ? "最近有推理活动" : null;
                    break;
                }
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { return default; }
        return envelope && at != default ? new(at, signal, detail, start) : default;
    }

    public void Dispose() => _watch?.Dispose();
}
