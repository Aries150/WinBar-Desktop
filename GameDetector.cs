using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;

namespace WinBar
{
    /// <summary>
    /// Pauses WinBar's hotkeys while a game is the foreground window, so combinations such as
    /// Ctrl+Space reach the game. A foreground program counts as a game when
    ///  - the user listed it as one (<see cref="Config.GameProcesses"/>), or
    ///  - it runs from a game library folder (Steam, Epic, WeGame, Riot, miHoYo, Xbox …), or
    ///  - Windows reports an exclusive full-screen Direct3D app, or its window covers the whole monitor
    /// unless the user listed it as not a game (<see cref="Config.NonGameProcesses"/>).
    /// </summary>
    internal static class GameDetector
    {
        private static DispatcherTimer? _timer;
        private static uint _lastPid;
        private static string? _lastPath;

        private static readonly string[] GameFolders =
        {
            @"\steamapps\common\", @"\Epic Games\", @"\WeGameApps\", @"\Riot Games\", @"\miHoYo\", @"\HoYoPlay\games\",
            @"\Ubisoft Game Launcher\games\", @"\EA Games\", @"\GOG Galaxy\Games\", @"\XboxGames\", @"\Blizzard\", @"\Netease\",
        };

        // Shell surfaces that can cover the screen but are never games.
        private static readonly HashSet<string> ShellApps = new(StringComparer.OrdinalIgnoreCase)
        {
            "explorer.exe", "SearchHost.exe", "StartMenuExperienceHost.exe", "ShellExperienceHost.exe",
            "LockApp.exe", "TextInputHost.exe", "ScreenClippingHost.exe", "SnippingTool.exe",
        };

        // Programs that go full screen for a moment or for work, never to play: screenshot tools draw a
        // full-screen layer to select from, presentations and video players fill the screen.
        internal static readonly HashSet<string> NotGames = new(StringComparer.OrdinalIgnoreCase)
        {
            "PixPin.exe", "Snipaste.exe", "ShareX.exe", "FSCapture.exe", "FastStoneCapture.exe", "Greenshot.exe",
            "Lightshot.exe", "Flameshot.exe", "PicPick.exe", "ScreenToGif.exe", "QQScreenShot.exe", "WeChatAppEx.exe",
            "POWERPNT.EXE", "wpp.exe", "wps.exe", "msedge.exe", "chrome.exe", "firefox.exe", "claude.exe",
            "PotPlayerMini64.exe", "PotPlayerMini.exe", "vlc.exe", "mpv.exe", "mpc-hc64.exe", "mpc-be64.exe",
            "Microsoft.Media.Player.exe", "Video.UI.exe", "PhotosApp.exe", "Photos.exe", "mstsc.exe",
        };

        /// <summary>
        /// A program judged a game only by filling the screen must keep doing so this long, so a
        /// screenshot tool's selection layer or a short full-screen moment doesn't release the hotkeys.
        /// </summary>
        private static readonly TimeSpan FullScreenGrace = TimeSpan.FromSeconds(3);
        private static string? _coverExe;
        private static DateTime _coverSince;

        public static void Start()
        {
            // A switch of program is seen at once; the timer catches a program going full screen later.
            _timer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
            _timer.Tick -= Tick;
            _timer.Tick += Tick;
            _timer.Start();
            App.ForegroundChanged -= OnForeground;
            App.ForegroundChanged += OnForeground;
            Tick(null, EventArgs.Empty);
        }

        public static void Stop() { _timer?.Stop(); App.ForegroundChanged -= OnForeground; }

        private static void OnForeground() => Tick(null, EventArgs.Empty);

        private static void Tick(object? sender, EventArgs e)
        {
            if (!App.Config.PauseHotkeysInGames) { Hotkeys.SetPausedFor(null); return; }
            var fg = Native.GetForegroundWindow();
            // WinBar's own windows (e.g. the top bar being clicked) keep whatever state we had.
            if (fg == IntPtr.Zero || Native.IsOwnWindow(fg)) return;
            var (exe, sure) = GameName(fg);
            if (exe != null && !sure)
            {
                // Full screen only: wait until it has stayed so for a while.
                if (!string.Equals(exe, _coverExe, StringComparison.OrdinalIgnoreCase)) { _coverExe = exe; _coverSince = DateTime.UtcNow; }
                if (DateTime.UtcNow - _coverSince < FullScreenGrace && Hotkeys.PausedFor == null) return;
            }
            else _coverExe = null;
            Hotkeys.SetPausedFor(exe);
        }

        /// <summary>
        /// The exe name of the game in this window, or null when it is not a game; <c>Sure</c> is false
        /// when the only sign is that it fills the screen.
        /// </summary>
        private static (string? Exe, bool Sure) GameName(IntPtr hwnd)
        {
            if (Native.IsDesktop(hwnd)) return (null, true);
            string? path = PathOf(hwnd);
            if (path == null) return (null, true);
            string exe = Path.GetFileName(path);

            if (App.Config.NonGameProcesses.Contains(exe, StringComparer.OrdinalIgnoreCase) || ShellApps.Contains(exe)) return (null, true);
            if (App.Config.GameProcesses.Contains(exe, StringComparer.OrdinalIgnoreCase)) return (exe, true);
            if (GameFolders.Any(f => path.Contains(f, StringComparison.OrdinalIgnoreCase)) &&
                !exe.Contains("launcher", StringComparison.OrdinalIgnoreCase)) return (exe, true);
            if (NotGames.Contains(exe)) return (null, true);
            if (SHQueryUserNotificationState(out int state) == 0 && state == 3 /*QUNS_RUNNING_D3D_FULL_SCREEN*/) return (exe, false);
            if (CoversMonitor(hwnd)) return (exe, false);
            return (null, true);
        }

        /// <summary>Exe path of the window's process (cached for the last process asked about).</summary>
        public static string? PathOf(IntPtr hwnd)
        {
            Native.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return null;
            if (pid == _lastPid) return _lastPath;
            string? path = null;
            var proc = OpenProcess(0x1000 /*PROCESS_QUERY_LIMITED_INFORMATION*/, false, pid);
            if (proc != IntPtr.Zero)
            {
                try
                {
                    var sb = new StringBuilder(1024);
                    int len = sb.Capacity;
                    if (QueryFullProcessImageName(proc, 0, sb, ref len)) path = sb.ToString();
                }
                finally { CloseHandle(proc); }
            }
            _lastPid = pid;
            _lastPath = path;
            return path;
        }

        /// <summary>Borderless full screen: no title bar, not maximized, and covering the whole monitor.</summary>
        private static bool CoversMonitor(IntPtr hwnd)
        {
            // With the taskbar hidden a maximized window spans the monitor too; that is not full screen.
            long style = Native.GetWindowLongPtr(hwnd, -16 /*GWL_STYLE*/).ToInt64();
            if (IsZoomed(hwnd) || (style & 0x00C00000) == 0x00C00000 /*WS_CAPTION*/) return false;
            if (!GetWindowRect(hwnd, out var r)) return false;
            var mon = MonitorFromWindow(hwnd, 2 /*MONITOR_DEFAULTTONEAREST*/);
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(mon, ref mi)) return false;
            var m = mi.rcMonitor;
            return r.Left <= m.Left && r.Top <= m.Top && r.Right >= m.Right && r.Bottom >= m.Bottom;
        }

        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] private struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }
        [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hWnd, uint flags);
        [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr mon, ref MONITORINFO info);
        [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out int state);
        [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageName(IntPtr proc, int flags, StringBuilder name, ref int size);
    }
}
