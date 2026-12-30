using System;
using System.Collections.Generic;
using System.Linq;

namespace WinBar;

// One attention cue at a time, without opening a popup or taking window focus.
// Only event identity is queued. A reply, another turn or expiry cancels it.
internal sealed class IslandAlerts
{
    private readonly record struct Stamp((LiveSource, string?) Key, LivePhase Phase, DateTimeOffset At);
    private readonly Dictionary<(LiveSource, string?), DateTimeOffset> _seen = new();
    private readonly List<Stamp> _queue = [];
    private DateTimeOffset _since, _until;

    internal IslandAlerts(DateTimeOffset since) => _since = since;

    // Briefly surface a new job, without demoting active training behind a transfer.
    internal static LiveActivity? Started(LiveActivity[] items, LiveActivity[] previous, DateTimeOffset now)
    {
        LiveActivity? first = null;
        foreach (var item in items)
        {
            if (item.Phase != LivePhase.Running || now - (item.Started ?? item.Updated) >= TimeSpan.FromSeconds(8) ||
                previous.Any(old => !old.Ended && old.Key == item.Key)) continue;
            if (item.Source != LiveSource.Codex) return item;
            first ??= item;
        }
        return first;
    }

    internal static LiveActivity? StartingActivity(LiveActivity[] items, (LiveSource Source, string? Thread) key) =>
        key.Source != LiveSource.Codex && items.Length > 0 && items[0].Phase == LivePhase.Running &&
        (items[0].Source != LiveSource.Training || key.Source == LiveSource.Training)
            ? items.FirstOrDefault(x => x.Key == key && x.Phase == LivePhase.Running) : null;

    // Some approval prompts arrive as a Windows reminder without an input
    // tool in the rollout. Reuse the already-authorized notification view.
    // Do not scan notification bodies, infer success, or guess between names.
    internal static void AddReminders(List<LiveActivity> rows, IReadOnlyList<NotificationFeed.Item> notices,
        DateTimeOffset now, DateTimeOffset since)
    {
        foreach (var notice in notices)
        {
            if (!notice.Reminder || notice.Time < since || now - notice.Time >= TimeSpan.FromSeconds(9) ||
                now - notice.Time < TimeSpan.FromSeconds(1) ||
                !string.Equals(notice.Aumid, ActivityIcons.CodexApp, StringComparison.OrdinalIgnoreCase)) continue;
            if (CodexNames.Clean(notice.Title) is not { } name) continue;
            int match = -1;
            for (int i = 0; i < rows.Count; ++i)
            {
                if (rows[i].Source != LiveSource.Codex || rows[i].Title != name) continue;
                if (match >= 0) { match = -1; break; }
                match = i;
            }
            if (match >= 0 && rows[match] is { Phase: LivePhase.Running or LivePhase.Stale } row &&
                row.Updated < notice.Time && (row.Started == null || row.Started <= notice.Time))
                rows[match] = row with { Phase = LivePhase.Attention, QuestionAt = notice.Time };
        }
    }

    internal void Reset(DateTimeOffset since)
    {
        _since = since;
        _seen.Clear();
        _queue.Clear();
        _until = default;
    }

    internal LiveActivity? Next(IReadOnlyList<LiveActivity> items, DateTimeOffset now, bool allow, Func<LiveActivity, bool>? muted = null)
    {
        var active = new HashSet<Stamp>();
        foreach (var row in items)
        {
            if (row.AlertTime is not { } time) continue;
            if (muted?.Invoke(row) == true) { _seen[row.Key] = time; continue; }
            var stamp = new Stamp(row.Key, row.Phase, time);
            active.Add(stamp);
            if (_seen.TryGetValue(row.Key, out var latest) && latest >= time) continue;
            _seen[row.Key] = time;
            if (allow && time >= _since && now - time < TimeSpan.FromSeconds(10)) _queue.Add(stamp);
        }
        // Nothing suppressed by quiet mode or a game should replay on return.
        if (!allow) { _queue.Clear(); _until = default; }
        // A brief hardware hint must never delay an input request or a result.
        if (_queue.Count > 0 && items.Any(i => i.Phase is LivePhase.Waiting or LivePhase.Attention or LivePhase.Error ||
            i.Phase == LivePhase.Complete && _queue.Any(s => s.Key == i.Key)))
        {
            if (_queue[0].Phase is LivePhase.Connected or LivePhase.Disconnected) _until = default;
            _queue.RemoveAll(s => s.Phase is LivePhase.Connected or LivePhase.Disconnected);
        }
        if (_seen.Count > 64)
            foreach (var key in _seen.Keys.Where(k => !items.Any(i => i.Key == k)).ToArray()) _seen.Remove(key);
        if (_queue.Count == 0) return null;
        if (!active.Contains(_queue[0]) || _until != default && now >= _until)
        {
            _queue.RemoveAt(0);
            _until = default;
        }
        _queue.RemoveAll(x => !active.Contains(x));
        if (_queue.Count == 0) return null;
        // Leave enough time for another completion in the same burst.
        var end = now.AddSeconds(_queue.Count > 1 ? 3 : 6);
        if (_until == default || end < _until) _until = end;
        return items.FirstOrDefault(i => i.Key == _queue[0].Key);
    }
}
