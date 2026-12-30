using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace WinBar;

internal enum LiveSource { Codex, IDM, Baidu, Chrome, Edge, Browser, Explorer, Drive, Training, Headphones, DualSense, Xbox, Power }
internal enum LivePhase { Running, Waiting, Attention, Paused, Error, Complete, Stopped, Stale, Connected, Disconnected }

// A counted stage (train, validation, feature extraction...) or one epoch.
// Reaching Total ends this slice only. The job still needs a completion event.
internal readonly record struct TrainingProgress(int Epoch, int Done, int Total, string? Stage = null)
{
    internal static TrainingProgress? Create(long epoch, long done, long total, string? stage = null) =>
        epoch is >= 0 and <= int.MaxValue && total is > 0 and <= int.MaxValue && done >= 0 && done <= total
            ? new((int)epoch, (int)done, (int)total, stage) : null;
    internal double Fraction => (double)Done / Total;
    internal int Percent => (int)(100L * Done / Total);
    internal string PercentText => Done == Total ? "100%" :
        Math.Min(99.9, Fraction * 100).ToString("0.#", CultureInfo.InvariantCulture) + "%";
    internal string Label => Stage == null ? $"{Done}/{Total} 步" : $"{Stage} {Done}/{Total}";
    internal string CompactLabel => Stage != null && (Stage.Length > 3 || Total > 9999) ? Stage : Label;
}

internal sealed record LiveActivity(LiveSource Source, LivePhase Phase, DateTimeOffset Updated,
    DateTimeOffset? Started = null, int? Percent = null, string? Detail = null, int Count = 1, bool FileSignal = false,
    string? ThreadId = null, string? Title = null, DateTimeOffset? QuestionAt = null, char? DriveLetter = null,
    string? InstanceId = null, string? Indicator = null)
{
    internal TrainingLocation? Location { get; init; }
    internal bool TrainingProbe { get; init; }
    internal TrainingProgress? Progress { get; init; }
    internal string? ReportId { get; init; }
    internal bool ExpectsSteps { get; init; }
    internal string DisplayStatus => Progress is { } p ? $"{Status} · {p.PercentText}" : Status;
    internal string? Insight { get; init; }
    internal string? CompactTitle { get; init; }
    internal bool BatteryCharging { get; init; }
    internal (LiveSource Source, string? Thread) Key => (Source, Source == LiveSource.Drive ? DriveLetter?.ToString() : InstanceId ?? ThreadId);
    internal bool Brief => Phase is LivePhase.Connected or LivePhase.Disconnected;
    internal string Caption => Source == LiveSource.Codex ? Title ?? (ThreadId is { Length: >= 6 } id
        ? "对话 · " + id[^6..] : "新对话") : Source switch
    {
        LiveSource.Baidu => "网盘下载",
        LiveSource.Browser => "浏览器下载",
        LiveSource.Explorer => "文件操作",
        LiveSource.Drive => $"磁盘 {DriveLetter}:",
        LiveSource.Training or LiveSource.Power or LiveSource.Headphones or LiveSource.DualSense or LiveSource.Xbox => Title ?? Name,
        _ => "文件下载"
    };
    internal DateTimeOffset? AlertTime => Phase is LivePhase.Waiting or LivePhase.Attention ? QuestionAt ?? Updated :
        Phase == LivePhase.Complete || Brief || Source == LiveSource.Drive && Phase == LivePhase.Error ||
        Source == LiveSource.Training && Phase is LivePhase.Error or LivePhase.Stopped
            ? Updated : null;
    internal string Name => Source switch
    {
        LiveSource.Codex => "Codex",
        LiveSource.IDM => "IDM",
        LiveSource.Baidu => "百度网盘",
        LiveSource.Chrome => "Chrome",
        LiveSource.Edge => "Edge",
        LiveSource.Explorer => "资源管理器",
        LiveSource.Drive => "磁盘",
        LiveSource.Training => "模型训练",
        LiveSource.Headphones => "蓝牙耳机",
        LiveSource.DualSense => "DualSense",
        LiveSource.Xbox => "Xbox 手柄",
        LiveSource.Power => "电池",
        _ => "浏览器"
    };
    internal bool Ended => Phase is LivePhase.Complete or LivePhase.Stopped or LivePhase.Connected or LivePhase.Disconnected;
    internal string Status => Indicator ?? Phase switch
    {
        LivePhase.Complete => "已完成",
        LivePhase.Connected => Source == LiveSource.Drive ? "已接入" : "已连接",
        LivePhase.Disconnected => Source == LiveSource.Drive ? "已移除" : "已断开",
        LivePhase.Waiting => "待回复",
        LivePhase.Attention => "请查看",
        LivePhase.Stopped => "已中断",
        LivePhase.Paused => "已暂停",
        LivePhase.Error => "出错",
        LivePhase.Stale => "等待更新",
        _ when Percent.HasValue => Percent.Value + "%",
        _ when FileSignal => "有活动",
        _ => Source is LiveSource.Codex or LiveSource.Explorer or LiveSource.Training ? "进行中" : "下载中"
    };

    internal string Elapsed(DateTimeOffset now)
    {
        if (Started == null || Started > now) return "";
        var elapsed = (Ended ? Updated : now) - Started.Value;
        if (elapsed < TimeSpan.Zero) return "";
        return elapsed.TotalHours >= 1 ? $"{(int)elapsed.TotalHours}时{elapsed.Minutes}分" :
               elapsed.TotalMinutes >= 1 ? $"{(int)elapsed.TotalMinutes}分{elapsed.Seconds:00}秒" : $"{elapsed.Seconds}秒";
    }

    // The Windows shell creates operation dialogs in the process that started
    // the copy. They can belong to Explorer, a backup tool, or another client.
    internal const string OperationClass = "OperationStatusWindow";
    internal static LiveSource? Identify(string? path, string? windowClass = null) =>
        windowClass == OperationClass ? LiveSource.Explorer : Path.GetFileNameWithoutExtension(path)?.ToLowerInvariant() switch
    {
        "codex" or "chatgpt" => LiveSource.Codex,
        "idman" => LiveSource.IDM,
        "baidunetdisk" or "baiduyunguanjia" or "baidunetdiskhost" or "baidunetdiskunite" => LiveSource.Baidu,
        "chrome" => LiveSource.Chrome,
        "msedge" => LiveSource.Edge,
        _ => null
    };

    // Only dedicated transfer captions may supplement shell progress. Never
    // inspect an ordinary browser tab or a file browser's folder title.
    private static readonly Regex Percentage = new(@"(?:^|[^\d.])(\d{1,3}(?:[.,]\d{1,3})?)\s*[%％]",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(30));

    internal static LiveActivity? FromWindow(LiveSource source, int flags, int value, string? title, DateTimeOffset now)
    {
        if (source is not (LiveSource.IDM or LiveSource.Baidu or LiveSource.Chrome or LiveSource.Edge or LiveSource.Browser or LiveSource.Explorer))
            return null;
        // A shell "busy" flag can coexist with a precise transfer caption.
        if (source is not (LiveSource.IDM or LiveSource.Baidu or LiveSource.Explorer)) title = null;
        if (title != null) title = title[..Math.Min(384, title.Length)].TrimStart();
        bool Has(string s) => title?.Contains(s, StringComparison.OrdinalIgnoreCase) == true;
        if (source != LiveSource.Explorer && (Has("上传") || Has("upload"))) return null;
        string progress = source == LiveSource.Explorer ? "资源管理器报告的进度" : "应用报告的进度";
        LivePhase phase = LivePhase.Running;
        if (flags != 0)
        {
            phase = SideBar.ResolveStatus(flags, false, false) switch
            {
                SideBar.Status.Error => LivePhase.Error,
                SideBar.Status.Paused => LivePhase.Paused,
                _ when flags == 2 && value == 100 => LivePhase.Complete,
                _ => LivePhase.Running
            };
            if ((flags & 1) == 0 && value is > 0 and <= 100)
                return new(source, phase, now, Percent: value, Detail: progress);
        }
        if (!string.IsNullOrEmpty(title) && Percentage.Match(title) is { Success: true } match &&
            (source == LiveSource.Explorer ? Has("完成") || Has("complete") || Has("暂停") || Has("paused") :
                Has("下载") || Has("download") || Has("/s") || source == LiveSource.IDM && match.Index == 0) &&
            double.TryParse(match.Groups[1].Value.Replace(',', '.'), NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var pct) && pct <= 100)
        {
            if (phase == LivePhase.Running)
                phase = Has("失败") || Has("error") ? LivePhase.Error :
                    Has("暂停") || Has("paused") ? LivePhase.Paused :
                    pct == 100 ? LivePhase.Complete : LivePhase.Running;
            return new(source, phase, now, Percent: (int)pct,
                Detail: source == LiveSource.Explorer ? progress : "下载窗口报告的进度");
        }
        return flags == 0 ? null : new(source, phase, now, Detail: progress);
    }

    // A browser may repeat its aggregate progress on every window. Never add up
    // percentages, or count those repeated reports as independent downloads.
    internal static LiveActivity[] Combine(IEnumerable<LiveActivity> items, DateTimeOffset now)
    {
        static int Priority(LiveActivity x) => x.Phase switch
        {
            LivePhase.Waiting or LivePhase.Attention => 0, LivePhase.Error => 1, LivePhase.Complete => 2, LivePhase.Running => 3,
            LivePhase.Connected or LivePhase.Disconnected => 3,
            LivePhase.Paused => 4, LivePhase.Stale => 5, _ => 6
        };
        var rows = new List<LiveActivity>();
        // The feed owns drive expiry so that a row held under the pointer
        // survives the generic ten-second completion timeout.
        foreach (var group in items.Where(x => x.Source == LiveSource.Drive || !x.Ended || now - x.Updated < TimeSpan.FromSeconds(10)).GroupBy(x => x.Key))
        {
            if (group.Key.Source is LiveSource.Codex or LiveSource.Training)
            {
                // A process can own many windows and conversations. Preserve a
                // distinct identity even when two threads have the same title.
                rows.Add(group.MaxBy(x => x.Updated)!);
                continue;
            }
            var live = group.Where(x => !x.Ended).OrderBy(x => x.FileSignal).ThenBy(Priority).ThenByDescending(x => x.Percent.HasValue)
                .ThenByDescending(x => x.Updated).ToArray();
            if (live.Length > 0)
            {
                var top = live[0];
                rows.Add(top with { Count = live.Max(x => x.Count) });
            }
            else if (group.MaxBy(x => x.Updated) is { } ended) rows.Add(ended);
        }
        return rows.OrderBy(Priority)
            .ThenBy(x => x.Source switch
            {
                LiveSource.Training => 0,
                LiveSource.Explorer or LiveSource.IDM or LiveSource.Chrome or LiveSource.Edge or LiveSource.Baidu or LiveSource.Browser => 1,
                LiveSource.Codex => 2, _ => 3
            })
            .ThenByDescending(x => x.AlertTime ?? (x.Source == LiveSource.Codex ? x.Started : null))
            .ThenBy(x => x.Source).ThenBy(x => x.ThreadId, StringComparer.Ordinal).ToArray();
    }
}
