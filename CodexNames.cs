using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace WinBar;

// Codex's sidebar index is separate from session messages. In particular, do
// not fall back to "title" in the state database: it can be a whole prompt.
internal sealed class CodexNames(string home)
{
    private const int MaxBytes = 2 * 1024 * 1024;
    private readonly string _index = Path.Combine(home, "session_index.jsonl");
    private readonly Dictionary<string, string> _names = new(StringComparer.OrdinalIgnoreCase);
    private (DateTime Modified, long Length) _stamp;
    private HashSet<string> _wanted = new(StringComparer.OrdinalIgnoreCase);
    internal DateTimeOffset CheckAt { get; private set; }

    internal static string? FromFilename(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        return name.Length >= 36 && Guid.TryParseExact(name.AsSpan(name.Length - 36), "D", out Guid id)
            ? id.ToString("D") : null;
    }

    internal static string? Clean(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        var text = new StringBuilder();
        bool gap = false;
        foreach (var ch in title.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(ch)) { gap = text.Length > 0; continue; }
            if (Rune.GetUnicodeCategory(ch) is UnicodeCategory.Control or UnicodeCategory.Format) continue;
            if (text.Length >= 128) { text.Append('…'); break; }
            if (gap) text.Append(' ');
            text.Append(ch);
            gap = false;
        }
        return text.Length == 0 ? null : text.ToString();
    }

    internal void Attach(LiveActivity[] rows, DateTimeOffset now)
    {
        if (rows.Length == 0) { _names.Clear(); _wanted.Clear(); CheckAt = DateTimeOffset.MaxValue; return; }
        var wanted = rows.Select(x => x.ThreadId).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool changed = !_wanted.SetEquals(wanted);
        if (changed || now >= CheckAt)
        {
            CheckAt = now.AddSeconds(5);
            try
            {
                var file = new FileInfo(_index);
                if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    _names.Clear();
                    _stamp = default;
                }
                else if (changed || _stamp != (file.LastWriteTimeUtc, file.Length))
                {
                    var next = ReadNames(file, wanted);
                    _names.Clear();
                    foreach (var pair in next) _names[pair.Key] = pair.Value;
                    _stamp = (file.LastWriteTimeUtc, file.Length);
                }
                _wanted = wanted;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                CheckAt = now.AddSeconds(2);
                _stamp = default;
            }
        }
        for (int i = 0; i < rows.Length; ++i)
            if (rows[i].ThreadId is string id && _names.TryGetValue(id, out var title)) rows[i] = rows[i] with { Title = title };
    }

    private static Dictionary<string, string> ReadNames(FileInfo file, HashSet<string> wanted)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        stream.Position = Math.Max(0, file.Length - MaxBytes);
        using var reader = new StreamReader(stream);
        if (file.Length > MaxBytes) reader.ReadLine();
        while (reader.ReadLine() is { } line)
        {
            if (line.Length is 0 or > 4096) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var obj = doc.RootElement;
                if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty("id", out var key) ||
                    key.ValueKind != JsonValueKind.String || key.GetString() is not { } id || !wanted.Contains(id) ||
                    !obj.TryGetProperty("thread_name", out var name)) continue;
                if (name.ValueKind == JsonValueKind.String && Clean(name.GetString()) is { } title) result[id] = title;
                else result.Remove(id);
            }
            catch (JsonException) { } // a concurrently written last line
        }
        return result;
    }
}
