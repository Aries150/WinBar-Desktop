using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WinBar;

// A token_usage_record describes one response. Turn/thread totals and the
// subsequent token_count event describe overlapping usage, not new charges.
// Persist neither response identifiers nor the underlying message in WinBar.
internal readonly record struct CodexTokens(DateTimeOffset Time, Guid Key, long Input, long Cached, long Output, long Total)
{
    internal static bool TryParse(ReadOnlyMemory<byte> line, out CodexTokens result)
    {
        result = default;
        if (line.Length > 32 * 1024 || line.Span[..Math.Min(line.Length, 256)].IndexOf("\"token_usage_record\""u8) < 0) return false;
        if (line.Span.StartsWith("\uFEFF"u8)) line = line[3..];
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var type) ||
                type.ValueKind != JsonValueKind.String || !type.ValueEquals("token_usage_record") ||
                !root.TryGetProperty("timestamp", out var time) || time.ValueKind != JsonValueKind.String ||
                !time.TryGetDateTimeOffset(out var stamp) ||
                !root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object ||
                !payload.TryGetProperty("response_id", out var id) || id.ValueKind != JsonValueKind.String ||
                id.GetString() is not { Length: > 0 and <= 512 } response ||
                !payload.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object) return false;

            static bool Count(JsonElement usage, string field, out long n)
            {
                n = 0;
                return usage.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number &&
                    value.TryGetInt64(out n) && n is >= 0 and <= 1_000_000_000_000;
            }
            if (!Count(usage, "total_tokens", out var total) || !Count(usage, "input_tokens", out var input) ||
                !Count(usage, "output_tokens", out var output) || total != input + output) return false;
            long cached = 0;
            if (usage.TryGetProperty("cached_input_tokens", out _) &&
                (!Count(usage, "cached_input_tokens", out cached) || cached > input)) return false;
            Span<byte> hash = stackalloc byte[32];
            SHA256.HashData(Encoding.UTF8.GetBytes(response), hash);
            result = new(stamp.ToUniversalTime(), new Guid(hash[..16]), input, cached, output, total);
            return true;
        }
        catch (JsonException) { return false; }
    }
}

internal readonly record struct TokenDay(DateOnly Day, long Input = 0, long Cached = 0, long Output = 0, long Total = 0,
    int Records = 0)
{
    internal const int Week = 7, Month = 30;
    // Calendar days follow local midnight, including changes in UTC offset.
    internal static DateTimeOffset MonthStart(DateTimeOffset now) =>
        new DateTimeOffset(now.LocalDateTime.Date.AddDays(1 - Month)).ToUniversalTime();

    internal static TokenDay[] Summarize(IEnumerable<CodexTokens> records, DateTimeOffset now, int count = Week)
    {
        var first = DateOnly.FromDateTime(now.LocalDateTime).AddDays(1 - count);
        var result = new TokenDay[count];
        for (int i = 0; i < result.Length; ++i) result[i] = new(first.AddDays(i));
        var seen = new HashSet<Guid>();
        foreach (var row in records)
        {
            if (row.Time > now) continue;
            int index = DateOnly.FromDateTime(row.Time.LocalDateTime).DayNumber - first.DayNumber;
            if (index < 0 || index >= result.Length || !seen.Add(row.Key)) continue;
            var d = result[index];
            result[index] = new(d.Day, d.Input + row.Input, d.Cached + row.Cached,
                d.Output + row.Output, d.Total + row.Total, d.Records + 1);
        }
        return result;
    }
}
