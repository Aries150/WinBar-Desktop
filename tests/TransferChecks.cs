using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace WinBar.Tests;

internal static class TransferChecks
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Transfer: " + message);
    }

    internal static void Run()
    {
        var now = DateTimeOffset.UtcNow;
        BaiduTransfers(now);
        ExplorerAndDrives(now);
        Check(LiveActivity.Identify(@"D:\Client\module\BrowserEngine\BaiduNetdiskUnite.exe") == LiveSource.Baidu &&
            LiveActivity.Identify("BaiduNetdiskHost.exe") == LiveSource.Baidu &&
            LiveActivity.Identify("IDMan.exe") == LiveSource.IDM, "actual client executables");
        using var watcher = new DownloadActivity([]);
        const DownloadActivity.Folder idm = DownloadActivity.Folder.IDM;
        const DownloadActivity.Folder baidu = DownloadActivity.Folder.Baidu;
        // Chromium hands a request to IDM. A cancelled .crdownload must not
        // show a success or turn the pieces in DwnlData into more activities.
        watcher.Notice(DownloadActivity.Folder.Chrome, "a.crdownload", WatcherChangeTypes.Created, now);
        watcher.Notice(DownloadActivity.Folder.Chrome, "a.crdownload", WatcherChangeTypes.Deleted, now);
        watcher.Notice(idm, "seg/a.crdownload", WatcherChangeTypes.Created, now);
        watcher.Notice(idm, "seg/a_2.part", WatcherChangeTypes.Changed, now);
        watcher.Notice(idm, "seg/a.ini", WatcherChangeTypes.Changed, now);
        var files = watcher.Read(now, false);
        Check(files is [{ Source: LiveSource.IDM, FileSignal: true, Count: 1, Percent: null }],
            "Chrome handoff counted twice or inferred progress.");
        watcher.Notice(baidu, "b.baidunetdisk.downloading", WatcherChangeTypes.Created, now);
        var two = watcher.Read(now, false);
        Check(two.Length == 2 && two.Any(r => r.Source == LiveSource.Baidu), "two simultaneous clients");
        watcher.Notice(baidu, "b.baidunetdisk.downloading", WatcherChangeTypes.Deleted, now);
        Check(watcher.Read(now, false) is [{ Source: LiveSource.IDM }], "cancelled Baidu download showed success");
        Check(watcher.Read(now.AddSeconds(16), false).Length == 0, "orphan segments stuck on screen");
        Check(LiveActivity.FromWindow(LiveSource.Baidu, 2, 100, "上传进度 100%", now) == null, "upload became a download");
        Check(LiveActivity.FromWindow(LiveSource.Chrome, 1, 0, "下载 85%", now)?.Percent == null,
            "a browser page title was treated as progress");
        Check(LiveActivity.FromWindow(LiveSource.IDM, 1, 0, "77% sample.zip", now)?.Percent == 77 &&
            LiveActivity.FromWindow(LiveSource.IDM, 2, 0, "77% sample.zip", now)?.Percent == 77 &&
            LiveActivity.FromWindow(LiveSource.IDM, 2, 81, "77% sample.zip", now)?.Percent == 81,
            "manager caption fallback must respect numeric taskbar progress");
        foreach ((int flags, int value, LivePhase phase) in new[]
        {
            (1, 0, LivePhase.Running), (8, 0, LivePhase.Paused), (4, 0, LivePhase.Error), (2, 100, LivePhase.Complete)
        })
        {
            var state = new[]
            {
                LiveActivity.FromWindow(LiveSource.IDM, flags, value, "77% sample.zip", now)!,
                LiveActivity.FromWindow(LiveSource.Baidu, flags, value, "下载 43% · 百度网盘", now)!
            };
            Check(state.All(r => r.Phase == phase) && state[0].Percent == (value == 100 ? 100 : 77) &&
                state[1].Percent == (value == 100 ? 100 : 43), "incorrect percent, pause or completion");
            if (phase != LivePhase.Complete)
            {
                var combined = LiveActivity.Combine(two.Concat(state), now);
                Check(combined.Length == 2 && combined.All(s => !s.FileSignal && s.Phase == phase),
                    "folder activity obscured reported transfer state");
            }
            Display(state, now, "transfers-" + phase);
        }
        Check(LiveActivity.FromWindow(LiveSource.IDM, 8, 0, "100% sample.zip", now)?.Phase == LivePhase.Paused &&
              LiveActivity.FromWindow(LiveSource.Baidu, 4, 0, "下载 100%", now)?.Phase == LivePhase.Error &&
              LiveActivity.FromWindow(LiveSource.IDM, 0, 0, "100% sample.zip", now)?.Phase == LivePhase.Complete,
            "paused or failed manager should not report success");
    }

    private static void BaiduTransfers(DateTimeOffset now)
    {
        const DownloadActivity.Folder extra = DownloadActivity.Folder.General;
        const string suffix = ".baiduyun.p.downloading";
        Check(DownloadActivity.Identify("a.csv" + suffix, extra) == LiveSource.Baidu &&
            DownloadActivity.Identify("b.csv.BAIDUNETDISK.P.DOWNLOADING", DownloadActivity.Folder.Chrome) == LiveSource.Baidu &&
            DownloadActivity.Identify("a.csv.downloading", extra) == null &&
            DownloadActivity.Identify("a.csv.p.downloading", extra) == null &&
            DownloadActivity.Identify("a.csv" + suffix + ".bak", extra) == null &&
            DownloadActivity.Identify("a.csv" + suffix, DownloadActivity.Folder.IDM) == LiveSource.IDM,
            "Baidu Unite signature must be recognized in custom folders only with a reliable suffix");

        var root = Directory.CreateDirectory(Path.Combine(Config.Dir, "extra downloads")).FullName;
        var file = Path.Combine(root, "样本 1.csv");
        var temp = file + suffix;
        using var watcher = new DownloadActivity([]);
        watcher.WatchFolders(new() { [root] = extra });
        File.WriteAllText(temp, "test");
        Check(SpinWait.SpinUntil(() => watcher.Read(now, false).Any(x => x is
            { Source: LiveSource.Baidu, Phase: LivePhase.Running, FileSignal: true, Percent: null }), 3000),
            "Baidu Unite did not start in a configured directory");
        var active = watcher.Read(now, false).Single(x => x.Source == LiveSource.Baidu);
        var chat = new LiveActivity(LiveSource.Codex, LivePhase.Running, now, now.AddMinutes(-1), ThreadId: "c");
        var rows = LiveActivity.Combine([chat, active], now);
        Check(rows[0] == active && IslandAlerts.Started(rows, [chat], now) == active &&
            IslandAlerts.StartingActivity(rows, active.Key) == active &&
            IslandAlerts.Started(rows, rows, now.AddSeconds(1)) == null,
            "a new transfer must get a single cue next to a running conversation");
        foreach (var phase in new[] { LivePhase.Waiting, LivePhase.Complete, LivePhase.Error })
            Check(IslandAlerts.StartingActivity([chat with { Phase = phase }, active], active.Key) == null,
                "a new transfer obscured a priority notice");
        File.Move(temp, file);
        Check(SpinWait.SpinUntil(() => watcher.Read(DateTimeOffset.UtcNow, false)
            .Any(x => x is { Source: LiveSource.Baidu, Phase: LivePhase.Complete }), 3000),
            "Baidu final rename did not reach the island");

        using var canceled = new DownloadActivity([]);
        canceled.Notice(extra, temp, WatcherChangeTypes.Created, now);
        canceled.Notice(extra, file + ".cancelled", WatcherChangeTypes.Renamed, now, temp);
        File.WriteAllText(file + ".cancelled", "cancelled");
        Check(canceled.Read(now, false).Length == 0, "unrelated rename announced Baidu completion");
        canceled.Notice(extra, temp, WatcherChangeTypes.Created, now);
        canceled.Notice(extra, temp, WatcherChangeTypes.Deleted, now);
        Check(canceled.Read(now, false).Length == 0, "user cancellation announced Baidu completion");
    }

    // Opt-in local check. Capture only source, state and the resulting island UI.
    internal static void Observe(int seconds)
    {
        bool explorer = Environment.GetEnvironmentVariable("WINBAR_TEST_EXPLORER") == "1";
        var config = new Config { IslandCodex = false, IslandDownloads = !explorer, IslandDrives = false,
            IslandFileOperations = explorer, IslandAccessories = false, IslandPower = false };
        if (Environment.GetEnvironmentVariable("WINBAR_TEST_TRANSFER_FOLDER") is { Length: > 0 } path)
        {
            Check(DownloadActivity.LocalFolder(path), "invalid extra download folder");
            config.DownloadFolders.Add(path);
        }
        using var feed = new ActivityFeed(config, DateTimeOffset.UtcNow);
        var timer = Stopwatch.StartNew();
        string? previous = null;
        int eventId = 0;
        do
        {
            var now = DateTimeOffset.UtcNow;
            feed.RefreshAsync(now).GetAwaiter().GetResult();
            var rows = feed.Collect(now, []);
            var key = string.Join(", ", rows.Select(r => $"{r.Source} {r.Phase} {r.Status} x{r.Count}"));
            if (key != previous)
            {
                Console.WriteLine($"{timer.Elapsed.TotalSeconds:F2}s   {(key.Length > 0 ? key : "idle")}");
                if (rows.Length > 0 && eventId < 32)
                    Display(rows, now, $"local-{++eventId}-{rows[0].Source}-{rows[0].Phase}");
                previous = key;
            }
            Thread.Sleep(250);
        }
        while (timer.Elapsed < TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 120)));
    }

    private static void ExplorerAndDrives(DateTimeOffset now)
    {
        const string explorer = @"C:\Windows\explorer.exe";
        const LiveSource op = LiveSource.Explorer;
        Check(LiveActivity.Identify(explorer, "OperationStatusWindow") == op &&
            LiveActivity.Identify(explorer) == null &&
            LiveActivity.Identify(explorer, "CabinetWClass") == null &&
            LiveActivity.Identify("dotnet.exe", "OperationStatusWindow") == op &&
            LiveActivity.Identify("other.exe", "OtherStatusWindow") == null,
            "ordinary Explorer windows must not become transfers");
        var copy = LiveActivity.FromWindow(op, 2, 63, "已完成 61% · 私密文件名", now)!;
        Check(copy.Percent == 63 && !copy.ToString().Contains("私密文件名") && copy.Caption == "文件操作" &&
            LiveActivity.FromWindow(op, 0, 0, "已完成 42%", now)?.Percent == 42 &&
            LiveActivity.FromWindow(op, 0, 0, "45% complete", now)?.Percent == 45 &&
            LiveActivity.FromWindow(op, 0, 0, "45% discount", now) == null &&
            LiveActivity.FromWindow(op, 8, 57, null, now)?.Phase == LivePhase.Paused &&
            LiveActivity.FromWindow(op, 4, 100, null, now)?.Phase == LivePhase.Error &&
            LiveActivity.FromWindow(op, 2, 100, null, now)?.Phase == LivePhase.Complete &&
            LiveActivity.FromWindow(op, 0, 0, null, now) == null, "Explorer progress and cancellation");
        Check(LiveActivity.FromWindow(LiveSource.Drive, 2, 100, null, now) == null,
            "device synthesized from a window");
        var fallback = new FileOperationActivity();
        Check(fallback.Update(copy, 1, now) == copy && fallback.Update(null, 0, now.AddSeconds(1)) == null,
            "a disappearing copy dialog reported completion");
        var finished = LiveActivity.FromWindow(op, 0, 0, "已完成 100%", now)!;
        Check(fallback.Update(finished, 2, now) == finished &&
            fallback.Update(finished with { Updated = now.AddSeconds(1) }, 2, now.AddSeconds(1)) == finished &&
            fallback.Update(null, 0, now.AddSeconds(2)) == finished &&
            fallback.Update(null, 0, now.AddSeconds(10)) == null, "short completion or repeated dialog");
        Check(fallback.Update(copy, 3, now.AddSeconds(12)) == copy, "new copy hidden by earlier completion");
        var detector = new DriveActivity();
        var system = new DriveActivity.Disk('C');
        var drive = new DriveActivity.Disk('G', 42L << 30, 128L << 30);
        var second = new DriveActivity.Disk('H', 1L << 29, 1L << 40);
        Check(detector.Compare([system], now).Length == 0, "startup announced existing drives");
        var changes = detector.Compare([system, drive, drive, second, new('!')], now);
        Check(changes.Length == 2 && changes[0].Detail == "可用 42 GB · 共 128 GB" &&
            changes[1].Detail == "可用 512 MB · 共 1 TB" &&
            LiveActivity.Combine(changes, now).Length == 2 &&
            detector.Compare([second, system, drive], now).Length == 0, "duplicate or multi-volume arrival");
        var connected = changes[0];
        Check(connected.Phase == LivePhase.Connected && ActivityTarget.DrivePath(connected) == @"G:\" &&
            ActivityTarget.DrivePath(connected with { DriveLetter = '\\' }) == null &&
            ActivityTarget.DrivePath(connected with { Source = LiveSource.Codex }) == null,
            "unsafe connected disk target");
        var removed = detector.Compare([system, second], now.AddSeconds(1)).Single();
        Check(removed is { Phase: LivePhase.Disconnected, DriveLetter: 'G' } && !ActivityTarget.CanOpen(removed) &&
            ActivityTarget.DrivePath(removed) == null, "a disconnected disk could still be opened");
        int reads = 0;
        DriveActivity.Disk[] snapshot = [system];
        var config = new Config { IslandCodex = false, IslandDownloads = false, IslandFileOperations = false,
            IslandAccessories = false, IslandPower = false, IslandDrives = true };
        using var feed = new ActivityFeed(config, now, () => { reads++; return snapshot; });
        LiveActivity[] Poll(int second, bool allow = true)
        {
            DateTimeOffset tick = now.AddSeconds(second);
            System.Threading.Tasks.Task.Run(() => feed.RefreshAsync(tick)).GetAwaiter().GetResult();
            return feed.Collect(tick, [], allow);
        }
        Check(Poll(0).Length == 0 && Poll(30).Length == 0 && reads == 1, "drive scan on idle tick");
        snapshot = [system, drive];
        feed.DrivesChanged(now.AddSeconds(30));
        feed.DrivesChanged(now.AddSeconds(30));
        Check(Poll(31) is [{ Phase: LivePhase.Connected, DriveLetter: 'G' }] &&
            Poll(37).Length == 0 && reads == 2, "duplicate broadcasts or drive notice expiry");
        snapshot = [system];
        feed.DrivesChanged(now.AddSeconds(37));
        Check(Poll(38, false).Length == 0 && Poll(39).Length == 0 && reads == 3, "suppressed removal replayed");
        snapshot = [system, drive];
        feed.DrivesChanged(now.AddSeconds(40));
        var attached = Poll(41).Single();
        Check(feed.Collect(now.AddSeconds(63), [], holdDrives: true).Single() == attached,
            "drive disappeared while choosing an action");
        var sent = feed.DriveResult(attached, true, now.AddSeconds(63));
        Check(sent?.Status == "已发送" && Poll(65).Single() == sent && Poll(69).Length == 0,
            "drive feedback missing or stuck");
        var folderCommand = Launchpad.ExplorerFolderCommand(@"C:\演示 文件夹\");
        Check(folderCommand.FileName == Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe")
            && !folderCommand.UseShellExecute && folderCommand.ArgumentList.Single() == @"C:\演示 文件夹\",
            "Explorer fallback must preserve spaces, Unicode and the trailing separator");
        string? requested = null;
        bool Capture(string path) { requested = path; return true; }
        char local = Path.GetPathRoot(Config.Dir)![0];
        Check(!ActivityTarget.OpenDrive(removed, Capture) && requested == null &&
            ActivityTarget.OpenDrive(connected with { DriveLetter = local }, Capture) && requested == $@"{local}:\",
            "drive manager dispatch");
        if (Environment.GetEnvironmentVariable("WINBAR_TEST_DISK") is [char letter])
        {
            Check(ActivityTarget.OpenDrive(connected with { DriveLetter = letter }, Capture) && requested == $@"{letter}:\",
                "connected disk dispatch");
            Console.WriteLine($"PASS  disk {letter}: validated (launch intercepted)");
        }
        var alerts = new IslandAlerts(now);
        Check(alerts.Next([connected, copy], now, true) == connected &&
            alerts.Next([removed], now.AddSeconds(1), true) == removed, "stale mount reminder");
        var question = new LiveActivity(LiveSource.Codex, LivePhase.Waiting, now.AddSeconds(2),
            ThreadId: "active", QuestionAt: now.AddSeconds(2));
        Check(alerts.Next([question, removed], now.AddSeconds(2), true) == question, "drive blocked input");
        alerts.Reset(now);
        Check(alerts.Next([connected], now, false) == null && alerts.Next([connected], now.AddSeconds(1), true) == null,
            "replayed a muted drive notice");
        using var watcher = new DownloadActivity([@"G:\Downloads"]);
        watcher.Notice(DownloadActivity.Folder.General, @"G:\Downloads\sample.baiduyun.p.downloading",
            WatcherChangeTypes.Created, now);
        watcher.Notice(DownloadActivity.Folder.General, @"F:\Downloads\sample.baiduyun.p.downloading",
            WatcherChangeTypes.Created, now);
        watcher.DrivesChanged([removed]);
        Check(watcher.Read(now, false) is [{ Source: LiveSource.Baidu, Count: 1, Phase: LivePhase.Running }],
            "unplug left stale work or cleared another disk");
        Display([connected, copy], now, "disk-connected");
        Display([removed], now.AddSeconds(1), "disk-removed");
        Display([copy, connected], now, "explorer-copy");
        Display([copy with { Phase = LivePhase.Paused }], now, "explorer-paused");
    }

    internal static void Display(LiveActivity[] rows, DateTimeOffset now, string name)
    {
        var compact = new ActivityCapsule();
        var sheet = new ActivitySheet();
        compact.Render(rows, now, animate: false);
        sheet.Render(rows, now, _ => false);
        var root = new StackPanel
        {
            Width = sheet.Width, Children = { compact, new Border { Height = 9 }, sheet }
        };
        BarViewChecks.Layout(root);
        var buttons = (StackPanel)((ScrollViewer)sheet.Child).Content;
        if (buttons.Children.Count != rows.Length ||
            !AutomationProperties.GetName(compact).Contains(rows[0].Status))
            throw new InvalidOperationException("Transfer did not reach the capsule and detail rows.");
        for (int i = 0; i < rows.Length; i++)
        {
            string label = AutomationProperties.GetName(buttons.Children[i]);
            if (!label.Contains(rows[i].Name) || !label.Contains(rows[i].Status))
                throw new InvalidOperationException("Incorrect app or transfer phase on island.");
        }
        BarViewChecks.Save(root, name);
    }
}
