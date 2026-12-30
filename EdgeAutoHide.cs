using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace WinBar
{
    /// <summary>
    /// Windows-taskbar-style auto-hide for a floating bar: it slides in when the cursor rests on the
    /// screen edge and slides out shortly after the cursor leaves. When pinned it simply stays shown.
    /// </summary>
    internal sealed class EdgeAutoHide
    {
        public enum Edge { Left, Right, Top, Bottom }

        internal const int TickMs = 40;
        private const int LeaveTicks = 10;
        private const double NearMargin = 16;      // DIPs around the bar that still count as "on it"

        private readonly Window _win;
        private readonly Edge _edge;
        private readonly Func<double> _shownPos;   // Left (side edges) or Top (top/bottom edges) while shown
        private readonly Func<Point, bool> _isTrigger;
        private readonly Func<bool> _isBusy;
        private readonly int _dwellTicks;
        private bool _started;
        private long _due;
        private static Native.POINT _cursor;
        private static bool _sampled;
        private static event Action<long>? Poll;

        internal static bool NearEdge { get; private set; }
        internal static void PollEdges()
        {
            NearEdge = false;
            _sampled = false;
            Poll?.Invoke(Environment.TickCount64);
        }

        internal static bool Pointer(out Native.POINT p)
        {
            if (!_sampled) _sampled = Native.GetCursorPos(out _cursor);
            p = _cursor;
            return _sampled;
        }
        private int _dwell, _away;
        private bool _pinned, _suppressed;
        /// <summary>
        /// When true (default), a maximized window in front means only a click on the edge brings the bar out.
        /// A bottom dock covers no scroll bar or window control, so it keeps coming out on hover then.
        /// </summary>
        public bool ClickOnlyOverMaximized { get; set; } = true;
        private Point? _pressAt;                   // where the left button went down on the edge (full screen)
        private const double ClickSlop = 6;        // DIPs the cursor may move during a click before it counts as a drag

        public bool Revealed { get; private set; }
        public event Action? StateChanged;

        private readonly Visual _dpiReference;

        /// <param name="dpiReference">An always-shown window (the app-bar strip) used to convert cursor pixels to DIPs.</param>
        public EdgeAutoHide(Window win, Visual dpiReference, Edge edge, Func<double> shownPos, Func<Point, bool> isTrigger, Func<bool> isBusy, int dwellMs)
        {
            _win = win;
            _dpiReference = dpiReference;
            _edge = edge;
            _shownPos = shownPos;
            _isTrigger = isTrigger;
            _isBusy = isBusy;
            _dwellTicks = Math.Max(1, dwellMs / TickMs);
            Poll += Tick;
            // A click in the game (or anywhere outside WinBar) ends a peek at once.
            App.OutsideClick += OnOutsideClick;
            App.PrimaryButtonChanged += OnPrimaryButton;
            _win.Closed += (_, _) =>
            {
                Poll -= Tick;
                App.OutsideClick -= OnOutsideClick;
                App.PrimaryButtonChanged -= OnPrimaryButton;
            };
        }

        private void OnOutsideClick() { if (_peeking) EndPeek(); }

        private bool _peeking;
        private long _peekUntil;
        private const int PeekMs = 5000;

        /// <summary>
        /// Shows the bar briefly even over a full-screen app (the Win key in a game). It stays while the
        /// pointer is on it, as usual, and goes when the pointer hasn't come within <see cref="PeekMs"/>, on a
        /// click elsewhere, or on a second call.
        /// </summary>
        public void Peek()
        {
            if (_peeking && Revealed) { EndPeek(); return; }
            _peeking = true;
            _peekUntil = Environment.TickCount64 + PeekMs;
            _dwell = _away = 0;
            Reveal();
        }

        private void EndPeek()
        {
            _peeking = false;
            if (Revealed && !EffectivelyPinned && !_isBusy()) Conceal();
        }

        public void Start(bool pinned)
        {
            _pinned = pinned;
            if (pinned) Reveal(animate: false);
            _started = true;
        }

        public bool Pinned
        {
            get => _pinned;
            set
            {
                _pinned = value;
                _away = 0;
                _due = 0;
                if (EffectivelyPinned) Reveal();
                StateChanged?.Invoke();
            }
        }

        /// <summary>
        /// True while a full-screen app (game, video) is in front: the bar gets out of the way and acts
        /// as auto-hide even when pinned. Resting on the edge does not bring it out then (dragging a
        /// scroll bar or reaching for a corner would keep popping it up); a click on the edge does.
        /// </summary>
        public bool Suppressed
        {
            get => _suppressed;
            set
            {
                if (_suppressed == value) return;
                _suppressed = value;
                _due = 0;
                _dwell = _away = 0;
                _pressAt = null;
                if (value && _win.IsVisible) { StopAnimation(); _win.Hide(); Revealed = false; StateChanged?.Invoke(); }
                else if (!value && _pinned) Reveal(animate: false);
            }
        }

        private bool EffectivelyPinned => _pinned && !_suppressed;

        // GetCursorPos uses virtual-desktop pixels. Check both axes before converting to
        // the primary monitor's DIPs, particularly when the adjacent screen has a different DPI.
        internal static bool OnPrimary(Native.POINT p, int width, int height) =>
            p.X >= 0 && p.Y >= 0 && p.X < width && p.Y < height;

        private void Tick(long now)
        {
            if (!_started || EffectivelyPinned || now < _due || !Pointer(out var cursor)) return;
            bool inside = OnPrimary(cursor, Native.GetSystemMetrics(0), Native.GetSystemMetrics(1));
            var dpi = VisualTreeHelper.GetDpi(_dpiReference);
            var p = new Point(cursor.X / dpi.DpiScaleX, cursor.Y / dpi.DpiScaleY);
            // Hidden and the pointer far from this edge: nothing can happen soon, so look less often.
            bool far = !inside || DistanceToEdge(p) > FarFromEdge;
            NearEdge |= Revealed || !far;
            _due = !Revealed && far ? now + SlowTickMs : now;
            if (!Revealed && far)
            {
                _dwell = 0;
                _pressAt = null;
                return;
            }
            // Full screen, or a maximized window in front: only a click on the edge brings the bar out.
            // A game in front (even windowed or borderless, which the strip doesn't count as full screen) too.
            if (!Revealed && RequiresClick())
            {
                _dwell = 0;
                return;
            }
            _pressAt = null;
            if (!Revealed)
            {
                _dwell = _isTrigger(p) ? _dwell + 1 : 0;
                if (_dwell >= _dwellTicks) { _dwell = 0; Reveal(); }
                return;
            }
            var rect = new Rect(_win.Left, _win.Top, _win.ActualWidth, _win.ActualHeight);
            rect.Inflate(NearMargin, NearMargin);
            if (_peeking)
            {
                // Reached by the pointer: from here on it's an ordinary reveal. Not yet: wait for it a while.
                if (inside && rect.Contains(p)) _peeking = false;
                else if (Environment.TickCount64 < _peekUntil || _isBusy()) return;
                else _peeking = false;
            }
            bool near = inside && (rect.Contains(p) || (_edge != Edge.Top && _isTrigger(p)));
            _away = near || _isBusy() ? 0 : _away + 1;
            if (_away >= LeaveTicks) { _away = 0; Conceal(); }
        }

        private const int SlowTickMs = 150;
        private const double FarFromEdge = 160;   // DIPs

        private double DistanceToEdge(Point p) => _edge switch
        {
            Edge.Left => p.X,
            Edge.Right => SystemParameters.PrimaryScreenWidth - p.X,
            Edge.Bottom => SystemParameters.PrimaryScreenHeight - p.Y,
            _ => p.Y,
        };

        private bool RequiresClick() => _suppressed || Hotkeys.PausedFor != null ||
            FullScreenCheck.ForegroundCoversMonitor() || (ClickOnlyOverMaximized && FullScreenCheck.ForegroundFillsScreen());

        // A click starting on a different monitor, or a drag ending at the edge,
        // must not open the bar. Both bars receive the same pair of samples.
        private void OnPrimaryButton(Native.POINT cursor, bool down)
        {
            var start = _pressAt;
            _pressAt = null;
            if (Revealed || EffectivelyPinned || (!down && start == null) ||
                !OnPrimary(cursor, Native.GetSystemMetrics(0), Native.GetSystemMetrics(1))) return;
            var dpi = VisualTreeHelper.GetDpi(_dpiReference);
            var p = new Point(cursor.X / dpi.DpiScaleX, cursor.Y / dpi.DpiScaleY);
            if (!_isTrigger(p) || !RequiresClick()) return;
            if (down) _pressAt = p;
            else if (start is Point at && (p - at).Length <= ClickSlop) Reveal();
        }

        private DependencyProperty Axis => _edge is Edge.Top or Edge.Bottom ? Window.TopProperty : Window.LeftProperty;

        private double HiddenPos => _edge switch
        {
            Edge.Left => -(_win.ActualWidth + 6),
            Edge.Right => SystemParameters.PrimaryScreenWidth + 6,
            Edge.Bottom => SystemParameters.PrimaryScreenHeight + 6,
            _ => -(_win.ActualHeight + 6),
        };

        public void Reveal(bool animate = true)
        {
            bool wasVisible = _win.IsVisible;
            Revealed = true;
            if (!wasVisible)
            {
                StopAnimation();
                _win.SetValue(Axis, _edge switch
                {
                    Edge.Right => SystemParameters.PrimaryScreenWidth + 2000,
                    Edge.Bottom => SystemParameters.PrimaryScreenHeight + 2000,
                    _ => -2000.0,
                });   // first layout happens off-screen
                _win.Show();
                _win.UpdateLayout();
                _win.SetValue(Axis, HiddenPos);
            }
            Animate(_shownPos(), animate ? 180 : 0, null);
            StateChanged?.Invoke();
        }

        public void Conceal()
        {
            Revealed = false;
            Animate(HiddenPos, 160, () => { if (!Revealed) _win.Hide(); });
            StateChanged?.Invoke();
        }

        /// <summary>Moves a shown bar to its current home position (e.g. after its size changed).</summary>
        public void Reposition()
        {
            if (Revealed && _win.IsVisible) Animate(_shownPos(), 0, null);
        }

        private void StopAnimation()
        {
            var current = (double)_win.GetValue(Axis);
            _win.BeginAnimation(Axis, null);
            _win.SetValue(Axis, current);
        }

        private void Animate(double to, double ms, Action? done)
        {
            var from = (double)_win.GetValue(Axis);
            _win.BeginAnimation(Axis, null);
            _win.SetValue(Axis, to);
            if (ms <= 0 || Math.Abs(from - to) < 0.5) { done?.Invoke(); return; }
            var anim = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(ms))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            anim.Completed += (s, e) => { _win.BeginAnimation(Axis, null); done?.Invoke(); };
            _win.BeginAnimation(Axis, anim);
        }
    }
}
