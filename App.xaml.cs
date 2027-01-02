using System;
using System.Threading;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using ManagedShell;
using ManagedShell.AppBar;
using ManagedShell.Common.Enums;

namespace WinBar
{
    public partial class App : Application
    {
        public static ShellManager Shell { get; private set; } = null!;
        internal static Config Config { get; private set; } = null!;

        /// <summary>Last foreground window that does not belong to WinBar.</summary>
        public static IntPtr LastForeground { get; private set; }
        public static event Action? ForegroundChanged;

        private const string InstanceName = "WinBar.SingleInstance";
        private Mutex? _mutex;
        private ExplorerState? _explorerState;
        private ShellWatchdog? _watchdog;
        private bool _cleanedUp;
        private DispatcherTimer? _iconTimer;
        private DispatcherTimer? _warmTimer;
        private SideBar? _side;
        private TopStrip? _strip;
        private LeftStrip? _leftStrip;
        private TopBar? _top;
        private TypingCatWindow? _typingCat;
        public static TopBar? TopBar => ((App)Current)._top;

        /// <summary>WinBar is closing its windows on purpose (exit, restart, end of the session).</summary>
        internal static bool Exiting { get; private set; }

        /// <summary>
        /// Keeps a long-lived WinBar window open when something else asks to close it (Alt+F4 on it,
        /// a program sending WM_CLOSE): a closed window can't be shown again, and later calls on it threw.
        /// </summary>
        internal static void KeepOpen(Window w, Func<bool>? allow = null) =>
            w.Closing += (s, e) => { if (!Exiting && allow?.Invoke() != true) e.Cancel = true; };
        private DispatcherTimer? _fgTimer;

        // WPF queues startup even if a test only pumps a nested DispatcherFrame.
        private readonly bool _resourcesOnly;
        public App() { }
        internal App(bool resourcesOnly) => _resourcesOnly = resourcesOnly;

        protected override void OnStartup(StartupEventArgs e)
        {
            if (_resourcesOnly) return;
            if (e.Args is ["--check-install"])
            {
                // Load desktop resources and native SQLite without taking over Explorer.
                try
                {
                    Theme.Load(this, "dark");
                    using var db = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
                    db.Open();
                    Shutdown(0);
                }
                catch { Shutdown(1); }
                return;
            }
            if (e.Args is ["--prepare-uninstall"])
            {
                if (!Autostart.IsInstalled) { Shutdown(1); return; }
                if (EventWaitHandle.TryOpenExisting(InstalledExitEvent, out var signal))
                {
                    using (signal) signal.Set();
                    // Wait for graceful cleanup of the installed app and its watchdog only.
                    var deadline = Stopwatch.StartNew();
                    while (InstalledCopyRunning() && deadline.Elapsed < TimeSpan.FromSeconds(12))
                        Thread.Sleep(150);
                }
                if (InstalledCopyRunning()) { Shutdown(2); return; }
                try { Autostart.RemoveInstalledTask(); }
                catch (Exception ex) { Config.Log("Remove startup task: " + ex.Message); }
                try { Autostart.RemoveLegacyShortcutAsync().GetAwaiter().GetResult(); }
                catch (Exception ex) { Config.Log("Remove startup shortcut: " + ex.Message); }
                Shutdown(0);
                return;
            }
            if (e.Args is ["--restore"])
            {
                Shutdown(ShellWatchdog.RequestRestore() ? 0 : 1);
                return;
            }
            if (e.Args.Length > 0 && e.Args[0] == "--shell-open")
            {
                Shutdown(AppLauncher.ShellOpen(e.Args));
                return;
            }
            if (e.Args.Length > 0 && e.Args[0] == "--watch")
            {
                if (e.Args.Length == 4 && int.TryParse(e.Args[1], out int watched) &&
                    Guid.TryParseExact(e.Args[3], "N", out var id)) Watch(watched, e.Args[2], id);
                else Shutdown();
                return;
            }

            bool showSettings = Array.IndexOf(e.Args, "--settings") >= 0;
            _mutex = new Mutex(true, InstanceName, out bool isNew);
            if (!isNew)
            {
                // "WinBar.exe --settings" while WinBar runs: ask the running one to open its settings.
                if (showSettings)
                    try { using var ev = EventWaitHandle.OpenExisting(SettingsEventName); ev.Set(); }
                    catch (Exception ex) { Config.Log("Settings request: " + ex.Message); }
                _mutex.Dispose(); _mutex = null; Shutdown(); return;
            }
            try
            {
                if (Array.IndexOf(e.Args, "--autostart") >= 0) WaitForExplorer();
                showSettingsAtStart = showSettings;
                StartWinBar(e);
            }
            catch (Exception ex)
            {
                Config.Log("Startup: " + ex);
                Cleanup();
                MessageBox.Show("WinBar 启动失败，已尝试恢复 Windows 桌面。详情见 WinBar 日志。", "WinBar");
                Shutdown(1);
            }
        }

        private void StartWinBar(StartupEventArgs e)
        {

            // A process the Task Scheduler starts (and every child of it, such as a restarted WinBar)
            // runs below normal priority unless the task says otherwise.
            try
            {
                using var me = System.Diagnostics.Process.GetCurrentProcess();
                if (me.PriorityClass != System.Diagnostics.ProcessPriorityClass.Normal)
                {
                    Config.Log($"Priority was {me.PriorityClass}; set to Normal");
                    me.PriorityClass = System.Diagnostics.ProcessPriorityClass.Normal;
                }
            }
            catch { }
            Config.Log($"Start {Environment.ProcessPath} ({string.Join(" ", e.Args)})");
            DispatcherUnhandledException += (s, ex) =>
            {
                Config.Log(ex.Exception.ToString());
                if (Exiting || ex.Exception is OutOfMemoryException) return;
                ex.Handled = true;
                // Return ownership to Explorer instead of running with a partially mutated UI.
                Dispatcher.BeginInvoke(DispatcherPriority.Send, () => { if (!Exiting) ExitWinBar(); });
            };
            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (s, ex) => { Config.Log("Task: " + ex.Exception); ex.SetObserved(); };
            AppDomain.CurrentDomain.UnhandledException += (s, ex) =>
            {
                Config.Log(ex.ExceptionObject.ToString() ?? "");
            };

            base.OnStartup(e);
            // Signing out or shutting down: Windows ends WinBar without the usual exit, so write what
            // is still waiting now. Explorer starts afresh in the next session, so nothing to restore.
            SessionEnding += (s, ev) =>
            {
                Config.Log("Session ending: " + ev.ReasonSessionEnding);
                Exiting = true;
                TryCleanup(SearchMemory.Flush);
            };
            Config = Config.Load();
            SafeMode = Array.IndexOf(e.Args, "--safe") >= 0 || Config.ReadOnlyReason != null;
            if (!SafeMode && Array.IndexOf(e.Args, "--autostart") >= 0)
                BluetoothLogin.Start(Config.DisconnectAudioOnLogin);
            Theme.Load(this, Config.Appearance);
            Theme.Watch();
            Motion.RegisterMenus();

            var original = ExplorerState.Capture();
            _watchdog = ShellWatchdog.Start(original, () => Dispatcher.BeginInvoke(() =>
            {
                if (Exiting || _cleanedUp) return;
                Config.Log("Desktop watchdog exited. Returning control to Explorer.");
                ExitWinBar();
            }));
            _explorerState = original;

            var cfg = ShellManager.DefaultShellConfig;
            cfg.EnableTasksService = true;
            cfg.AutoStartTasksService = true;
            cfg.TaskIconSize = IconSize.Large;
            cfg.EnableTrayService = true;
            cfg.AutoStartTrayService = true;
            Shell = new ShellManager(cfg);

            var screen = AppBarScreen.FromPrimaryScreen();
            _strip = new TopStrip(Shell, screen);
            _strip.Show();
            _leftStrip = new LeftStrip(Shell, screen);
            _leftStrip.Show();
            // The bars auto-hide by default and only appear on their own when pinned.
            _top = new TopBar(_strip);
            _top.Start();
            _side = new SideBar(Shell, _leftStrip);
            _side.Start();

            Shell.ExplorerHelper.HideExplorerTaskbar = true;
            // The desktop panels stand in for Explorer's icons.
            DesktopIcons.Enforce();
            // Explorer may (re)create the desktop after we start, e.g. at sign-in, so keep checking.
            _iconTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromSeconds(3) };
            _iconTimer.Tick += (s, ev) => { _watchdog?.Pulse(); DesktopIcons.Enforce(); };
            _iconTimer.Start();

            // Windows reports each foreground change; a slow check stays as a safety net in case an event
            // is missed (they are dropped while the UI thread is busy for a long time).
            _fgHook = Native.SetWinEventHook(0x0003 /*EVENT_SYSTEM_FOREGROUND*/, 0x0003, IntPtr.Zero, _fgProc,
                0, 0, 0x0000 /*WINEVENT_OUTOFCONTEXT*/);
            if (_fgHook == IntPtr.Zero) Config.Log("Foreground hook unavailable; polling");
            _fgTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(_fgHook == IntPtr.Zero ? 250 : 2000) };
            _fgTimer.Tick += (s, ev) => CheckForeground();
            _fgTimer.Start();

            // Popups of no-activate windows don't see clicks on the desktop or other apps,
            // so watch the mouse buttons and report presses outside WinBar.
            _clickTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(EdgeAutoHide.TickMs) };
            _clickTimer.Tick += PollButtons;
            _clickTimer.Start();

            if (!SafeMode)
            {
                StartWallpaper();
                try { Wallpaper.WatchFolder(); } catch (Exception ex) { Config.Log("Wallpaper folder: " + ex.Message); }
                WallpaperGuard.Start();
            }
            GoogleAgenda.Start(Shell.NotificationArea.TrayIcons);
            TodoReminder.Start();
            if (!SafeMode) DesktopFences.Start();

            Hotkeys.Register(0x0002 /*MOD_CONTROL*/, 0x20 /*VK_SPACE*/, () => Launchpad.Toggle());
            GameDetector.Start();
            EverythingSearch.Prepare();
            SearchMemory.Load();
            ClipboardHistory.Start();
            try { VolumeHud.Start(); } catch (Exception ex) { Config.Log("Volume indicator: " + ex); }
            _ = RemoveLegacyAutostartAsync();
            // Win key in a game: the dock and the top bar instead of the Start menu.
            WinKeyPeek.InGame = () => Hotkeys.PausedFor != null || (_strip?.IsFullScreen ?? false);
            WinKeyPeek.Tapped += () => { _side?.Peek(); _top?.Peek(); };
            WinKeyPeek.Start();
            _strip.FullScreenChanged += _ => RefreshTypingCat();
            Hotkeys.StateChanged += RefreshTypingCat;
            RefreshTypingCat();
            // Build the app library while idle, so the first Ctrl+Space opens at once.
            _warmTimer = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromSeconds(4) };
            _warmTimer.Tick += (s, ev) => { _warmTimer.Stop(); Launchpad.Prewarm(); };
            _warmTimer.Start();
            ListenForSettingsRequests();
            if (SafeMode) SettingsWindow.ShowSettings("诊断");
            else if (showSettingsAtStart) SettingsWindow.ShowSettings();
        }

        private const string InstalledExitEvent = "WinBar.Desktop.InstalledExit";

        private static bool InstalledCopyRunning()
        {
            bool running = false;
            foreach (var p in Process.GetProcessesByName("WinBar"))
            {
                using (p)
                {
                    try
                    {
                        if (p.Id != Environment.ProcessId &&
                            string.Equals(p.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
                            running = true;
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                }
            }
            return running;
        }

        private const string SettingsEventName = "WinBar.ShowSettings";
        internal static bool SafeMode { get; private set; }
        private bool showSettingsAtStart;

        private void ListenForSettingsRequests()
        {
            var ev = new EventWaitHandle(false, EventResetMode.AutoReset, SettingsEventName);
            var thread = new Thread(() =>
            {
                using var exit = Autostart.IsInstalled
                    ? new EventWaitHandle(false, EventResetMode.AutoReset, InstalledExitEvent) : null;
                WaitHandle[] requests = exit == null ? [ev] : [ev, exit];
                while (!_cleanedUp)
                {
                    int request = WaitHandle.WaitAny(requests);
                    if (_cleanedUp) return;
                    if (request == 1)
                    {
                        Dispatcher.BeginInvoke(() => { if (!Exiting) ExitWinBar(); });
                        return;
                    }
                    Dispatcher.BeginInvoke(() => SettingsWindow.ShowSettings());
                }
            }) { IsBackground = true, Name = "WinBar settings requests" };
            thread.Start();
        }

        private static async Task RemoveLegacyAutostartAsync()
        {
            try { await Autostart.RemoveLegacyShortcutAsync(); }
            catch (Exception ex) { Config.Log("Autostart migration: " + ex.Message); }
        }

        private static bool _sessionEnding;

        private async void Watch(int pid, string snapshot, Guid id)
        {
            SessionEnding += (s, e) => _sessionEnding = true;
            try
            {
                var explorerState = ExplorerState.Decode(snapshot);
                using var guard = new ShellWatchdog(id, create: false);
                using var process = Process.GetProcessById(pid);
                if (string.Equals(process.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
                {
                    var started = process.StartTime;
                    var reason = await guard.WaitForExitOrHang(process);
                    // Ended by sign-out or shutdown: not a crash, and restarting it would only hold Windows up.
                    if (_sessionEnding || Native.GetSystemMetrics(0x2000 /*SM_SHUTTINGDOWN*/) != 0)
                    {
                        Config.Log("WinBar ended with the session");
                    }
                    else if (reason != ShellWatchdog.Reason.Exited && !guard.Clean)
                    {
                        // The live instance still owns its mutex. Return control to Explorer
                        // without killing it. Our exit also requests cleanup when the UI resumes.
                        Config.Log($"Restoring Explorer ({reason}).");
                        RestoreDesktop(explorerState);
                    }
                    else if (!guard.Clean && RestoreAfterCrash(explorerState))
                    {
                        bool restart = process.ExitCode != 0 && DateTime.Now - started >= TimeSpan.FromSeconds(30);
                        Config.Log($"WinBar exited with 0x{process.ExitCode:X8}; explorer restored; restarting: {restart}");
                        if (restart)
                        {
                            await Task.Delay(1500);
                            using var replacement = Process.Start(ShellWatchdog.Self());
                        }
                    }
                }
            }
            catch (Exception ex) { Config.Log("Watchdog: " + ex.Message); }
            Shutdown();
        }

        private static bool RestoreAfterCrash(ExplorerState explorerState)
        {
            // A new, manually started WinBar may already own Explorer.
            using var instance = new Mutex(false, InstanceName);
            try { if (!instance.WaitOne(0)) return false; }
            catch (AbandonedMutexException) { }
            try { RestoreDesktop(explorerState); }
            finally { instance.ReleaseMutex(); }
            return true;
        }

        private static void RestoreDesktop(ExplorerState state)
        {
            try { state.Restore(afterCrash: true); }
            finally { TryCleanup(VolumeHud.ReleaseAfterCrash); }
        }

        /// <summary>
        /// Started at sign-in: wait (up to 30 s) until Explorer has created the taskbar and the desktop,
        /// then a little longer so the rest of the startup apps aren't competing with us.
        /// </summary>
        private static void WaitForExplorer()
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.Elapsed < TimeSpan.FromSeconds(30) &&
                   (Native.FindWindow("Shell_TrayWnd", null) == IntPtr.Zero || Native.FindWindow("Progman", null) == IntPtr.Zero))
                Thread.Sleep(500);
            Thread.Sleep(2000);
            Config.Log($"Autostart: Explorer ready after {sw.Elapsed.TotalSeconds:F1}s");
        }

        private IntPtr _fgHook;
        // Kept in a field: the hook calls it for as long as WinBar runs.
        private static readonly Native.WinEventProc _fgProc = (hook, ev, hwnd, obj, child, thread, time) => CheckForeground();

        private static void CheckForeground()
        {
            var fg = Native.GetForegroundWindow();
            if (fg == IntPtr.Zero || Native.IsOwnWindow(fg) || fg == LastForeground) return;
            LastForeground = fg;
            ForegroundChanged?.Invoke();
        }

        private DispatcherTimer? _clickTimer;

        internal void RefreshTypingCat()
        {
            if (Exiting) return;
            bool show = TypingCatWindow.ShouldShow(Config, SafeMode, TodoReminder.Locked,
                _strip?.IsFullScreen == true, Hotkeys.PausedFor != null);
            if (!show)
            {
                _typingCat?.Close();
                _typingCat = null;
                return;
            }
            if (_typingCat == null)
            {
                _typingCat = new TypingCatWindow();
                _typingCat.Closed += (_, _) => _typingCat = null;
                _typingCat.Show();
            }
            else _typingCat.Place();
        }

        internal void PausePointer(bool pause)
        {
            if (_clickTimer == null || Exiting) return;
            _buttonDown = _primaryDown = false;
            _clickTimer.IsEnabled = !pause;
            RefreshTypingCat();
        }
        // Shell flyout events for a drag can arrive just after the mouse button is released.
        private static long _lastPointerDown = -1000;
        internal static bool RecentPointerPress => Environment.TickCount64 - _lastPointerDown < 180;
        private bool _buttonDown, _primaryDown;
        internal static event Action<Native.POINT, bool>? PrimaryButtonChanged;

        private void PollButtons(object? sender, EventArgs e)
        {
            if (TodoReminder.Locked) return;
            using var sample = RuntimeStats.Pointer.Start();
            EdgeAutoHide.PollEdges();
            _typingCat?.Poll();
            // Read the short-press bit once. Polling it separately from each hidden
            // bar could let one bar consume a click intended for the other.
            short left = Native.GetAsyncKeyState(1), right = Native.GetAsyncKeyState(2);
            int both = (ushort)left | (ushort)right;
            bool idle = !_buttonDown && (both & 0x8001) == 0;
            if (_clickTimer != null)
            {
                int ms = RuntimeStats.PointerPeriod(idle && _typingCat == null && !EdgeAutoHide.NearEdge &&
                    Environment.TickCount64 - _lastPointerDown > 1500);
                if (_clickTimer.Interval.TotalMilliseconds != ms) _clickTimer.Interval = TimeSpan.FromMilliseconds(ms);
            }
            if (idle) return;
            bool down = (both & 0x8000) != 0;
            bool press = !_buttonDown && (both & 0x8001) != 0;
            if (down || press) _lastPointerDown = Environment.TickCount64;
            _buttonDown = down;
            int primary = Native.GetSystemMetrics(23 /*SM_SWAPBUTTON*/) != 0 ? right : left;
            bool held = (primary & 0x8000) != 0;
            bool start = !_primaryDown && (primary & 0x8001) != 0;
            bool end = !held && (_primaryDown || start);
            _primaryDown = held;
            if (!(press || start || end) || !EdgeAutoHide.Pointer(out var p)) return;
            if (press)
            {
                var hit = Native.WindowFromPoint(p);
                bool desktop = Native.IsDesktop(hit);
                if (hit == IntPtr.Zero || desktop || !Native.IsOwnWindow(hit)) OutsideClick?.Invoke();
                else _top?.DismissVolumeOutside(hit, p);
                if (start && desktop && Wallpaper.IsRunning) OnDesktopPress(p);
            }
            if (start) PrimaryButtonChanged?.Invoke(p, true);
            if (end) PrimaryButtonChanged?.Invoke(p, false);
        }
        private long _lastDesktopPress;
        private Native.POINT _lastDesktopPoint;

        internal static VideoWallpaper Wallpaper { get; } = new();

        public static void StartWallpaper()
        {
            VideoWallpaper.CancelPendingSelection();
            WallpaperGuard.ResetRotation();
            WallpaperGuard.ClearRetry();
            Wallpaper.Stop();
            if (SafeMode || !Config.WallpaperEnabled) return;
            try
            {
                if (VideoWallpaper.FindVideo() is { } video) WallpaperGuard.Attach(video);
            }
            catch (Exception ex) { Config.Log("Wallpaper: " + ex.Message); }
        }

        /// <summary>Double-clicking empty desktop pauses / resumes the video wallpaper.</summary>
        private void OnDesktopPress(Native.POINT p)
        {
            long now = Environment.TickCount64;
            bool dbl = now - _lastDesktopPress <= Native.GetDoubleClickTime()
                       && Math.Abs(p.X - _lastDesktopPoint.X) <= 4 && Math.Abs(p.Y - _lastDesktopPoint.Y) <= 4;
            if (dbl) { _lastDesktopPress = 0; Wallpaper.TogglePause(); }
            else { _lastDesktopPress = now; _lastDesktopPoint = p; }
        }

        /// <summary>A mouse button went down somewhere outside WinBar's windows.</summary>
        public static event Action? OutsideClick;

        /// <summary>Exits and starts a fresh instance after restoring Explorer and releasing the mutex.</summary>
        public void Restart() => StopWinBar(restart: true);

        public void ExitWinBar() => StopWinBar(restart: false);

        private void StopWinBar(bool restart)
        {
            Config.Log(restart ? "Restart requested" : "Exit requested");
            Cleanup();
            ReleaseInstance();

            if (restart)
            {
                try
                {
                    using var replacement = Process.Start(ShellWatchdog.Self())
                        ?? throw new InvalidOperationException("WinBar could not be started.");
                }
                catch (Exception ex)
                {
                    Config.Log("Restart: " + ex.Message);
                    MessageBox.Show("WinBar 重启失败，已尝试恢复 Windows 桌面。", "WinBar");
                }
            }
            Shutdown();
        }

        private void Cleanup()
        {
            if (_cleanedUp || _mutex == null) return;
            _cleanedUp = true;
            Exiting = true;
            _fgTimer?.Stop();
            if (_fgHook != IntPtr.Zero) { Native.UnhookWinEvent(_fgHook); _fgHook = IntPtr.Zero; }
            _clickTimer?.Stop();
            _iconTimer?.Stop();
            _warmTimer?.Stop();
            TryCleanup(SearchMemory.Flush);
            TryCleanup(BluetoothLogin.Stop);
            Hotkeys.StateChanged -= RefreshTypingCat;
            TryCleanup(() => _typingCat?.Close());
            TryCleanup(WinKeyPeek.Stop);
            TryCleanup(WallpaperGuard.Stop);
            TryCleanup(TodoReminder.Stop);
            TryCleanup(GoogleAgenda.Stop);
            TryCleanup(DesktopFences.Stop);
            TryCleanup(() => _top?.Close());
            TryCleanup(() => _side?.Close());
            foreach (var w in new AppBarWindow?[] { _leftStrip, _strip })
            {
                if (w == null) continue;
                TryCleanup(() => { w.AllowClose = true; w.Close(); });
            }
            TryCleanup(Wallpaper.Dispose);
            TryCleanup(Hotkeys.Dispose);
            TryCleanup(ClipboardHistory.Stop);
            TryCleanup(VolumeHud.Stop);
            if (Shell != null)
            {
                TryCleanup(() => Shell.ExplorerHelper.HideExplorerTaskbar = false);
                TryCleanup(Shell.Dispose);
            }
            try
            {
                _explorerState?.Restore(afterCrash: false);
                _watchdog?.MarkClean();
            }
            catch (Exception ex) { Config.Log("Desktop restore: " + ex.Message); }
            finally { _watchdog?.Dispose(); _watchdog = null; }
        }

        private static void TryCleanup(Action action)
        {
            try { action(); }
            catch (Exception ex) { Config.Log("Cleanup: " + ex); }
        }

        private void ReleaseInstance()
        {
            if (_mutex == null) return;
            _mutex.ReleaseMutex();
            _mutex.Dispose();
            _mutex = null;
        }

        protected override void OnExit(ExitEventArgs e)
        {
            Cleanup();
            ReleaseInstance();
            base.OnExit(e);
        }
    }
}
