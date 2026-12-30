using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;

namespace WinBar.Tests;

internal static class QuotaChecks
{
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static string Record(DateTimeOffset time, decimal percent, DateTimeOffset? reset, bool secondary = false,
        int minutes = 10080, string limit = "codex")
    {
        var week = new { used_percent = percent, window_minutes = minutes, resets_at = reset?.ToUnixTimeSeconds() };
        var other = new { used_percent = 93m, window_minutes = 300, resets_at = (long?)null };
        var limits = new { limit_id = limit, primary = secondary ? other : week, secondary = secondary ? week : other };
        return JsonSerializer.Serialize(new { timestamp = time, type = "event_msg", payload = new { type = "token_count", rate_limits = limits } });
    }

    private static string FileAt(string name, DateTimeOffset? day = null)
    {
        var stamp = (day ?? DateTimeOffset.UtcNow).UtcDateTime;
        var dir = Directory.CreateDirectory(Path.Combine(Config.Dir, "sessions", stamp.ToString("yyyy"), stamp.ToString("MM"), stamp.ToString("dd")));
        return Path.Combine(dir.FullName, "rollout-" + name + ".jsonl");
    }

    public static void Run()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var end = now.AddDays(3);
        bool Parse(string line, out QuotaPoint parsed) => QuotaPoint.TryParse(Encoding.UTF8.GetBytes(line), out parsed);
        Check(Parse(Record(now, 34.25m, end), out var point) &&
              point.Remaining == 65.75m && point.Time == now && point.Reset == end, "Weekly balance.");
        Check(Parse(Record(now, 0, null, secondary: true), out var other) &&
              other.Remaining == 100 && other.Reset == null, "Secondary weekly window with no reset time.");
        Check(Parse(Record(now, 100, end), out var exhausted) && exhausted.Remaining == 0, "Exhausted quota.");
        Check(!Parse(Record(now, 3, end, minutes: 300), out _) &&
              !Parse(Record(now, 4, end, limit: "another"), out _) &&
              !Parse(Record(now, -1, end), out _) && !Parse(Record(now, 101, end), out _) &&
              !Parse(Record(now, 0, end).Replace("event_msg", "response_item"), out _) &&
              !Parse(Record(now, 0, end).Replace("token_count", "other"), out _) &&
              !Parse(Record(now, 0, end)[..^4], out _) &&
              !Parse("""{"type":"event_msg","payload":{"type":"token_count","rate_limits":null}}""", out _),
              "Accepted malformed, unrelated or non-weekly usage.");
        var first = new QuotaPoint(now.AddHours(-24), 35, now.AddHours(-12));
        var middle = new QuotaPoint(now.AddHours(-18), 40, first.Reset!.Value.AddSeconds(2));
        var last = new QuotaPoint(now.AddHours(-3), 5, end);
        var samples = QuotaSnapshot.Compact([last, first, middle, last, first with { Time = now.AddDays(-9) },
            first with { Time = now.AddHours(1) }], now);
        var vertices = CodexUsageChart.Plot(samples, now, false);
        Check(vertices.Length == 3 && vertices[0].X == 0 && vertices[1].X == .25 && vertices[2].X == .875 &&
              vertices[0].Start && !vertices[1].Start && vertices[2].Start, "Wrong time scale, reset or stale tail.");
        Check(vertices[0].Y(10, 110) == 45 && vertices[1].Y(10, 110) == 50 && vertices[2].Y(10, 110) == 15,
              "Remaining quota should descend with use and restart near the top.");
        var limits = CodexUsageChart.Plot([first with { Used = 0 }, middle with { Used = 100 }], now, true);
        Check(limits[0].Y(8, 42) == 8 && limits[1].Y(8, 42) == 42, "Fixed 100-to-zero vertical scale.");
        Check(CodexUsageChart.Plot([first with { Time = now.AddHours(-25) }], now, false).Length == 0 &&
              CodexUsageChart.Plot([first with { Time = now.AddHours(-25) }], now, true).Length == 1, "Time range filtering.");
        Check((last with { Reset = null }).ChangeFrom(middle with { Reset = null }) == QuotaChange.Recovery,
            "A jump without a timestamp has an unknown cause.");
        Check(new QuotaSnapshot([point]).Status(now.AddMinutes(15)) == QuotaStatus.Stale &&
              new QuotaSnapshot([point]).Status(end) == QuotaStatus.Expired &&
              new QuotaSnapshot([point], Unavailable: true).Status(now) == QuotaStatus.Stale,
              "Out-of-date balances must not look current.");

        Check(CodexQuotaReader.ProjectName("""{"type":"session_meta","payload":{"cwd":"F:\\test\\Demo"}}"""u8) == "Demo" &&
            CodexQuotaReader.ProjectName("""{"type":"event_msg","payload":{"cwd":"secret"}}"""u8) == null, "project metadata");
        var forecast = new QuotaSnapshot(Enumerable.Range(0, 7)
            .Select(i => new QuotaPoint(now.AddHours(i - 6), 70 + i, end)).ToArray());
        Check(QuotaSummary.Weekly(forecast, now).Contains("24 小时") &&
            !QuotaSummary.Weekly(forecast, now.AddHours(1)).Contains("估算"), "estimate validity");
        Check(QuotaSummary.Daily([new(default, Total: 100, Records: 1), new(default, Total: 150, Records: 1)]).Contains("+50%"),
            "daily comparison");
        ResetEvents(now);
        Files(now, end);
        Widget(now, end);
        Layout();
        TokenHistory();
        IndexChecks(now, end);
        QuotaChartChecks.Run();
    }

    private static void ResetEvents(DateTimeOffset now)
    {
        var marks = new List<CodexUsageChart.ResetMark>();
        var due = now.AddHours(-6);
        var before = new QuotaPoint(now.AddHours(-26), 78, due);
        var after = new QuotaPoint(now.AddHours(-3), 13, due.AddDays(7));
        var plot = CodexUsageChart.Plot([before, after], now, false, marks);
        Check(plot is [{ Start: true, X: .875 }] && marks is [{ Kind: QuotaChange.Scheduled,
              Left: 0, X: .75, Right: .875 }] && marks[0].Detail.Contains("22%") && marks[0].Detail.Contains("87%"),
              "The 24h view lost the prior period, misplaced its deadline, or created a synthetic 100%.");
        Check(CodexUsageChart.HitMark(marks, .75, 260) == 0 && CodexUsageChart.HitMark(marks, .8, 260) == 0 &&
            CodexUsageChart.HitMark(marks, .92, 260) == -1, "Guide or marker hover.");
        plot = CodexUsageChart.Plot([before, before with { Time = due.AddSeconds(2) }, after], now, true, marks);
        Check(plot.Length == 2 && marks is [{ Kind: QuotaChange.Scheduled }],
            "An expired echo hid a scheduled reset or created an extra sample.");
        CodexUsageChart.Plot([before, after with { Time = due.AddSeconds(-4) }], now, false, marks);
        Check(marks is [{ Kind: QuotaChange.Scheduled }] && marks[0].X == marks[0].Right,
            "Slight clock skew marked an ordinary reset as early or placed it in the future.");
        CodexUsageChart.Plot([before with { Reset = now.AddHours(-25) }, after], now, false, marks);
        Check(marks.Count == 0, "A scheduled reset outside the chart got a visible arrow.");
        CodexUsageChart.Plot([before], now, true, marks);
        Check(marks.Count == 0, "Passing the expected deadline alone created a reset.");
        var earlier = new QuotaPoint(now.AddHours(-49), 96, now.AddHours(-12));
        var reset1 = new QuotaPoint(now.AddHours(-36), 0, now.AddHours(-36).AddDays(7));
        var used = new QuotaPoint(now.AddHours(-21), 60, reset1.Reset!.Value.AddSeconds(3));
        var reset2 = new QuotaPoint(now.AddHours(-8), 0, now.AddHours(-8).AddDays(7));
        var latest = new QuotaPoint(now, 40, reset2.Reset);
        QuotaPoint[] sequence = [earlier, reset1, used, reset2, latest];
        plot = CodexUsageChart.Plot(sequence, now, true, marks);
        Check(plot.Length == sequence.Length && plot.Count(v => v.Start) == 3 &&
            marks is [{ Kind: QuotaChange.Early }, { Kind: QuotaChange.Early }] &&
            marks[0].X == plot[1].X && marks[1].X == plot[3].X &&
            marks[0].Detail.Contains("4%") && marks[1].Detail.Contains("40%") &&
            marks.All(m => m.Detail.Contains("未注明原因")), "Early resets should appear at first observation.");
        CodexUsageChart.Plot(sequence, now, false, marks);
        Check(marks is [{ Kind: QuotaChange.Early }], "The 24h chart must only count the second recovery.");
        var chart = new CodexUsageChart();
        chart.Update(sequence, now, true, null);
        Check(chart.Legend == "提前恢复 2 次" && AutomationProperties.GetHelpText(chart).Contains("100%"),
            "Weekly reset count or accessible help text.");
        chart.Update(sequence, now, false, null);
        Check(chart.Legend == "提前恢复", "Daily legend retained the weekly count.");
        chart.Update([], now, false, "未找到记录");
        Check(chart.Legend == "" && chart.LegendDetail == "", "Stale reset label.");
        Check((latest with { Used = 0 }).ChangeFrom(used) == QuotaChange.Early &&
              (latest with { Used = 0, Reset = used.Reset }).ChangeFrom(used) == QuotaChange.Recovery &&
              (latest with { Used = 0, Reset = null }).ChangeFrom(used) == QuotaChange.Recovery &&
              (latest with { Used = 56, Reset = used.Reset!.Value.AddSeconds(4) }).ChangeFrom(used) == QuotaChange.None &&
              (latest with { Used = 56, Reset = null }).ChangeFrom(used) == QuotaChange.None &&
              (latest with { Used = 65 }).ChangeFrom(used) == QuotaChange.None &&
              (latest with { Reset = due }).ChangeFrom(before) == QuotaChange.None,
              "Deadline change, small cross-session corrections or stale events were mistaken for resets.");
        var chartEnd = after with { Used = 82 };
        Check(chartEnd.ChangeFrom(before) == QuotaChange.Scheduled, "A new period can be well underway by the next sample.");
    }

    private static void TokenHistory()
    {
        var local = new DateTimeOffset(DateTime.Today.AddHours(12));
        var midnight = new DateTimeOffset(DateTime.Today);
        var root = Path.Combine(Config.Dir, "token-fixture");
        var sessions = Path.Combine(root, "sessions");
        var folder = Directory.CreateDirectory(Path.Combine(sessions, local.ToString("yyyy"), local.ToString("MM"), local.ToString("dd")));
        string path = Path.Combine(folder.FullName, "rollout-daily.jsonl");
        var archives = Directory.CreateDirectory(Path.Combine(root, "archived_sessions"));
        string previous = Path.Combine(archives.FullName, "rollout-older.jsonl");
        static string Entry(DateTimeOffset when, string id, long input, long output, long cached = 0) =>
            JsonSerializer.Serialize(new
            {
                timestamp = when.ToUniversalTime(), type = "token_usage_record",
                payload = new { response_id = id, usage = new
                    {
                        input_tokens = input, cached_input_tokens = cached, output_tokens = output,
                        reasoning_output_tokens = output / 2, total_tokens = input + output
                    }, thread_token_usage = new { total_tokens = 9999999 } }
            });
        var first = Entry(midnight, "a", 110, 40, 65);
        string more = Entry(local.AddMinutes(-1), "b", 190, 10, 140);
        File.WriteAllText(path, first + "\n" + new string('x', 400000) + "\n" +
            Record(local, 23, local.AddDays(1)) + "\n" + more[..40]);
        File.WriteAllText(previous, first + "\n" + Entry(midnight.AddSeconds(-1), "prior", 14, 6) +
            "\n" + Entry(midnight.AddDays(-6), "first", 30, 10) + "\n" +
            Entry(midnight.AddDays(-6).AddSeconds(-1), "outside", 9, 90) + "\n" +
            Entry(midnight, "invalid", 50, 4, 100) + "\n" + Record(local, 90, local.AddDays(6)) + "\n");
        var reader = new CodexQuotaReader(sessions);
        QuotaSnapshot Read(bool daily = true, DateTimeOffset? at = null) =>
            reader.ReadAsync(at ?? local, null, default, daily).GetAwaiter().GetResult();
        var quota = Read(false);
        Check(quota.Latest?.Remaining == 77 && !quota.ArchiveIncluded && quota.Days.Length == 0, "Archived history is opt-in.");
        var daily = Read();
        Check(daily.ArchiveIncluded && daily.Days.Length == 7 && reader.FilesRead == 1 &&
            daily.Days[0].Total == 40 && daily.Days[5].Total == 20 && daily.Days[6] is { Total: 150, Cached: 65, Records: 1 } &&
            daily.Days.Sum(d => d.Total) == 210 && daily.Latest?.Remaining == 77, "Midnight, cached input, duplicate response or archive leakage.");
        File.AppendAllText(path, more[40..] + "\n" + more + "\n");
        Check(Read().Days[^1] is { Input: 300, Output: 50, Total: 350, Cached: 205, Records: 2 } &&
            reader.BytesRead < 2000, "Partial line, incremental append or overlapping token records.");
        Check(Read().Days[^1].Total == 350 && reader.BytesRead == 0, "Idle daily view reread history.");
        using (var session = new CancellationTokenSource())
        {
            string label = reader.ProjectsAsync(local, session.Token).GetAwaiter().GetResult();
            Check(label == $"未识别　{410:N0}", "project totals differed from daily de-duplicated records " + label);
            session.Cancel();
        }
        File.Delete(previous);
        Check(Read().Days.Sum(d => d.Total) == 350, "Removed archive retained usage.");
        Check(Read(at: local.AddDays(1)).Days[^2].Total == 350 && Read(at: local.AddDays(1)).Days[^1].Records == 0,
            "Day boundary without an append must roll the chart.");
        File.WriteAllText(path, Entry(local, "c", 256, 2));
        Check(Read().Days[^1].Total == 258, "Truncation and final record without newline.");

        // An old response can be in a recently resumed file, as well as an
        // unchanged older file. The month view must find both without a full reread.
        var oldest = new DateTimeOffset(DateTime.Today.AddDays(-29));
        var stamp = local.LocalDateTime.AddDays(-21);
        var oldFolder = Directory.CreateDirectory(Path.Combine(sessions, stamp.ToString("yyyy"), stamp.ToString("MM"), stamp.ToString("dd")));
        string older = Path.Combine(oldFolder.FullName, "rollout-older.jsonl");
        string priorArchive = Path.Combine(archives.FullName, "rollout-prior.jsonl");
        File.AppendAllText(path, "\n" + Entry(oldest, "resumed", 13, 7) + "\n" + Entry(oldest.AddSeconds(-1), "expired", 333, 666) + "\n");
        File.WriteAllText(older, Entry(local.AddDays(-21), "older", 90, 10) + "\n" +
            Record(local.AddDays(-21), 80, local.AddDays(-19)) + "\n");
        File.WriteAllText(priorArchive, Entry(local.AddDays(-21), "older", 90, 10) + "\n" +
            Entry(local.AddDays(-14), "archived", 30, 1) + "\n" + Entry(local.AddDays(-14), "zero", 0, 0) + "\n");
        File.SetLastWriteTimeUtc(older, stamp.ToUniversalTime());
        File.SetLastWriteTimeUtc(priorArchive, local.AddDays(-14).UtcDateTime);
        var warm = new CodexQuotaReader(sessions);
        QuotaSnapshot History(bool month, DateTimeOffset? at = null) =>
            warm.ReadAsync(at ?? local, null, default, includeArchived: true, includeMonth: month).GetAwaiter().GetResult();
        Check(History(false).Days.Sum(d => d.Total) == 258 && warm.FilesRead == 1, "week opened older files early");
        var month = History(true);
        Check(month.Days.Length == 30 && month.Days[0].Total == 20 && month.Days[8].Total == 100 &&
            month.Days[15] is { Total: 31, Records: 2 } && month.Days.Sum(d => d.Total) == 409 &&
            month.Latest == null && warm.FilesRead == 2, "month boundary, archive deduplication or 7-day quota isolation");
        Check(History(true).Days.Sum(d => d.Total) == 409 && warm.BytesRead == 0, "month reread unchanged logs");
        var tomorrow = History(true, new DateTimeOffset(DateTime.Today.AddDays(1).AddHours(12)));
        Check(tomorrow.Days[0].Records == 0 && tomorrow.Days.Sum(d => d.Total) == 389 &&
            tomorrow.Days[^2].Total == 258 && tomorrow.Days[^1].Records == 0, "rolling month did not roll over locally");
        Check(CodexTokenChart.Level(new(default), 1) == 0 && CodexTokenChart.Level(new(default, Records: 1), 1) == 1 &&
            CodexTokenChart.Level(new(default, Total: 1, Records: 1), 1000) > 1 &&
            CodexTokenChart.Level(new(default, Total: 1000, Records: 1), 1000) == 6, "missing, zero, small or peak heat level");
    }

    private static void IndexChecks(DateTimeOffset now, DateTimeOffset end)
    {
        var root = Path.Combine(Config.Dir, "cache-test", "sessions");
        var day = Directory.CreateDirectory(Path.Combine(root, now.ToString("yyyy/MM/dd", System.Globalization.CultureInfo.InvariantCulture)));
        var path = Path.Combine(day.FullName, "rollout-sensitive-name.jsonl");
        File.WriteAllText(path, "personal-text\n" + Record(now.AddMinutes(-1), 24, end) + "\n");
        QuotaSnapshot Read(CodexQuotaReader r) => r.ReadAsync(now, null, default).GetAwaiter().GetResult();
        var first = new CodexQuotaReader(root, () => true);
        Check(Read(first).FiveHour?.Used == 93, "missing short window");
        string saved = File.ReadAllText(CodexQuotaReader.CachePath);
        Check(!saved.Contains("personal") && !saved.Contains("sensitive") && !saved.Contains(root), "cached content");
        var second = new CodexQuotaReader(root, () => true);
        Check(Read(second).Latest?.Used == 24 && second.CacheHits == 1 && second.BytesRead == 0, "cold restart missed index");
        File.AppendAllText(path, Record(now, 32, end) + "\n");
        var third = new CodexQuotaReader(root, () => true);
        Check(Read(third).Latest?.Used == 32 && third.CacheHits == 0, "stale cache");
        File.WriteAllText(CodexQuotaReader.CachePath, "{");
        Check(Read(new CodexQuotaReader(root, () => true)).Latest?.Used == 32, "corrupt cache fallback");
        Check(third.ClearIndexAsync().GetAwaiter().GetResult() && !File.Exists(CodexQuotaReader.CachePath), "cache deletion");
    }

    internal static void LocalTokenProbe()
    {
        var reader = new CodexQuotaReader(cache: () => true);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var clock = Stopwatch.StartNew();
        var snap = reader.ReadAsync(now, null, default, true).GetAwaiter().GetResult();
        Console.WriteLine($"Local token index: {reader.FilesRead} file reads, {reader.BytesRead} bytes, {clock.ElapsedMilliseconds} ms, partial {snap.Unavailable || snap.ArchiveUnavailable}");
        if (Environment.GetEnvironmentVariable("WINBAR_TEST_QUOTA_PREVIEW") is { Length: > 0 } folder)
            QuotaChartChecks.SaveLocalQuota(snap, now, folder);
        var marks = new List<CodexUsageChart.ResetMark>();
        foreach (bool week in new[] { true, false })
        {
            var series = CodexUsageChart.Plot(snap.Points, now, week, marks);
            Console.WriteLine($"Quota ({(week ? "7d" : "24h")}): {series.Length} samples, {marks.Count} changes.");
        }
        clock.Restart();
        var month = reader.ReadAsync(now, null, default, true, true).GetAwaiter().GetResult();
        Check(month.Days.Length == 30 && month.Days[^7..].SequenceEqual(snap.Days) && month.Points.SequenceEqual(snap.Points),
            "local weekly numbers changed after opening the heatmap");
        Console.WriteLine($"Local month: {month.Days.Count(d => d.Records > 0)} recorded days, {reader.FilesRead} incremental files, {reader.BytesRead} bytes, {clock.ElapsedMilliseconds} ms, partial {month.Unavailable || month.ArchiveUnavailable}");
        if (Environment.GetEnvironmentVariable("WINBAR_TEST_QUOTA_PREVIEW") is { Length: > 0 } dest)
            QuotaChartChecks.SaveLocalQuota(month, now, dest);
        clock.Restart();
        var again = reader.ReadAsync(now, null, default, true, true, forceDiscovery: true).GetAwaiter().GetResult();
        var repeatMs = clock.ElapsedMilliseconds;
        clock.Restart();
        var restart = new CodexQuotaReader(cache: () => true);
        var restored = restart.ReadAsync(now, null, default, true, true).GetAwaiter().GetResult();
        Console.WriteLine($"Restart: hits={restart.CacheHits}, bytes={restart.BytesRead}, ms={clock.ElapsedMilliseconds}, equal={again.Days.SequenceEqual(restored.Days) && again.Points.SequenceEqual(restored.Points)}, cache={new FileInfo(CodexQuotaReader.CachePath).Length}");
        Console.WriteLine($"Repeat bytes: {reader.BytesRead}, elapsed {repeatMs} ms, same days={month.Days.SequenceEqual(again.Days)}");
    }

    private static void Files(DateTimeOffset now, DateTimeOffset end)
    {
        var reader = new CodexQuotaReader(Path.Combine(Config.Dir, "sessions"));
        QuotaSnapshot Read() => reader.ReadAsync(now, null, default).GetAwaiter().GetResult();
        Check(Read().Status(now) == QuotaStatus.Missing, "Missing sessions directory.");
        string path = FileAt("basic");
        string wrong = Path.Combine(Path.GetDirectoryName(path)!, "unrelated.jsonl");
        File.WriteAllText(wrong, Record(now, 100, end) + "\n");
        File.WriteAllText(path, "invalid\n" + Record(now, 99, end, minutes: 300) + "\n");
        Check(Read().Status(now) == QuotaStatus.Empty, "No weekly records.");
        string initial = Record(now.AddMinutes(-5), 21, end);
        File.AppendAllText(path, initial[..80]);
        Check(Read().Points.Length == 0, "Unfinished event published.");
        File.AppendAllText(path, initial[80..] + "\r\n");
        var a = Read();
        Check(a.Points.Length == 1 && a.Latest?.Remaining == 79 && reader.BytesRead < 512, "Split line lost.");
        var b = Read();
        Check(ReferenceEquals(a.Points, b.Points) && reader.FilesRead == 0 && reader.BytesRead == 0, "Idle poll reread logs.");
        string appended = Record(now.AddMinutes(-3), 32.5m, end, true) + "\n";
        File.AppendAllText(path, appended);
        Check(Read().Latest?.Remaining == 67.5m && reader.BytesRead == Encoding.UTF8.GetByteCount(appended), "Non-incremental append.");
        File.WriteAllText(path, Record(now.AddMinutes(-2), 36, end) + "\n");
        var replaced = Read();
        Check(replaced.Points.Length == 1 && replaced.Latest?.Used == 36, "Truncation retained obsolete samples.");

        string older = FileAt("resumed", now.AddDays(-29));
        File.WriteAllText(older, Record(now.AddMinutes(-1), 37, end) + "\n");
        var afterRestart = new CodexQuotaReader(Path.Combine(Config.Dir, "sessions"));
        Check(afterRestart.ReadAsync(now, null, default).GetAwaiter().GetResult().Latest?.Used == 37, "Resumed older session.");
        File.SetLastWriteTimeUtc(older, now.UtcDateTime.AddDays(-29));
        using (var active = new CancellationTokenSource())
        {
            QuotaSnapshot Poll() => afterRestart.ReadAsync(now, null, active.Token).GetAwaiter().GetResult();
            try
            {
                Check(Poll().Latest?.Used == 37, "Recent sample lost when last-write time froze.");
                var frozen = new CodexQuotaReader(Path.Combine(Config.Dir, "sessions"));
                Check(frozen.ReadAsync(now, null, default).GetAwaiter().GetResult().Latest?.Used == 37,
                    "Cold start skipped an active older session.");
                File.AppendAllText(older, Record(now.AddSeconds(-12), 37.5m, end) + "\n");
                File.SetLastWriteTimeUtc(older, now.UtcDateTime.AddDays(-29));
                Check(frozen.ReadAsync(now, null, default).GetAwaiter().GetResult().Latest?.Used == 37.5m,
                    "Missed append while last-write time remained frozen.");
                Check(Poll().Latest?.Used == 37.5m, "Watcher lost a frozen append.");
                File.AppendAllText(older, Record(now, 38, end) + "\n");
                WaitUntil(() => Poll().Latest?.Used == 38);
                Check(afterRestart.FilesRead == 1, "Resuming a historical session reread unrelated files.");
                Check(Poll().Latest?.Used == 38 && afterRestart.BytesRead == 0, "Repeated change events forced a reread.");
            }
            finally { active.Cancel(); }
        }
        File.Delete(older);

        string huge = FileAt("long");
        string gap = new('x', 570000);
        File.WriteAllText(huge, Record(now.AddHours(-2), 20, end) + "\n" + gap + "\n" + Record(now, 40, end) + "\n");
        using (var interrupted = new CancellationTokenSource())
        {
            try
            {
                reader.ReadAsync(now, preview =>
                {
                    Check(preview.Loading && preview.Latest?.Used == 40 && reader.BytesRead <= 32768,
                        "Cold preview did not prioritize the tail.");
                    interrupted.Cancel();
                }, interrupted.Token).GetAwaiter().GetResult();
                throw new InvalidOperationException("Folding did not interrupt history loading.");
            }
            catch (OperationCanceledException) when (interrupted.IsCancellationRequested) { }
        }
        var loaded = Read();
        Check(loaded.Points.Length == 3 && loaded.Latest?.Used == 40 && loaded.Points[0].Used == 20, "Tail or backfill lost around a huge line.");
        File.AppendAllText(huge, gap);
        Read();
        File.AppendAllText(huge, gap + "\n" + Record(now, 40, end) + "\n");
        Check(Read().Points.Length == 3, "Oversize records or repeated snapshots leaked through.");
        File.Delete(huge);
        Check(Read().Latest?.Used == 36, "Removed log left a current balance.");

        string locked = FileAt("locked");
        File.WriteAllText(locked, Record(now.AddSeconds(-1), 38, end) + "\n");
        using (File.Open(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Check(Read().Status(now) == QuotaStatus.Stale, "Transient read failure must flag old data.");
        Check(Read().Latest?.Used == 38, "Read access did not recover.");
        File.Delete(locked);
        File.Delete(path);
        Check(Read().Status(now) == QuotaStatus.Empty, "Stale points after log deletion.");

        // A new billing period must not be inferred just because the old reset time passed.
        File.WriteAllText(path, Record(now.AddHours(-1), 97, now) + "\n");
        Check(Read().Status(now) == QuotaStatus.Expired, "Expired period reused as current.");
        File.AppendAllText(path, Record(now, 2, end));
        var next = Read();
        Check(next.Latest?.Remaining == 98 && CodexUsageChart.Plot(next.Points, now, true)[^1].Start,
            "New period connected to the old high or incomplete final line.");
        File.WriteAllText(path, Record(now, 9, end));
        File.SetLastWriteTimeUtc(path, now.AddSeconds(3).UtcDateTime);
        Check(Read().Latest?.Remaining == 91, "Same-length replacement was ignored.");
        File.Delete(path);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        try { reader.ReadAsync(now, null, cancel.Token).GetAwaiter().GetResult(); throw new InvalidOperationException("Ignored cancellation."); }
        catch (OperationCanceledException) { }
    }

    private static void WaitUntil(Func<bool> condition, int milliseconds = 5000)
    {
        var sw = Stopwatch.StartNew();
        do
        {
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
            if (condition()) return;
            Thread.Sleep(5);
        } while (sw.ElapsedMilliseconds < milliseconds);
        throw new TimeoutException("Quota UI did not settle.");
    }

    private static void Widget(DateTimeOffset now, DateTimeOffset end)
    {
        var path = FileAt("ui");
        File.WriteAllText(path, Record(now.AddMinutes(-2), 43, end) + "\n");
        var reader = new CodexQuotaReader(Path.Combine(Config.Dir, "sessions"));
        var q = new CodexQuotaWidget(reader);
        var host = new Window
        {
            Content = q, WindowStyle = WindowStyle.None, AllowsTransparency = true, Opacity = 0, ShowActivated = false,
            ShowInTaskbar = false, ResizeMode = ResizeMode.NoResize, Width = 344, Height = CodexQuotaWidget.PanelHeight,
            Left = -4000, Top = -4000, IsHitTestVisible = false
        };
        try
        {
            host.Show();
            WaitUntil(() => q.IsLoaded);
            Check(!q.Polling && reader.FilesRead == 0, "Folded panel read a log.");
            q.SetExpanded(true);
            WaitUntil(() => q.Polling && !q.Refreshing);
            Check(q.Remaining.Text == "57%" && q.Used.Text == "已用 43%" && q.Interval == TimeSpan.FromMinutes(1),
                "Opening did not refresh the weekly balance.");
            int files = reader.FilesRead;
            q.Day.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(AutomationProperties.GetItemStatus(q.Day) == "已选中" &&
                AutomationProperties.GetItemStatus(q.Week) == "" && q.Remaining.Text == "57%", "24h selection changed the balance.");
            q.Week.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(AutomationProperties.GetItemStatus(q.Week) == "已选中" &&
                AutomationProperties.GetItemStatus(q.Day) == "" && reader.FilesRead == files && !q.Refreshing,
                "Week selection did not apply or read logs again.");
            var archive = Directory.CreateDirectory(Path.Combine(Config.Dir, "archived_sessions"));
            var archived = Path.Combine(archive.FullName, "rollout-test.jsonl");
            File.WriteAllText(archived, JsonSerializer.Serialize(new
            {
                timestamp = now, type = "token_usage_record", payload = new
                {
                    response_id = "fixture-archived", usage = new { total_tokens = 3505, input_tokens = 3500, output_tokens = 5 }
                }
            }) + "\n");
            q.TokenTab.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            WaitUntil(() => !q.Refreshing && q.Tokens.SelectedTotal == "3,505");
            Check(q.Tokens.Visibility == Visibility.Visible && q.Chart.Visibility == Visibility.Collapsed &&
                reader.FilesRead == 1 && q.Remaining.Text == "57%", "Selecting daily tokens should add just the archive.");
            q.QuotaTab.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            q.TokenTab.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(!q.Refreshing && q.Tokens.SelectedTotal == "3,505", "Returning to tokens should use the index.");
            q.TokenMonth.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            WaitUntil(() => !q.Refreshing);
            Check(q.Tokens.SelectedTotal == "3,505" && q.Tokens.DayAt(29).IsVisible && reader.BytesRead == 0,
                "first opening of month lost the active day or reread files");
            q.TokenWeek.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(!q.Refreshing && q.Tokens.DayAt(6).IsVisible, "a cached week required disk I/O");
            q.QuotaTab.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            File.Delete(archived);
            File.AppendAllText(path, Record(now.AddMinutes(-1), 48, end) + "\n");
            Task pending = q.RefreshAsync();
            WaitUntil(() => pending.IsCompleted);
            Check(q.Remaining.Text == "52%" && q.Reset.Text == $"重置 {end.LocalDateTime:M/d HH:mm}", "Failed refresh or reset time.");
            q.SetExpanded(false);
            Check(!q.Polling && !q.Refreshing, "Collapsed panel kept polling.");
            File.AppendAllText(path, Record(now, 55, end) + "\n");
            q.RefreshAsync().GetAwaiter().GetResult();
            Check(q.Remaining.Text == "52%", "Hidden panel was updated.");
            q.SetExpanded(true);
            WaitUntil(() => !q.Refreshing && q.Remaining.Text == "45%");
            q.Visibility = Visibility.Hidden;
            Check(!q.Polling, "Privacy mode kept polling.");
            q.Visibility = Visibility.Visible;
            WaitUntil(() => q.Polling && !q.Refreshing);

            // Drive the real button and timer, without activating a visible desktop window.
            void RefreshNow() => q.RefreshButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var recent = DateTimeOffset.UtcNow;
            File.AppendAllText(path, Record(recent, 58, end) + "\n");
            RefreshNow();
            Check(q.Refreshing && !q.RefreshButton.IsEnabled, "manual button did not start a read immediately");
            WaitUntil(() => !q.Refreshing && q.RefreshButton.IsEnabled);
            Check(q.Remaining.Text == "42%" && q.FreshDot.IsVisible && q.RefreshCheck.IsVisible && q.RefreshNote.Text == "已刷新",
                "a completed manual refresh did not show the new balance and indicator");
            string observed = q.Updated.Text;
            QuotaChartChecks.Save(q, "quota-refreshed");
            RefreshNow();
            WaitUntil(() => !q.Refreshing);
            Check(q.FreshDot.IsVisible && q.RefreshNote.Text == "无新记录" && q.Updated.Text == observed &&
                reader.BytesRead == 0, "a no-op refresh changed the observation time or re-read log contents");
            WaitUntil(() => !q.FreshDot.IsVisible && q.RefreshArrow.IsVisible && !q.RefreshCheck.IsVisible, 7500);
            File.AppendAllText(path, Record(DateTimeOffset.UtcNow, 59, end) + "\n");
            using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                // A changed, inaccessible log must not receive a success mark.
                RefreshNow();
                WaitUntil(() => !q.Refreshing);
                Check(!q.FreshDot.IsVisible && q.RefreshWarning.IsVisible && q.Remaining.Text == "42%",
                    "read error looked successful or lost the previous value");
            }
            _ = q.RefreshAsync();
            RefreshNow();
            WaitUntil(() => !q.Refreshing && q.RefreshButton.IsEnabled);
            Check(q.FreshDot.IsVisible && q.Remaining.Text == "41%", "manual click during polling was lost");
            q.SetExpanded(false);
            Check(!q.FreshDot.IsVisible && !q.Polling, "folded widget retained feedback");
            q.SetExpanded(true);
            WaitUntil(() => !q.Refreshing);
            q.ShowSnapshot(new([new(now.AddHours(-2), 61, end)]), now);
            Check(q.Meaning.Text.Contains("旧快照") && q.Updated.Text.Contains(now.AddHours(-2).LocalDateTime.ToString("HH:mm")), "Stale sampling time.");
            q.ShowSnapshot(new([new(now.AddDays(-1), 98, now)]), now);
            Check(q.Remaining.Text == "—" && q.Meaning.Text.Contains("过期") && !q.Used.Text.Contains('%') &&
                  q.Reset.Text.Contains("等待"), "Reset guessed a new balance.");
            q.ShowSnapshot(new([new(now, 95, now.AddSeconds(18))]), now);
            Check(q.Interval == TimeSpan.FromSeconds(18), "Imminent reset would leave the old value on screen.");
            q.ShowSnapshot(new([], Missing: true), now);
            Check(q.Remaining.Text == "—" && !q.Updated.Text.Contains(':'), "Fabricated timestamp for missing data.");
            host.Content = null;
            WaitUntil(() => !q.Polling);
        }
        finally { host.Close(); }
    }

    private static void Layout()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        static object Field(object obj, string name) => obj.GetType().GetField(name, flags)!.GetValue(obj)!;
        var cfg = App.Config;
        var old = (cfg.NotifyPanel, cfg.TodoPanel, cfg.HideCodexQuota);
        var home = new DesktopHome();
        try
        {
            cfg.TodoPanel = new() { Name = "todo", HiddenOnDesktop = true };
            cfg.NotifyPanel = new() { Name = "notify", Box = [0, 0, 344, 190] };
            var area = new Rect(0, 0, 1440, 900);
            object Bind()
            {
                home.Bind([], area);
                return ((IDictionary)Field(home, "_panels"))["\u0001notify"]!;
            }
            cfg.HideCodexQuota = false;
            var panel = Bind();
            var root = (Border)Field(panel, "Root");
            var body = (Grid)((ScrollViewer)Field(panel, "Body")).Content;
            var feed = (NotificationWidget)body.Children[0];
            var q = (CodexQuotaWidget)body.Children[1];
            var sample = new DateTimeOffset(2026, 12, 21, 12, 59, 0, TimeSpan.Zero);
            q.ShowSnapshot(new([new(sample, 55.25m, sample.AddDays(5))]), sample.AddHours(1));
            foreach (int width in new[] { 176, 228, 254, 255, 256, 344, 500 })
            foreach (int rows in new[] { 1, 2, 3, 6 })
            foreach (bool hide in new[] { false, true, false })
            {
                double saved = 40 + 50 * rows;
                cfg.NotifyPanel.Box = [0, 0, width, saved];
                cfg.HideCodexQuota = hide;
                Check(ReferenceEquals(panel, Bind()), "Footer switch recreated the notification panel.");
                root.Measure(new Size(width, root.Height));
                root.Arrange(new Rect(0, 0, width, root.Height));
                root.UpdateLayout();
                Check(root.Height == saved + (hide ? 0 : CodexQuotaWidget.PanelHeight) &&
                    (int)typeof(NotificationWidget).GetProperty("Visible", flags)!.GetValue(feed)! == rows,
                    "Quota footer changed notification row count.");
                if (!hide)
                {
                    Check(q.ActualHeight == CodexQuotaWidget.PanelHeight && q.Chart.ActualHeight > 40 &&
                        q.TranslatePoint(default, body).Y >= feed.TranslatePoint(new Point(0, feed.ActualHeight), body).Y,
                        "Chart clipped or overlapped the list.");
                    Check(q.Reset.ActualWidth >= q.Reset.DesiredSize.Width - 1 &&
                          q.Updated.ActualWidth >= q.Updated.DesiredSize.Width - 1, "Footer timestamp clipped.");
                    Rect Bounds(FrameworkElement element) => element.TransformToAncestor(q)
                        .TransformBounds(new Rect(element.RenderSize));
                    Check(!Bounds(q.Updated).IntersectsWith(Bounds(q.Reset)) &&
                          !Bounds(q.Meaning).IntersectsWith(Bounds(q.Used)) &&
                          !Bounds(q.Caption).IntersectsWith(Bounds(q.Day)), "Quota labels overlap.");
                }
                typeof(DesktopHome).GetMethod("Save", flags)!.Invoke(home, [panel]);
                Check(cfg.NotifyPanel.Box![3] == saved, "Footer persisted as extra notification rows.");
            }
            cfg.NotifyPanel.Collapsed = true;
            Bind();
            Check(root.Height == 30 && !q.Polling, "Collapsed height.");
            cfg.NotifyPanel.Collapsed = false;
            cfg.NotifyPanel.Box = [0, 400, 344, 890];
            area.Height = 480;
            Bind();
            var box = (Rect)Field(panel, "Box");
            Check(box.Bottom <= area.Height && (box.Height - 40 - CodexQuotaWidget.PanelHeight) % 50 == 0, "Row snapping left the desktop.");
        }
        finally
        {
            home.Close();
            (cfg.NotifyPanel, cfg.TodoPanel, cfg.HideCodexQuota) = old;
        }
    }
}
