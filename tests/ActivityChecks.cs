using System;
using Status = WinBar.SideBar.Status;
using System.Linq;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;

namespace WinBar.Tests;

internal static class ActivityChecks
{
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException("Activities: " + message);
    }

    internal static void Run()
    {
        Check(SideBar.ResolveStatus(4 | 8 | 2, false, false) == Status.Error, "error must win over pause");
        Check(SideBar.ResolveStatus(8 | 1, false, false) == Status.Paused, "paused and indeterminate");
        Check(!SideBar.IsComplete(0, 90, false, false) && !SideBar.IsComplete(8, 100, false, false) &&
            !SideBar.IsComplete(4, 100, false, false) && SideBar.ResolveStatus(0, false, false) == Status.None,
            "cancelled, paused, closed and failed windows are not complete");
        Check(SideBar.IsComplete(2, 100, false, false) && SideBar.IsComplete(0, 0, true, false) &&
            !SideBar.IsComplete(0, 0, true, true) && !SideBar.IsComplete(2, 1, true, false), "confirmed completion only");
        Codex();
        FrozenWriteTime();
        Conversations();
        Alerts();
        Downloads();
        TransferChecks.Run();
        Preview();
        var dir = Directory.CreateDirectory(Path.Combine(Config.Dir, "测试文件夹.2026")).FullName;
        for (int i = 0; i < 16; ++i)
        {
            var file = Path.Combine(dir, $"{i}.txt");
            File.WriteAllText(file, "fixture");
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(i));
        }
        var stack = SideBar.ReadStack(dir);
        Check(SideBar.CanPin(dir) && stack.More && stack.Files.Length == 12 && stack.Files[0].Name == "15.txt"
            && Directory.GetFiles(dir).Length == 16, "non-destructive folder stack");
    }

    internal static void LocalProbe()
    {
        var status = new DesktopStatus();
        var host = new Window
        {
            Content = status, WindowStyle = WindowStyle.None, AllowsTransparency = true, Opacity = 0,
            ShowActivated = false, ShowInTaskbar = false, ResizeMode = ResizeMode.NoResize,
            Width = 344, Height = DesktopStatus.HeaderHeight, Left = -30000, Top = -30000, IsHitTestVisible = false
        };
        try
        {
            host.Show();
            var meter = status.Children.OfType<Grid>().Single().Children.OfType<Button>().Single(b => b.Name == "TrafficButton");
            var clock = status.Children.OfType<Button>().Single();
            var frame = new DispatcherFrame();
            long start = Environment.TickCount64;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            timer.Tick += (_, _) =>
            {
                if (AutomationProperties.GetName(meter).Contains("上传") || Environment.TickCount64 - start > 3500) frame.Continue = false;
            };
            timer.Start();
            Dispatcher.PushFrame(frame);
            timer.Stop();
            Check(AutomationProperties.GetName(meter).Contains("上传") && AutomationProperties.GetName(clock).Contains("周"),
                "status on a live WPF dispatcher without a visible top bar");
            status.SetExpanded(false);
            Check(!meter.IsVisible && !status.NetPopup.IsOpen && clock.IsVisible, "collapsed agenda retains the clock only");
            status.SetExpanded(true);
            Check(meter.IsVisible, "expanded agenda meter");
            Console.WriteLine("Desktop date, traffic and collapse PASS");
        }
        finally { host.Close(); }
        Check(TcpOwners.Read().Length <= 5, "native owner table");
        var adapters = NetworkHistory.Adapters();
        Console.WriteLine($"Active NIC counters {NetworkHistory.Read(adapters).Length}");
        var now = DateTimeOffset.UtcNow;
        using var reader = new CodexActivity(now);
        var rows = reader.Read(now);
        for (int batch = 1; batch < 128 && reader.NeedsRead(now); batch++) rows = reader.Read(now);
        long bytes = reader.BytesRead;
        var live = rows.Count(x => !x.Ended && now - x.Updated < TimeSpan.FromMinutes(5));
        _ = reader.Read(DateTimeOffset.UtcNow);
        Console.WriteLine($"Codex observer {reader.Watching}, recent {live}, active {rows.Length}, named {rows.Count(x => x.Title != null)}, with start {rows.Count(x => x.Started.HasValue)}, pending {rows.Count(x => x.Phase == LivePhase.Waiting)}, replayed {rows.Count(x => x.Ended)}, bootstrap {bytes}, repeat {reader.BytesRead - bytes}");
        var locations = DownloadActivity.Discover([]);
        Console.WriteLine("Detected sources " + string.Join(", ", locations.Values));
        using var files = new DownloadActivity([]);
        files.Read(now);
        Console.WriteLine($"Active download folders {files.Watched}");
    }

    private static void Codex()
    {
        var now = DateTimeOffset.UtcNow;
        var home = Path.Combine(Config.Dir, "sessions");
        var folder = Directory.CreateDirectory(Path.Combine(home, now.ToString("yyyy/MM/dd", System.Globalization.CultureInfo.InvariantCulture))).FullName;
        var log = Path.Combine(folder, "rollout-test.jsonl");
        string Event(string kind, int second, string message = "") => JsonSerializer.Serialize(new
        {
            timestamp = now.AddSeconds(second), type = "event_msg", payload = new { type = kind, last_agent_message = message }
        });
        File.WriteAllText(log, Event("task_started", -10) + "\n" + Event("task_complete", -1) + "\n");
        using var reader = new CodexActivity(now, home);
        Check(reader.Read(now).Length == 0, "don't replay an old completion");
        var start = Event("task_started", 1);
        File.AppendAllText(log, start[..42]);
        reader.Mark(log);
        Check(reader.Read(now.AddSeconds(1)).Length == 0, "partial event");
        File.AppendAllText(log, start[42..] + "\n");
        Check(SpinWait.SpinUntil(() => reader.NeedsRead(now.AddSeconds(2)), 2500), "log watcher");
        var began = reader.Read(now.AddSeconds(2)).Single();
        Check(began.Phase == LivePhase.Running && began.Started == now.AddSeconds(1), "new task");
        var offset = reader.BytesRead;
        Check(reader.Read(now.AddSeconds(2)).Length == 1 && reader.BytesRead == offset, "no idle re-read");
        File.AppendAllText(log, "{bad}\n" + JsonSerializer.Serialize(new
        {
            timestamp = now.AddSeconds(3), type = "response_item", payload = new { type = "task_complete", text = Event("task_complete", 3) }
        }) + "\n" + JsonSerializer.Serialize(new
        {
            timestamp = now.AddSeconds(3), type = "event_msg", payload = new { type = "item_completed", item = new { type = "FileChange", text = "secret" } }
        }) + "\n");
        reader.Mark(log);
        var updated = reader.Read(now.AddSeconds(3)).Single();
        Check(updated.Detail == "最近更新了文件" && !updated.Ended && !updated.ToString().Contains("secret"), "typed activity only");
        string huge = Event("task_complete", 4, new string('x', 180_000));
        File.AppendAllText(log, huge);
        reader.Mark(log);
        Check(!reader.Read(now.AddSeconds(4)).Single().Ended, "large unfinished line");
        File.AppendAllText(log, "\n");
        reader.Mark(log);
        var done = reader.Read(now.AddSeconds(4)).Single();
        Check(done.Phase == LivePhase.Complete && done.Elapsed(now.AddSeconds(5)) == "3秒", "long response completion");
        File.AppendAllText(log, Event("task_started", 5) + "\n" + Event("turn_aborted", 6) + "\n");
        reader.Mark(log);
        Check(reader.Read(now.AddSeconds(6)).Single().Phase == LivePhase.Stopped, "cancel isn't completion");
        var child = Path.Combine(folder, "rollout-child.jsonl");
        File.WriteAllText(child, JsonSerializer.Serialize(new { type = "session_meta", payload = new { source = new { subagent = "child" } } }) +
            "\n" + Event("task_started", 8) + "\n");
        reader.Mark(child);
        Check(reader.Read(now.AddSeconds(17)).Length == 0, "child task excluded / notice expired");
        File.WriteAllText(log, Event("task_started", 18) + "\n");
        reader.Mark(log);
        Check(reader.Read(now.AddSeconds(18)).Single().Phase == LivePhase.Running, "log truncation");
    }

    private static void FrozenWriteTime()
    {
        var now = DateTimeOffset.UtcNow;
        var root = Path.Combine(Config.Dir, "frozen", "sessions");
        var day = Directory.CreateDirectory(Path.Combine(root, "2025", "01", "01")).FullName;
        var log = Path.Combine(day, $"rollout-{Guid.NewGuid():D}.jsonl");
        var stamp = now.UtcDateTime.AddHours(-6).AddMinutes(1);
        string Event(DateTimeOffset at, string type) =>
            JsonSerializer.Serialize(new { timestamp = at, type = "event_msg", payload = new { type } }) + "\n";
        void Append(string line)
        {
            File.AppendAllText(log, line);
            File.SetLastWriteTimeUtc(log, stamp);
        }
        Append(Event(now.AddMinutes(-8), "task_started"));
        using var reader = new CodexActivity(now, root);
        Check(reader.Read(now).Single().Started == now.AddMinutes(-8), "initial turn under six hours of file age");
        // Simulate Windows missing a size notification as the write time crosses six hours.
        var watch = (FileSystemWatcher)typeof(CodexActivity).GetField("_watch",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(reader)!;
        watch.EnableRaisingEvents = false;
        var later = now.AddSeconds(75);
        Append(Event(later, "item_completed"));
        Check(reader.Read(later).Single().Updated == later, "live turn discarded at frozen write-time cutoff");
        var next = later.AddSeconds(6);
        Append(Event(next, "item_completed"));
        Check(reader.NeedsRead(next) && reader.Read(next).Single().Updated == next, "missed notification during an active turn");
        for (int i = 0; i < 70; i++)
            File.WriteAllText(Path.Combine(day, $"rollout-idle-{i}.jsonl"), Event(now.AddHours(-7), "task_started"));
        using var fresh = new CodexActivity(next, root);
        for (int i = 0; i < 3; i++) fresh.Read(next);
        var bytes = fresh.BytesRead;
        Check(fresh.Read(next.AddSeconds(31)).Single().Started == now.AddMinutes(-8) && bytes == fresh.BytesRead,
            "recover an older active log after restart without rereading idle history");
        var end = next.AddSeconds(32);
        Append(Event(end, "task_complete"));
        fresh.Mark(log);
        Check(fresh.Read(end).Single().Phase == LivePhase.Complete && fresh.Read(end.AddSeconds(11)).Length == 0,
            "a real terminal record still retires a turn");
        Console.WriteLine("PASS  frozen Codex write time, missed events, restart, expiry");
    }

    private static void Conversations()
    {
        var now = DateTimeOffset.UtcNow;
        var home = Path.Combine(Config.Dir, "chats");
        var root = Path.Combine(home, "sessions");
        var day = Directory.CreateDirectory(Path.Combine(root, "2026", "12", "27")).FullName;
        var a = Guid.NewGuid().ToString();
        var b = Guid.NewGuid().ToString();
        var ids = Path.Combine(home, "session_index.jsonl");
        string Row(string id, string name) => JsonSerializer.Serialize(new { id, thread_name = name }) + "\n";
        string FileOf(string id) => Path.Combine(day, $"rollout-2026-12-27T12-01-21-{id}.jsonl");
        string Log(int seconds, object payload, string kind = "event_msg") =>
            JsonSerializer.Serialize(new { timestamp = now.AddSeconds(seconds), type = kind, payload }) + "\n";
        string Ask(int seconds, string id) => Log(seconds, new { type = "item_completed", item = new
        {
            type = "AgentMessage", id, content = new string('t', 1700), delivery = "async",
            questions = new[] { new { title = "never retain this question" } }
        } });
        string Reply(int seconds, string id)
        {
            string text = "<send_user_message_question_reply>\n" + JsonSerializer.Serialize(new[]
            {
                new { questionItemId = JsonSerializer.Serialize(new object[] { "request_user_input_async", id, 0 }), answer = "private" }
            }) + "\n</send_user_message_question_reply>";
            return Log(seconds, new { type = "item_completed", item = new { type = "UserMessage", content = new[] { new { type = "text", text } } } });
        }
        File.WriteAllText(ids, Row(a, "old") + Row(a, "同名对话") + Row(b, "同名对话") + "{bad}\n");
        File.WriteAllText(FileOf(a), Log(-50, new { type = "task_started" }) + Ask(-38, "q1") + Ask(-37, "q2") +
            Log(-37, new { type = "function_call_output", call_id = "q1" }, "response_item") +
            Log(-36, new { type = "item_completed", item = new { type = "CommandExecution", text = new string('x', 1926500) } }) +
            Reply(-31, "q2") + Log(-29, new { type = "item_completed", item = new { type = "FileChange" } }));
        File.WriteAllText(FileOf(b), Log(-40, new { type = "task_started" }) +
            Log(-2, new { type = "item_completed", item = new { type = "AgentMessage", id = "i1", delivery = "async", questions = Array.Empty<string>() } }));
        using var watcher = new CodexActivity(now, root);
        var rows = LiveActivity.Combine(watcher.Read(now), now);
        Check(rows.Length == 2 && rows[0].ThreadId == a && rows[1].ThreadId == b && rows[0].Caption == rows[1].Caption &&
            rows[0].Caption == "同名对话" && rows[0].Phase == LivePhase.Waiting && rows[0].QuestionAt == now.AddSeconds(-38) &&
            rows[1].Phase == LivePhase.Running && rows[0].Started == now.AddSeconds(-50), "restore the unanswered question across long tool output");
        Check(!rows[0].ToString().Contains("private") && !rows[0].ToString().Contains("never retain") &&
            ActivityTarget.Conversation(rows[0]) == "codex://threads/" + a &&
            ActivityTarget.Conversation(rows[1] with { ThreadId = "https://example.invalid" }) == null,
            "Only thread identity, name and status may be published or used for links.");
        void Append(string id, string text) { File.AppendAllText(FileOf(id), text); watcher.Mark(FileOf(id)); }
        LiveActivity Read(string id, int second) => watcher.Read(now.AddSeconds(second)).Single(r => r.ThreadId == id);
        Append(a, Reply(1, "q2"));
        Check(Read(a, 1).Phase == LivePhase.Waiting, "unrelated response cleared another request");
        Append(a, Reply(2, "q1"));
        Check(Read(a, 2).Phase == LivePhase.Running, "matching answer clears the right thread");
        Append(b, Log(3, new { type = "function_call", name = "request_user_input", call_id = "call_sync" }, "response_item"));
        Check(Read(b, 3).Phase == LivePhase.Waiting, "synchronous question");
        Append(b, Log(4, new { type = "function_call_output", call_id = "other" }, "response_item"));
        Check(Read(b, 4).Phase == LivePhase.Waiting, "wrong call resolved prompt");
        Append(b, Log(5, new { type = "function_call_output", call_id = "call_sync" }, "response_item"));
        Check(Read(b, 5).Phase == LivePhase.Running, "matching result");
        File.AppendAllText(ids, Row(b, "新标题\n\u202e测试"));
        var bytes = watcher.BytesRead;
        Check(Read(b, 11).Title == "新标题 测试" && watcher.BytesRead == bytes, "rename, direction control or idle read");
        Append(b, Ask(12, "q3") + Log(13, new { type = "turn_aborted" }));
        Check(Read(b, 13).Phase == LivePhase.Stopped, "cancelled question must never produce a checkmark");
        Append(b, Log(14, new { type = "task_started" }));
        Check(Read(b, 14).Phase == LivePhase.Running, "next turn inherited pending input");
        Append(a, Log(15, new { type = "task_complete" }));
        Check(Read(a, 15).Phase == LivePhase.Complete && Read(b, 15).Phase == LivePhase.Running, "independent completion");
        using var fresh = new CodexActivity(now.AddSeconds(20), root);
        Check(fresh.Read(now.AddSeconds(20)).Single().ThreadId == b && fresh.BytesRead < 140_000, "backwards discovery must stop at idle boundaries");
    }

    private static void Alerts()
    {
        var now = DateTimeOffset.UtcNow;
        var alerts = new IslandAlerts(now);
        var ask = new LiveActivity(LiveSource.Codex, LivePhase.Waiting, now, ThreadId: "1", QuestionAt: now);
        var done = new LiveActivity(LiveSource.Codex, LivePhase.Complete, now, ThreadId: "2");
        Check(alerts.Next([ask, done], now, true) == ask, "pending question priority");
        Check(alerts.Next([ask, done], now.AddSeconds(3), true) == done, "second item in the burst must get its own notice");
        Check(alerts.Next([ask with { Updated = now.AddSeconds(9) }, done], now.AddSeconds(9), true) == null,
            "new background work repeated the same prompt");
        var another = ask with { QuestionAt = now.AddSeconds(10) };
        Check(alerts.Next([another], now.AddSeconds(10), true) == another, "another question in the same chat");
        Check(alerts.Next([], now.AddSeconds(11), true) == null, "a reply cancels the pulse immediately");
        var next = done with { Updated = now.AddSeconds(13) };
        Check(alerts.Next([next], now.AddSeconds(13), false) == null && alerts.Next([next], now.AddSeconds(14), true) == null,
            "do not replay suppressed notices");
        alerts.Reset(now.AddSeconds(15));
        Check(alerts.Next([ask, next], now.AddSeconds(15), true) == null, "no alert from before startup");
        Check(alerts.Next([done with { Phase = LivePhase.Stopped, Updated = now.AddSeconds(16) }], now.AddSeconds(16), true) == null,
            "interruption was announced as completion");
        var xml = NotificationFeed.ParsePayload("<toast scenario='reminder'><visual><binding><text>示例</text><text>private</text></binding></visual></toast>"u8.ToArray());
        Check(xml.Reminder && xml.Title == "示例" && !NotificationFeed.ParsePayload("<toast/>"u8.ToArray()).Reminder, "typed Windows reminder");
        var notice = new NotificationFeed.Item(20, "ChatGPT", ActivityIcons.CodexApp, "示例", "private", now, null, true);
        var chat = new LiveActivity(LiveSource.Codex, LivePhase.Running, now.AddSeconds(-10), Title: "示例", ThreadId: "c");
        LiveActivity Match(NotificationFeed.Item toast, params LiveActivity[] candidates)
        {
            var inputs = candidates.ToList();
            IslandAlerts.AddReminders(inputs, [toast], now.AddSeconds(2), now.AddSeconds(-15));
            return inputs[0];
        }
        Check(Match(notice, chat).Phase == LivePhase.Attention && !Match(notice, chat).ToString().Contains("private") &&
            Match(notice, chat, chat with { ThreadId = "different" }) == chat && Match(notice with { Reminder = false }, chat) == chat &&
            Match(notice with { Aumid = "other" }, chat) == chat && Match(notice, chat with { Updated = now.AddSeconds(1) }).Phase == LivePhase.Running &&
            Match(notice, chat with { Phase = LivePhase.Waiting }).Phase == LivePhase.Waiting, "sender, freshness, title collision and structured question priority");
    }

    private static void Downloads()
    {
        var now = DateTimeOffset.UtcNow;
        var temp = Path.Combine(Config.Dir, "file.zip.crdownload");
        var final = Path.Combine(Config.Dir, "file.zip");
        using var reader = new DownloadActivity([]);
        var chrome = DownloadActivity.Folder.Chrome;
        Check(DownloadActivity.Identify(temp, chrome | DownloadActivity.Folder.Edge) == LiveSource.Browser &&
            DownloadActivity.Identify(temp, DownloadActivity.Folder.Edge) == LiveSource.Edge &&
            DownloadActivity.Identify("f.baiduyun.downloading", 0) == LiveSource.Baidu &&
            DownloadActivity.Identify("f.part", DownloadActivity.Folder.IDM) == LiveSource.IDM &&
            DownloadActivity.Identify("f.pdf", 0) == null, "temp signatures and shared folder");
        reader.Notice(chrome, temp, WatcherChangeTypes.Created, now);
        Check(reader.Read(now, false).Single() is { Source: LiveSource.Chrome, Percent: null }, "no fake progress");
        reader.Notice(chrome, temp, WatcherChangeTypes.Deleted, now);
        Check(reader.Read(now, false).Length == 0, "deleted is not done");
        reader.Notice(chrome, final, WatcherChangeTypes.Renamed, now, temp);
        Check(reader.Read(now, false).Length == 0, "missing final");
        File.WriteAllText(final, "fixture");
        reader.Notice(chrome, final, WatcherChangeTypes.Renamed, now, temp);
        Check(reader.Read(now, false).Single().Phase == LivePhase.Complete && reader.Read(now.AddSeconds(11), false).Length == 0, "confirmed final");
        var pref = Path.Combine(Config.Dir, "prefs-test.json");
        File.WriteAllText(pref, JsonSerializer.Serialize(new { other = new { default_directory = "wrong" },
            download = new { default_directory = Config.Dir } }));
        Check(DownloadActivity.BrowserFolder(pref) == Config.Dir, "profile folder selection");
        var testFolder = Directory.CreateDirectory(Path.Combine(Config.Dir, "watch")).FullName;
        var path = Path.Combine(testFolder, "real-test.zip.crdownload");
        using var watcher = new DownloadActivity([]);
        watcher.WatchFolders(new() { [testFolder] = chrome });
        Check(watcher.Watched == 1, "real file watcher");
        File.WriteAllText(path, "sample");
        Check(SpinWait.SpinUntil(() => watcher.Read(DateTimeOffset.UtcNow, false).Any(x => !x.Ended && x.FileSignal), 3000),
            "browser starts writing");
        File.Move(path, Path.Combine(testFolder, "real-test.zip"));
        Check(SpinWait.SpinUntil(() => watcher.Read(DateTimeOffset.UtcNow, false).Any(x => x.Phase == LivePhase.Complete), 3000),
            "temp to final rename");
        Check(LiveActivity.FromWindow(LiveSource.Chrome, 0, 0, "下载 45%", now) == null &&
            LiveActivity.FromWindow(LiveSource.IDM, 0, 0, "56.75% filename", now)?.Percent == 56 &&
            LiveActivity.FromWindow(LiveSource.Baidu, 0, 0, "百度网盘 上传 30%", now) == null &&
            LiveActivity.FromWindow(LiveSource.Baidu, 0, 0, "下载中 37% · 百度网盘", now)?.Percent == 37, "title scope");
        var edge = LiveActivity.FromWindow(LiveSource.Edge, 2, 81, null, now)!;
        Check(LiveActivity.Combine([edge with { Phase = LivePhase.Paused }, new(LiveSource.Edge, LivePhase.Running, now,
            FileSignal: true)], now).Single().Phase == LivePhase.Paused, "file changes must not override a reported pause");
        var combined = LiveActivity.Combine([edge, edge, new(LiveSource.Edge, LivePhase.Running, now),
            new(LiveSource.Codex, LivePhase.Running, now, ThreadId: "one"), new(LiveSource.Codex, LivePhase.Running, now, ThreadId: "two"),
            new(LiveSource.Codex, LivePhase.Complete, now, ThreadId: "three")], now);
        Check(combined.Length == 4 && combined[0].Ended && combined.Single(a => a.Source == LiveSource.Edge) is { Percent: 81, Count: 1 } &&
            combined.Count(a => a.Source == LiveSource.Codex && !a.Ended) == 2, "separate threads and aggregate browser progress");
    }

    private static void Preview()
    {
        var tile = new System.Windows.Controls.Button();
        var more = new System.Windows.Controls.Button();
        Check(SideBar.AnchorForDetails(tile, true, more) == more && SideBar.AnchorForDetails(tile, false, more) == tile,
            "keep the folder and preview anchored after overflow collapses");
        var area = new Rect(0, 0, 1366, 768);
        foreach (var side in new[] { DockSide.Left, DockSide.Bottom, DockSide.Right })
        {
            var size = new Size(908, 205);
            var point = DockPreviewWindow.Placement(area, new Rect(1300, 708, 52, 60), size, side);
            Check(area.Contains(new Rect(point, size)), "preview overflow");
        }
        Check(DockPreviewWindow.Fit(new Rect(0, 0, 200, 150), 1600, 800) == new Rect(0, 25, 200, 100), "letterbox");
        var source = new Window
        {
            Left = -30000, Top = -30000, Width = 260, Height = 180, ShowInTaskbar = false, ShowActivated = false,
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, Content = "WinBar test"
        };
        source.Show();
        DockPreviewWindow? destination = null;
        try
        {
            var handle = new WindowInteropHelper(source).Handle;
            var targets = Enumerable.Range(1, 5).Select(i => new DockPreviewWindow.Target(handle,
                (uint)Environment.ProcessId, "示例窗口 " + i, null, _ => { })).ToList();
            destination = new DockPreviewWindow(targets, 1200) { Left = -29800, Top = -29800 };
            destination.Show();
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Check(destination.Registrations == 4, "DWM first page " + destination.Registrations);
            destination.Turn(1);
            Check(destination.Registrations == 1, "DWM page disposal");
            App.Config.PresentationPrivacy = true;
            destination.Turn(-1);
            Check(destination.Registrations == 0, "private DWM registration");
        }
        finally
        {
            App.Config.PresentationPrivacy = false;
            destination?.Close();
            source.Close();
        }
        Check(destination.Registrations == 0, "leaked DWM handle");
    }
}
