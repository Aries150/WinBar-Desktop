using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using System.Linq;
using System.Windows;
using static WinBar.LaunchSearch;

namespace WinBar;

internal static class QuickActions
{
    internal static bool IsQuery(string q) => q.Length > 0 && q[0] is '>' or '＞' or '@' or '＠' or '=' or '＝' or '+' or '＋';

    internal static string Hint(string q) => q[0] switch
    {
        '=' or '＝' => "输入算式，例如 =(15+3)*2　回车复制结果",
        '+' or '＋' => "输入本地待办，例如 +明天 提交报告",
        '@' or '＠' => "没有匹配的窗口",
        _ => "没有匹配的命令，输入 > 查看全部"
    };

    internal static (DateOnly Day, string Text) Todo(string text, DateOnly today)
    {
        foreach (var (prefix, days) in new[] { ("今天", 0), ("明天", 1), ("后天", 2) })
            if (text.StartsWith(prefix, StringComparison.Ordinal)) return (today.AddDays(days), text[2..].Trim());
        return (today, text.Trim());
    }

    // Explicit > only. No I/O while typing, no argument strings, no program execution.
    internal static string? NavigationPath(string text)
    {
        if (text.Length >= 2 && text[0] == '"' && text[^1] == '"') text = text[1..^1];
        if (text.Length < 3 || !char.IsAsciiLetter(text[0]) || text[1] != ':' || text[2] is not ('\\' or '/')
            || text.Skip(2).Any(c => char.IsControl(c) || c is ':' or '*' or '?' or '"' or '<' or '>' or '|')) return null;
        try { return Path.GetFullPath(text); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    private static async void Navigate(string path, bool personal = false)
    {
        try
        {
            var kind = await Task.Run(() => Directory.Exists(path) ? 1 : File.Exists(path) ? 2 : 0);
            if (App.Exiting || personal && (TodoReminder.Locked || App.Config.PresentationPrivacy)) return;
            if (kind == 1)
            {
                if (Launchpad.OpenInFileManager(path)) return;
                string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                using var process = Process.Start(new ProcessStartInfo(explorer) { UseShellExecute = false, ArgumentList = { path } });
            }
            else if (kind == 2) Launchpad.RevealInFileManager(path);
            else MessageBox.Show("路径不存在或暂时无法访问。", "WinBar");
        }
        catch (Exception ex) { MessageBox.Show("文件管理器未能打开：" + ex.Message, "WinBar"); }
    }

    internal static List<Item> Results(string q)
    {
        var results = new List<Item>();
        string text = q[1..].Trim();
        void Add(string name, string icon, Action action) =>
            results.Add(new Item(name, "action:" + results.Count, Run: action, Glyph: icon));
        switch (q[0])
        {
            case '@': case '＠':
                return SideBar.Instance?.WindowActions(text).ToList() ?? new();
            case '=': case '＝':
                if (Arithmetic.Evaluate(text) is string value) Add(value, "\uE8EF", () => Clipboard.SetText(value));
                break;
            case '+': case '＋':
                var (day, task) = Todo(text, DateOnly.FromDateTime(DateTime.Today));
                if (task.Length > 0) Add($"本地 {day:MM/dd} · {task}", "\uE73E", () =>
                {
                    if (!TodoStore.Add(task, day, upload: false)) MessageBox.Show("本地待办未能保存，请检查数据目录。", "WinBar");
                });
                break;
            default:
                if (NavigationPath(text) is { } path)
                {
                    Add($"打开位置 · {path}", "\uE8B7", () => Navigate(path));
                    break;
                }
                void Command(string name, string icon, Action run)
                {
                    if (name.Contains(text, StringComparison.OrdinalIgnoreCase) || Pinyin.Matches(name, text, out _)) Add(name, icon, run);
                }
                Command("任务中心 · 活动历史", "\uE8FD", () => SettingsWindow.ShowTasks("全部"));
                Command("模型训练", "\uE9D2", () => SettingsWindow.ShowTasks("训练"));
                Command("下载与文件操作", "\uE896", () => SettingsWindow.ShowTasks("下载"));
                Command("Codex 额度与 Token", "\uE9D2", () => SettingsWindow.ShowTasks("额度"));
                Command("Codex 对话", "\uE8F2", () => SettingsWindow.ShowTasks("Codex"));
                if (!App.Config.PresentationPrivacy && !TodoReminder.Locked)
                    foreach (var (alias, folder) in App.Config.FolderCommands.Take(32))
                        if (folder != null && NavigationPath(folder) is { } location && alias.Length is > 0 and <= 30)
                            Command(alias + " · 文件夹", "\uE8B7", () => Navigate(location, personal: true));
                Command("打开设置", "\uE713", () => SettingsWindow.ShowSettings());
                foreach (var (name,icon) in new[] { ("蓝牙","\uE702"), ("Wi-Fi","\uE701"), ("音量","\uE767"), ("剪贴板","\uE77F") })
                    Command(name, icon, () => App.TopBar?.OpenPanel(name));
                if (App.Wallpaper.IsRunning && !App.Wallpaper.StaticImage)
                    Command(App.Wallpaper.Paused ? "继续壁纸" : "暂停壁纸", "\uE768", App.Wallpaper.TogglePause);
                Command("用户目录 · OneCommander", "\uE8B7", () => Navigate(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
                Command("文档文件夹", "\uE8B7", () => Navigate(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)));
                Command("桌面文件夹", "\uE8B7", () => Navigate(Launchpad.UserDesktop));
                Command("下一张壁纸", "\uE893", WallpaperRotation.Next);
                Command("桌面分组与恢复", "\uE8B7", () => SettingsWindow.ShowSettings("桌面"));
                Command(App.Config.PresentationPrivacy ? "关闭演示保护" : "开启演示保护", "\uE72E",
                    () => SettingsWindow.SetPrivacy(!App.Config.PresentationPrivacy));
                Command("隐私与提醒", "\uE91C", () => SettingsWindow.ShowSettings("隐私与提醒"));
                Command(RuntimeStats.Economy ? "关闭节能" : "本次节能", "\uEBAF", () => RuntimeStats.Economy = !RuntimeStats.Economy);
                Command(App.Config.Quiet ? "结束专注" : "专注勿扰", "\uE708", () =>
                {
                    App.Config.Quiet = !App.Config.Quiet;
                    App.Config.Save();
                    if (App.Config.Quiet) TodoReminder.Silence();
                    App.TopBar?.UpdateIslandVisibility();
                });
                Command("清理缓存 · Codex 统计索引", "\uE74D", async () =>
                {
                    if (MessageBox.Show("清除 WinBar 本地额度索引？不会删除 Codex 会话。", "WinBar", MessageBoxButton.OKCancel) == MessageBoxResult.OK &&
                        !await CodexQuotaReader.Shared.ClearIndexAsync()) MessageBox.Show("索引清除失败。", "WinBar");
                });
                Command("性能诊断", "\uE9D2", () => SettingsWindow.ShowSettings("诊断"));
                Command("Google 同步设置", "\uE787", () => SettingsWindow.ShowSettings("Google 日历"));
                Command("重启 WinBar", "\uE72C", () =>
                {
                    if (MessageBox.Show("确认重启 WinBar？", "WinBar", MessageBoxButton.OKCancel) == MessageBoxResult.OK)
                        ((App)Application.Current).Restart();
                });
                break;
        }
        return results;
    }
}

// Small decimal grammar. Never pass typed input to a shell or general-purpose evaluator.
internal sealed class Arithmetic
{
    private readonly string _s;
    private int _i;
    private Arithmetic(string text) => _s = text.Replace('×','*').Replace('÷','/').Replace('（','(').Replace('）',')');
    private char Next { get { while (_i < _s.Length && char.IsWhiteSpace(_s[_i])) _i++; return _i < _s.Length ? _s[_i] : '\0'; } }
    private bool Take(char c) { if (Next != c) return false; _i++; return true; }
    private decimal Primary()
    {
        if (Take('-')) return -Primary();
        if (Take('+')) return Primary();
        if (Take('(')) { var n = Sum(); if (!Take(')')) throw new FormatException(); return n; }
        _ = Next;
        int start = _i;
        while (_i < _s.Length && (char.IsAsciiDigit(_s[_i]) || _s[_i] == '.')) _i++;
        return decimal.Parse(_s.AsSpan(start, _i - start), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
    }
    private decimal Product()
    {
        var n = Primary();
        while (true)
            if (Take('*')) n *= Primary();
            else if (Take('/')) n /= Primary();
            else return n;
    }
    private decimal Sum()
    {
        var n = Product();
        while (true)
            if (Take('+')) n += Product();
            else if (Take('-')) n -= Product();
            else return n;
    }
    internal static string? Evaluate(string text)
    {
        if (text.Length is 0 or > 256) return null;
        try
        {
            var parser = new Arithmetic(text);
            var n = parser.Sum();
            return parser.Next == '\0' && parser._i == text.Length ? n.ToString("G29", CultureInfo.InvariantCulture) : null;
        }
        catch (Exception ex) when (ex is ArithmeticException or FormatException) { return null; }
    }
}
