using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace WinBar;

// Session-only summaries. Do not store hardware events, paths from log text or
// notification contents. A lock or a privacy switch clears all UI references.
internal sealed class ActivityJournal
{
    private readonly List<LiveActivity> _history = [];
    private readonly HashSet<(LiveSource, string?)> _muted = [];
    private (LiveSource, string?)? _pin, _wheel;
    private DateTimeOffset _until;
    internal LiveActivity[] Current { get; private set; } = [];
    internal IReadOnlyList<LiveActivity> History => _history;
    internal event Action? Changed;
    internal static bool TaskRow(LiveActivity row) => row.Source is LiveSource.Training or LiveSource.Codex
        or LiveSource.Explorer or LiveSource.IDM or LiveSource.Baidu or LiveSource.Browser or LiveSource.Edge or LiveSource.Chrome;
    internal static bool Enabled(LiveActivity x, Config cfg) => x.Source switch
    {
        LiveSource.Codex => cfg.IslandCodex,
        LiveSource.Training => cfg.IslandTraining && (x.Location == null ||
            cfg.TrainingRoots().Contains(x.Location.Root, StringComparer.OrdinalIgnoreCase)),
        LiveSource.Drive => cfg.IslandDrives, LiveSource.Power => cfg.IslandPower,
        LiveSource.Headphones or LiveSource.DualSense or LiveSource.Xbox => cfg.IslandAccessories,
        LiveSource.Explorer => cfg.IslandFileOperations, _ => cfg.IslandDownloads
    };
    internal bool Pinned(LiveActivity item) => _pin == item.Key;
    internal bool Muted(LiveActivity item) => _muted.Contains(item.Key);
    internal void Pin(LiveActivity item)
    {
        _pin = Pinned(item) ? null : item.Key;
        _wheel = null;
        Changed?.Invoke();
    }
    internal void Mute(LiveActivity item)
    {
        if (!_muted.Remove(item.Key)) _muted.Add(item.Key);
        Changed?.Invoke();
    }
    internal LiveActivity? Preferred(LiveActivity[] rows, DateTimeOffset now)
    {
        if (_wheel != null && now < _until && rows.FirstOrDefault(x => x.Key == _wheel) is { } wheel) return wheel;
        if (_pin == null || rows.Length == 0 || rows[0].Phase is LivePhase.Waiting or LivePhase.Attention or LivePhase.Error) return null;
        return rows.FirstOrDefault(Pinned);
    }
    internal void Cycle(LiveActivity[] rows, int direction, DateTimeOffset now)
    {
        if (rows.Length < 2) return;
        var main = Preferred(rows, now) ?? rows[0];
        _wheel = rows[(Array.IndexOf(rows, main) + rows.Length + direction) % rows.Length].Key;
        _until = now.AddSeconds(8);
    }
    internal void Update(LiveActivity[] rows)
    {
        var tasks = rows.Where(TaskRow).ToArray();
        if (Current.SequenceEqual(tasks)) return;
        bool repaint = Current.Length != tasks.Length;
        // Progress samples can arrive every second. Rebuild the visible page only
        // for a change in actual labels, available actions, order or minute.
        if (!repaint && Changed != null)
        {
            for (int i = 0; i < tasks.Length; i++)
            {
                var a = Current[i];
                var b = tasks[i];
                if (a.Key != b.Key || a.Phase != b.Phase || a.Status != b.Status || a.Detail != b.Detail ||
                    a.Insight != b.Insight || a.Location != b.Location || a.Caption != b.Caption ||
                    a.Updated.ToUnixTimeSeconds() / 60 != b.Updated.ToUnixTimeSeconds() / 60)
                { repaint = true; break; }
            }
        }
        foreach (var item in tasks)
        {
            if (!item.Ended && item.Phase != LivePhase.Error) continue;
            if (Current.Any(x => x.Key == item.Key && x.Phase == item.Phase && x.Updated == item.Updated)) continue;
            int prior = _history.FindIndex(x => x.Key == item.Key && x.Phase == item.Phase &&
                (x.Updated == item.Updated || item.Phase == LivePhase.Error && Current.Any(c => c.Key == x.Key && c.Phase == x.Phase)));
            if (prior >= 0) _history.RemoveAt(prior);
            _history.Insert(0, item);
            if (_history.Count > 40) _history.RemoveAt(_history.Count - 1);
        }
        Current = tasks;
        _muted.RemoveWhere(k => !tasks.Any(t => t.Key == k));
        if (!tasks.Any(Pinned)) _pin = null;
        if (repaint) Changed?.Invoke();
    }
    internal void Filter(Config cfg)
    {
        _history.RemoveAll(x => !Enabled(x, cfg));
        Update(Current.Where(x => Enabled(x, cfg)).ToArray());
        Changed?.Invoke();
    }
    internal void ClearHistory() { _history.Clear(); Changed?.Invoke(); }
    internal void Clear()
    {
        Current = [];
        _wheel = _pin = null;
        _muted.Clear();
        ClearHistory();
    }
}

internal sealed partial class SettingsWindow
{
    private static string _taskFilter = "全部";
    internal static void ShowTasks(string filter)
    {
        _taskFilter = filter;
        ShowSettings("任务中心");
    }
    private UIElement TasksPage()
    {
        var page = Page();
        var journal = App.TopBar?.Journal;
        if (journal == null) { page.Children.Add(Note("顶栏尚未启动")); return page; }
        string[] filters = ["全部", "训练", "下载", "Codex", "额度"];
        page.Children.Add(Segments(filters, Array.IndexOf(filters, _taskFilter), i => ShowTasks(filters[i])));
        if (_taskFilter == "额度")
        {
            AddQuotaSummary(page);
            return page;
        }
        var body = new StackPanel();
        page.Children.Add(body);
        bool Include(LiveActivity x) => _taskFilter switch
        {
            "训练" => x.Source == LiveSource.Training, "Codex" => x.Source == LiveSource.Codex,
            "下载" => x.Source is not (LiveSource.Training or LiveSource.Codex), _ => true
        };
        UIElement Item(LiveActivity row, bool recent)
        {
            var buttons = new List<(string, Action?)>();
            if (!recent)
            {
                buttons.Add((journal.Pinned(row) ? "取消固定" : "固定", () => { journal.Pin(row); App.TopBar?.UpdateIslandVisibility(); }));
                buttons.Add((journal.Muted(row) ? "恢复提醒" : "静音", () => { journal.Mute(row); App.TopBar?.UpdateIslandVisibility(); }));
            }
            if (row.Location?.Log != null) buttons.Add(("定位日志", () => row.Location.Open(true)));
            if (ActivityTarget.CanOpen(row) && (!recent || row.Source is LiveSource.Codex or LiveSource.Training))
                buttons.Add((row.Location == null ? "打开" : "目录", () => ActivityTarget.Open(row)));
            var subtitle = string.Join(" · ", new[] { row.Updated.LocalDateTime.ToString("MM/dd HH:mm"), row.Detail, row.Insight }
                .Where(s => !string.IsNullOrWhiteSpace(s)));
            return Row($"{row.Caption}  ·  {row.DisplayStatus}", subtitle, Buttons(buttons.ToArray()));
        }
        void Render()
        {
            body.Children.Clear();
            if (App.Config.PresentationPrivacy || TodoReminder.Locked || !App.Config.LiveIsland)
            { body.Children.Add(Note("灵动岛已暂停，任务内容已清空。")); return; }
            var live = journal.Current.Where(x => Include(x) && !x.Ended &&
                !(x.Source == LiveSource.Training && x.Phase == LivePhase.Error)).ToArray();
            if (live.Length == 0) body.Children.Add(Note($"{_taskFilter} · 暂无活动任务"));
            foreach (var group in live.GroupBy(x => x.Source))
            {
                body.Children.Add(Heading(group.First().Name));
                body.Children.Add(Card(group.Select(x => Item(x, false)).ToArray()));
            }
            body.Children.Add(Heading("最近结束与异常"));
            body.Children.Add(Row("仅本次会话", "最多保留 40 条。锁屏、演示保护或退出后清空。", Buttons(("清空全部", journal.ClearHistory))));
            var recent = journal.History.Where(Include).ToArray();
            if (recent.Length > 0) body.Children.Add(Card(recent.Select(x => Item(x, true)).ToArray()));
        }
        Render();
        page.Loaded += (_, _) => { journal.Changed += Render; Render(); };
        page.Unloaded += (_, _) => journal.Changed -= Render;
        return page;
    }
}
