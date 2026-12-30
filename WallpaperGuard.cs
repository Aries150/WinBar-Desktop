using System;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace WinBar
{
    /// <summary>
    /// Holds the video wallpaper while nobody can see it: a maximized or full-screen window covers the
    /// primary screen, or the laptop runs on battery. Checked once a second.
    /// </summary>
    internal static class WallpaperGuard
    {
        private delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc p, IntPtr l);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr h);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(Native.POINT p, uint flags);
        [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr m, ref MONITORINFO mi);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);

        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int L, T, R, B; }
        [StructLayout(LayoutKind.Sequential)] private struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public int dwFlags; }

        private const int WS_EX_TRANSPARENT = 0x20;
        private static DispatcherTimer? _timer;
        private static long _next;
        internal static void ResetRotation() => _next = Environment.TickCount64 + Math.Max(1, App.Config.RotationMinutes) * 60000L;

        public static void Start()
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += (s, e) => Check();
            _timer.Start();
        }

        public static void Stop()
        {
            _timer?.Stop();
            ClearRetry();
        }

        private static long _retryAt;
        private static int _attempt;
        private static string? _pendingVideo;
        internal static void ClearRetry()
        {
            _attempt = 0;
            _pendingVideo = null;
        }

        // Explorer can replace its child windows in stages. Retry a missing parent without
        // changing user selection, resetting rotation or repeatedly restarting a broken codec.
        internal static void Attach(string video)
        {
            _pendingVideo = null;
            // A covered startup should not pay for a complete decoder just to pause it.
            if (!App.Wallpaper.IsRunning)
                App.Wallpaper.SetSuspended(VideoWallpaper.IsVideo(video) && ShouldSuspend(App.Config));
            if (App.Wallpaper.Start(video)) { ClearRetry(); return; }
            if (_attempt == 0) Config.Log("Wallpaper: waiting for desktop window");
            if (_attempt >= 5) { Config.Log("Wallpaper: desktop unavailable"); return; }
            _pendingVideo = video;
            _retryAt = Environment.TickCount64 + (1000L << _attempt++);
        }

        private static void Check()
        {
            var cfg = App.Config;
            if (!cfg.WallpaperEnabled) return;
            if (App.Wallpaper.NeedsReattach) { App.StartWallpaper(); return; }
            if (!App.Wallpaper.IsRunning)
            {
                if (_pendingVideo is { } video && Environment.TickCount64 >= _retryAt)
                {
                    try { Attach(video); }
                    catch (Exception ex) { Config.Log("Wallpaper retry: " + ex.GetType().Name); }
                }
                return;
            }
            bool rotating = cfg.RotationMinutes > 0;
            bool idle = App.Wallpaper.Paused || App.Wallpaper.StaticImage;
            if (idle && (!rotating || Environment.TickCount64 < _next)) return;
            bool suspended = ShouldSuspend(cfg);
            App.Wallpaper.SetSuspended(suspended);
            if (rotating && !suspended && Environment.TickCount64 >= _next)
            {
                ResetRotation();
                try { WallpaperRotation.Next(); } catch (Exception ex) { Config.Log("Rotation: " + ex.Message); }
            }
        }

        private static bool ShouldSuspend(Config cfg) => TodoReminder.Locked || Hotkeys.PausedFor != null
            || cfg.WallpaperPauseOnBattery && OnBattery() || cfg.WallpaperPauseWhenCovered && DesktopCovered();

        private static bool OnBattery() => Native.GetSystemPowerStatus(out var s) && s.ACLineStatus == 0;

        /// <summary>True when some visible, non-minimized window fills the primary monitor's work area.</summary>
        private static IntPtr _covering;
        private static bool DesktopCovered()
        {
            var primary = MonitorFromPoint(new Native.POINT(), 1 /*MONITOR_DEFAULTTOPRIMARY*/);
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(primary, ref mi)) return false;
            var work = mi.rcWork;

            bool covered = false;
            bool Inspect(IntPtr h, IntPtr l)
            {
                if (!IsWindowVisible(h) || Native.IsIconic(h) || Native.IsOwnWindow(h)) return true;
                if (MonitorFromWindow(h, 0) != primary) return true;
                long ex = Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE).ToInt64();
                if ((ex & (WS_EX_TRANSPARENT | Native.WS_EX_TOOLWINDOW)) != 0) return true;   // overlays such as game bars
                if (DwmGetWindowAttribute(h, 14 /*DWMWA_CLOAKED*/, out int cloaked, 4) == 0 && cloaked != 0) return true;
                string cls = Native.ClassOf(h);
                if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd") return true;
                if (!GetWindowRect(h, out var r)) return true;
                // Pause even if a narrow band of the wallpaper remains visible.
                long shown = (long)Math.Max(0, Math.Min(r.R, work.R) - Math.Max(r.L, work.L)) * Math.Max(0, Math.Min(r.B, work.B) - Math.Max(r.T, work.T));
                long whole = (long)(work.R - work.L) * (work.B - work.T);
                if (IsZoomed(h) || shown * 100 >= whole * 93)
                {
                    _covering = h;
                    covered = true;
                    return false;
                }
                return true;
            }
            // Revalidate the full predicate, including geometry and virtual desktop.
            // The same maximized window often stays visible for hours.
            if (_covering != IntPtr.Zero && !Inspect(_covering, IntPtr.Zero)) return true;
            _covering = IntPtr.Zero;
            EnumWindows(Inspect, IntPtr.Zero);
            return covered;
        }
    }
}
