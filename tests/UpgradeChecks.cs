using System;
using System.IO;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace WinBar.Tests;

internal static class UpgradeChecks
{
    static void Check(bool test, string message)
    {
        if (!test) throw new InvalidOperationException(message);
    }

    internal static void Cycle(string path)
    {
        using var host = new System.Windows.Interop.HwndSource(new System.Windows.Interop.HwndSourceParameters("WinBar test", 1280, 720)
            { WindowStyle = 0, PositionX = -10000, PositionY = -10000 });
        using var wp = new VideoWallpaper();
        var d = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        var loop = new System.Windows.Threading.DispatcherFrame();
        Exception? error = null;
        using var process = Process.GetCurrentProcess();
        void Sample()
        {
            process.Refresh();
            Console.WriteLine($"{wp.State} position={wp.CurrentPosition/10000} private={process.PrivateMemorySize64 / 1048576} handles={process.HandleCount} cpu={process.TotalProcessorTime.TotalSeconds:F2}s");
        }
        async Task WaitForStill()
        {
            for (int i = 0; i < 100 && !wp.HasStill; i++) await Task.Delay(100);
            Sample();
            Check(wp.HasStill, "Player was not released");
        }
        d.BeginInvoke(async () =>
        {
            try
            {
                App.Config.WallpaperPaused = true;
                wp.Attach(path, host.Handle, IntPtr.Zero, true);
                await WaitForStill();
                bool stress = Environment.GetEnvironmentVariable("WINBAR_TEST_STRESS") == "1";
                var elapsed = Stopwatch.StartNew();
                for (int i = 0; i < (stress ? 20 : 3); i++)
                {
                    var at = wp.CurrentPosition;
                    elapsed.Restart();
                    wp.TogglePause();
                    for (int n = 0; n < 60 && wp.CurrentPosition < at + 4000000; n++) await Task.Delay(100);
                    if (stress) Console.Write($"#{i + 1} to +400ms: {elapsed.ElapsedMilliseconds} ms  ");
                    Sample();
                    Check(wp.CurrentPosition >= at + 4000000, "Playback failed to resume");
                    elapsed.Restart();
                    wp.TogglePause();
                    await WaitForStill();
                    if (stress) Console.WriteLine($"Pause to still: {elapsed.ElapsedMilliseconds} ms");
                    Check(wp.CurrentPosition > at, "Lost paused position");
                }
                await Task.Delay(6500);
                Sample();
                if (stress)
                {
                    var at = wp.CurrentPosition;
                    wp.TogglePause();
                    await Task.Delay(1200);
                    Check(wp.CurrentPosition > at, "Playback failed before cover");
                    wp.SetSuspended(true);
                    await Task.Delay(1200);
                    Check(!wp.HasStill && !wp.Paused, "Short cover destroyed player");
                    wp.SetSuspended(false);
                    await Task.Delay(750);
                    Check(wp.CurrentPosition > at, "Short cover lost position");
                    wp.SetSuspended(true);
                    await Task.Delay(45500);
                    await WaitForStill();
                    Check(!wp.Paused && !App.Config.WallpaperPaused, "Cover changed manual pause");
                    await Task.Delay(6500);
                    Sample();
                    at = wp.CurrentPosition;
                    wp.SetSuspended(false);
                    await Task.Delay(1500);
                    Sample();
                    Check(wp.CurrentPosition > at, "Long cover lost position");
                    wp.TogglePause();
                    await Task.Delay(400);
                    wp.TogglePause();
                    await Task.Delay(1800);
                    Check(!wp.Paused && !wp.HasStill && wp.CurrentPosition > at, "A stale frame replaced playback");
                    wp.Stop();
                    await Task.Delay(6500);
                    Sample();
                }
                wp.Stop();
                App.Config.WallpaperPaused = false;
                wp.SetSuspended(true);
                wp.Attach(path, host.Handle, IntPtr.Zero, true);
                await WaitForStill();
                Check(!wp.Paused && wp.CurrentPosition == 0, "covered startup changed pause preference");
                wp.SetSuspended(false);
                for (int n = 0; n < 60 && wp.CurrentPosition < 4000000; n++) await Task.Delay(100);
                Check(wp.CurrentPosition >= 4000000, "covered startup did not resume");
                Console.WriteLine("Covered startup and resume passed");
            }
            catch (Exception ex) { error = ex; }
            finally { loop.Continue = false; }
        });
        System.Windows.Threading.Dispatcher.PushFrame(loop);
        if (error != null) throw error;
    }

    internal static void Frame(string path)
    {
        using var p = Process.GetCurrentProcess();
        void Measure()
        {
            p.Refresh();
            Console.WriteLine($"Private {p.PrivateMemorySize64/1048576} MiB   Working {p.WorkingSet64/1048576} MiB");
        }
        Measure();
        using var frame = Task.Run(() => VideoWallpaper.DecodeFrame(path, 0, 2560, 1440))
            .WaitAsync(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();
        Check(frame.Width == 2560 && frame.Height == 1440, "Unexpected still dimensions");
        Console.WriteLine("Nonblack pixels in sample: " + Enumerable.Range(1, 50).Count(i => frame.GetPixel(i*48, i*26).GetBrightness() > 0.01));
        if (Path.GetFileName(path) == "Long-bands.mp4")
        {
            foreach (bool gpu in new[] {false, true})
            {
                using var top = Task.Run(() => WallpaperReader.ReadCore(path, 4500000, 640, 360, gpu, default)).GetAwaiter().GetResult();
                Check(top.GetPixel(320, 90).R > 200 && top.GetPixel(320, 270).B > 200, "surface orientation");
                using var late = Task.Run(() => WallpaperReader.ReadCore(path, 90000000, 640, 360, gpu, default)).GetAwaiter().GetResult();
                Check(late.GetPixel(320, 90).R > 200 && late.GetPixel(320, 90).G > 200, "long GOP seek");
                Console.WriteLine($"Orientation and long seek passed (D3D11={gpu})");
            }
        }
        if (Path.GetFileName(path) == "WinBar-bands.mp4")
        {
            Check(frame.GetPixel(1280, 360).R > 200 && frame.GetPixel(1280, 1080).B > 200, "orientation");
            using var sought = Task.Run(() => VideoWallpaper.DecodeFrame(path, TimeSpan.TicksPerSecond * 2, 640, 360)).GetAwaiter().GetResult();
            Check(sought.GetPixel(320, 90).G > 100 && sought.GetPixel(320, 90).R < 50, "seek");
            Console.WriteLine("Orientation and seek passed");
        }
        Measure();
        System.Threading.Thread.Sleep(6500);
        Measure();
    }

    internal static void LiveSearch()
    {
        if (!EverythingSearch.IsRunning) throw new InvalidOperationException("Everything not running");
        var d = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        var loop = new System.Windows.Threading.DispatcherFrame();
        Exception? error = null;
        d.BeginInvoke(async () =>
        {
            try
            {
                foreach (var prefix in new[] { "folder:", "file:" })
                {
                    var hits = await EverythingSearch.QueryAsync(prefix + @" C:\Windows\System32\", 1000);
                    if (hits == null || hits.Count == 0) throw new InvalidOperationException("Everything did not respond");
                    var wanted = prefix == "folder:";
                    var count = hits.Count(i => i.Folder == wanted);
                    Console.WriteLine($"{prefix} flags {count}/{hits.Count}");
                    Check(count == hits.Count, "Incorrect type flags");
                    var items = hits.Select(h => new LaunchSearch.Item(Path.GetFileName(h.Path), h.Path, true, h.Folder)).ToArray();
                    long start = Stopwatch.GetTimestamp();
                    var ranked = items.OrderBy(i => LaunchSearch.Relevance(i, "system")).Take(240).ToArray();
                    Console.WriteLine($"Scoring + top {ranked.Length}: {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1} ms");
                }
                var launcher = new Launchpad(scan: false);
                try
                {
                    var search = (System.Windows.Controls.TextBox)launcher.FindName("Search");
                    foreach (var text in new[] {"notepad.exe", "kernel32.dll", "notepad.exe", "kernel32.dll"})
                    {
                        var previous = Launchpad.LastSearch;
                        if (previous == null)
                        {
                            search.Text = "winbar_obsolete_query_test";
                            await Task.Delay(45);
                        }
                        search.Text = text;
                        for (int i = 0; i < 600 && ReferenceEquals(previous, Launchpad.LastSearch); i++) await Task.Delay(10);
                        var t = Launchpad.LastSearch;
                        Check(!ReferenceEquals(t, previous) && t is { Responded: true, DiskCount: > 0 }, "stale search or no response");
                        Console.WriteLine($"UI local={t!.LocalMs:F1}ms total={t.TotalMs:F1}ms sort={t.SortMs:F1}ms");
                    }
                }
                finally { launcher.Close(); }
            }
            catch (Exception ex) { error = ex; }
            finally { loop.Continue = false; }
        });
        System.Windows.Threading.Dispatcher.PushFrame(loop);
        if (error != null) throw error;
    }

    internal static void Run()
    {
        using (var db = new SqliteConnection("Data Source=:memory:"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "create table t(id integer);insert into t values (1);select id from t;";
            Check(Convert.ToInt32(cmd.ExecuteScalar()) == 1, "SQLite runtime");
            Console.WriteLine($"SQLite {db.ServerVersion}");
        }
        var dir = Config.Dir;
        string file = Path.Combine(dir, "config.json"), backup = file + ".bak";
        const string current = """{"LaunchInbox":"NEW"}""", old = """{"LaunchInbox":"OLD"}""";
        File.WriteAllText(file, "{");
        File.WriteAllText(backup, "[");
        var corrupt = Config.Load();
        corrupt.Save();
        Check(corrupt.ReadOnlyReason != null && !corrupt.RestoreBackup() && File.ReadAllText(file) == "{"
            && File.ReadAllText(backup) == "[", "two damaged settings files overwritten");
        File.Delete(file);
        File.Delete(backup);
        var initial = Config.Load();
        initial.LaunchInbox = "first-run";
        initial.Save();
        initial.LaunchInbox = "next-save";
        initial.Save();
        Check(Config.Load().LaunchInbox == "next-save" && File.ReadAllText(backup).Contains("first-run"), "first save and restart");
        // Existing installations can still carry the retired cross-app tab
        // preference. Reading it must not mutate settings or affect previews.
        foreach (var enabled in new[] { "true", "false" })
        {
            string legacy = $$"""{"WindowTabs":{{enabled}},"TopPinned":true,"DockPreviews":false,"LaunchInbox":"custom"}""";
            File.WriteAllText(file, legacy);
            var loaded = Config.Load();
            Check(loaded.ReadOnlyReason == null && File.ReadAllText(file) == legacy, "Legacy settings changed on load.");
            loaded.Save();
            Check(!File.ReadAllText(file).Contains("\"WindowTabs\"") && File.ReadAllText(backup) == legacy &&
                  Config.Load() is { TopPinned: true, DockPreviews: false, LaunchInbox: "custom" },
                  "Removed preference leaked into a new save or disturbed another setting.");
        }
        File.WriteAllText(file, current);
        File.WriteAllText(backup, old);
        Config stale;
        using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            stale = Config.Load();
        stale.Save();
        stale.Save();
        Check(stale.ReadOnlyReason != null && !stale.RestoreBackup() && File.ReadAllText(file) == current && Config.Load().LaunchInbox == "NEW", "stale config overwrite");
        var changed = Config.Load();
        File.WriteAllText(file, old);
        changed.Save();
        Check(changed.ReadOnlyReason != null && File.ReadAllText(file) == old, "external edit lost");
        File.WriteAllText(file, "{");
        Check(Config.Load().RestoreBackup() && File.ReadAllText(file) == old && File.ReadAllText(Directory.GetFiles(dir,"config.corrupt.*").Single()) == "{", "backup restore");
        File.WriteAllText(file, """{"Pinned":null,"KeepVisible":null,"LaunchGroups":[{"Name":"A","Box":[0,0,-1,10]},{"Name":"A"}]}""");
        var cfg = Config.Load();
        Check(cfg.Pinned.Count + cfg.KeepVisible.Count == 0 && cfg.LaunchGroups![0].Box == null &&
            cfg.LaunchGroups[0].Name != cfg.LaunchGroups[1].Name && !cfg.NormalizeSettings(), "invalid groups");
        var folder = Directory.CreateDirectory(Path.Combine(dir, "wallpapers")).FullName;
        var image = Path.Combine(dir, "image.png");
        using (var src = new System.Drawing.Bitmap(100, 50))
        {
            using (var g = System.Drawing.Graphics.FromImage(src)) g.Clear(System.Drawing.Color.Red);
            src.Save(image, System.Drawing.Imaging.ImageFormat.Png);
        }
        string copy = VideoWallpaper.ImportOne(image, folder);
        Check(copy != VideoWallpaper.ImportOne(image, folder) && Directory.GetFiles(folder).Length == 2, "duplicate import");
        using var still = VideoWallpaper.DecodeFrame(copy, 0, 20, 20);
        Check(still.GetPixel(10,10).R == 255, "image crop");
        Layout(cfg);
        Search();
        CacheRefresh();
        Interface();
    }

    private static void Layout(Config cfg)
    {
        var groups = cfg.LaunchGroups!;
        groups[0].Items.AddRange(["cat.jpg","dog.lnk"]);
        cfg.Save();
        var initial = groups[0].Name;
        LayoutHistory.SaveSnapshot(cfg);
        LayoutHistory.Organize(groups[0]);
        cfg.Save();
        Check(groups[0].Items[0] == "dog.lnk" && cfg.Layout.Count == 1, "organize history");
        string path = Path.Combine(Config.Dir, "config.json");
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Check(!cfg.Layout.Undo(cfg) && cfg.Layout.Count == 1 && !cfg.Layout.CanRedo &&
                ReferenceEquals(groups, cfg.LaunchGroups) && groups[0].Items[0] == "dog.lnk", "failed undo rollback");
        }
        Check(cfg.Layout.Undo(cfg) && cfg.LaunchGroups![0].Items[0] == "cat.jpg", "undo");
        Check(cfg.Layout.Undo(cfg, true) && cfg.LaunchGroups![0].Items[0] == "dog.lnk", "redo");
        cfg.LaunchGroups![0].Name = "renamed";
        cfg.LaunchGroups[0].Items.Remove("dog.lnk");
        cfg.LaunchGroups[1].Items.Add("extra.txt");
        cfg.Save();
        Check(!cfg.Layout.Undo(cfg), "history kept across file changes");
        groups = cfg.LaunchGroups;
        cfg.TodoPanel.Collapsed = !cfg.TodoPanel.Collapsed;
        bool collapsed = cfg.TodoPanel.Collapsed;
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            bool failed = false;
            try { LayoutHistory.RestoreSnapshot(cfg, LayoutHistory.Snapshots().Single()); }
            catch (IOException) { failed = true; }
            Check(failed && ReferenceEquals(groups, cfg.LaunchGroups) && groups[0].Name == "renamed" &&
                cfg.TodoPanel.Collapsed == collapsed, "failed snapshot rollback");
        }
        cfg.Save();
        Check(Config.Load().LaunchGroups![0].Name == "renamed", "unrelated save retained original layout");
        LayoutHistory.RestoreSnapshot(cfg, LayoutHistory.Snapshots().Single());
        Check(cfg.LaunchGroups[0].Name == initial && cfg.LaunchGroups.SelectMany(g => g.Items)
            .Order().SequenceEqual(["cat.jpg","extra.txt"]), "snapshot resurrected a file or lost a new reference");
    }

    private static void Search()
    {
        Check(Arithmetic.Evaluate("-(3+1.5)*2 / .5") == "-18" && Arithmetic.Evaluate("1/0") == null &&
              Arithmetic.Evaluate("1+2x") == null && Arithmetic.Evaluate(new string('-',300)) == null, "arithmetic grammar");
        var today = new DateOnly(2024, 2, 28);
        Check(QuickActions.Todo("明天 测试", today) == (today.AddDays(1), "测试"), "local day");
        Check(QuickActions.Results(">蓝牙").Count == 1 && QuickActions.Results("=3×4").Single().Name == "12" &&
            QuickActions.Results("+明天").Count == 0 && QuickActions.Results(">").All(i => i.Run != null), "commands");
        Check(QuickActions.NavigationPath("\"C:\\Program Files\\A B\\app.exe\"") == @"C:\Program Files\A B\app.exe" &&
              QuickActions.NavigationPath(@"C:\安全\..\文档") == @"C:\文档" &&
              QuickActions.NavigationPath("https://example.org") == null && QuickActions.NavigationPath(@"\\server\test") == null &&
              QuickActions.NavigationPath("C:\\file\" -run") == null && QuickActions.NavigationPath("D: 文件") == null &&
              QuickActions.Results(@">E:\不存在的资料\笔记.txt").Single().Name.StartsWith("打开位置"), "explicit path navigation");
        var packet = new byte[44];
        void Put(int i, int n) => System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(i), n);
        Put(0, 1); Put(4, 1); Put(12, 3); Put(20, 1); Put(24, 28); Put(28, 1); Put(36, 1);
        packet[32] = (byte)'x'; packet[40] = (byte)'y';
        Check(EverythingSearch.ParseList2(packet, 1)?.Single() == new EverythingSearch.Hit(@"y\x", 1), "folder flag");
        Put(20, 0);
        Check(EverythingSearch.ParseList2(packet, 1)?.Single().Folder == false, "file flag");
        Put(24, 3000);
        Check(EverythingSearch.ParseList2(packet, 1) == null, "truncated result accepted");
        Check(SearchMemory.Under(@"D:\data\file", @"d:\DATA\") && !SearchMemory.Under(@"D:\dataset", @"D:\data"), "directory boundary");
        App.Config.PresentationPrivacy = true;
        ClipboardHistory.Record("secret");
        SearchMemory.Record("::hidden", "hidden", "hidden");
        Check(!SearchMemory.Known("::hidden") && ClipboardHistory.Items.Count == 0, "privacy");
        App.Config.PresentationPrivacy = false;
        var icon = new System.Windows.Media.DrawingImage();
        for (int i=0;i<512;i++) IconHelper.Remember($"icon{i}|48", icon);
        Check(IconHelper.TryGetCached("icon0",48,out _), "hot entry");
        IconHelper.Remember("overflow|48",icon);
        Check(IconHelper.TryGetCached("icon0",48,out _) && !IconHelper.TryGetCached("icon1",48,out _) &&
            IconHelper.CachedBytes <= 32*1024*1024, "LRU eviction");
    }

    private static void CacheRefresh()
    {
        var path = Path.Combine(Config.Dir, "expired-item.txt");
        File.WriteAllText(path, "a");
        Check(!LaunchSearch.VisiblePath(path, true), "cold UI search probed synchronously");
        var pending = new System.Windows.Threading.DispatcherFrame();
        var deadline = Stopwatch.StartNew();
        var pump = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(15) };
        pump.Tick += (_, _) =>
        {
            if (deadline.ElapsedMilliseconds < 3000 && !LaunchSearch.VisiblePath(path, true)) return;
            pump.Stop();
            pending.Continue = false;
        };
        pump.Start();
        System.Windows.Threading.Dispatcher.PushFrame(pending);
        Check(LaunchSearch.VisiblePath(path, true), "cold UI path never appeared");
        Check(LaunchSearch.Exists(path), "initial lookup");
        File.Delete(path);
        LaunchSearch.Expire(path);
        Check(LaunchSearch.Exists(path), "stale hit blocked on I/O");
        var frame = new System.Windows.Threading.DispatcherFrame();
        var elapsed = Stopwatch.StartNew();
        var tick = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        tick.Tick += (_, _) =>
        {
            if (elapsed.ElapsedMilliseconds < 3000 && LaunchSearch.Exists(path)) return;
            tick.Stop();
            frame.Continue = false;
        };
        tick.Start();
        System.Windows.Threading.Dispatcher.PushFrame(frame);
        Check(!LaunchSearch.Exists(path), "background refresh did not remove stale entry");
        File.WriteAllText(path, "b");
        LaunchSearch.ForgetExists(path);
        Check(LaunchSearch.Exists(path), "manual refresh stale");
        File.Delete(path);
        LaunchSearch.Expire(path);
        _ = LaunchSearch.Exists(path);
        LaunchSearch.ForgetExists(path);
        File.WriteAllText(path, "c");
        LaunchSearch.RememberFile(new FileInfo(path));
        System.Threading.Thread.Sleep(80);
        System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => {}, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        Check(LaunchSearch.Exists(path), "late result replaced watcher value");
    }

    private static void Interface()
    {
        var launcher = new Launchpad(scan: false);
        var search = (System.Windows.Controls.TextBox)launcher.FindName("Search");
        foreach (var text in new[] { ">", "=12*23", "+明天 提交报告", "@不存在" })
        {
            search.Text = text;
            typeof(Launchpad).GetMethod("Render", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly)!.Invoke(launcher, null);
            var content = (System.Windows.FrameworkElement)launcher.Content;
            content.Opacity = 1;
            content.RenderTransform = System.Windows.Media.Transform.Identity;
            content.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
            content.Arrange(new System.Windows.Rect(content.DesiredSize));
            var grid = (System.Windows.Controls.Panel)launcher.FindName("Grid");
            Check((text.StartsWith('@') ? 0 : text == ">" ? 10 : 1) <= grid.Children.OfType<System.Windows.Controls.Button>().Count(), "command tiles");
            if (text == ">") Render(content, "command");
        }
        CheckTileCache(launcher);
        launcher.Close();
        var strip = new System.Windows.Window();
        var top = new TopBar(strip);
        var topField = typeof(App).GetField("_top", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var oldTop = topField.GetValue(System.Windows.Application.Current);
        topField.SetValue(System.Windows.Application.Current, top);
        var at = DateTimeOffset.UtcNow;
        top.Journal.Update([
            new(LiveSource.Codex, LivePhase.Waiting, at, ThreadId: "example", Title: "确认数据导出选项"),
            new(LiveSource.Training, LivePhase.Running, at, InstanceId: "demo", Title: "模型训练",
                Indicator: "第 45 步", Detail: "训练 2/4 轮 · 损失 0.425")
                { Location = new TrainingLocation(Config.Dir, "demo", "demo.log"), Insight = "Loss 0.47 → 0.425" },
            new(LiveSource.Edge, LivePhase.Complete, at)]);
        try
        {
        var select = typeof(SettingsWindow).GetMethod("Select", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        foreach (var section in new[] { "Dock 与顶栏", "桌面", "隐私与提醒", "诊断", "动态壁纸", "任务中心", "额度" })
        {
            var settings = (SettingsWindow)Activator.CreateInstance(typeof(SettingsWindow), nonPublic:true)!;
            var filter = typeof(SettingsWindow).GetField("_taskFilter", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            filter.SetValue(null, section == "额度" ? "额度" : "全部");
            select.Invoke(settings, [section == "额度" ? "任务中心" : section]);
            filter.SetValue(null, "全部");
            var scroll = (System.Windows.Controls.ScrollViewer)typeof(SettingsWindow).GetField("_scroll", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(settings)!;
            var page = (System.Windows.FrameworkElement)scroll.Content;
            page.BeginAnimation(System.Windows.UIElement.OpacityProperty, null);
            page.RenderTransform = System.Windows.Media.Transform.Identity;
            var content = (System.Windows.FrameworkElement)settings.Content;
            content.Measure(new System.Windows.Size(760,620));
            content.Arrange(new System.Windows.Rect(0,0,760,620));
            Check(content.ActualWidth > 0, "settings layout");
            Render(content, section);
            settings.Close();
        }
        }
        finally
        {
            topField.SetValue(System.Windows.Application.Current, oldTop);
            top.Close();
            strip.Close();
        }
    }

    private static void CheckTileCache(Launchpad launcher)
    {
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var tile = typeof(Launchpad).GetMethod("Tile", flags)!;
        var trim = typeof(Launchpad).GetMethod("TrimTiles", flags)!;
        var cache = (System.Collections.IDictionary)typeof(Launchpad).GetField("_tiles", flags)!.GetValue(launcher)!;
        var icon = new System.Windows.Media.DrawingImage();
        object Use(int i, bool disk = true)
        {
            string path = Path.Combine(Config.Dir, $"test-{i}.txt");
            IconHelper.Remember(path + "|96", icon);
            return tile.Invoke(launcher, [new LaunchSearch.Item($"test-{i}", path, Disk: disk)])!;
        }
        var first = Use(0);
        for (int i = 1; i < 128; i++) Use(i);
        Check(ReferenceEquals(first, Use(0)), "hidden tile recreated");
        Use(128);
        trim.Invoke(launcher, [128]);
        Check(cache.Count == 128 && ReferenceEquals(first, Use(0)) &&
            !cache.Contains(Path.Combine(Config.Dir, "test-1.txt")), "tile eviction order");
        Check(!ReferenceEquals(first, Use(0, false)), "disk badge persisted across views");
        trim.Invoke(launcher, [0]);
        Check(cache.Count == 0, "tile cache clear");
    }

    private static void Render(System.Windows.FrameworkElement content, string section)
    {
        if (Environment.GetEnvironmentVariable("WINBAR_TEST_UI") is not { Length: > 0 } folder) return;
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)content.ActualWidth, (int)content.ActualHeight,
            96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        var backdrop = new System.Windows.Media.DrawingVisual();
        using (var g = backdrop.RenderOpen())
            g.DrawRectangle(new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(32,34,40)), null, new System.Windows.Rect(content.RenderSize));
        bitmap.Render(backdrop);
        bitmap.Render(content);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(folder, section + ".png"));
        encoder.Save(stream);
    }
}
