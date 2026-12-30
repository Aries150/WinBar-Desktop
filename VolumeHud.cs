using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;

namespace WinBar
{
    /// <summary>
    /// Master volume and panel brightness come directly from Windows. The
    /// Explorer hook only handles the native flyout and fallback detection.
    /// Neither game hotkey suspension nor mouse clicks block device events.
    /// </summary>
    internal sealed class VolumeHud : Window
    {
        #region Windows' indicator

        private const string IslandClass = "XamlExplorerHostIslandWindow";
        private const int GWL_EXSTYLE = -20;
        private const long WS_EX_LAYERED = 0x80000, WS_EX_TRANSPARENT = 0x20;

        private static IntPtr _hook;
        private static readonly Native.WinEventProc ShowProc = OnObjectShow;
        private static IntPtr _island, _candidate;
        private static long _candidateAt;
        private static bool _running;
        private static int _probe, _generation;
        private static AudioController.LevelMonitor? _audio;
        private static IDisposable? _brightnessEvents;
        private static long _lastKey = -1000, _lastShown = -1000;
        private static bool _readingKey;
        private const string IndicatorMarker = "WinBar.VolumeHud.OriginalStyle";
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool SetProp(IntPtr hwnd, string key, IntPtr value);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr RemoveProp(IntPtr hwnd, string key);

        [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(IntPtr h, uint key, byte alpha, uint flags);

        public static void Start()
        {
            if (_running || !App.Config.OwnVolumeHud) return;
            _running = true;
            // All processes, so a restarted Explorer's new indicator is caught too; the callback only
            // looks further at top-level windows of the indicator's class.
            _hook = Native.SetWinEventHook(0x8002 /*SHOW*/, 0x8003 /*HIDE*/, IntPtr.Zero, ShowProc, 0, 0, 0 /*OUTOFCONTEXT*/);
            WinKeyPeek.VolumePressed += VolumeKey;
            SystemEvents.PowerModeChanged += PowerChanged;
            Connect();
        }

        public static void Stop()
        {
            if (!_running) return;
            _running = false;
            _generation++;
            _probe++;
            WinKeyPeek.VolumePressed -= VolumeKey;
            SystemEvents.PowerModeChanged -= PowerChanged;
            Disconnect();
            if (_hook != IntPtr.Zero) { Native.UnhookWinEvent(_hook); _hook = IntPtr.Zero; }
            Restore();
            _instance?._tick.Stop();
            _instance?.Close();
            _instance = null;
        }

        private static bool IsIndicatorIsland(IntPtr h)
        {
            var bridge = Native.FindWindowEx(h, IntPtr.Zero, "Windows.UI.Composition.DesktopWindowContentBridge", null);
            return bridge != IntPtr.Zero && Native.FindWindowEx(bridge, IntPtr.Zero, "Windows.UI.Input.InputSite.WindowClass", null) != IntPtr.Zero;
        }

        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);

        // Explorer also uses XAML islands for snap layouts. Only take over a
        // compact system indicator near the bottom centre of its own monitor.
        internal static bool IndicatorBounds(Rect rect, Size screen, double scale)
        {
            if (scale <= 0 || screen.Width <= 0 || screen.Height <= 0) return false;
            double width = rect.Width / scale, height = rect.Height / scale;
            return width is >= 120 and <= 550 && height is >= 24 and <= 150 && width >= 1.8 * height &&
                Math.Abs(rect.Left + rect.Width / 2 - screen.Width / 2) <= 80 * scale &&
                rect.Top > screen.Height / 2 && (screen.Height - rect.Bottom) / scale is >= -5 and <= 225;
        }

        private static bool IsShellIndicator(IntPtr hwnd)
        {
            Native.GetWindowThreadProcessId(Native.FindWindow("Shell_TrayWnd", null), out uint shell);
            Native.GetWindowThreadProcessId(hwnd, out uint owner);
            if (shell == 0 || shell != owner || !GetWindowRect(hwnd, out var r) ||
                r.Right <= r.Left || r.Bottom <= r.Top) return false;
            var display = System.Windows.Forms.Screen.FromHandle(hwnd).Bounds;
            var rect = new Rect(r.Left - display.Left, r.Top - display.Top, r.Right - r.Left, r.Bottom - r.Top);
            return IndicatorBounds(rect, new Size(display.Width, display.Height), GetDpiForWindow(hwnd) / 96.0);
        }

        private static bool Conceal(IntPtr island)
        {
            long ex = Native.GetWindowLongPtr(island, GWL_EXSTYLE).ToInt64();
            if (island != _island)
            {
                Restore();
                // The marker disappears when the HWND is destroyed. Never restore a recycled handle.
                if (!SetProp(island, IndicatorMarker, new IntPtr(1 + (ex & (WS_EX_LAYERED | WS_EX_TRANSPARENT))))) return false;
                _island = island;
            }
            if ((ex & (WS_EX_LAYERED | WS_EX_TRANSPARENT)) != (WS_EX_LAYERED | WS_EX_TRANSPARENT))
                Native.SetWindowLongPtr(island, GWL_EXSTYLE, new IntPtr(ex | WS_EX_LAYERED | WS_EX_TRANSPARENT));
            if (SetLayeredWindowAttributes(island, 0, 0, 0x2 /*LWA_ALPHA*/)) return true;
            Restore();
            return false;
        }

        private static void Restore()
        {
            if (_island == IntPtr.Zero) return;
            try
            {
                RestoreMarked(_island);
            }
            catch (Exception ex) { Config.Log("Volume indicator restore: " + ex.Message); }
            _island = IntPtr.Zero;
        }

        private static void RestoreMarked(IntPtr hwnd)
        {
            long saved = RemoveProp(hwnd, IndicatorMarker).ToInt64();
            if (saved == 0) return;
            long ex = Native.GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            long original = (ex & ~(WS_EX_LAYERED | WS_EX_TRANSPARENT)) | (saved - 1);
            Native.SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(original));
            if ((original & WS_EX_LAYERED) != 0) SetLayeredWindowAttributes(hwnd, 0, 255, 0x2);
        }

        /// <summary>Only undo changes to the window actually marked by WinBar.</summary>
        public static void ReleaseAfterCrash()
        {
            IntPtr h = IntPtr.Zero;
            while ((h = Native.FindWindowEx(IntPtr.Zero, h, IslandClass, null)) != IntPtr.Zero)
                RestoreMarked(h);
        }

        private static void OnObjectShow(IntPtr hook, uint ev, IntPtr hwnd, int obj, int child, uint thread, uint time)
        {
            if (obj != 0 || child != 0 || hwnd == IntPtr.Zero || !_running || hook != _hook) return;
            if (ev == 0x8003)
            {
                if (hwnd == _candidate) { _candidate = IntPtr.Zero; _probe++; }
                if (hwnd == _island) Restore();
                return;
            }
            if (Native.ClassOf(hwnd) != IslandClass || !IsIndicatorIsland(hwnd)) return;
            // SHOW and the hardware notification may arrive in either order.
            // A window alone is never evidence that the user changed a level.
            _candidate = hwnd;
            _candidateAt = Environment.TickCount64;
            _ = CheckIndicatorAsync(hwnd, ++_probe);
        }

        #endregion

        #region What changed

        internal enum Kind { None, Volume, Brightness }

        private static int? _lastBrightness;
        private static long _brightnessChangedAt;
        private static (int Volume, bool Muted)? _lastVolume;

        private static void PowerChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume)
                Application.Current?.Dispatcher.BeginInvoke(() => { if (_running) Connect(); });
        }

        private static void Connect()
        {
            int generation = ++_generation;
            _probe++;
            Disconnect();
            _lastVolume = null;
            _lastBrightness = null;
            _brightnessChangedAt = Environment.TickCount64;
            _lastKey = _lastShown = -1000;
            var ui = Application.Current.Dispatcher;
            _audio = new AudioController.LevelMonitor(ui, (value, baseline) =>
            {
                if (generation != _generation) return;
                if (baseline) _lastVolume = value;
                else Level(Kind.Volume, value.volume, value.muted);
            });
            _audio.Start();
            _ = ConnectBrightnessAsync(generation, ui);
        }

        private static void Disconnect()
        {
            _candidate = IntPtr.Zero;
            _readingKey = false;
            _audio?.Dispose();
            _audio = null;
            if (_brightnessEvents is { } old) ReleaseWatcher(old);
            _brightnessEvents = null;
        }

        private static void ReleaseWatcher(IDisposable watcher) => _ = Task.Run(() =>
        {
            try { watcher.Dispose(); }
            catch (Exception ex) { Config.Log("Brightness events stop: " + ex.GetType().Name); }
        });

        private static async Task ConnectBrightnessAsync(int generation, Dispatcher ui)
        {
            try
            {
                var watcher = await Task.Run(() => Brightness.Watch(level =>
                {
                    if (!ui.HasShutdownStarted) ui.BeginInvoke(DispatcherPriority.Input, () =>
                    {
                        if (generation == _generation) Level(Kind.Brightness, level);
                    });
                }));
                if (generation != _generation)
                {
                    if (watcher != null) ReleaseWatcher(watcher);
                    return;
                }
                _brightnessEvents = watcher;
                int? value = await Brightness.GetAsync();
                if (_running && generation == _generation) _lastBrightness ??= value;
            }
            catch (Exception ex) { Config.Log("Brightness events: " + ex.GetType().Name); }
        }

        private static async void VolumeKey()
        {
            if (!_running || TodoReminder.Locked || App.Exiting) return;
            _lastKey = Environment.TickCount64;
            if (_readingKey) return;
            _readingKey = true;
            long shownAt = _lastShown;
            int generation = _generation;
            try
            {
                // The low-level key message can precede the actual system change.
                await Task.Delay(40);
                if (generation != _generation || !_running || _lastShown != shownAt) return;
                if (_audio is { Listening: false }) _audio.Start();
                if (AudioController.Get() is { } v) Level(Kind.Volume, v.volume, v.muted, true);
            }
            catch (Exception ex) { Config.Log("Volume key: " + ex.GetType().Name); }
            finally { if (generation == _generation) _readingKey = false; }
        }

        // Some panel drivers accept a subscription but send no events. Reuse
        // the existing status samples, rejecting reads begun before a newer event.
        internal static void Observe(Kind kind, int value, bool muted = false, long sampledAt = long.MaxValue)
        {
            if (!_running) return;
            if (kind == Kind.Volume && _audio is not { Listening: true, FollowsDefault: true })
            {
                if (_lastVolume == null) _lastVolume = (value, muted);
                else Level(kind, value, muted);
            }
            if (kind == Kind.Brightness && sampledAt >= _brightnessChangedAt)
            {
                if (_lastBrightness == null) _lastBrightness = value;
                else Level(kind, value);
            }
        }

        internal static Kind DetectKind(bool dragging, bool volumeKey, (int, bool)? oldVolume,
            (int, bool)? volume, int? oldBrightness, int? brightness)
        {
            if (dragging) return Kind.None;
            if (volumeKey || (oldVolume != null && volume != null && volume != oldVolume)) return Kind.Volume;
            if (oldBrightness != null && brightness != null && brightness != oldBrightness) return Kind.Brightness;
            return Kind.None;
        }

        private static bool Down(int key) => (Native.GetAsyncKeyState(key) & 0x8000) != 0;
        private static bool PointerDown => Down(0x01) || Down(0x02);

        private static async Task CheckIndicatorAsync(IntPtr hwnd, int probe)
        {
            try
            {
                if (RecentlyShown())
                {
                    ConcealIfSafe();
                    if (_brightnessEvents != null) return;
                }
                // Don't probe a snap layout during a drag. A confirmed system
                // indicator can still be read while playing with the mouse down.
                if ((PointerDown || App.RecentPointerPress) && !IsShellIndicator(hwnd)) return;
                bool key = (_lastKey > _lastShown && Environment.TickCount64 - _lastKey < 250) ||
                    Down(0xAD) || Down(0xAE) || Down(0xAF);
                var volume = AudioController.Get();
                var kind = DetectKind(false, key, _lastVolume, volume, null, null);
                int? brightness = null;
                if (kind == Kind.None)
                {
                    long started = Environment.TickCount64;
                    brightness = await Brightness.GetAsync();
                    if (!_running || probe != _probe || started < _brightnessChangedAt) return;
                    volume = AudioController.Get();
                    bool drag = (PointerDown || App.RecentPointerPress) && !IsShellIndicator(hwnd);
                    kind = DetectKind(drag, false, _lastVolume, volume, _lastBrightness, brightness);
                    _lastBrightness ??= brightness;
                }
                if (!Native.IsWindowVisible(hwnd) || Native.ClassOf(hwnd) != IslandClass) return;
                if (kind == Kind.Volume && volume is { } v) Level(kind, v.volume, v.muted, true);
                if (kind == Kind.Brightness && brightness is int b) Level(kind, b, force: true);
            }
            catch (Exception ex) { Config.Log("Volume indicator check: " + ex.Message); }
        }

        #endregion

        #region The panel

        private static VolumeHud? _instance;

        private const int PairWindowMs = 300;

        // Opening the interactive slider replaces only the passive volume
        // indication. Brightness remains independent, including during a drag.
        internal static void DismissVolume()
        {
            if (_instance is not { IsVisible: true, _kind: Kind.Volume } hud) return;
            hud._tick.Stop();
            hud._hiding = false;
            hud.BeginAnimation(OpacityProperty, null);
            hud.Hide();
        }

        private static bool RecentlyShown() => Environment.TickCount64 - _lastShown < PairWindowMs &&
            (_instance is { IsVisible: true, _hiding: false } || App.TopBar?.VolPopup.Child.IsVisible == true);

        private static void ConcealIfSafe()
        {
            var hwnd = _candidate;
            if (hwnd == IntPtr.Zero || hwnd == _island || !RecentlyShown() ||
                Environment.TickCount64 - _candidateAt >= PairWindowMs) return;
            try
            {
                if (Native.IsWindowVisible(hwnd) && Native.ClassOf(hwnd) == IslandClass &&
                    IsIndicatorIsland(hwnd) && IsShellIndicator(hwnd)) Conceal(hwnd);
            }
            catch (Exception ex) { Restore(); Config.Log("Volume indicator conceal: " + ex.GetType().Name); }
        }

        internal static bool Level(Kind kind, int value, bool muted = false, bool force = false)
        {
            if (!_running || kind == Kind.None || value is < 0 or > 100) return false;
            bool changed = kind == Kind.Volume ? _lastVolume != (value, muted) : _lastBrightness != value;
            if (kind == Kind.Volume) _lastVolume = (value, muted);
            else
            {
                _lastBrightness = value;
                if (changed || force) _brightnessChangedAt = Environment.TickCount64;
            }
            if ((!changed && !force) || TodoReminder.Locked || App.Exiting) return false;
            try
            {
                bool visible;
                if (kind == Kind.Volume && App.TopBar is { VolPopup.IsOpen: true } bar)
                {
                    bar.DisplayVolume((value, muted));
                    visible = bar.VolPopup.Child.IsVisible;
                }
                else
                {
                    _instance ??= new VolumeHud();
                    _instance.Present(kind, value, muted);
                    visible = _instance.IsVisible;
                }
                if (!visible) return false;
                _lastShown = Environment.TickCount64;
                ConcealIfSafe();
                return true;
            }
            catch (Exception ex)
            {
                Restore();
                Config.Log("Volume indicator show: " + ex.GetType().Name);
                return false;
            }
        }

        private const double PanelW = 250, ShadowRoom = 14;
        private readonly TextBlock _glyph = new() { FontSize = 18, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        private readonly TextBlock _title = new() { FontSize = 12.5 };
        private readonly TextBlock _value = new() { FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Right };
        private readonly Border _fill = new() { CornerRadius = new CornerRadius(3), HorizontalAlignment = HorizontalAlignment.Left };
        private readonly Border _track = new() { Height = 6, CornerRadius = new CornerRadius(3), Margin = new Thickness(0, 7, 0, 0) };
        private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromMilliseconds(150) };
        private Kind _kind;
        private long _hideAt;
        private bool _hiding;

        private VolumeHud()
        {
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            Background = Brushes.Transparent;
            Width = PanelW + 2 * ShadowRoom;
            SizeToContent = SizeToContent.Height;
            FontFamily = (FontFamily)Application.Current.FindResource("UiFont");
            Foreground = (Brush)Application.Current.FindResource("Fg");
            TextOptions.SetTextRenderingMode(this, TextRenderingMode.Grayscale);

            _glyph.Style = (Style)Application.Current.FindResource("Glyph");
            _glyph.FontSize = 16;
            _title.Foreground = Foreground;
            _title.FontFamily = (FontFamily)Application.Current.FindResource("UiFontMedium");
            _title.FontWeight = FontWeights.SemiBold;
            _value.Foreground = (Brush)Application.Current.FindResource("FgDim");
            _track.Background = (Brush)Application.Current.FindResource("Track");
            _fill.Background = (Brush)Application.Current.FindResource("Fg");
            _track.Child = _fill;

            var disc = new Grid { Width = 32, Height = 32, Margin = new Thickness(0, 0, 12, 0) };
            disc.Children.Add(new System.Windows.Shapes.Ellipse { Fill = (Brush)Application.Current.FindResource("PinOffBg") });
            disc.Children.Add(_glyph);
            var head = new Grid();
            head.Children.Add(_title);
            head.Children.Add(_value);
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(head);
            text.Children.Add(_track);
            var row = new DockPanel { Margin = new Thickness(14, 12, 16, 13) };
            DockPanel.SetDock(disc, Dock.Left);
            row.Children.Add(disc);
            row.Children.Add(text);
            // Same card as the control center's popups.
            Content = new Border
            {
                Margin = new Thickness(ShadowRoom), CornerRadius = new CornerRadius(16), Child = row,
                Background = (Brush)Application.Current.FindResource("PopupBg"),
                BorderBrush = (Brush)Application.Current.FindResource("PopupEdge"), BorderThickness = new Thickness(0.75),
                Effect = (System.Windows.Media.Effects.Effect)Application.Current.FindResource("PopupShadow"),
            };

            SourceInitialized += (s, e) =>
            {
                var hwnd = new WindowInteropHelper(this).Handle;
                Native.MakeNoActivate(hwnd);
                long ex = Native.GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
                Native.SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(ex | WS_EX_TRANSPARENT));   // clicks go through
            };
            _tick.Tick += (s, e) => Tick();
        }

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);

        private void Present(Kind kind, int value, bool muted)
        {
            _kind = kind;
            DrawLevel(kind, value, muted);
            _hideAt = Environment.TickCount64 + 1500;

            // Top right, under the top bar, like the menu bar's indicators on macOS.
            var wa = SystemParameters.WorkArea;
            Left = wa.Right - PanelW - 14 - ShadowRoom;
            Top = Math.Max(wa.Top, App.Config.TopPinned ? TopStrip.StripHeight - 4 : 0) + 10 - ShadowRoom;
            if (!IsVisible || _hiding)
            {
                _hiding = false;
                BeginAnimation(OpacityProperty, null);
                Opacity = 0;
                if (!IsVisible) Show();
                BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(120)));
            }
            // Bring a reused window above other topmost windows, without taking focus.
            SetWindowPos(new WindowInteropHelper(this).Handle, new IntPtr(-1), 0, 0, 0, 0,
                0x0001 | 0x0002 | 0x0010 /* NOSIZE | NOMOVE | NOACTIVATE */);
            _tick.Start();
        }

        private bool _checking;
        private async void Tick()
        {
            if (!_running || _hiding) return;
            // A slow display driver must never keep the overlay open.
            if (Environment.TickCount64 >= _hideAt)
            {
                _tick.Stop();
                _hiding = true;
                var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(260));
                fade.Completed += (s, e) => { if (_hiding) { Hide(); _hiding = false; } };
                BeginAnimation(OpacityProperty, fade);
                // Restore the native indicator on its own HIDE, not mid-fade.
                if (_island != IntPtr.Zero && !Native.IsWindowVisible(_island)) Restore();
                return;
            }
            if (_checking) return;
            _checking = true;
            int generation = _generation;
            try
            {
                // Fallback only during a visible HUD on hardware without events.
                if (_kind == Kind.Volume && _audio?.Listening != true && AudioController.Get() is { } v)
                    Level(Kind.Volume, v.volume, v.muted);
                else if (_kind == Kind.Brightness && _brightnessEvents == null)
                {
                    var shown = _lastShown;
                    int? current = await Brightness.GetAsync();
                    if (!_running || generation != _generation || _hiding || !IsVisible ||
                        _kind != Kind.Brightness || shown != _lastShown) return;
                    if (current is int b) Level(Kind.Brightness, b);
                }
            }
            catch (Exception ex) { Config.Log("Volume indicator refresh: " + ex.GetType().Name); }
            finally { _checking = false; }
        }

        internal void DrawLevel(Kind kind, int level, bool muted = false)
        {
            bool brightness = kind == Kind.Brightness;
            muted &= !brightness;
            _title.Text = brightness ? "屏幕亮度" : "音量";
            _glyph.Text = brightness ? "\uE706" : muted ? "\uE74F" : level == 0 ? "\uE992" :
                level < 34 ? "\uE993" : level < 67 ? "\uE994" : "\uE995";
            _value.Text = muted ? "静音" : $"{level}%";
            const double width = PanelW - 14 - 16 - 32 - 12 - 1.5;
            _fill.Width = width * Math.Clamp(level, 0, 100) / 100.0;
            _fill.Opacity = muted ? 0.35 : 1;
        }

        #endregion
    }
}
