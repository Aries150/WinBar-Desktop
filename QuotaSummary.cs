using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace WinBar;

internal static class QuotaSummary
{
    internal static string Describe(QuotaPoint sample, DateTimeOffset now)
    {
        string text = $"本机记录 {sample.Time.LocalDateTime:M/d HH:mm}";
        if (now - sample.Time >= TimeSpan.FromMinutes(15)) text += " · 旧快照";
        if (sample.Reset is not { } reset) return text + " · 重置时间未知";
        var left = reset - now;
        return left <= TimeSpan.Zero ? text + " · 等待新记录" :
            $"{text} · {reset.LocalDateTime:M/d HH:mm} 重置（约 {(int)left.TotalHours} 小时 {left.Minutes} 分钟后）";
    }

    internal static string Weekly(QuotaSnapshot snapshot, DateTimeOffset now)
    {
        if (snapshot.Latest is not { } last || snapshot.Status(now) == QuotaStatus.Expired) return "等待有效周额度记录";
        string label = Describe(last, now);
        if (snapshot.Status(now) != QuotaStatus.Ready || last.Remaining <= 0 || snapshot.Loading) return label;
        // Use only recent samples in the same uninterrupted period. Avoid extrapolating
        // from one burst or through a reset, missing data or a recovery.
        int n = 0;
        var next = last;
        foreach (var p in snapshot.Points.Reverse().Skip(1))
        {
            if (last.Time - p.Time > TimeSpan.FromHours(24) || next.Time - p.Time > TimeSpan.FromHours(2) ||
                next.ChangeFrom(p) != QuotaChange.None || next.Used < p.Used) break;
            next = p;
            n++;
        }
        double hours = (last.Time - next.Time).TotalHours;
        if (n < 4 || hours < 2 || last.Used - next.Used < 2) return label;
        double estimate = hours * (double)(last.Remaining / (last.Used - next.Used));
        if (estimate > 168 || last.Reset is not { } reset || now.AddHours(estimate) >= reset) return label;
        return label + $"\n按过去 {hours:0.#} 小时平均用量估算，约还能使用 {estimate:0.#} 小时";
    }

    internal static string Daily(TokenDay[] days)
    {
        if (days.Length < 2) return "点击 Token 查看日均和昨日对比";
        var complete = days[..^1].Where(x => x.Records > 0).ToArray();
        var today = days[^1];
        var previous = days[^2];
        string avg = complete.Length == 0 ? "暂无完整日期" : $"有记录的 {complete.Length} 天日均 {complete.Average(x => (double)x.Total):N0}（不含今天）";
        return avg + (previous.Total > 0 && today.Records > 0 ?
            $"\n今天截至目前 {today.Total:N0}，较昨天全天 {(today.Total / (double)previous.Total - 1):+0.#%;-0.#%;0%}" : "");
    }
}

internal sealed partial class SettingsWindow
{
    private static void AddQuotaSummary(StackPanel page)
    {
        if (App.Config.PresentationPrivacy || TodoReminder.Locked || App.Config.HideCodexQuota)
        { page.Children.Add(Note("额度显示已关闭或隐私保护已启用。")); return; }
        var widget = new CodexQuotaWidget();
        var summary = Note("");
        widget.SummaryChanged += (snapshot, now) => summary.Text =
            QuotaSummary.Weekly(snapshot, now) + "\n" + QuotaSummary.Daily(snapshot.Days);
        page.Children.Add(Heading("本机 Codex 用量"));
        page.Children.Add(Card(widget));
        page.Children.Add(summary);
        page.Children.Add(Note("刷新只检查本地记录，不请求服务端。估算仅供参考，不包含其他设备。"));
        widget.SetExpanded(true);
        var projects = Note("");
        System.Threading.CancellationTokenSource? request = null;
        async void Report()
        {
            if (request != null || TodoReminder.Locked || App.Config.PresentationPrivacy || App.Config.HideCodexQuota) return;
            using var current = request = new System.Threading.CancellationTokenSource();
            projects.Text = "正在汇总…";
            try
            {
                var result = await CodexQuotaReader.Shared.ProjectsAsync(DateTimeOffset.UtcNow, current.Token);
                if (!current.IsCancellationRequested && !TodoReminder.Locked && !App.Config.PresentationPrivacy && !App.Config.HideCodexQuota)
                    projects.Text = result;
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { Config.Log("Project totals: " + e.GetType().Name); projects.Text = "项目统计暂不可用"; }
            finally { current.Cancel(); request = null; }
        }
        page.Unloaded += (_, _) => { request?.Cancel(); projects.Text = ""; };
        page.Children.Add(Heading("项目用量"));
        page.Children.Add(Card(Row("近 7 天 Token", "点击后按会话初始工作目录的末级名称汇总。同名目录会合并，项目名不写入索引。", Buttons(("按项目统计", Report)))));
        page.Children.Add(projects);
    }
    internal static void RefreshTasksPrivacy()
    {
        if (_open?._current == "任务中心") _open.Reload();
    }
}
