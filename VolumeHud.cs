using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace WinBar
{
    /// <summary>
    /// The volume and brightness indicator, done the way macOS 26 does it: a small panel at the top right,
    /// under the menu bar, with a symbol, a name and a level bar. Windows' own indicator sits at the bottom
    /// centre, right over the dock. Make it transparent until it hides, without moving the host.
    /// Several unrelated Explorer flyouts share the host class. Confirm a key or a changed level
    /// before touching the native window or showing a replacement.
    /// </summary>
    internal sealed class VolumeHud : Window
    {
        #region Windows' indicator

        private const string IslandClass = "XamlExplorerHostIslandWindow";
        private const int GWL_EXSTYLE = -20;
        private const long WS_EX_LAYERED = 0x80000, WS_EX_TRANSPARENT = 0x20;

        private static IntPtr _hook;
        private static readonly Native.WinEventProc ShowProc = OnObjectShow;
        private static IntPtr _island;
        private static bool _running;
        private static int _probe;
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
            _lastBrightness = null;
            _ = ReadBaselineAsync();
        }

        public static void Stop()
        {
            if (!_running) return;
            _running = false;
            _probe++;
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
                if (hwnd == _island) Restore();
                return;
            }
            if (Native.ClassOf(hwnd) != IslandClass || !IsIndicatorIsland(hwnd)) return;
            if (App.RecentPointerPress) { _probe++; return; }
            _ = CheckIndicatorAsync(hwnd, ++_probe);
        }

        #endregion

        #region What changed

        internal enum Kind { None, Volume, Brightness }

        private static int? _lastBrightness;
        private static (int Volume, bool Muted)? _lastVolume;

        private static async Task ReadBaselineAsync()
        {
            int probe = _probe;
            _lastVolume = AudioController.Get();
            int? value = await Brightness.GetAsync();
            if (_running && probe == _probe) _lastBrightness = value;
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
                // Dragging a tab can show the Windows snap UI with the very same XAML host.
                if (PointerDown) return;
                bool key = Down(0xAD) || Down(0xAE) || Down(0xAF);
                var volume = AudioController.Get();
                var kind = DetectKind(false, key, _lastVolume, volume, null, null);
                if (kind == Kind.None)
                {
                    int? brightness = await Brightness.GetAsync();
                    if (!_running || probe != _probe) return;
                    kind = DetectKind(PointerDown || App.RecentPointerPress, false, _lastVolume, AudioController.Get(), _lastBrightness, brightness);
                    if (brightness.HasValue) _lastBrightness = brightness;
                }
                if (kind == Kind.None || !Native.IsWindowVisible(hwnd) || Native.ClassOf(hwnd) != IslandClass) return;
                if (Conceal(hwnd)) Show(kind);
            }
            catch (Exception ex) { Config.Log("Volume indicator check: " + ex.Message); }
        }

        #endregion

        #region The panel

        private static VolumeHud? _instance;

        private static void Show(Kind kind)
        {
            if (!_running || kind == Kind.None) return;
            _instance ??= new VolumeHud();
            _instance.Present(kind);
        }

        private const double PanelW = 250, ShadowRoom = 14;
        private readonly TextBlock _glyph = new() { FontSize = 18, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        private readonly TextBlock _title = new() { FontSize = 12.5 };
        private readonly TextBlock _value = new() { FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Right };
        private readonly Border _fill = new() { CornerRadius = new CornerRadius(3), HorizontalAlignment = HorizontalAlignment.Left };
        private readonly Border _track = new() { Height = 6, CornerRadius = new CornerRadius(3), Margin = new Thickness(0, 7, 0, 0) };
        private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromMilliseconds(80) };
        private Kind _kind;
        private long _hideAt;
        private bool _briReading;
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

        private void Present(Kind kind)
        {
            _kind = kind;
            _glyph.Text = kind == Kind.Brightness ? "" : "";
            _title.Text = kind == Kind.Brightness ? "显示器" : "声音";
            Refresh();
            _hideAt = Environment.TickCount64 + 1500;

            // Top right, under the top bar, like the menu bar's indicators on macOS.
            var wa = SystemParameters.WorkArea;
            Left = wa.Right - PanelW - 14 - ShadowRoom;
            Top = 10 - ShadowRoom + (App.Config.TopPinned ? TopStrip.StripHeight - 4 : 0);
            if (!IsVisible || _hiding)
            {
                _hiding = false;
                BeginAnimation(OpacityProperty, null);
                Opacity = 0;
                if (!IsVisible) Show();
                BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(120)));
            }
            _tick.Start();
        }

        /// <summary>Keeps the level current while a key is held; the panel goes 1.5 s after the last change.</summary>
        private void Tick()
        {
            bool changed = Refresh();
            long now = Environment.TickCount64;
            bool held = (Native.GetAsyncKeyState(0xAE) & 0x8000) != 0 || (Native.GetAsyncKeyState(0xAF) & 0x8000) != 0;
            if (changed || held) _hideAt = now + 1500;
            if (now < _hideAt || _hiding) return;
            _tick.Stop();
            _hiding = true;
            var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(260));
            fade.Completed += (s, e) => { if (_hiding) { Hide(); _hiding = false; } };
            BeginAnimation(OpacityProperty, fade);
            _ = ReadBaselineAsync();
        }

        private int _shown = -1;
        private bool _shownMuted;

        /// <summary>Reads the level and shows it; true when it changed.</summary>
        private bool Refresh()
        {
            if (_kind == Kind.Volume)
            {
                if (AudioController.Get() is not { } v) return false;
                _lastVolume = v;
                return ShowLevel(v.volume, v.muted, v.muted ? "" : v.volume == 0 ? "" : v.volume < 34 ? "" : v.volume < 67 ? "" : "");
            }
            if (_briReading) return false;
            _briReading = true;
            Brightness.GetAsync().ContinueWith(t => Dispatcher.BeginInvoke(() =>
            {
                _briReading = false;
                if (!t.IsCompletedSuccessfully || t.Result is not int b || _kind != Kind.Brightness) return;
                _lastBrightness = b;
                if (ShowLevel(b, false, "")) _hideAt = Environment.TickCount64 + 1500;
            }));
            return false;
        }

        private bool ShowLevel(int level, bool muted, string glyph)
        {
            bool changed = level != _shown || muted != _shownMuted;
            _shown = level;
            _shownMuted = muted;
            _glyph.Text = glyph;
            _value.Text = muted ? "静音" : level.ToString();
            double width = PanelW - 14 - 16 - 32 - 12;
            _fill.Width = Math.Max(0, width * Math.Clamp(level, 0, 100) / 100.0);
            _fill.Opacity = muted ? 0.35 : 1;
            return changed;
        }

        #endregion
    }
}
