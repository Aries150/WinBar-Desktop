using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace WinBar
{
    /// <summary>
    /// Browser-style tabs for any app windows, after WindowTabs (github.com/leafOfTree/WindowTabs, MIT):
    /// windows are never reparented. A group's windows stay top-level at the same frame, the inactive
    /// ones stacked right behind the active one, and a small strip of tabs sits on the active window's
    /// top edge.
    ///
    /// Merge: drag a window by its title bar while holding Shift and release it over another window's
    /// title bar (or its tabs). Split: drag a tab off the strip; the window follows the mouse.
    /// </summary>
    internal static class WindowTabs
    {
        private static readonly List<TabGroup> Groups = new();
        private static W.WinEventProc? _proc;   // kept referenced while hooked
        private static IntPtr _hookSystem, _hookObject;

        // Title-bar drag in progress (any app), and where it would be dropped.
        private static IntPtr _dragging;
        private static W.RECT _dragStart;
        private static IntPtr _dropTarget;
        private static long _shiftSeenAt;
        private static DropHighlight? _highlight;

        /// <summary>
        /// Window events arrive a little after the fact, so a Shift let go together with the mouse may
        /// already read as up when the drag ends; it still counts if it was down this recently.
        /// </summary>
        private const long ShiftGraceMs = 400;
        private static readonly DispatcherTimer DragTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };

        public static void Start()
        {
            if (_proc != null) return;
            _proc = OnEvent;
            const uint flags = W.WINEVENT_OUTOFCONTEXT | W.WINEVENT_SKIPOWNPROCESS;
            _hookSystem = W.SetWinEventHook(W.EVENT_SYSTEM_FOREGROUND, W.EVENT_SYSTEM_MINIMIZESTART, IntPtr.Zero, _proc, 0, 0, flags);
            _hookObject = W.SetWinEventHook(W.EVENT_OBJECT_DESTROY, W.EVENT_OBJECT_NAMECHANGE, IntPtr.Zero, _proc, 0, 0, flags);
            DragTimer.Tick -= DragTick;
            DragTimer.Tick += DragTick;
        }

        /// <summary>Unhooks and dissolves every group; the windows stay where they are.</summary>
        public static void Stop()
        {
            if (_proc == null) return;
            W.UnhookWinEvent(_hookSystem);
            W.UnhookWinEvent(_hookObject);
            _proc = null;
            StopWheelHook();
            DragTimer.Stop();
            _dragging = _dropTarget = Moving = IntPtr.Zero;
            _shiftSeenAt = 0;
            foreach (var g in Groups.ToList()) Dissolve(g);
            _highlight?.Close();
            _highlight = null;
        }

        internal static TabGroup? GroupOf(IntPtr hwnd) => Groups.FirstOrDefault(g => g.Windows.Contains(hwnd));

        private static void OnEvent(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
        {
            if (_proc == null || (hook != _hookSystem && hook != _hookObject) ||
                hwnd == IntPtr.Zero || idObject != 0 || idChild != 0) return;
            try
            {
                switch (evt)
                {
                    case W.EVENT_SYSTEM_FOREGROUND: GroupOf(hwnd)?.OnForeground(hwnd); break;
                    case W.EVENT_SYSTEM_MOVESIZESTART: OnMoveStart(hwnd); break;
                    case W.EVENT_SYSTEM_MOVESIZEEND: OnMoveEnd(hwnd); break;
                    case W.EVENT_SYSTEM_MINIMIZESTART: GroupOf(hwnd)?.OnMinimize(hwnd); break;
                    case W.EVENT_OBJECT_LOCATIONCHANGE:
                        if (GroupOf(hwnd) is { } g && g.Active == hwnd) g.RequestFollow();
                        break;
                    case W.EVENT_OBJECT_DESTROY: Remove(hwnd); break;
                    case W.EVENT_OBJECT_HIDE:
                        // Chromium hides a window just before destroying it; apps going to the tray hide for good.
                        if (GroupOf(hwnd) != null)
                        {
                            var check = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
                            check.Tick += (s, e) => { check.Stop(); if (!W.IsWindow(hwnd) || !W.IsWindowVisible(hwnd)) Remove(hwnd); };
                            check.Start();
                        }
                        break;
                    // Titles can wait while a tab is dragged; the strip is redrawn when the drag ends.
                    case W.EVENT_OBJECT_NAMECHANGE when Moving == IntPtr.Zero: GroupOf(hwnd)?.Strip.Refresh(); break;
                }
            }
            catch (Exception ex) { Config.Log("WindowTabs: " + ex); }
        }

        #region Shift-drag to merge

        private static void OnMoveStart(IntPtr hwnd)
        {
            if (!IsCandidate(hwnd)) return;
            if (_dragging != IntPtr.Zero) CancelMove();
            _missedMoveTicks = 0;
            if (GroupOf(hwnd) is { } g && g.Active == hwnd) { Moving = hwnd; g.BeginMove(); }
            _dragging = hwnd;
            _shiftSeenAt = 0;
            W.GetWindowRect(hwnd, out _dragStart);
            DragTimer.Start();
            UpdateDrop();
        }

        private static void DragTick(object? sender, EventArgs e)
        {
            if (_dragging == IntPtr.Zero) return;
            // End events can be lost when an app closes mid-drag. Do not merge on a
            // timeout, and check the native move loop so keyboard moves keep working.
            uint thread = Native.GetWindowThreadProcessId(_dragging, out _);
            var info = new W.GUITHREADINFO { cbSize = Marshal.SizeOf<W.GUITHREADINFO>() };
            if (thread == 0 || (W.GetGUIThreadInfo(thread, ref info) && (info.flags & 2 /*GUI_INMOVESIZE*/) == 0))
            {
                if (++_missedMoveTicks >= 4) CancelMove();
                return;
            }
            _missedMoveTicks = 0;
            UpdateDrop();
        }

        private static int _missedMoveTicks;
        private static void CancelMove()
        {
            var previous = Moving;
            _dragging = _dropTarget = Moving = IntPtr.Zero;
            _missedMoveTicks = 0;
            DragTimer.Stop();
            _highlight?.Hide();
            if (previous != IntPtr.Zero) GroupOf(previous)?.EndMove();
        }

        /// <summary>While Shift is held, finds the title bar under the cursor and highlights it.</summary>
        private static void UpdateDrop()
        {
            _dropTarget = IntPtr.Zero;
            long now = Environment.TickCount64;
            if ((Native.GetAsyncKeyState(0x10 /*VK_SHIFT*/) & 0x8000) != 0) _shiftSeenAt = now;
            if (_shiftSeenAt != 0 && now - _shiftSeenAt <= ShiftGraceMs)
            {
                Native.GetCursorPos(out var p);
                var own = GroupOf(_dragging);
                _dropTarget = TargetAt(p, own?.Windows ?? new List<IntPtr> { _dragging }, own);
            }
            if (_dropTarget == IntPtr.Zero) { _highlight?.Hide(); return; }
            _highlight ??= new DropHighlight();
            var f = Frame(_dropTarget);
            int zone = (int)(TitleZone * Scale(_dropTarget));
            _highlight.ShowAt(new W.RECT { Left = f.Left, Top = f.Top, Right = f.Right, Bottom = f.Top + zone });
        }

        private static void OnMoveEnd(IntPtr hwnd)
        {
            if (hwnd == Moving)
            {
                Moving = IntPtr.Zero;
                GroupOf(hwnd)?.EndMove();
            }
            if (hwnd != _dragging) return;
            UpdateDrop();
            var target = _dropTarget;
            _dragging = _dropTarget = IntPtr.Zero;
            DragTimer.Stop();
            _highlight?.Hide();

            W.GetWindowRect(hwnd, out var r);
            bool resized = r.Width != _dragStart.Width || r.Height != _dragStart.Height;
            if (target != IntPtr.Zero && !resized) Merge(hwnd, target);
            else GroupOf(hwnd)?.Follow();
        }

        /// <summary>Height of the title-bar band that takes a dropped window, in logical pixels.</summary>
        private const double TitleZone = 40;

        /// <summary>
        /// The window whose title bar (or tab strip) is at the point, if the topmost window there is one
        /// that can take tabs. Windows being dragged are skipped.
        /// </summary>
        private static IntPtr TargetAt(Native.POINT p, ICollection<IntPtr> exclude, TabGroup? own)
        {
            foreach (var g in Groups)
            {
                if (g == own || !g.Strip.IsVisible) continue;
                W.GetWindowRect(g.Strip.Handle, out var sr);
                if (sr.Contains(p)) return g.Active;
            }
            for (var h = W.GetTopWindow(IntPtr.Zero); h != IntPtr.Zero; h = W.GetWindow(h, W.GW_HWNDNEXT))
            {
                if (exclude.Contains(h) || !W.IsWindowVisible(h) || !IsCandidate(h)) continue;
                var f = Frame(h);
                if (!f.Contains(p)) continue;
                // The topmost real window under the cursor decides: a window covering a title bar blocks it.
                return p.Y < f.Top + TitleZone * Scale(h) ? h : IntPtr.Zero;
            }
            return IntPtr.Zero;
        }

        private static void Merge(IntPtr dragged, IntPtr target)
        {
            var from = GroupOf(dragged);
            var moving = from?.Windows.ToList() ?? new List<IntPtr> { dragged };
            if (from != null) Dissolve(from);
            var to = GroupOf(target);
            if (to == null)
            {
                to = new TabGroup(target);
                Groups.Add(to);
            }
            foreach (var w in moving) if (!to.Windows.Contains(w)) to.Windows.Add(w);
            to.Activate(dragged, focus: true);
            Config.Log($"WindowTabs: merged {moving.Count} window(s) into a group of {to.Windows.Count}");
        }

        #endregion

        #region Ctrl+wheel to switch tabs

        private static System.Threading.CancellationTokenSource? _wheelStop;

        /// <summary>Snapshot of where each group takes Ctrl+wheel, for the hook thread.</summary>
        private static volatile (W.RECT Rect, TabGroup Group, IntPtr Active, IntPtr Strip)[] _hitAreas =
            Array.Empty<(W.RECT, TabGroup, IntPtr, IntPtr)>();

        internal static void UpdateHitAreas()
        {
            _hitAreas = Groups.Where(g => g.HitRect.Width > 0).Select(g => (g.HitRect, g, g.Active, g.Strip.Handle)).ToArray();
            // A low-level mouse hook sits in the path of every mouse move (window drags included), so it
            // is only installed while Ctrl is held down and a group exists.
            if (Groups.Count > 0 && _proc != null) { CtrlTimer.Tick -= CtrlTick; CtrlTimer.Tick += CtrlTick; CtrlTimer.Start(); }
            else { CtrlTimer.Stop(); StopWheelHook(); }
        }

        private static readonly DispatcherTimer CtrlTimer = new() { Interval = TimeSpan.FromMilliseconds(60) };

        private static void CtrlTick(object? sender, EventArgs e)
        {
            if ((Native.GetAsyncKeyState(0x11 /*VK_CONTROL*/) & 0x8000) != 0) StartWheelHook();
            else StopWheelHook();
        }

        private static void StopWheelHook()
        {
            _wheelStop?.Cancel();
            _wheelStop = null;
        }

        /// <summary>The front tab being moved or resized by the user, if any.</summary>
        internal static IntPtr Moving;

        /// <summary>
        /// Ctrl+wheel over a tab group's strip or front window shows the previous (up) or next (down) tab.
        /// The hook runs on its own thread so a busy UI thread never stalls the mouse.
        /// </summary>
        internal static bool WheelTargetsGroup(IntPtr root, IntPtr foreground, IntPtr active, IntPtr strip) =>
            root != IntPtr.Zero && active != IntPtr.Zero && (root == active || root == strip) &&
            (foreground == active || (strip != IntPtr.Zero && foreground == strip));

        private static void StartWheelHook()
        {
            if (_wheelStop != null) return;
            var stop = _wheelStop = new System.Threading.CancellationTokenSource();
            var token = stop.Token;
            var dispatcher = Application.Current.Dispatcher;
            int wheelRest = 0;
            TabGroup? last = null;
            W.HookProc proc = (code, wParam, lParam) =>
            {
                if (code >= 0 && wParam.ToInt32() == 0x020A /*WM_MOUSEWHEEL*/ && !token.IsCancellationRequested &&
                    (Native.GetAsyncKeyState(0x11 /*VK_CONTROL*/) & 0x8000) != 0)
                {
                    var p = new Native.POINT { X = Marshal.ReadInt32(lParam, 0), Y = Marshal.ReadInt32(lParam, 4) };
                    var root = Native.GetAncestor(Native.WindowFromPoint(p), 2 /*GA_ROOT*/);
                    var foreground = Native.GetForegroundWindow();
                    foreach (var (rect, group, active, strip) in _hitAreas)
                    {
                        if (!rect.Contains(p) || !WheelTargetsGroup(root, foreground, active, strip)) continue;
                        if (last != group) { last = group; wheelRest = 0; }
                        wheelRest += (short)(Marshal.ReadInt32(lParam, 8) >> 16);
                        int steps = wheelRest / 120;
                        wheelRest -= steps * 120;
                        if (steps != 0) dispatcher.BeginInvoke(() =>
                        {
                            if (Groups.Contains(group) && Moving == IntPtr.Zero && Native.GetCursorPos(out var now) &&
                                group.HitRect.Contains(now) && WheelTargetsGroup(Native.GetAncestor(Native.WindowFromPoint(now), 2),
                                    Native.GetForegroundWindow(), group.Active, strip))
                                group.Step(-steps);
                        });
                        return (IntPtr)1;
                    }
                    last = null;
                }
                return W.CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
            };
            var thread = new System.Threading.Thread(() =>
            {
                uint id = W.GetCurrentThreadId();
                W.PeekMessage(out _, IntPtr.Zero, 0, 0, 0); // create queue before a possible WM_QUIT
                using var registration = token.Register(() => W.PostThreadMessage(id, 0x0012, IntPtr.Zero, IntPtr.Zero));
                var hook = W.SetWindowsHookEx(14 /*WH_MOUSE_LL*/, proc, W.GetModuleHandle(null), 0);
                if (hook != IntPtr.Zero)
                {
                    while (!token.IsCancellationRequested && W.GetMessage(out _, IntPtr.Zero, 0, 0) > 0) { }
                    W.UnhookWindowsHookEx(hook);
                }
                else Config.Log("Tab wheel hook unavailable");
                GC.KeepAlive(proc);
                dispatcher.BeginInvoke(() => { if (_wheelStop == stop) _wheelStop = null; stop.Dispose(); });
            }) { IsBackground = true, Name = "TabWheelHook" };
            thread.Start();
        }

        #endregion

        #region Leaving a group

        private static void Remove(IntPtr hwnd)
        {
            if (hwnd == _dragging) CancelMove();
            if (GroupOf(hwnd) is not { } g) return;
            bool wasActive = g.Active == hwnd;
            g.Windows.Remove(hwnd);
            if (g.Windows.Count < 2) { Dissolve(g); return; }
            if (wasActive) g.Activate(g.Windows[^1], focus: false);
            else g.Strip.Refresh();
        }

        internal static void Dissolve(TabGroup g)
        {
            if (g.Fullscreen) g.SetFullscreen(false);
            Groups.Remove(g);
            g.Close();
            UpdateHitAreas();
        }

        /// <summary>Takes a window out of its group; with <paramref name="drag"/> it follows the mouse until released.</summary>
        /// <summary>
        /// The strip's empty part was dragged: the front tab's own move loop takes over the mouse, as when
        /// dragging a title bar (the tabs behind follow when it ends). Out of full screen first, like
        /// dragging a maximized window down: the window comes back under the cursor, held at the same
        /// spot along its width.
        /// </summary>
        internal static void DragGroup(TabGroup g)
        {
            var a = g.Active;
            Native.GetCursorPos(out var p);
            if (g.Fullscreen)
            {
                var full = Frame(a);
                double along = full.Width > 0 ? (double)(p.X - full.Left) / full.Width : 0.5;
                g.SetFullscreen(false, keepNormal: true);
                var f = Frame(a);
                int w = f.Width, h = f.Height, stripH = (int)(TabStrip.StripHeight * Scale(a));
                // The strip sits right above the window: keep it under the cursor.
                var to = new W.RECT { Left = p.X - (int)(w * along), Top = p.Y + stripH / 2 };
                to.Right = to.Left + w;
                to.Bottom = to.Top + h;
                SetFrame(a, to, async: false);
                g.Follow();
            }
            Native.ForceForeground(a);
            Mouse.Capture(null);
            W.ReleaseCapture();
            W.PostMessage(a, W.WM_SYSCOMMAND, (IntPtr)W.SC_DRAGMOVE, IntPtr.Zero);
        }

        internal static void Detach(TabGroup g, IntPtr hwnd, bool drag)
        {
            bool wasActive = g.Active == hwnd;
            g.Windows.Remove(hwnd);
            if (g.Windows.Count < 2) Dissolve(g);
            else if (wasActive) g.Activate(g.Windows[^1], focus: false);
            else g.Strip.Refresh();

            if (W.IsZoomed(hwnd) || Native.IsIconic(hwnd)) W.ShowWindow(hwnd, W.SW_RESTORE);
            var f = Frame(hwnd);
            double s = Scale(hwnd);
            Native.GetCursorPos(out var p);
            var to = drag
                ? new W.RECT { Left = p.X - Math.Min((int)(120 * s), f.Width / 2), Top = p.Y - (int)(14 * s) }
                : new W.RECT { Left = f.Left + (int)(40 * s), Top = f.Top + (int)(40 * s) };
            to.Right = to.Left + f.Width;
            to.Bottom = to.Top + f.Height;
            SetFrame(hwnd, to, async: false);
            Native.ForceForeground(hwnd);
            if (drag)
            {
                // Hand the still-pressed mouse to the window's own move loop, like a browser tab torn off.
                Mouse.Capture(null);
                W.ReleaseCapture();
                W.PostMessage(hwnd, W.WM_SYSCOMMAND, (IntPtr)W.SC_DRAGMOVE, IntPtr.Zero);
            }
        }

        #endregion

        #region Window helpers

        /// <summary>A normal app window: top-level, unowned, with a frame, not WinBar's and not the shell's.</summary>
        internal static bool IsCandidate(IntPtr h)
        {
            if (!W.IsWindowVisible(h) || Native.IsOwnWindow(h)) return false;
            if (W.GetWindow(h, W.GW_OWNER) != IntPtr.Zero) return false;
            long style = Native.GetWindowLongPtr(h, W.GWL_STYLE).ToInt64();
            long ex = Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE).ToInt64();
            if ((ex & (Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE)) != 0) return false;
            if ((style & W.WS_CAPTION) != W.WS_CAPTION && (style & W.WS_THICKFRAME) == 0) return false;
            if (W.DwmGetWindowAttribute(h, W.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return false;
            string cls = Native.ClassOf(h);
            return cls is not ("Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd");
        }

        /// <summary>The visible frame (without the invisible resize borders), in physical pixels.</summary>
        internal static W.RECT Frame(IntPtr h)
        {
            if (W.DwmGetWindowAttribute(h, W.DWMWA_EXTENDED_FRAME_BOUNDS, out W.RECT r, Marshal.SizeOf<W.RECT>()) == 0) return r;
            W.GetWindowRect(h, out r);
            return r;
        }

        /// <summary>Moves a window so its visible frame lands on <paramref name="frame"/>.</summary>
        internal static void SetFrame(IntPtr h, W.RECT frame, bool async)
        {
            W.GetWindowRect(h, out var wr);
            var fr = Frame(h);
            int l = frame.Left - (fr.Left - wr.Left), t = frame.Top - (fr.Top - wr.Top);
            int r = frame.Right + (wr.Right - fr.Right), b = frame.Bottom + (wr.Bottom - fr.Bottom);
            uint flags = W.SWP_NOZORDER | W.SWP_NOACTIVATE | W.SWP_NOOWNERZORDER | (async ? W.SWP_ASYNCWINDOWPOS : 0);
            W.SetWindowPos(h, IntPtr.Zero, l, t, r - l, b - t, flags);
        }

        internal static double Scale(IntPtr h)
        {
            uint dpi = W.GetDpiForWindow(h);
            return dpi == 0 ? 1 : dpi / 96.0;
        }

        internal static string Title(IntPtr h)
        {
            var sb = new StringBuilder(512);
            W.GetWindowText(h, sb, sb.Capacity);
            return sb.ToString();
        }

        internal static ImageSource? IconOf(IntPtr h)
        {
            Native.GetWindowThreadProcessId(h, out uint pid);
            var proc = W.OpenProcess(W.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (proc == IntPtr.Zero) return null;
            try
            {
                var sb = new StringBuilder(1024);
                int len = sb.Capacity;
                return W.QueryFullProcessImageName(proc, 0, sb, ref len) ? IconHelper.Get(sb.ToString(), 32) : null;
            }
            finally { W.CloseHandle(proc); }
        }

        #endregion
    }

    /// <summary>Windows shown as tabs of one another. The first in <see cref="Windows"/> order is the leftmost tab.</summary>
    internal sealed class TabGroup
    {
        public readonly List<IntPtr> Windows = new();
        public IntPtr Active;
        public TabStrip Strip { get; private set; }
        private W.RECT _synced;   // the frame the windows behind were last moved to

        /// <summary>
        /// Keep ordinary windows at valid locations even if WinBar exits during a drag.
        /// While moving, translate the others without resizing. Do the final layout on release.
        /// The strip drops its blur meanwhile, since a moving acrylic window is slow to compose.
        /// </summary>
        public void BeginMove()
        {
            _dragOffsets.Clear();
            var frame = WindowTabs.Frame(Active);
            foreach (var w in Windows)
                if (w != Active && !Native.IsIconic(w) && !W.IsZoomed(w) && W.GetWindowRect(w, out var r))
                    _dragOffsets[w] = (r.Left - frame.Left, r.Top - frame.Top);
            // Avoid cross-process ownership during a drag to keep other windows responsive.
            Strip.SetOwner(IntPtr.Zero);
            W.SetWindowPos(Strip.Handle, W.HWND_TOPMOST, 0, 0, 0, 0, W.SWP_NOMOVE | W.SWP_NOSIZE | W.SWP_NOACTIVATE);
            Strip.SetMoving(true);
            _moveStarted = Environment.TickCount64;
            _moveEvents = 0;
        }

        private readonly Dictionary<IntPtr, (int X, int Y)> _dragOffsets = new();
        private bool _followQueued;

        /// <summary>
        /// Some apps report many position changes per frame while dragged; the strip follows at most
        /// once per rendered frame, after the queued events are drained.
        /// </summary>
        public void RequestFollow()
        {
            _moveEvents++;
            if (_followQueued) return;
            _followQueued = true;
            Strip.Dispatcher.BeginInvoke(DispatcherPriority.Render, () => { _followQueued = false; if (!_dissolved) Follow(); });
        }

        /// <summary>Position events seen during the current drag, for the log.</summary>
        internal int _moveEvents;
        private long _moveStarted;

        public void EndMove()
        {
            _dragOffsets.Clear();
            Strip.SetMoving(false);
            W.SetWindowPos(Strip.Handle, W.HWND_NOTOPMOST, 0, 0, 0, 0, W.SWP_NOMOVE | W.SWP_NOSIZE | W.SWP_NOACTIVATE);
            long ms = Environment.TickCount64 - _moveStarted;
            if (ms > 300)
                Config.Log($"WindowTabs: drag of {Native.ClassOf(Active)} took {ms} ms, {_moveEvents} position events ({_moveEvents * 1000 / Math.Max(1, ms)}/s)");
            if (!W.IsWindow(Active)) return;
            Strip.Refresh();
            _synced = default;
            bool zoomed = W.IsZoomed(Active);
            foreach (var w in Windows)
            {
                if (w == Active || Native.IsIconic(w)) continue;
                // Dragging a maximized tab restores it (and snapping maximizes it): the others match.
                if (zoomed && !W.IsZoomed(w)) W.ShowWindowAsync(w, W.SW_MAXIMIZE);
                else if (!zoomed && W.IsZoomed(w)) W.ShowWindow(w, W.SW_SHOWNOACTIVATE);
            }
            Follow();
            Restack();
        }

        /// <summary>The group fills the screen below a full-width row of tabs.</summary>
        public bool Fullscreen { get; private set; }
        private W.RECT _restore;  // front tab's frame before full screen
        private bool _restoreZoomed;

        /// <summary>Strip plus front window, in physical pixels; where Ctrl+wheel switches tabs. Read by the mouse hook thread.</summary>
        public W.RECT HitRect;

        public TabGroup(IntPtr first)
        {
            Windows.Add(first);
            Active = first;
            Strip = NewStrip();
        }

        /// <summary>Brings a tab to the front at the group's frame and state; the others go right behind it.</summary>
        public void Activate(IntPtr hwnd, bool focus)
        {
            var previous = Active;
            Active = hwnd;
            if (hwnd != previous && W.IsWindow(previous) && !Native.IsIconic(previous))
            {
                if (W.IsZoomed(previous))
                {
                    if (!W.IsZoomed(hwnd)) W.ShowWindow(hwnd, W.SW_MAXIMIZE);
                }
                else
                {
                    if (W.IsZoomed(hwnd) || Native.IsIconic(hwnd)) W.ShowWindow(hwnd, W.SW_SHOWNOACTIVATE);
                    var front = WindowTabs.Frame(previous);
                    WindowTabs.SetFrame(hwnd, front, async: false);
                    WindowTabs.SetFrame(previous, Behind(front), async: true);
                }
            }
            else if (Native.IsIconic(hwnd)) W.ShowWindow(hwnd, W.SW_SHOWNOACTIVATE);
            if (focus) Native.ForceForeground(hwnd);
            _synced = WindowTabs.Frame(hwnd);
            Restack();
            Strip.Refresh();
            Place();
        }

        /// <summary>Shows the previous (<paramref name="delta"/> &lt; 0) or next tab, wrapping around at either end.</summary>
        public void Step(int delta)
        {
            int n = Windows.Count;
            if (n < 2) return;
            int i = ((Windows.IndexOf(Active) + delta) % n + n) % n;
            if (Windows[i] != Active) Activate(Windows[i], focus: true);
        }

        /// <param name="fromMaximize">Entered by maximizing a tab: leaving goes back to the normal size, not maximized again.</param>
        /// <param name="keepNormal">Leaving: stay at the normal size even if the group was maximized before (dragged out of full screen).</param>
        public void SetFullscreen(bool on, bool fromMaximize = false, bool keepNormal = false)
        {
            if (on == Fullscreen || !W.IsWindow(Active)) return;
            if (on)
            {
                _restoreZoomed = W.IsZoomed(Active) && !fromMaximize;
                if (W.IsZoomed(Active)) W.ShowWindow(Active, W.SW_RESTORE);
                _restore = WindowTabs.Frame(Active);
                Fullscreen = true;
                var full = FullFrame();
                foreach (var w in Windows)
                {
                    if (W.IsZoomed(w) || Native.IsIconic(w)) W.ShowWindow(w, W.SW_SHOWNOACTIVATE);
                    WindowTabs.SetFrame(w, w == Active ? full : Behind(full), async: false);
                }
                _synced = full;
            }
            else
            {
                Fullscreen = false;
                foreach (var w in Windows)
                    if (!Native.IsIconic(w)) WindowTabs.SetFrame(w, w == Active ? _restore : Behind(_restore), async: false);
                _synced = _restore;
                if (_restoreZoomed && !keepNormal) W.ShowWindow(Active, W.SW_MAXIMIZE);
            }
            Native.ForceForeground(Active);
            Restack();
            Strip.Refresh();
            Place();
        }

        /// <summary>The front tab's monitor work area, less the row of tabs on top.</summary>
        private W.RECT FullFrame()
        {
            var r = MonitorOf(Active).rcWork;
            r.Top += (int)(TabStrip.StripHeight * WindowTabs.Scale(Active)) + 1;   // + the row the tabs behind peek through
            return r;
        }

        /// <summary>
        /// Where a tab behind the front one sits: the same frame, one pixel taller at the top. Chromium and
        /// Some Chromium-based apps stop drawing a window that is completely covered, and then
        /// come up blank for a while when it is shown; a one-pixel row left uncovered keeps them drawing.
        /// </summary>
        internal static W.RECT Behind(W.RECT front)
        {
            front.Top -= 1;
            return front;
        }

        private static W.MONITORINFO MonitorOf(IntPtr h)
        {
            var mi = new W.MONITORINFO { cbSize = Marshal.SizeOf<W.MONITORINFO>() };
            W.GetMonitorInfo(W.MonitorFromWindow(h, 2 /*MONITOR_DEFAULTTONEAREST*/), ref mi);
            return mi;
        }

        public void OnForeground(IntPtr hwnd)
        {
            if (hwnd != Active) { Activate(hwnd, focus: false); return; }
            Restack();
            Place();
        }

        /// <summary>Minimizing the front tab minimizes the whole group, so the tabs behind don't show.</summary>
        public void OnMinimize(IntPtr hwnd)
        {
            if (hwnd != Active) return;
            foreach (var w in Windows)
                if (w != Active && !Native.IsIconic(w)) W.ShowWindowAsync(w, W.SW_SHOWMINNOACTIVE);
            Strip.Hide();
            HitRect = default;
            WindowTabs.UpdateHitAreas();
        }

        /// <summary>The front tab moved or resized: the strip and the tabs behind follow it.</summary>
        public void Follow()
        {
            Place();
            if (Native.IsIconic(Active) || W.IsZoomed(Active)) return;
            var f = WindowTabs.Frame(Active);
            if (f.Equals(_synced)) return;
            if (WindowTabs.Moving == Active)
            {
                if (f.Left != _synced.Left || f.Top != _synced.Top)
                    foreach (var (w, offset) in _dragOffsets)
                        if (Windows.Contains(w) && w != Active && !Native.IsIconic(w) && !W.IsZoomed(w))
                            W.SetWindowPos(w, IntPtr.Zero, f.Left + offset.X, f.Top + offset.Y, 0, 0,
                                W.SWP_NOSIZE | W.SWP_NOZORDER | W.SWP_NOACTIVATE | W.SWP_NOOWNERZORDER | W.SWP_ASYNCWINDOWPOS);
                _synced = f;
                return;
            }
            _synced = f;
            foreach (var w in Windows)
                if (w != Active && !Native.IsIconic(w) && !W.IsZoomed(w)) WindowTabs.SetFrame(w, Behind(f), async: true);
        }

        private void Restack()
        {
            foreach (var w in Windows)
                if (w != Active && !Native.IsIconic(w))
                    W.SetWindowPos(w, Active, 0, 0, 0, 0,
                        W.SWP_NOMOVE | W.SWP_NOSIZE | W.SWP_NOACTIVATE | W.SWP_NOOWNERZORDER | W.SWP_ASYNCWINDOWPOS);
        }

        /// <summary>
        /// Puts the strip on the front tab: just above its top edge when there's room, otherwise (maximized
        /// or at the top of the screen) inside the title bar, left of the caption buttons.
        /// </summary>
        public void Place()
        {
            var a = Active;
            if (!W.IsWindowVisible(a) || Native.IsIconic(a))
            {
                Strip.Hide();
                HitRect = default;
                WindowTabs.UpdateHitAreas();
                return;
            }
            var f = WindowTabs.Frame(a);
            double s = WindowTabs.Scale(a);
            var mi = new W.MONITORINFO { cbSize = Marshal.SizeOf<W.MONITORINFO>() };
            W.GetMonitorInfo(W.MonitorFromWindow(a, 2 /*MONITOR_DEFAULTTONEAREST*/), ref mi);

            // Maximizing a tab is how the group goes full screen: the row of tabs takes the top of the
            // screen and the windows fill the rest, instead of the strip squeezing into the title bar.
            if (!Fullscreen && W.IsZoomed(a) && WindowTabs.Moving != a)
            {
                SetFullscreen(true, fromMaximize: true);
                return;
            }
            // A maximized tab would cover the row of tabs: put it back into the full-screen frame instead.
            if (Fullscreen && W.IsZoomed(a))
            {
                W.ShowWindow(a, W.SW_RESTORE);
                WindowTabs.SetFrame(a, FullFrame(), async: false);
                f = WindowTabs.Frame(a);
            }

            double tabWidth = Strip.TabWidth;
            int w, h = (int)(TabStrip.StripHeight * s), x, y;
            if (Fullscreen)
            {
                Strip.FitRow(Windows.Count, mi.rcWork.Width / s);
                x = mi.rcWork.Left; y = mi.rcWork.Top; w = mi.rcWork.Width;
            }
            else
            {
                w = (int)(Strip.WidthFor(Windows.Count, f.Width / s) * s);
                if (!W.IsZoomed(a) && f.Top - h >= mi.rcWork.Top) { x = f.Left + (int)(10 * s); y = f.Top - h; }
                else { x = Math.Max(f.Left, f.Right - w - (int)(150 * s)); y = f.Top + (int)(2 * s); }
            }
            if (Strip.TabWidth != tabWidth) Strip.Refresh();

            HitRect = new W.RECT { Left = Math.Min(x, f.Left), Top = Math.Min(y, f.Top), Right = Math.Max(x + w, f.Right), Bottom = Math.Max(y + h, f.Bottom) };
            WindowTabs.UpdateHitAreas();

            if (!Strip.IsVisible) Strip.Show();
            // Owned by the front tab, the strip stays right above it in the z-order (a background process
            // cannot raise its own window over the foreground one) and hides with it on minimize.
            if (WindowTabs.Moving != a && Strip.SetOwner(a) && Native.GetForegroundWindow() == a)
                W.SetWindowPos(a, W.HWND_TOP, 0, 0, 0, 0, W.SWP_NOMOVE | W.SWP_NOSIZE | W.SWP_NOACTIVATE | W.SWP_ASYNCWINDOWPOS);
            W.SetWindowPos(Strip.Handle, IntPtr.Zero, x, y, w, h, W.SWP_NOACTIVATE | W.SWP_NOZORDER);
        }

        /// <summary>A strip goes when the window owning it is destroyed; the group then gets a new one.</summary>
        private void OnStripClosed(object? sender, EventArgs e)
        {
            if (_dissolved) return;
            Strip = NewStrip();
            Strip.Refresh();
            if (W.IsWindow(Active)) Place();
        }

        private TabStrip NewStrip()
        {
            var strip = new TabStrip(this);
            strip.Closed += OnStripClosed;
            return strip;
        }

        private bool _dissolved;

        /// <summary>Removes the strip for good; the windows stay where they are.</summary>
        public void Close()
        {
            _dissolved = true;
            HitRect = default;
            Strip.SetOwner(IntPtr.Zero);
            Strip.Close();
        }
    }

    /// <summary>The row of tabs drawn on a group's front window.</summary>
    internal sealed class TabStrip : Window
    {
        public const double StripHeight = 34;
        private const double MaxTab = 210, MinTab = 92;
        private const double DragOutMargin = 24;

        private readonly TabGroup _group;
        private readonly StackPanel _row = new() { Orientation = Orientation.Horizontal };
        private readonly Dictionary<IntPtr, ImageSource?> _icons = new();
        private double _tabWidth = MaxTab;
        public double TabWidth => _tabWidth;

        public IntPtr Handle => new WindowInteropHelper(this).EnsureHandle();

        public TabStrip(TabGroup group)
        {
            _group = group;
            Title = "WinBar Tabs";
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            ShowActivated = false;
            Background = Brushes.Transparent;
            Left = Top = -32000;
            Width = MaxTab;
            Height = StripHeight;
            TextOptions.SetTextRenderingMode(this, TextRenderingMode.Grayscale);
            _full = new TextBlock
            {
                Style = (Style)FindResource("Glyph"), FontSize = 11, Width = 26, Height = 26, Padding = new Thickness(0, 7, 0, 0),
                TextAlignment = TextAlignment.Center, Foreground = FgDim, Background = Brushes.Transparent,
            };
            var fullBox = new Border { CornerRadius = new CornerRadius(7), Child = _full, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 0, 0) };
            fullBox.MouseEnter += (s, e) => fullBox.Background = HoverBg;
            fullBox.MouseLeave += (s, e) => fullBox.Background = Brushes.Transparent;
            fullBox.MouseLeftButtonDown += (s, e) => e.Handled = true;
            fullBox.MouseLeftButtonUp += (s, e) => _group.SetFullscreen(!_group.Fullscreen);
            DockPanel.SetDock(fullBox, Dock.Right);
            var panel = new DockPanel { LastChildFill = true };
            panel.Children.Add(fullBox);
            panel.Children.Add(_row);
            var strip = new Border { Background = Brushes.Transparent, Padding = new Thickness(4, 4, 4, 4), Child = panel };
            Content = strip;

            // The empty part of the strip works like a title bar: drag it to move the group (in full
            // screen, drag it down to get the windows back), double-click it to toggle full screen.
            Point? emptyDown = null;
            strip.MouseLeftButtonDown += (s, e) =>
            {
                if (e.ClickCount == 2) { emptyDown = null; _group.SetFullscreen(!_group.Fullscreen); return; }
                emptyDown = e.GetPosition(this);
                strip.CaptureMouse();
            };
            strip.MouseMove += (s, e) =>
            {
                if (emptyDown is not Point start || e.LeftButton != MouseButtonState.Pressed) return;
                var d = e.GetPosition(this) - start;
                bool moved = _group.Fullscreen ? d.Y > 8 : Math.Abs(d.X) > 4 || Math.Abs(d.Y) > 4;
                if (!moved) return;
                emptyDown = null;
                strip.ReleaseMouseCapture();
                WindowTabs.DragGroup(_group);
            };
            strip.MouseLeftButtonUp += (s, e) => { emptyDown = null; strip.ReleaseMouseCapture(); };
            SourceInitialized += (s, e) =>
            {
                Native.MakeNoActivate(Handle);
                Acrylic.Apply(this, Acrylic.LightTint, round: true, light: true);
            };
        }

        // Light palette: the strip sits on app windows, and most of them are light-themed.
        private static readonly Brush Fg = Frozen(0xE6, 0x1B, 0x1B, 0x1F);
        private static readonly Brush FgDim = Frozen(0x8C, 0x1B, 0x1B, 0x1F);
        private static readonly Brush HoverBg = Frozen(0x12, 0x00, 0x00, 0x00);
        private static readonly Brush ActiveBg = Frozen(0xFF, 0xFF, 0xFF, 0xFF);
        private static readonly Brush ActiveEdge = Frozen(0x1A, 0x00, 0x00, 0x00);

        private static Brush Frozen(byte a, byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
            brush.Freeze();
            return brush;
        }

        /// <summary>Button glyph at the strip's right end: enter or leave the full-screen tab view.</summary>
        private readonly TextBlock _full;
        public const double ButtonWidth = 30;

        /// <summary>Flat color instead of blur while the strip follows a window being dragged.</summary>
        public void SetMoving(bool moving) =>
            Acrylic.SetAccent(this, moving ? Color.FromRgb(0xF1, 0xF1, 0xF3) : Acrylic.LightTint, blur: !moving);

        private IntPtr _owner;

        /// <summary>Makes <paramref name="owner"/> (another app's window) own the strip; true when it changed.</summary>
        public bool SetOwner(IntPtr owner)
        {
            if (owner == _owner) return false;
            _owner = owner;
            Native.SetWindowLongPtr(Handle, W.GWLP_HWNDPARENT, owner);
            return true;
        }

        /// <summary>Strip width in logical pixels for <paramref name="count"/> tabs on a window that wide.</summary>
        public double WidthFor(int count, double windowWidth)
        {
            double room = Math.Max(MinTab * 2, windowWidth * 0.7 - 8);
            _tabWidth = Math.Clamp(room / Math.Max(1, count), MinTab, MaxTab);
            return _tabWidth * count + 8 + ButtonWidth;
        }

        /// <summary>Tab width when the strip spans a whole row <paramref name="width"/> wide.</summary>
        public void FitRow(int count, double width)
        {
            _tabWidth = Math.Clamp((width - 8 - ButtonWidth) / Math.Max(1, count), MinTab, MaxTab + 40);
        }

        public void Refresh()
        {
            _row.Children.Clear();
            foreach (var hwnd in _group.Windows) _row.Children.Add(MakeTab(hwnd));
            _full.Text = _group.Fullscreen ? "" : "";
            _full.ToolTip = _group.Fullscreen ? "退出全屏标签模式" : "全屏标签模式（Ctrl+滚轮切换标签）";
            // A row spanning the screen edge to edge has square corners; a strip on a window is rounded.
            Acrylic.SetRound(this, !_group.Fullscreen);
        }

        private FrameworkElement MakeTab(IntPtr hwnd)
        {
            bool active = hwnd == _group.Active;
            if (!_icons.TryGetValue(hwnd, out var icon)) _icons[hwnd] = icon = WindowTabs.IconOf(hwnd);
            string title = WindowTabs.Title(hwnd);

            var close = new TextBlock
            {
                Style = (Style)FindResource("Glyph"), Text = "", FontSize = 9, Width = 18, Height = 18,
                TextAlignment = TextAlignment.Center, Padding = new Thickness(0, 4, 0, 0),
                Foreground = FgDim, Visibility = active ? Visibility.Visible : Visibility.Hidden,
                ToolTip = "关闭窗口",
            };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var image = new Image { Source = icon, Width = 16, Height = 16, Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center };
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
            var text = new TextBlock
            {
                Style = (Style)FindResource("Label"), Text = title, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = active ? Fg : FgDim,
            };
            Grid.SetColumn(text, 1);
            Grid.SetColumn(close, 2);
            grid.Children.Add(image);
            grid.Children.Add(text);
            grid.Children.Add(close);

            var tab = new Border
            {
                Width = _tabWidth, CornerRadius = new CornerRadius(7), Padding = new Thickness(9, 0, 4, 0), Child = grid,
                Background = active ? ActiveBg : Brushes.Transparent,
                BorderBrush = active ? ActiveEdge : Brushes.Transparent, BorderThickness = new Thickness(1),
                ToolTip = title,
            };
            tab.MouseEnter += (s, e) => { close.Visibility = Visibility.Visible; if (!active) tab.Background = HoverBg; };
            tab.MouseLeave += (s, e) => { close.Visibility = active ? Visibility.Visible : Visibility.Hidden; if (!active) tab.Background = Brushes.Transparent; };
            close.MouseLeftButtonUp += (s, e) => { W.PostMessage(hwnd, W.WM_CLOSE, IntPtr.Zero, IntPtr.Zero); e.Handled = true; };
            close.MouseLeftButtonDown += (s, e) => e.Handled = true;

            Point? down = null;
            bool dragged = false;
            tab.MouseLeftButtonDown += (s, e) => { down = e.GetPosition(this); dragged = false; tab.CaptureMouse(); e.Handled = true; };
            tab.MouseMove += (s, e) =>
            {
                if (down is not Point start || e.LeftButton != MouseButtonState.Pressed) return;
                var p = e.GetPosition(this);
                if ((p - start).Length > 5) dragged = true;
                // Torn off once the pointer leaves the strip by a margin; inside it the drag does nothing yet.
                bool outside = p.X < -DragOutMargin || p.Y < -DragOutMargin || p.X > ActualWidth + DragOutMargin || p.Y > ActualHeight + DragOutMargin;
                if (dragged && outside)
                {
                    down = null;
                    tab.ReleaseMouseCapture();
                    WindowTabs.Detach(_group, hwnd, drag: true);
                }
            };
            tab.MouseLeftButtonUp += (s, e) =>
            {
                bool click = down != null && !dragged;
                down = null;
                tab.ReleaseMouseCapture();
                if (click) _group.Activate(hwnd, focus: true);
            };
            tab.MouseUp += (s, e) =>
            {
                if (e.ChangedButton == MouseButton.Middle) W.PostMessage(hwnd, W.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            };
            tab.MouseRightButtonUp += (s, e) => { ShowMenu(hwnd, tab); e.Handled = true; };
            return tab;
        }

        private void ShowMenu(IntPtr hwnd, FrameworkElement target)
        {
            var menu = new ContextMenu { PlacementTarget = target };
            var detach = new MenuItem { Header = "移出分组" };
            detach.Click += (s, e) => WindowTabs.Detach(_group, hwnd, drag: false);
            var close = new MenuItem { Header = "关闭窗口" };
            close.Click += (s, e) => W.PostMessage(hwnd, W.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            var dissolve = new MenuItem { Header = "解散分组" };
            dissolve.Click += (s, e) => WindowTabs.Dissolve(_group);
            var full = new MenuItem { Header = _group.Fullscreen ? "退出全屏标签模式" : "全屏标签模式" };
            full.Click += (s, e) => _group.SetFullscreen(!_group.Fullscreen);
            menu.Items.Add(detach);
            menu.Items.Add(close);
            menu.Items.Add(new Separator());
            menu.Items.Add(full);
            menu.Items.Add(dissolve);
            menu.IsOpen = true;
        }
    }

    /// <summary>Click-through marker over the title bar a Shift-dragged window would join.</summary>
    internal sealed class DropHighlight : Window
    {
        public DropHighlight()
        {
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            Left = Top = -32000;
            Width = Height = 10;
            Content = new Border
            {
                CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(2),
                BorderBrush = (Brush)Application.Current.FindResource("Accent"),
                Background = new SolidColorBrush(Color.FromArgb(0x40, 0x4C, 0xC2, 0xFF)),
                Child = new TextBlock
                {
                    Style = (Style)Application.Current.FindResource("Label"), Text = "松开鼠标，合并为标签",
                    HorizontalAlignment = HorizontalAlignment.Center,
                },
            };
            SourceInitialized += (s, e) =>
            {
                var h = new WindowInteropHelper(this).Handle;
                long ex = Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE).ToInt64();
                Native.SetWindowLongPtr(h, Native.GWL_EXSTYLE, new IntPtr(ex | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW | W.WS_EX_TRANSPARENT));
            };
        }

        public void ShowAt(W.RECT r)
        {
            if (!IsVisible) Show();
            W.SetWindowPos(new WindowInteropHelper(this).Handle, W.HWND_TOPMOST, r.Left, r.Top, r.Width, r.Height, W.SWP_NOACTIVATE);
        }
    }

    /// <summary>Win32 used by the window tabs.</summary>
    internal static class W
    {
        public delegate void WinEventProc(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

        public const uint WINEVENT_OUTOFCONTEXT = 0x0000, WINEVENT_SKIPOWNPROCESS = 0x0002;
        public const uint EVENT_SYSTEM_FOREGROUND = 0x0003, EVENT_SYSTEM_MOVESIZESTART = 0x000A, EVENT_SYSTEM_MOVESIZEEND = 0x000B;
        public const uint EVENT_SYSTEM_MINIMIZESTART = 0x0016;
        public const uint EVENT_OBJECT_DESTROY = 0x8001, EVENT_OBJECT_HIDE = 0x8003, EVENT_OBJECT_LOCATIONCHANGE = 0x800B, EVENT_OBJECT_NAMECHANGE = 0x800C;

        public const int GWL_STYLE = -16, GWLP_HWNDPARENT = -8;
        public const long WS_CAPTION = 0x00C00000, WS_THICKFRAME = 0x00040000;
        public const long WS_EX_TRANSPARENT = 0x00000020;
        public const uint GW_HWNDNEXT = 2, GW_HWNDPREV = 3, GW_OWNER = 4;
        public const int SW_SHOWNOACTIVATE = 4, SW_MAXIMIZE = 3, SW_SHOWMINNOACTIVE = 7, SW_RESTORE = 9;
        public const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10, SWP_NOOWNERZORDER = 0x200, SWP_ASYNCWINDOWPOS = 0x4000;
        public static readonly IntPtr HWND_TOP = IntPtr.Zero, HWND_TOPMOST = new(-1), HWND_NOTOPMOST = new(-2);
        public const int WM_CLOSE = 0x0010, WM_SYSCOMMAND = 0x0112, SC_DRAGMOVE = 0xF012;
        public const int DWMWA_EXTENDED_FRAME_BOUNDS = 9, DWMWA_CLOAKED = 14;
        public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left, Top, Right, Bottom;
            public int Width => Right - Left;
            public int Height => Bottom - Top;
            public bool Contains(Native.POINT p) => p.X >= Left && p.X < Right && p.Y >= Top && p.Y < Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }

        public delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);
        [StructLayout(LayoutKind.Sequential)] public struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }
        [StructLayout(LayoutKind.Sequential)]
        public struct GUITHREADINFO
        {
            public int cbSize, flags;
            public IntPtr active, focus, capture, menuOwner, moveSize, caret;
            public RECT caretRect;
        }
        [DllImport("user32.dll")] public static extern bool GetGUIThreadInfo(uint threadId, ref GUITHREADINFO info);
        [DllImport("user32.dll")] public static extern bool PeekMessage(out MSG msg, IntPtr hwnd, uint min, uint max, uint flags);
        [DllImport("user32.dll")] public static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr module, uint thread);
        [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] public static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);
        [DllImport("user32.dll")] public static extern bool PostThreadMessage(uint thread, uint msg, IntPtr w, IntPtr l);
        [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandle(string? name);
        [DllImport("user32.dll")] public static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventProc proc, uint pid, uint thread, uint flags);
        [DllImport("user32.dll")] public static extern bool UnhookWinEvent(IntPtr hook);
        [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsZoomed(IntPtr h);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] public static extern bool ShowWindowAsync(IntPtr h, int cmd);
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] public static extern IntPtr GetTopWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr h, uint cmd);
        [DllImport("user32.dll", SetLastError = true)] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] public static extern bool ReleaseCapture();
        [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);
        [DllImport("user32.dll")] public static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
        [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr h, int attr, out RECT value, int size);
        [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);
        [DllImport("kernel32.dll")] public static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern bool QueryFullProcessImageName(IntPtr proc, int flags, StringBuilder name, ref int size);
    }
}
