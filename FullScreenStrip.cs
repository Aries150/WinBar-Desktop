using System;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using ManagedShell;
using ManagedShell.AppBar;

namespace WinBar
{
    /// <summary>
    /// Invisible, non-reserving app bar whose only job is to tell its bar when a full-screen app is in
    /// front. It fixes two ways ManagedShell's detection can leave the bars hidden for good:
    /// <list type="bullet">
    /// <item>base.OnFullScreenEnter sometimes ignores the app and stays Topmost. ManagedShell only calls
    /// OnFullScreenLeave while !Topmost, so reporting "full screen" in that case can never be undone.</item>
    /// <item>On Windows 8+ ManagedShell only re-checks on shell events. A missed one leaves the state stale,
    /// so while hidden we check the foreground window ourselves and restore the bars if it isn't full screen.</item>
    /// </list>
    /// </summary>
    public abstract class FullScreenStrip : AppBarWindow
    {
        public event Action<bool>? FullScreenChanged;
        public bool IsFullScreen { get; private set; }

        private readonly DispatcherTimer _watch;

        protected FullScreenStrip(ShellManager shell, AppBarScreen screen, AppBarEdge edge, double size)
            : base(shell.AppBarManager, shell.ExplorerHelper, shell.FullScreenHelper, screen, edge, AppBarMode.None, size)
        {
            _watch = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
            _watch.Tick += (s, e) => VerifyStillFullScreen();
            Closed += (s, e) => _watch.Stop();
        }

        private IntPtr OwnHandle => new WindowInteropHelper(this).Handle;

        protected override void OnFullScreenEnter(FullScreenApp app)
        {
            base.OnFullScreenEnter(app);
            if (Topmost) return;   // base ignored this app; see the class summary
            if (!FullScreenCheck.IsFullScreen(app.hWnd, OwnHandle))
            {
                // e.g. a maximized window on a screen without a taskbar: the bars should stay usable.
                base.OnFullScreenLeave();
                return;
            }
            SetFullScreen(true);
        }

        protected override void OnFullScreenLeave()
        {
            base.OnFullScreenLeave();
            SetFullScreen(false);
        }

        private void SetFullScreen(bool value)
        {
            if (IsFullScreen == value) return;
            IsFullScreen = value;
            if (value) _watch.Start(); else _watch.Stop();
            FullScreenChanged?.Invoke(value);
        }

        private void VerifyStillFullScreen()
        {
            IntPtr fg = Native.GetForegroundWindow();
            if (fg == IntPtr.Zero) return;   // mid-switch; decide on a later tick
            // A topmost overlay (game bar, Steam overlay…) over a full-screen app doesn't end full screen.
            if (!Native.IsDesktop(fg) && !Native.IsOwnWindow(fg) && FullScreenCheck.IsTopmost(fg)) return;
            if (FullScreenCheck.IsFullScreen(fg, OwnHandle)) return;
            Config.Log($"{Title}: full-screen state was stale (foreground {Native.ClassOf(fg)}); restoring bars");
            OnFullScreenLeave();
        }
    }

    internal static class FullScreenCheck
    {
        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }

        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr h);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] private static extern int MapWindowPoints(IntPtr from, IntPtr to, ref RECT r, int n);
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);
        [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr mon, ref MONITORINFO mi);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(IntPtr h, int index);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);

        public static bool IsTopmost(IntPtr hwnd) => (GetWindowLong(hwnd, -20 /*GWL_EXSTYLE*/) & 0x8 /*WS_EX_TOPMOST*/) != 0;

        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h, int attr, out RECT value, int size);

        /// <summary>
        /// True when the foreground window (another app's) is maximized, full screen, or otherwise fills the
        /// work area of its monitor (e.g. a window-tab group in its full-screen frame). The bars then only
        /// come out on a click on the edge, so dragging a scroll bar or reaching for a corner doesn't pop them up.
        /// </summary>
        private static long _fillsAt;
        private static bool _fills;

        /// <summary>Like <see cref="ForegroundFillsScreenNow"/>, reused for a moment: both bars ask on every tick.</summary>
        public static bool ForegroundFillsScreen()
        {
            long now = Environment.TickCount64;
            if (now - _fillsAt >= 200) { _fills = ForegroundFillsScreenNow(); _fillsAt = now; }
            return _fills;
        }

        private static long _coversAt;
        private static bool _covers;

        /// <summary>
        /// True when the foreground window covers its whole monitor without being maximized (a borderless or
        /// full-screen game or video). Reused for a moment like <see cref="ForegroundFillsScreen"/>.
        /// </summary>
        public static bool ForegroundCoversMonitor()
        {
            long now = Environment.TickCount64;
            if (now - _coversAt >= 200)
            {
                IntPtr fg = Native.GetForegroundWindow();
                _covers = IsFullScreen(fg, fg);
                _coversAt = now;
            }
            return _covers;
        }

        public static bool ForegroundFillsScreenNow()
        {
            IntPtr hwnd = Native.GetForegroundWindow();
            if (hwnd == IntPtr.Zero || Native.IsDesktop(hwnd) || Native.IsOwnWindow(hwnd)) return false;
            if (!IsWindowVisible(hwnd) || Native.IsIconic(hwnd)) return false;
            if (IsZoomed(hwnd)) return true;
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(MonitorFromWindow(hwnd, 2 /*MONITOR_DEFAULTTONEAREST*/), ref mi)) return false;
            if (DwmGetWindowAttribute(hwnd, 9 /*DWMWA_EXTENDED_FRAME_BOUNDS*/, out RECT r, Marshal.SizeOf<RECT>()) != 0
                && !GetWindowRect(hwnd, out r)) return false;
            const int slop = 12;   // px; a frame drawn a little inside the work area still counts
            var w = mi.rcWork;
            return r.Left <= w.Left + slop && r.Top <= w.Top + slop && r.Right >= w.Right - slop && r.Bottom >= w.Bottom - slop;
        }

        /// <summary>
        /// True when <paramref name="hwnd"/> is a visible, non-maximized window of another app that covers
        /// the whole monitor <paramref name="reference"/> is on. Uses the client rect for framed windows,
        /// like ManagedShell does.
        /// </summary>
        public static bool IsFullScreen(IntPtr hwnd, IntPtr reference)
        {
            if (hwnd == IntPtr.Zero || Native.IsDesktop(hwnd) || Native.IsOwnWindow(hwnd)) return false;
            if (!IsWindowVisible(hwnd) || Native.IsIconic(hwnd) || IsZoomed(hwnd)) return false;
            if (DwmGetWindowAttribute(hwnd, 14 /*DWMWA_CLOAKED*/, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return false;

            IntPtr mon = MonitorFromWindow(reference, 2 /*MONITOR_DEFAULTTONEAREST*/);
            if (MonitorFromWindow(hwnd, 2) != mon) return false;
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(mon, ref mi)) return false;

            uint style = (uint)GetWindowLong(hwnd, -16 /*GWL_STYLE*/);
            bool framed = (style & 0xC40000u) == 0xC40000u || (style & 0x80040000u) == 0x80040000u || (style & 0x80800000u) == 0x80800000u;
            RECT r;
            if (framed) { GetClientRect(hwnd, out r); MapWindowPoints(hwnd, IntPtr.Zero, ref r, 2); }
            else GetWindowRect(hwnd, out r);

            var m = mi.rcMonitor;
            return r.Left <= m.Left && r.Top <= m.Top && r.Right >= m.Right && r.Bottom >= m.Bottom;
        }
    }
}
