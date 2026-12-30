using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace WinBar;

internal sealed partial class CodexQuotaReader
{
    // Explicit request only. The metadata is display-only. Never open or resolve a
    // working directory supplied by a session. Do not add project names to the index.
    internal static string? ProjectName(ReadOnlySpan<byte> bytes)
    {
        int end = bytes.IndexOf((byte)'\n');
        if (end > 0) bytes = bytes[..end];
        try
        {
            var reader = new Utf8JsonReader(bytes, isFinalBlock: false, state: default);
            bool header = false, payload = false;
            string? dir = null;
            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName) continue;
                if (reader.CurrentDepth == 1 && reader.ValueTextEquals("type"u8))
                    header = reader.Read() && reader.TokenType == JsonTokenType.String && reader.ValueTextEquals("session_meta"u8);
                else if (reader.CurrentDepth == 1)
                    payload = reader.ValueTextEquals("payload"u8);
                else if (payload && reader.CurrentDepth == 2 && reader.ValueTextEquals("cwd"u8) &&
                    reader.Read() && reader.TokenType == JsonTokenType.String)
                    dir = reader.GetString();
                if (!header || string.IsNullOrWhiteSpace(dir)) continue;
                var name = Path.GetFileName(dir.TrimEnd('\\', '/'));
                if (name.Length == 0 || name.Any(char.IsControl)) return null;
                return name.Length > 56 ? name[..55] + "…" : name;
            }
        }
        catch (JsonException) { }
        return null;
    }

    internal async Task<string> ProjectsAsync(DateTimeOffset now, CancellationToken token)
    {
        var snapshot = await ReadAsync(now, null, token, includeArchived: true).ConfigureAwait(false);
        if (snapshot.Unavailable || snapshot.ArchiveUnavailable || snapshot.Missing) return "记录不完整，暂时无法按项目统计。";
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                var cutoff = new DateTimeOffset(now.LocalDateTime.Date.AddDays(-6)).ToUniversalTime();
                var totals = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                var seen = new HashSet<Guid>();
                var buffer = ArrayPool<byte>.Shared.Rent(8192);
                try
                {
                    foreach (var (path, log) in _logs)
                    {
                        token.ThrowIfCancellationRequested();
                        long sum = 0;
                        foreach (var t in log.Tokens)
                            if (t.Time >= cutoff && t.Time <= now && seen.Add(t.Key)) sum += t.Total;
                        if (sum <= 0) continue;
                        string? project = null;
                        try
                        {
                            var file = new FileInfo(path);
                            bool safe = file.Exists && !Link(file);
                            for (var parent = file.Directory; safe && parent != null; parent = parent.Parent)
                            {
                                if (Link(parent)) safe = false;
                                if (parent.FullName == _root || parent.FullName == _archive) break;
                            }
                            if (safe && file.CreationTimeUtc == log.Created)
                            {
                                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                                int n = stream.Read(buffer, 0, 8192);
                                project = ProjectName(buffer.AsSpan(0, n));
                            }
                        }
                        catch (Exception e) when (Inaccessible(e)) { }
                        project ??= "未识别";
                        totals[project] = totals.GetValueOrDefault(project) + sum;
                    }
                }
                finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
                return totals.Count == 0 ? "近七天没有可统计的 Token" :
                    string.Join("\n", totals.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key}　{kv.Value:N0}"));
            }, token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }
}
