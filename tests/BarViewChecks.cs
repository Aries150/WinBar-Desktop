using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Diagnostics;
using System.Text.Json;

namespace WinBar.Tests;

// Render the real controls with deterministic local fixtures. No shell manager,
// clipboard listener, network scan, external images or access to user documents.
internal static class BarViewChecks
{
    private static readonly DateTimeOffset Now = new(new DateTime(2026, 12, 20, 14, 30, 0, DateTimeKind.Local));
    private static readonly LiveActivity[] Items =
    [
        new(LiveSource.Codex, LivePhase.Waiting, Now, Now.AddMinutes(-3), ThreadId: "one", Title: "确认周报的配图", QuestionAt: Now),
        new(LiveSource.Codex, LivePhase.Running, Now, Now.AddSeconds(-143), Detail: "最近更新了文件", ThreadId: "two", Title: "优化桌面待办布局和日历交互"),
        new(LiveSource.Codex, LivePhase.Complete, Now, Now.AddMinutes(-7), ThreadId: "three", Title: "整理项目资料"),
        new(LiveSource.Chrome, LivePhase.Running, Now, Percent: 64, Detail: "浏览器报告的下载进度"),
        new(LiveSource.Baidu, LivePhase.Paused, Now, Percent: 32, Detail: "已下载 32%")
    ];

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException("Bar view: " + message);
    }

    internal static void Run()
    {
        IconChecks();
        foreach (var theme in new[] { "light", "dark" })
        {
            Theme.Load(Application.Current, theme);
            TrainingMeter(theme);
            var strip = new Window();
            var bar = new TopBar(strip);
            try
            {
                foreach (var removed in new[] { "StatsBtn", "NetworkBtn", "ClockBtn", "NetPopup" })
                    Check(bar.FindName(removed) == null, removed + " removed from the top");
                bar.VolText.Text = "35%";
                bar.BatText.Text = "87%";
                bar.BtBtn.Visibility = Visibility.Visible;
                bar.IslandButton.Visibility = Visibility.Visible;
                bar.IslandButton.Render(Items, Now);
                bar.IslandDetails.Render(Items, Now, _ => true);
                bar.LeftWing.SharedSizeGroup = bar.RightWing.SharedSizeGroup = "Wing";
                var root = (FrameworkElement)bar.Content;
                foreach (int width in new[] { 640, 820, 1024, 1380 })
                {
                    bar.Pill.MaxWidth = width;
                    Layout(root);
                    var center = bar.IslandButton.TranslatePoint(new Point(bar.IslandButton.ActualWidth / 2, 0), root);
                    Check(root.ActualWidth <= width + 0.1 && Math.Abs(center.X - root.ActualWidth / 2) < 1.5,
                        $"island centering at {width}: {center.X} vs {root.ActualWidth / 2}");
                    Check(bar.WifiBtn.TranslatePoint(new Point(), root).X < bar.BtBtn.TranslatePoint(new Point(), root).X, "Wi-Fi beside Bluetooth");
                }
                Save(root, theme + "-bar");
                Layout(bar.IslandDetails);
                Save(bar.IslandDetails, theme + "-island");
                Check(bar.IslandDetails.ActualWidth == 392 && bar.IslandDetails.ActualHeight is > 295 and < 350, "island size");
                var apps = new[] { Items[1], new LiveActivity(LiveSource.IDM, LivePhase.Running, Now, Percent: 68),
                    Items[4], Items[3], new LiveActivity(LiveSource.Edge, LivePhase.Complete, Now) };
                bar.IslandDetails.Render(apps, Now, _ => true);
                Layout(bar.IslandDetails);
                Save(bar.IslandDetails, theme + "-island-apps");
                bar.IslandDetails.Render([Items[1]], Now, _ => true);
                Layout(bar.IslandDetails);
                Save(bar.IslandDetails, theme + "-island-solo");
                var many = Enumerable.Range(1, 11).Select(i => Items[1] with
                    { Title = $"并行任务 {i} · 这是一条较长的示例对话标题，检查换行时能否保留完整的状态和图标", ThreadId = $"item{i}" }).ToArray();
                bar.IslandDetails.Render(many, Now, _ => true);
                Layout(bar.IslandDetails);
                var scroll = (ScrollViewer)bar.IslandDetails.Child;
                var rows = (StackPanel)scroll.Content;
                Check(rows.Children.Count == 11 && scroll.ScrollableHeight > 0 && bar.IslandDetails.ActualHeight < 405,
                      "more than seven active chats should scroll instead of vanishing");
                Save(bar.IslandDetails, theme + "-many");
                LiveActivity? clicked = null;
                var isolated = new ActivitySheet();
                isolated.ActivateSource += item => clicked = item;
                isolated.Render(many, Now, _ => true);
                var list = (StackPanel)((ScrollViewer)isolated.Child).Content;
                var firstRow = (Button)list.Children[0];
                isolated.Render(many.Reverse().ToArray(), Now.AddSeconds(1), _ => true);
                firstRow.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(list.Children[10] == firstRow && clicked?.ThreadId == many[0].ThreadId, "row identity survives reorder");
                bar.IslandButton.Render(Items, Now, Items[2], false);
                Layout(root);
                Save(root, theme + "-completed");
                bar.IslandButton.Render(Items, Now, Items[0], false);
                Layout(root);
                Save(root, theme + "-waiting");
                bar.IslandButton.Render([Items[1]], Now, animate: false);
                Layout(root);
                Save(root, theme + "-running");
                bar.IslandDetails.Render([new(LiveSource.Codex, LivePhase.Complete, Now, Now.AddMinutes(-1))], Now, _ => false);
                Layout(bar.IslandDetails);
                Check(bar.IslandDetails.ActualHeight < 155, "finished sheet contracts");
                bar.BatBtn.Visibility = Visibility.Collapsed;
                Layout(root);
                var cx = bar.IslandButton.TranslatePoint(new Point(bar.IslandButton.ActualWidth / 2, 0), root).X;
                Check(Math.Abs(cx - root.ActualWidth / 2) < 1.5, "no-battery alignment");
                Save(root, theme + "-desktop");
                bar.CcMain.Visibility = Visibility.Collapsed;
                bar.CcWifiPage.Visibility = Visibility.Visible;
                bar.CcWifiPage.Render(new(WiFi.State.Ready,
                    [new("Studio", 5, true, true), new("Office 5G", 4, true, false), new("Guest", 3, false, false)]));
                var panel = (FrameworkElement)bar.CcPopup.Child;
                Layout(panel);
                Save(panel, theme + "-wifi");
                bar.CcWifiPage.Visibility = Visibility.Collapsed;
                bar.CcClipPage.Visibility = Visibility.Visible;
                ClipboardHistory.Clear();
                ClipboardHistory.Record("上周讨论的论文已整理到资料库。");
                var mock = new byte[256 * 160 * 4];
                for (int i = 0; i < mock.Length; i += 4)
                {
                    mock[i] = 196;
                    mock[i + 1] = (byte)(118 + i / 4096);
                    mock[i + 2] = 25;
                    mock[i + 3] = 255;
                }
                ClipboardHistory.RecordEntry(new(null, new ClipboardImage(
                    BitmapSource.Create(256, 160, 96, 96, PixelFormats.Bgra32, null, mock, 256 * 4))));
                ClipboardHistory.Record("WinBar · 实时活动");
                typeof(TopBar).GetMethod("ShowClipboard", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(bar, null);
                Check(bar.ClipList.Children.Count == 3, "clipboard timeline rows");
                Layout(panel);
                Save(panel, theme + "-clip");
                ClipboardHistory.Clear();
                var history = new NetworkHistory();
                long rx = 0, tx = 0;
                for (int i = 0; i <= 30; ++i)
                {
                    rx += (long)((5.45 + 2.7 * Math.Sin(i / 2.4) + Math.Sin(i * 1.7)) * 1_048_576);
                    tx += (long)((1.1 + .7 * Math.Sin(i / 1.7) + .3 * Math.Cos(i)) * 1_048_576);
                    history.Append(1_000 * i, [new("以太网", "以太网", rx, tx, 1_000_000_000)]);
                }
                var status = AgendaView(theme);
                status.NetPanel.Render(history);
                status.NetPanel.Owners([new("Chrome", 26), new("Codex", 8), new("IDMan", 4)], false);
                var traffic = (FrameworkElement)status.NetPopup.Child;
                Layout(traffic);
                Save(traffic, theme + "-network");
                Check(traffic.ActualHeight < 550, "network sheet size");
                bar.UpdateIslandVisibility();
                Check(bar.IslandButton.Visibility == Visibility.Collapsed, "don't reserve an empty slot");
            }
            finally { bar.Close(); strip.Close(); }
        }
        IslandTransitions();
        LiveBridge();
    }

    private static void IslandTransitions()
    {
        var strip = new Window();
        var bar = new TopBar(strip);
        var button = bar.IslandButton;
        var root = (FrameworkElement)bar.Content;
        try
        {
            button.SetShown(false, false);
            Layout(root);
            double idle = root.ActualWidth;
            button.SetShown(true, false);
            var run = Items[1];
            var done = run with { Phase = LivePhase.Complete };
            button.Render([run], Now);
            Layout(root);
            double expanded = root.ActualWidth;
            button.Render([done], Now, done);
            Layout(root);
            Check(expanded > idle && Math.Abs(root.ActualWidth - expanded) < .1 &&
                ((Border)button.Content).RenderTransform.Value.IsIdentity, "completion must not stretch the title or bar");
            static void Advance(int ms)
            {
                var frame = new DispatcherFrame();
                var wait = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
                wait.Tick += (_, _) => frame.Continue = false;
                wait.Start();
                Dispatcher.PushFrame(frame);
                wait.Stop();
            }
            button.SetShown(false, true);
            Check(!SystemParameters.ClientAreaAnimation || button.Width == 242, "closing jumped to its end on the first frame");
            Advance(155);
            double interrupted = button.Width;
            button.SetShown(true, true);
            Check(!SystemParameters.ClientAreaAnimation || Math.Abs(button.Width - interrupted) < .1,
                "a new turn restarted the width animation from zero");
            button.Render([run], Now);
            Advance(500);
            Layout(root);
            Check(button.Visibility == Visibility.Visible && button.IsHitTestVisible && button.Width == 242 &&
                button.ToolTip is string label && label.Contains("进行中"), "a closing animation hid a newer conversation");
            button.SetShown(false, true);
            button.SetShown(false, false);
            Layout(root);
            Check(button.Visibility == Visibility.Collapsed && button.ToolTip == null &&
                Math.Abs(root.ActualWidth - idle) < .1, "immediate privacy clear or empty slot");
        }
        finally { bar.Close(); strip.Close(); }
    }

    // Run the real top bar layout and clocks offscreen with synthetic conversations.
    private static void TrainingMeter(string theme)
    {
        var sample = new LiveActivity(LiveSource.Training, LivePhase.Running, Now, Now.AddMinutes(-4),
            Title: "模型训练", InstanceId: "demo", Indicator: "第 3/8 轮",
            Detail: "第 3/8 轮 · 64/100 步 · 损失 0.173") { Progress = new(3, 64, 100), CompactTitle = "模型训练" };
        var capsule = new ActivityCapsule { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 16) };
        var sheet = new ActivitySheet();
        var panel = new Border { Padding = new Thickness(20), Background = ActivityMark.Paint(0x272A31),
            Child = new StackPanel { Children = { capsule, sheet } } };
        capsule.SetShown(true, false);
        LiveActivity[] entries = [sample, new(LiveSource.Chrome, LivePhase.Running, Now, Percent: 37), Items[1]];
        capsule.Render(entries, Now, animate: false);
        sheet.Render(entries, Now, _ => true);
        Layout(panel);
        Check(capsule.MeterTarget == sample.Progress && capsule.ToolTip?.ToString()?.Contains("64/100 步") == true, "step tooltip");
        Save(panel, theme + "-training-steps");
        var counted = sample with { Title = "模型训练", CompactTitle = "模型训练",
            Indicator = "训练集 1400/2000", Detail = "训练集 1400/2000", Progress = new(0, 1400, 2000, "训练集") };
        entries[0] = counted;
        capsule.Render(entries, Now, animate: false);
        sheet.Render(entries, Now, _ => true);
        Layout(panel);
        var layer = (WinBar.TrainingMeter)((Grid)((Border)capsule.Content).Child).Children[0];
        var line = (Button)((StackPanel)((ScrollViewer)sheet.Child).Content).Children[0];
        var detail = (WinBar.TrainingMeter)((Grid)line.Content).Children[0];
        Check(layer.ActualWidth >= 238 && layer.ActualHeight >= 26 && layer.Clip is RectangleGeometry { RadiusX: > 12 }
            && !layer.IsHitTestVisible && layer.Fraction == .7 && detail.Fraction == .7 && detail.ActualHeight > 50,
            "full-height training fill missing, unrounded or taking input");
        Check(capsule.ToolTip?.ToString()?.Contains("训练集 1400/2000 · 70%") == true, "counter tooltip");
        Save(panel, theme + "-training-split");
        var validation = counted with { Indicator = "验证集 200/360", Detail = "验证集 200/360",
            Progress = new(0, 200, 360, "验证集") };
        entries[0] = validation;
        capsule.Render(entries, Now, animate: false);
        sheet.Render(entries, Now, _ => true);
        Layout(panel);
        Check(layer.Target?.Stage == "验证集" && Math.Abs(layer.Fraction - 200.0 / 360) < 1e-6 &&
            detail.Target == layer.Target && capsule.ToolTip?.ToString()?.Contains("55.6%") == true,
            "validation fill, detail or percentage");
        Save(panel, theme + "-training-val");
        capsule.Render([validation with { Phase = LivePhase.Complete, Indicator = null, Progress = null }], Now, animate: false);
        Check(layer.Complete && layer.Fraction == 1 && layer.Target == null, "confirmation background");
        capsule.Render([validation with { Phase = LivePhase.Error, Indicator = null, Progress = null }], Now, animate: false);
        Check(!layer.Complete && layer.Visibility == Visibility.Collapsed, "failure kept success tint");
        capsule.Render(entries, Now, animate: false);
        var meter = new WinBar.TrainingMeter();
        meter.Set(sample, false);
        Check(Math.Abs(meter.Fraction - .64) < 1e-6 && meter.Visibility == Visibility.Visible, "confirmed progress");
        var fresh = sample with { Progress = new(4, 0, 10) };
        meter.Set(fresh);
        Check(meter.Fraction == 0, "epoch did not reset");
        meter.Set(Items[1]);
        Check(meter.Visibility == Visibility.Collapsed && meter.Target == null, "non-training progress");
        capsule.Render(entries, Now, Items[1], false);
        Check(capsule.MeterTarget == null, "training meter left on another task");
        capsule.Render([sample], Now, animate: false);
        capsule.SetShown(false, false);
        Check(capsule.MeterTarget == null, "meter left on hidden island");
    }

    internal static void IslandFrames(string folder)
    {
        var strip = new Window();
        var bar = new TopBar(strip);
        try
        {
            bar.BatText.Text = "95%";
            bar.VolText.Text = "64";
            bar.ImeText.Text = "英";
            bar.BtBtn.Visibility = Visibility.Visible;
            var button = bar.IslandButton;
            var root = (FrameworkElement)bar.Content;
            bar.Content = null;
            var pill = new Border { Child = root, Background = ActivityMark.Paint(0x26272B), CornerRadius = new CornerRadius(10),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var panel = new Border { Width = 788, Height = 60, Background = new LinearGradientBrush(
                Color.FromRgb(49, 70, 91), Color.FromRgb(120, 150, 179), 18), Child = pill };
            var first = Items[1] with { Title = "优化桌面待办布局" };
            var other = first with { ThreadId = "other", Title = "整理本周项目资料", Started = Now.AddSeconds(-29) };
            var done = first with { Phase = LivePhase.Complete };
            var last = other with { Phase = LivePhase.Complete };
            button.SetShown(false, false);
            Layout(panel);
            double idle = pill.ActualWidth;
            var clock = Stopwatch.StartNew();
            var frames = new DispatcherFrame();
            var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(9) };
            int index = -1, mid = 0;
            double previous = idle;
            timer.Tick += (_, _) =>
            {
                int end = Math.Min(134, (int)(clock.Elapsed.TotalSeconds * 30));
                while (index < end)
                {
                    switch (++index)
                    {
                        case 7: button.SetShown(true, true); button.Render([first, other], Now); break;
                        case 39: button.Render([done, other], Now, done); break;
                        case 70: button.Render([other], Now); break;
                        case 90: button.Render([last], Now, last); break;
                        case 119: button.SetShown(false, true); break;
                    }
                    Layout(panel);
                    Check(index < 119 ? pill.ActualWidth >= previous - 1 : pill.ActualWidth <= previous + 1,
                        "island width reversed during an uninterrupted transition");
                    previous = pill.ActualWidth;
                    if (button.Width is > 1 and < 241) mid++;
                    if (index is >= 24 and < 119)
                    {
                        double center = button.TranslatePoint(new Point(button.ActualWidth / 2, 0), panel).X;
                        Check(Math.Abs(center - panel.ActualWidth / 2) < 1.5, "animated island drift");
                    }
                    Save(panel, $"frame-{index:D3}", folder);
                }
                if (index == 134) { timer.Stop(); frames.Continue = false; }
            };
            timer.Start();
            Dispatcher.PushFrame(frames);
            Check(!SystemParameters.ClientAreaAnimation || mid >= 4, "missing in-between frames");
            Check(Math.Abs(pill.ActualWidth - idle) < 1 && button.Visibility == Visibility.Collapsed, "normal exit stayed open");
            Console.WriteLine($"PASS  island preview, {index + 1} frames, {mid} in-between widths");
        }
        finally { bar.Close(); strip.Close(); }
    }

    private static void IconChecks()
    {
        var apps = Enum.GetValues<LiveSource>();
        Check(apps.Select(ActivityIcons.Get).Distinct().Count() == apps.Length, "each app has a distinct island icon");
        var samples = new StackPanel { Background = Brushes.Black, Width = 20 + 100 * apps.Length };
        foreach (int size in new[] { 22, 36, 88 })
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8) };
            foreach (var app in apps)
            {
                var icon = new ActivityIcon(size) { Margin = new Thickness(6) };
                icon.Set(new LiveActivity(app, LivePhase.Running, default) { BatteryCharging = app == LiveSource.Power });
                Check(icon.Source is DrawingImage { IsFrozen: true } && ReferenceEquals(icon.Source, ActivityIcons.Get(app)),
                    "use a shared frozen vector, including for the generic browser");
                if (size != 88)
                    foreach (double dpi in new[] { 96d, 144d, 192d })
                    {
                        int pixels = (int)(size * dpi / 96);
                        var visual = new DrawingVisual();
                        using (var dc = visual.RenderOpen()) dc.DrawImage(icon.Source, new Rect(0, 0, size, size));
                        var bitmap = new RenderTargetBitmap(pixels, pixels, dpi, dpi, PixelFormats.Pbgra32);
                        bitmap.Render(visual);
                        var data = new byte[4 * pixels * pixels];
                        bitmap.CopyPixels(data, 4 * pixels, 0);
                        double coverage = Enumerable.Range(0, pixels * pixels).Average(i => data[4 * i + 3] / 255d);
                        Check(coverage is > .10 and < .6 && data[3] == 0 && data[^1] == 0,
                            $"unexpected blank icon or opaque tile on {app} at {size}/{dpi}");
                        if (app == LiveSource.Codex)
                            Check(data[4 * ((pixels / 2) * pixels + pixels / 2) + 3] == 0, "transparent Codex centre");
                    }
                row.Children.Add(icon);
            }
            samples.Children.Add(row);
        }
        Layout(samples);
        Save(samples, "island-icons");
    }

    private static DesktopStatus AgendaView(string theme)
    {
        var cfg = App.Config;
        var saved = (cfg.TodoPanel, cfg.NotifyPanel, cfg.PresentationPrivacy);
        var home = new DesktopHome();
        var flags = BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        var items = typeof(TodoStore).GetField("_items", flags)!;
        var original = items.GetValue(null);
        var today = DateOnly.FromDateTime(Now.DateTime);
        try
        {
            cfg.PresentationPrivacy = false;
            cfg.TodoPanel = new() { Name = "待办", Box = [1327, 0, 344, 210] };
            cfg.NotifyPanel = new() { Name = "通知", Box = [1327, 224, 344, 190] };
            items.SetValue(null, new System.Collections.Generic.List<TodoStore.Item>
            {
                new() { Text = "整理设计稿", Day = today }, new() { Text = "确认下周安排", Day = today.AddDays(1) }
            });
            home.Bind([], new Rect(0, 0, 1706, 1000));
            var canvas = (Canvas)home.Content;
            var card = (Border)canvas.Children[0];
            var grid = (Grid)card.Child;
            var status = grid.Children.OfType<DesktopStatus>().Single();
            var body = grid.Children.OfType<ScrollViewer>().Single();
            var agenda = (TodoWidget)body.Content;
            typeof(TodoWidget).GetField("_today", flags)!.SetValue(agenda, today);
            typeof(TodoWidget).GetMethod("Rebuild", flags)!.Invoke(agenda, null);
            status.ShowClock(Now.DateTime);
            status.ShowResources(16, 52, 16.6, 32);
            status.ShowTraffic(8.2 * 1048576, 92 * 1024);
            Layout(card);
            Check(card.ActualWidth == 344 && card.ActualHeight == 210 && Canvas.GetTop(canvas.Children[1]) >= card.ActualHeight,
                "status fits above agenda without moving notifications");
            Check(status.ActualHeight <= body.Margin.Top && body.ActualHeight >= 140, "fixed status outside scrolling agenda");
            Save(card, theme + "-agenda");
            card.Width = 176;
            status.ShowResources(100, 100, 32, 32);
            status.ShowTraffic(990 * 1048576, 1.2 * 1073741824);
            Layout(card);
            Save(card, theme + "-narrow");
            return status;
        }
        finally
        {
            home.Close();
            items.SetValue(null, original);
            (cfg.TodoPanel, cfg.NotifyPanel, cfg.PresentationPrivacy) = saved;
        }
    }

    private static void LiveBridge()
    {
        // Exercise a real watched file through the feed, timer, hidden top strip
        // and privacy transitions, without opening a real user session or shell.
        string? previous = Environment.GetEnvironmentVariable("CODEX_HOME");
        var config = App.Config;
        var home = Directory.CreateDirectory(Path.Combine(Config.Dir, "fixture-home")).FullName;
        var day = Directory.CreateDirectory(Path.Combine(home, "sessions", "2026", "12", "27")).FullName;
        string log = Path.Combine(day, "rollout-local.jsonl");
        static string Event(string kind) => JsonSerializer.Serialize(new
        {
            timestamp = DateTimeOffset.UtcNow, type = "event_msg", payload = new { type = kind }
        }) + "\n";
        var strip = new Window();
        var bar = new TopBar(strip);
        var mini = (ActivityCapsule)strip.Content;
        var original = (config.IslandDownloads, config.KeepIslandVisible, config.Quiet, config.PresentationPrivacy,
            config.TopPinned, config.IslandDrives, config.IslandFileOperations, config.IslandPower, config.IslandAccessories);
        void Wait(string expected)
        {
            var frame = new DispatcherFrame();
            var watch = Stopwatch.StartNew();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(35) };
            bool Match() => mini.Visibility == Visibility.Visible && mini.ToolTip is string label && label.Contains(expected);
            timer.Tick += (_, _) => { if (Match() || watch.ElapsedMilliseconds > 5000) frame.Continue = false; };
            timer.Start();
            Dispatcher.PushFrame(frame);
            timer.Stop();
            Check(Match(), "hidden bar update " + expected);
        }
        try
        {
            config.IslandDownloads = config.Quiet = config.PresentationPrivacy = config.TopPinned = false;
            config.IslandDrives = config.IslandFileOperations = false;
            config.IslandPower = config.IslandAccessories = false;
            config.KeepIslandVisible = true;
            Environment.SetEnvironmentVariable("CODEX_HOME", home);
            File.WriteAllText(log, Event("task_started"));
            Dispatcher.CurrentDispatcher.BeginInvoke(bar.Start);
            Wait("进行中");
            config.Quiet = true;
            bar.UpdateIslandVisibility();
            Check(mini.Visibility == Visibility.Collapsed, "quiet mode overlay");
            config.Quiet = false;
            config.KeepIslandVisible = false;
            File.AppendAllText(log, JsonSerializer.Serialize(new { timestamp = DateTimeOffset.UtcNow, type = "event_msg",
                payload = new { type = "item_completed", item = new { type = "AgentMessage", id = "q", delivery = "async",
                    questions = new[] { new { title = "sample" } } } } }) + "\n");
            Wait("待回复");
            Check(!bar.IslandPopup.IsOpen && !bar.IsVisible, "a prompt must not activate or open the full bar");
            File.AppendAllText(log, Event("task_complete"));
            Wait("已完成");
            config.PresentationPrivacy = true;
            bar.ConfigureIsland();
            Check(mini.Visibility == Visibility.Collapsed && mini.ToolTip == null && bar.IslandButton.Visibility == Visibility.Collapsed, "privacy");
            File.AppendAllText(log, Event("task_started"));
            config.PresentationPrivacy = false;
            config.KeepIslandVisible = true;
            Dispatcher.CurrentDispatcher.BeginInvoke(bar.ConfigureIsland);
            Wait("进行中");
            File.AppendAllText(log, Event("turn_aborted"));
            Wait("已中断");
        }
        finally
        {
            bar.Close();
            strip.Close();
            Environment.SetEnvironmentVariable("CODEX_HOME", previous);
            (config.IslandDownloads, config.KeepIslandVisible, config.Quiet, config.PresentationPrivacy,
                config.TopPinned, config.IslandDrives, config.IslandFileOperations, config.IslandPower, config.IslandAccessories) = original;
        }
    }

    internal static void Layout(FrameworkElement root)
    {
        root.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        root.Arrange(new Rect(root.DesiredSize));
        root.UpdateLayout();
        // SharedSizeGroup can request a second pass when the other wing gets wider.
        root.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        root.Arrange(new Rect(root.DesiredSize));
        root.UpdateLayout();
    }

    internal static void Save(FrameworkElement view, string name, string? folder = null)
    {
        folder ??= Environment.GetEnvironmentVariable("WINBAR_TEST_UI");
        if (string.IsNullOrEmpty(folder)) return;
        var visual = new DrawingVisual();
        var frame = new Rect(view.RenderSize);
        if (view is ActivitySheet) frame.Inflate(12, 12);
        var output = new Rect(frame.Size);
        using (var g = visual.RenderOpen())
        {
            g.DrawRectangle(new SolidColorBrush(Theme.Dark ? Color.FromRgb(38, 39, 43) : Color.FromRgb(245, 245, 247)),
                null, output);
            // Fit the control itself. A popup's outer shadow must not squash
            // the contents of a short, single-row card in a preview.
            var brush = new VisualBrush(view);
            if (view is ActivitySheet)
            {
                brush.ViewboxUnits = BrushMappingMode.Absolute;
                frame.Offset(VisualTreeHelper.GetOffset(view));
                brush.Viewbox = frame;
            }
            g.DrawRectangle(brush, null, output);
        }
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(output.Width * 1.5),
            (int)Math.Ceiling(output.Height * 1.5), 144, 144, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(folder, name + ".png"));
        encoder.Save(stream);
    }
}
