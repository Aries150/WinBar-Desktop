using System;
using System.Collections.Generic;
using System.Text.Json;

namespace WinBar;

internal enum QuotaChange { None, Scheduled, Early, Recovery }

/// <summary>A local observation, never an estimate of usage since the last event.</summary>
internal readonly record struct QuotaPoint(DateTimeOffset Time, decimal Used, DateTimeOffset? Reset)
{
    public decimal Remaining => 100m - Used;

    internal QuotaChange ChangeFrom(QuotaPoint previous)
    {
        if (Time <= previous.Time || Reset <= Time) return QuotaChange.None;
        // A new window confirms a rollover. Merely reaching the old deadline
        // (or seeing the reset estimate drift a few seconds) does not.
        if (previous.Reset is { } due && previous.Time < due && Reset is { } next && next - due > TimeSpan.FromMinutes(5))
        {
            // Adjacent sessions often disagree on the last few seconds.
            if (due - Time <= TimeSpan.FromSeconds(15)) return QuotaChange.Scheduled;
            if (Remaining > previous.Remaining) return QuotaChange.Early;
        }
        // Concurrent sessions can report slightly different balances. When
        // the deadline is unchanged or missing, only flag a substantial gain.
        // A balance change alone says nothing about a promotion or its timing.
        return Remaining - previous.Remaining >= 10m ? QuotaChange.Recovery : QuotaChange.None;
    }

    internal static bool TryParse(ReadOnlyMemory<byte> line, out QuotaPoint point) =>
        TryParse(line, out point, out _);

    internal static bool TryParse(ReadOnlyMemory<byte> line, out QuotaPoint point, out QuotaPoint? shortWindow)
    {
        shortWindow = null;
        point = default;
        if (line.Length > 32 * 1024 || line.Span.IndexOf("\"token_count\""u8) < 0 ||
            line.Span.IndexOf("\"rate_limits\""u8) < 0) return false;
        if (line.Span.StartsWith("\uFEFF"u8)) line = line[3..];
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!IsType(root, "event_msg") ||
                !root.TryGetProperty("timestamp", out var stamp) || stamp.ValueKind != JsonValueKind.String ||
                !stamp.TryGetDateTimeOffset(out var time) ||
                !root.TryGetProperty("payload", out var payload) || !IsType(payload, "token_count") ||
                !payload.TryGetProperty("rate_limits", out var limits) || limits.ValueKind != JsonValueKind.Object)
                return false;
            if (limits.TryGetProperty("limit_id", out var id) && id.ValueKind != JsonValueKind.Null &&
                (id.ValueKind != JsonValueKind.String || !id.ValueEquals("codex"))) return false;
            if (ReadWindow(limits, "primary", time, 300, out var five) || ReadWindow(limits, "secondary", time, 300, out five))
                shortWindow = five;
            return ReadWindow(limits, "primary", time, 10080, out point) || ReadWindow(limits, "secondary", time, 10080, out point);
        }
        catch (JsonException) { return false; }
    }

    private static bool IsType(JsonElement element, string type) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty("type", out var field) &&
        field.ValueKind == JsonValueKind.String && field.ValueEquals(type);

    private static bool ReadWindow(JsonElement limits, string name, DateTimeOffset time, int expected, out QuotaPoint point)
    {
        point = default;
        if (!limits.TryGetProperty(name, out var window) || window.ValueKind != JsonValueKind.Object ||
            !window.TryGetProperty("window_minutes", out var minutes) || minutes.ValueKind != JsonValueKind.Number ||
            !minutes.TryGetDecimal(out var length) || length != expected ||
            !window.TryGetProperty("used_percent", out var percent) || percent.ValueKind != JsonValueKind.Number ||
            !percent.TryGetDecimal(out decimal used) || used is < 0 or > 100) return false;

        DateTimeOffset? reset = null;
        if (window.TryGetProperty("resets_at", out var field) && field.ValueKind == JsonValueKind.Number &&
            field.TryGetInt64(out long seconds) && seconds is > 0 and <= 253402300799)
            reset = DateTimeOffset.FromUnixTimeSeconds(seconds);
        point = new QuotaPoint(time.ToUniversalTime(), used, reset);
        return true;
    }
}

internal enum QuotaStatus { Loading, Ready, Missing, Unavailable, Empty, Expired, Stale }

internal sealed record QuotaSnapshot(QuotaPoint[] Points, bool Unavailable = false, bool Missing = false, bool Loading = false)
{
    internal QuotaPoint? FiveHour { get; init; }
    internal TokenDay[] Days { get; init; } = [];
    internal bool ArchiveIncluded { get; init; }
    internal bool ArchiveUnavailable { get; init; }
    public static readonly QuotaSnapshot Initial = new([], Loading: true);
    public QuotaPoint? Latest => Points.Length == 0 ? null : Points[^1];

    public QuotaStatus Status(DateTimeOffset now)
    {
        if (Missing) return QuotaStatus.Missing;
        if (Latest is not { } sample)
            return Loading ? QuotaStatus.Loading : Unavailable ? QuotaStatus.Unavailable : QuotaStatus.Empty;
        if (sample.Reset <= now || now - sample.Time >= TimeSpan.FromDays(7)) return QuotaStatus.Expired;
        return Unavailable || now - sample.Time >= TimeSpan.FromMinutes(15) ? QuotaStatus.Stale : QuotaStatus.Ready;
    }

    // Keep the endpoints and actual timestamps of each plateau. Never join separate weekly periods.
    internal static QuotaPoint[] Compact(List<QuotaPoint> points, DateTimeOffset now)
    {
        points.Sort((a, b) => a.Time.CompareTo(b.Time));
        var result = new List<QuotaPoint>();
        var cutoff = now.AddDays(-7);
        foreach (var p in points)
        {
            if (p.Time < cutoff || p.Time > now) continue;
            if (result.Count > 0 && p == result[^1]) continue;
            if (result.Count > 1 && p.Used == result[^1].Used && p.Used == result[^2].Used &&
                p.ChangeFrom(result[^1]) == QuotaChange.None && result[^1].ChangeFrom(result[^2]) == QuotaChange.None &&
                p.Time - result[^2].Time < TimeSpan.FromMinutes(10))
                result[^1] = p;
            else result.Add(p);
        }
        return result.ToArray();
    }
}
