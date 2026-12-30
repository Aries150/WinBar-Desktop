using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace WinBar;

internal sealed partial class SettingsWindow
{
    private UIElement DiagnosticsPage()
    {
        var page = Page();
        var cfg = App.Config;
        void Restart() => ((App)Application.Current).Restart();
        void Recover()
        {
            if (MessageBox.Show(this, "仅在主文件缺失或损坏时恢复备份，保留损坏文件并重启。继续吗？",
                "恢复配置", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
            if (cfg.RestoreBackup()) Restart();
            else MessageBox.Show(this, "没有替换配置。主文件可能已可读，或文件仍被占用，请重启重读。");
        }
        page.Children.Add(Card(Row("配置", cfg.ReadOnlyReason ?? cfg.SaveError ?? "正常",
            Buttons(("重启重读", Restart), ("恢复备份", cfg.BackupAvailable ? Recover : null)))));
        if (cfg.ReadOnlyReason != null) page.Children.Add(Note("当前设置更改不会保存。解除占用后请选择重启重读。"));
        else if (cfg.SaveError != null) page.Children.Add(Buttons(("重试保存", () => { cfg.Save(); Reload(); })));
        if (App.SafeMode) page.Children.Add(Note("安全启动中。本次跳过壁纸和桌面组件，普通重启可恢复。"));
        var stats = Note("");
        void OpenLog()
        {
            try { Process.Start(new ProcessStartInfo(Config.LogPath) { UseShellExecute = true }); }
            catch (Exception ex) { MessageBox.Show(this, "无法打开日志：" + ex.Message, "WinBar"); }
        }
        page.Children.Add(Card(Row("本机性能", "仅在本页打开时采样", Buttons(("查看日志", OpenLog)))));
        page.Children.Add(stats);
        page.Children.Add(Heading("最近 60 秒"));
        var costs = Note("");
        page.Children.Add(costs);
        page.Children.Add(Note("耗时为墙钟时间，灵动岛包含后台读取等待。次数和耗时不能直接换算成 CPU 占用。"));
        page.Children.Add(Card(Row("本次节能", "降低远离边缘时的鼠标采样和 Dock 兜底检查频率。退出后恢复。", Switch(RuntimeStats.Economy, on => RuntimeStats.Economy = on))));
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        TimeSpan? previous = null;
        long last = 0;
        void Update()
        {
            using var p = Process.GetCurrentProcess();
            var now = Environment.TickCount64;
            var time = p.TotalProcessorTime;
            string cpu = previous is { } before && now > last
                ? $"{100 * (time - before).TotalMilliseconds / (now - last) / Environment.ProcessorCount:F2}%" : "采样中";
            last = now;
            previous = time;
            double hits = 100d * IconHelper.CacheHits / Math.Max(1, IconHelper.CacheChecks);
            costs.Text = string.Join("\n", RuntimeStats.Pointer.Summary("鼠标"), RuntimeStats.Dock.Summary("Dock"),
                RuntimeStats.Island.Summary("灵动岛"), RuntimeStats.Search.Summary("启动台"),
                $"本次运行 · 图标命中 {hits:0.#}% · Dock 按钮复用 {SideBar.ButtonsReused} / 新建 {SideBar.ButtonsMade}",
                App.TopBar?.FeedStats ?? "顶栏未运行",
                $"最近额度读取 {CodexQuotaReader.Shared.BytesRead / 1048576d:F1} MiB · 索引命中 {CodexQuotaReader.Shared.CacheHits}");
            string search = Launchpad.LastSearch is { } q
                ? $"本地 {q.LocalMs:F0} ms     全盘{(q.Responded ? "完成" : "未响应")} {q.TotalMs:F0} ms     其中排序 {q.SortMs:F1} ms"
                : "尚无搜索样本";
            stats.Text = $"CPU（整机） {cpu}     工作集 {p.WorkingSet64 / 1048576} MiB     私有提交 {p.PrivateMemorySize64 / 1048576} MiB\n" +
                $"图标缓存 {IconHelper.CachedBytes / 1048576.0:F1} MiB     托管 {GC.GetTotalMemory(false) / 1048576} MiB     句柄 {p.HandleCount}     线程 {p.Threads.Count}\n" +
                $"桌面分组  {(DesktopFences.Ready ? "运行中" : DesktopFences.Failed ? "已回退至系统桌面" : "未显示")}     快捷键  {Hotkeys.Status}\n" +
                $"壁纸  {App.Wallpaper.State}\n最近搜索（含等待）  {search}\n" +
                $"Google  {GoogleAgenda.Status}     待同步修改 {GoogleAgenda.PendingChanges}";
        }
        Update();
        timer.Tick += (_, _) => Update();
        stats.Loaded += (_, _) => timer.Start();
        stats.Unloaded += (_, _) => timer.Stop();
        page.Children.Add(Card(Row("Google 日历与待办", "查看同步时间、核对队列或手动重试",
            Buttons(("同步设置", () => Select("Google 日历"))))));
        if (DesktopFences.Failed) page.Children.Add(Buttons(("重试桌面分组", () => { DesktopFences.Start(); Reload(); })));
        page.Children.Add(Card(Row("恢复 Windows 桌面", "正常退出 WinBar，恢复任务栏和桌面图标",
            Buttons(("退出", () => ((App)Application.Current).ExitWinBar())))));
        return page;
    }
}
