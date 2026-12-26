using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.NetworkInformation;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using ManagedShell;
using ManagedShell.AppBar;

namespace WinBar
{
    /// <summary>Transparent, non-reserving app bar at the top; it only detects full-screen apps. The pill floats over windows.</summary>
    public class TopStrip : FullScreenStrip
    {
        public const double StripHeight = 46;

        public TopStrip(ShellManager shell, AppBarScreen screen)
            : base(shell, screen, AppBarEdge.Top, StripHeight)
        {
            Title = "WinBar Top Strip";
            AllowsTransparency = true;
            WindowStyle = WindowStyle.None;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            ResizeMode = ResizeMode.NoResize;
            SourceInitialized += (s, e) => Native.MakeNoActivate(new WindowInteropHelper(this).Handle);
        }
    }

    /// <summary>The acrylic pill centered at the top of the screen; auto-hides unless pinned.</summary>
    public partial class TopBar : Window
    {
        private readonly DispatcherTimer _timer;
        private readonly DispatcherTimer _imeTimer;
        private bool _updatingSlider;
        private string? _ssid;
        private DateTime _lastNetPoll = DateTime.MinValue;

        private readonly TopStrip _strip;
        private readonly EdgeAutoHide _autoHide;
        private int _openMenus;
        private double _lastWidth = 640;

        public TopBar(TopStrip strip)
        {
            _strip = strip;
            InitializeComponent();
            App.KeepOpen(this);
            SourceInitialized += (s, e) =>
            {
                Native.MakeNoActivate(new WindowInteropHelper(this).Handle);
                Acrylic.Apply(this, Theme.BarTint, round: true, light: !Theme.Dark, noBorder: true);
            };
            SizeChanged += (s, e) => { if (ActualWidth > 0) _lastWidth = ActualWidth; CenterOnScreen(); };

            // Revealed by resting on the top edge near the middle (not the whole edge: maximized
            // windows keep their tabs and title bars up there), for a little longer than the dock.
            _autoHide = new EdgeAutoHide(this, strip, EdgeAutoHide.Edge.Top,
                shownPos: () => (TopStrip.StripHeight - ActualHeight) / 2,
                isTrigger: p => p.Y <= 1 && Math.Abs(p.X - SystemParameters.PrimaryScreenWidth / 2) <= _lastWidth / 2 + 40,
                isBusy: () => _openMenus > 0 || PowerPopup.IsOpen || CcPopup.IsOpen || BatPopup.IsOpen || WpPopup.IsOpen || BtPopup.IsOpen,
                dwellMs: 200);
            strip.FullScreenChanged += full => _autoHide.Suppressed = full;
            foreach (var p in new[] { PowerPopup, CcPopup, BatPopup, WpPopup, BtPopup }) Motion.Attach(p);
            WallpaperRotation.Changed += () => Dispatcher.BeginInvoke(() => { if (WpPopup.IsOpen) FillWallpapers(); });
            foreach (var p in new[] { PowerPopup, CcPopup, BatPopup, WpPopup, BtPopup })
                p.Closed += (s, e) => _closedAt[(Popup)s!] = Environment.TickCount64;
            CcPopup.Closed += (s, e) =>
            {
                _ccClosedPage = new UIElement[] { CcMain, CcBtPage, CcSoundPage, CcWifiPage, CcClipPage }
                    .FirstOrDefault(p => p.Visibility == Visibility.Visible);
                ShowCcPage(CcMain, animate: false);
            };
            PillMenu.Opened += (s, e) => { _openMenus++; TopPinnedItem.IsChecked = Pinned; };
            PillMenu.Closed += (s, e) => _openMenus--;

            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += (s, e) => UpdateAll();
            _imeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            _imeTimer.Tick += (s, e) => UpdateIme();
            // Nothing to keep current while the bar is tucked away: the timers run only while it shows.
            IsVisibleChanged += (s, e) =>
            {
                if (IsVisible) { UpdateAll(); UpdateIme(); _timer.Start(); _imeTimer.Start(); }
                else { _timer.Stop(); _imeTimer.Stop(); }
            };

            NetworkChange.NetworkAddressChanged += (s, e) => Dispatcher.BeginInvoke(() => { _lastNetPoll = DateTime.MinValue; UpdateNetwork(); });
            App.ForegroundChanged += CloseAllPopups;
            App.OutsideClick += CloseAllPopups;
            Loaded += (s, e) => { UpdateAll(); UpdateHotkeyState(); };
            CcBtPanel.Back += () => ShowCcPage(CcMain, animate: true);
            BtPanel.Leaving += CloseAllPopups;
            CcBtPanel.Leaving += CloseAllPopups;
            Bluetooth.Changed += () => Dispatcher.BeginInvoke(UpdateBluetooth);
            ClipboardHistory.Changed += () => Dispatcher.BeginInvoke(() =>
            {
                UpdateClipTile();
                if (CcPopup.IsOpen && CcClipPage.Visibility == Visibility.Visible) ShowClipboard();
            });
            WiFi.Changed += () => Dispatcher.BeginInvoke(() =>
            {
                if (CcPopup.IsOpen && CcWifiPage.Visibility == Visibility.Visible) _ = ShowWifi(rescan: false);
            });
            Hotkeys.StateChanged += UpdateHotkeyState;
        }

        private void Settings_Click(object sender, RoutedEventArgs e) => SettingsWindow.ShowSettings();

        #region Hotkeys

        private void UpdateHotkeyState()
        {
            if (Hotkeys.ManualPaused)
            {
                HotkeyGlyph.Text = "";
                HotkeyGlyph.Foreground = (Brush)FindResource("FgDim");
                HotkeySlash.Visibility = Visibility.Visible;
                HotkeyBtn.ToolTip = "WinBar 快捷键已暂停（Ctrl+Space 交给其他程序）\n左键：重新开启　右键：游戏识别设置";
            }
            else if (Hotkeys.PausedFor is { } game)
            {
                HotkeyGlyph.Text = "";   // game controller
                HotkeyGlyph.Foreground = (Brush)FindResource("Caution");
                HotkeySlash.Visibility = Visibility.Collapsed;
                HotkeyBtn.ToolTip = $"检测到游戏 {game}，WinBar 快捷键已自动暂停，离开游戏后恢复\n左键：手动暂停　右键：游戏识别设置";
            }
            else
            {
                HotkeyGlyph.Text = "";
                HotkeyGlyph.Foreground = (Brush)FindResource("Fg");
                HotkeySlash.Visibility = Visibility.Collapsed;
                HotkeyBtn.ToolTip = "WinBar 快捷键已开启（Ctrl+Space 打开启动台）\n左键：暂停　右键：游戏识别设置";
            }
            ShowDisc(CcHotkeyDisc, CcHotkeyGlyph, !Hotkeys.Paused);
            CcHotkeyGlyph.Text = Hotkeys.PausedFor != null ? "\uE7FC" : "\uE765";
            CcHotkeySub.Text = Hotkeys.ManualPaused ? "已暂停" : Hotkeys.PausedFor is { } g ? "游戏中暂停" : "开启";
        }

        private void HotkeyBtn_Click(object sender, RoutedEventArgs e) => Hotkeys.SetManualPaused(!Hotkeys.ManualPaused);

        private void HotkeyBtn_RightClick(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            var menu = new ContextMenu { PlacementTarget = HotkeyBtn, Placement = PlacementMode.Bottom };
            menu.Opened += (s, a) => _openMenus++;
            menu.Closed += (s, a) => _openMenus--;

            var pause = new MenuItem { Header = "暂停 WinBar 快捷键", IsCheckable = true, IsChecked = Hotkeys.ManualPaused };
            pause.Click += (s, a) => Hotkeys.SetManualPaused(pause.IsChecked);
            menu.Items.Add(pause);
            var auto = new MenuItem { Header = "玩游戏时自动暂停（全屏或游戏库中的程序）", IsCheckable = true, IsChecked = App.Config.PauseHotkeysInGames };
            auto.Click += (s, a) => { App.Config.PauseHotkeysInGames = auto.IsChecked; App.Config.Save(); };
            menu.Items.Add(auto);

            // Correct the detection for the program that was in front before the click.
            if (App.LastForeground != IntPtr.Zero && GameDetector.PathOf(App.LastForeground) is { } path)
            {
                string exe = System.IO.Path.GetFileName(path);
                menu.Items.Add(new Separator());
                var isGame = new MenuItem { Header = $"总是把 {exe} 当作游戏", IsCheckable = true, IsChecked = App.Config.GameProcesses.Contains(exe, StringComparer.OrdinalIgnoreCase) };
                isGame.Click += (s, a) => SetGameList(exe, isGame.IsChecked ? true : null);
                menu.Items.Add(isGame);
                var notGame = new MenuItem { Header = $"{exe} 不是游戏（全屏也不暂停）", IsCheckable = true, IsChecked = App.Config.NonGameProcesses.Contains(exe, StringComparer.OrdinalIgnoreCase) };
                notGame.Click += (s, a) => SetGameList(exe, notGame.IsChecked ? false : null);
                menu.Items.Add(notGame);
            }
            menu.IsOpen = true;
        }

        /// <param name="game">true = always a game, false = never a game, null = let detection decide.</param>
        private static void SetGameList(string exe, bool? game)
        {
            App.Config.GameProcesses.RemoveAll(x => x.Equals(exe, StringComparison.OrdinalIgnoreCase));
            App.Config.NonGameProcesses.RemoveAll(x => x.Equals(exe, StringComparison.OrdinalIgnoreCase));
            if (game == true) App.Config.GameProcesses.Add(exe);
            else if (game == false) App.Config.NonGameProcesses.Add(exe);
            App.Config.Save();
        }

        #endregion

        // Only the horizontal position; the vertical one belongs to the auto-hide slide.
        private void CenterOnScreen()
        {
            Left = (SystemParameters.PrimaryScreenWidth - ActualWidth) / 2;
            _autoHide.Reposition();
        }

        public void Start()
        {
            _autoHide.Start(App.Config.TopPinned);
            UpdatePinState();
        }

        public bool Pinned
        {
            get => App.Config.TopPinned;
            set
            {
                if (App.Config.TopPinned == value) return;
                App.Config.TopPinned = value;
                App.Config.Save();
                _autoHide.Pinned = value;
                UpdatePinState();
            }
        }

        private void UpdatePinState()
        {
            PinTile.IsPinned = Pinned;
            PinBtn.ToolTip = Pinned ? "已固定：一直显示（点击改为自动隐藏）" : "自动隐藏（点击固定为一直显示）";
        }

        /// <summary>Shown for a moment over a game (Win key).</summary>
        public void Peek() => _autoHide.Peek();

        private void Pin_Click(object sender, RoutedEventArgs e) => Pinned = !Pinned;
        private void TopPinnedItem_Click(object sender, RoutedEventArgs e) => Pinned = TopPinnedItem.IsChecked;

        // A popup with StaysOpen=False closes itself on the mouse press outside it, so clicking the
        // button that opened it would close it and then open it again on release. A popup that
        // closed a moment ago counts as still open, so that click closes it instead.
        private readonly Dictionary<Popup, long> _closedAt = new();
        private UIElement? _ccClosedPage;
        private bool WasOpen(Popup p) =>
            p.IsOpen || (_closedAt.TryGetValue(p, out var t) && Environment.TickCount64 - t < 300);

        private void CloseAllPopups() => PowerPopup.IsOpen = CcPopup.IsOpen = BatPopup.IsOpen = WpPopup.IsOpen = BtPopup.IsOpen = false;

        private void UpdateAll()
        {
            UpdateStats();
            UpdateBrightness();
            UpdateMixer();
            UpdateClock();
            UpdateBattery();
            UpdateVolume();
            UpdateNetwork();
            if (Environment.TickCount64 >= _nextBluetoothPoll) UpdateBluetooth();
            if (CcPopup.IsOpen) UpdateCcSwitches();
        }

        #region Control center

        /// <summary>Opens the control center (or closes it when it is already open on that page).</summary>
        private void OpenCc(UIElement page)
        {
            bool wasOpen = WasOpen(CcPopup);
            var shown = CcPopup.IsOpen ? (page.Visibility == Visibility.Visible ? page : null) : _ccClosedPage;
            if (wasOpen && shown == page) { CcPopup.IsOpen = false; return; }
            PowerPopup.IsOpen = BatPopup.IsOpen = false;
            ShowCcPage(page, animate: wasOpen);
            UpdateVolume();
            UpdateCcSwitches();
            UpdateBrightness(now: true);
            CcPopup.IsOpen = true;
            if (page == CcSoundPage) { _mixerKeys = ""; UpdateMixer(); }
            if (page == CcWifiPage) _ = ShowWifi(rescan: true);
            if (page == CcClipPage) ShowClipboard();
        }

        private void ShowCcPage(UIElement page, bool animate)
        {
            foreach (var p in new UIElement[] { CcMain, CcBtPage, CcSoundPage, CcWifiPage, CcClipPage })
                p.Visibility = p == page ? Visibility.Visible : Visibility.Collapsed;
            if (animate) Motion.SlideIn(page, forward: page != CcMain);
        }

        // ---- Wallpaper ----

        private void WpBtn_Click(object sender, RoutedEventArgs e)
        {
            CloseAllPopups();
            WallpaperRotation.Next();
        }

        private void WpBtn_RightClick(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            bool open = !WasOpen(WpPopup);
            CloseAllPopups();
            if (!open) return;
            FillWallpapers();
            WpPopup.IsOpen = true;
        }

        private void FillWallpapers()
        {
            var videos = WallpaperRotation.Videos();
            string? current = App.Config.WallpaperEnabled ? VideoWallpaper.FindVideo() : null;
            WpToggle.IsChecked = App.Config.WallpaperEnabled;
            WpSub.Text = !App.Config.WallpaperEnabled ? "动态壁纸已关闭"
                : current != null ? App.Wallpaper.State + " · " + WallpaperRotation.NameOf(current) : "没有可播放的视频";
            WpEmpty.Visibility = videos.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            WpSpeedRow.Visibility = current != null && VideoWallpaper.IsVideo(current) ? Visibility.Visible : Visibility.Collapsed;
            if (current != null)
            {
                double speed = VideoWallpaper.SpeedOf(current);
                foreach (var rb in ((UniformGrid)((Border)WpSpeedRow.Children[1]).Child).Children.OfType<RadioButton>())
                    rb.IsChecked = Math.Abs(double.Parse((string)rb.Tag, System.Globalization.CultureInfo.InvariantCulture) - speed) < 0.001;
            }
            WpGrid.Children.Clear();
            foreach (var v in videos)
                WpGrid.Children.Add(WallpaperTile(v, current != null && v.Equals(current, StringComparison.OrdinalIgnoreCase)));
        }

        private FrameworkElement WallpaperTile(string video, bool current)
        {
            var accent = (Brush)FindResource("Accent");
            var thumb = new Border { Height = 62, CornerRadius = new CornerRadius(7), Background = (Brush)FindResource("ControlBg") };
            IconHelper.GetThumbAsync(video, 256, img =>
            {
                if (img != null) thumb.Background = new ImageBrush(img) { Stretch = Stretch.UniformToFill };
            });
            var ring = new Border
            {
                CornerRadius = new CornerRadius(10), Padding = new Thickness(2.5), BorderThickness = new Thickness(2.5),
                BorderBrush = current ? accent : Brushes.Transparent, Child = thumb,
            };
            var check = new Grid { Width = 18, Height = 18, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
                                   Margin = new Thickness(0, 7, 7, 0), Visibility = current ? Visibility.Visible : Visibility.Collapsed };
            check.Children.Add(new System.Windows.Shapes.Ellipse { Fill = accent, Stroke = Brushes.White, StrokeThickness = 1.2 });
            check.Children.Add(new TextBlock { Text = "\uE73E", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 9,
                                               Foreground = (Brush)FindResource("OnAccent"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
            var pic = new Grid();
            pic.Children.Add(ring);
            pic.Children.Add(check);
            var name = new TextBlock
            {
                Text = WallpaperRotation.NameOf(video), FontSize = 11, Margin = new Thickness(2, 3, 2, 0), TextAlignment = TextAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis, Foreground = (Brush)FindResource(current ? "Fg" : "FgDim"),
                FontWeight = current ? FontWeights.SemiBold : FontWeights.Normal,
            };
            var tile = new StackPanel { Margin = new Thickness(3, 2, 3, 8), Cursor = Cursors.Hand, Background = Brushes.Transparent, ToolTip = System.IO.Path.GetFileName(video) };
            tile.Children.Add(pic);
            tile.Children.Add(name);
            var hover = (Brush)FindResource("FgFaint");
            tile.MouseEnter += (s, e) => { if (!current) ring.BorderBrush = hover; };
            tile.MouseLeave += (s, e) => { if (!current) ring.BorderBrush = Brushes.Transparent; };
            tile.MouseLeftButtonUp += (s, e) => { if (!current || !App.Config.WallpaperEnabled) WallpaperRotation.Use(video); };
            return tile;
        }

        private void WpSpeed_Click(object sender, RoutedEventArgs e)
        {
            if (VideoWallpaper.FindVideo() is not { } current) return;
            double speed = double.Parse((string)((RadioButton)sender).Tag, System.Globalization.CultureInfo.InvariantCulture);
            App.Wallpaper.SetSpeed(current, speed);
        }

        private void WpToggle_Click(object sender, RoutedEventArgs e)
        {
            App.Config.WallpaperEnabled = WpToggle.IsChecked == true;
            App.Config.Save();
            App.StartWallpaper();
            FillWallpapers();
        }

        private async void WpAdd_Click(object sender, RoutedEventArgs e)
        {
            WpPopup.IsOpen = false;
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "添加壁纸",
                Filter = VideoWallpaper.Filter,
                Multiselect = true,
            };
            if (dlg.ShowDialog() != true) return;
            try { await VideoWallpaper.Import(dlg.FileNames); }
            catch (Exception ex) { MessageBox.Show("壁纸导入失败：" + ex.Message, "WinBar"); }
        }

        private void WpFolder_Click(object sender, RoutedEventArgs e)
        {
            WpPopup.IsOpen = false;
            System.IO.Directory.CreateDirectory(VideoWallpaper.Folder);
            if (!Launchpad.OpenInFileManager(VideoWallpaper.Folder)) Process.Start("explorer.exe", VideoWallpaper.Folder);
        }

        private void WpSettings_Click(object sender, RoutedEventArgs e)
        {
            WpPopup.IsOpen = false;
            SettingsWindow.ShowSettings("动态壁纸");
        }

        private void CcBtn_Click(object sender, RoutedEventArgs e) => OpenCc(CcMain);
        private void CcBack_Click(object sender, RoutedEventArgs e) => ShowCcPage(CcMain, animate: true);
        private async void CcNet_Click(object sender, RoutedEventArgs e)
        {
            if (!await WiFi.IsAvailableAsync()) { CcPopup.IsOpen = false; Run("ms-availablenetworks:"); return; }
            ShowCcPage(CcWifiPage, animate: true);
            await ShowWifi(rescan: true);
        }

        #region Wi-Fi

        private bool _wifiBusy;

        /// <summary>Fills the Wi-Fi page: the switch, then the networks in range (the connected one first).</summary>
        private async System.Threading.Tasks.Task ShowWifi(bool rescan)
        {
            bool? on = await WiFi.IsOnAsync();
            WifiToggle.IsChecked = on == true;
            WifiToggle.IsEnabled = on != null;
            if (on != true)
            {
                WifiState.Text = on == null ? "Wi-Fi 暂不可用，请稍后刷新" : "Wi-Fi 已关闭";
                WifiList.Children.Clear();
                return;
            }
            if (_wifiBusy) return;
            _wifiBusy = true;
            if (rescan) WifiState.Text = "正在搜索…";
            try
            {
                // What is already known shows at once; the fresh scan replaces it when it is done.
                if (rescan) RenderWifi(await WiFi.NetworksAsync(rescan: false));
                RenderWifi(await WiFi.NetworksAsync(rescan));
                WifiState.Text = "网络";
            }
            finally { _wifiBusy = false; }
        }

        private void RenderWifi(System.Collections.Generic.List<WiFi.Network> nets)
        {
            WifiList.Children.Clear();
            if (nets.Count == 0)
            {
                WifiList.Children.Add(new TextBlock { Style = (Style)FindResource("Label"), Text = "附近没有找到网络", Foreground = (Brush)FindResource("FgDim"), Margin = new Thickness(4, 2, 0, 2) });
                return;
            }
            foreach (var n in nets)
            {
                var row = new DockPanel();
                if (n.Secured)
                    row.Children.Add(Dock(new TextBlock { Style = (Style)FindResource("Glyph"), Text = "\uE72E", FontSize = 11, Foreground = (Brush)FindResource("FgDim"), Margin = new Thickness(6, 0, 2, 0) }, System.Windows.Controls.Dock.Right));
                var disc = new Grid { Width = 26, Height = 26 };
                disc.Children.Add(new System.Windows.Shapes.Ellipse { Fill = (Brush)FindResource(n.Connected ? "Accent" : "PinOffBg") });
                disc.Children.Add(new TextBlock
                {
                    Style = (Style)FindResource("Glyph"), FontSize = 12,
                    Text = n.Bars >= 4 ? "\uE701" : n.Bars == 3 ? "\uE874" : n.Bars == 2 ? "\uE873" : "\uE872",
                    Foreground = (Brush)FindResource(n.Connected ? "OnAccent" : "Fg"),
                });
                row.Children.Add(Dock(disc, System.Windows.Controls.Dock.Left));
                row.Children.Add(new TextBlock
                {
                    Style = (Style)FindResource(n.Connected ? "LabelStrong" : "Label"), Text = n.Ssid, Margin = new Thickness(10, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
                });
                var btn = new Button { Style = (Style)FindResource("CcRow"), Content = row, HorizontalContentAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 1, 0, 1) };
                btn.ToolTip = n.Connected ? "已连接（右键断开）" : n.Secured ? "连接（需要已保存的密码）" : "连接";
                btn.Click += async (s, e) => { if (!n.Connected) await JoinWifi(n); };
                btn.MouseRightButtonUp += async (s, e) =>
                {
                    if (!n.Connected) return;
                    e.Handled = true;
                    WiFi.Disconnect();
                    await System.Threading.Tasks.Task.Delay(500);
                    await ShowWifi(rescan: false);
                };
                WifiList.Children.Add(btn);
            }
        }

        private static UIElement Dock(UIElement el, System.Windows.Controls.Dock side) { DockPanel.SetDock(el, side); return el; }

        private async System.Threading.Tasks.Task JoinWifi(WiFi.Network n)
        {
            WifiState.Text = "正在连接 " + n.Ssid + "…";
            if (await WiFi.ConnectAsync(n))
            {
                _lastNetPoll = DateTime.MinValue;
                UpdateNetwork();
                await ShowWifi(rescan: false);
                return;
            }
            if (n.Secured)
            {
                // A password is needed: Windows' own list asks for it.
                WifiState.Text = "需要密码";
                CcPopup.IsOpen = false;
                Run("ms-availablenetworks:");
                return;
            }
            WifiState.Text = "连不上 " + n.Ssid;
        }

        private async void WifiToggle_Click(object sender, RoutedEventArgs e)
        {
            await WiFi.SetAsync(WifiToggle.IsChecked == true);
            await System.Threading.Tasks.Task.Delay(800);
            await ShowWifi(rescan: true);
        }

        private async void WifiRescan_Click(object sender, RoutedEventArgs e) => await ShowWifi(rescan: true);
        private void WifiSystemList_Click(object sender, RoutedEventArgs e) { CcPopup.IsOpen = false; Run("ms-availablenetworks:"); }
        private void WifiSettings_Click(object sender, RoutedEventArgs e) { CcPopup.IsOpen = false; Run("ms-settings:network-wifi"); }

        #endregion

        #region Clipboard history

        private void CcClipPage_Click(object sender, RoutedEventArgs e)
        {
            ShowCcPage(CcClipPage, animate: true);
            ShowClipboard();
        }

        internal void PrivacyChanged()
        {
            CloseAllPopups();
            ClipList.Children.Clear();
            UpdateClipTile();
        }

        private void UpdateClipTile() =>
            CcClipSub.Text = App.Config.PresentationPrivacy ? "已隐藏" : ClipboardHistory.LastCopyTooLarge ? "文字过长，未记入历史"
                : ClipboardHistory.Items.Count > 0 ? ClipboardHistory.Preview(ClipboardHistory.Items[0], 40) : "还没有复制过文字";

        private void ShowClipboard()
        {
            ClipList.Children.Clear();
            if (App.Config.PresentationPrivacy)
            {
                ClipList.Children.Add(new TextBlock { Text = "演示隐私保护中", Foreground = (Brush)FindResource("FgDim") });
                return;
            }
            if (ClipboardHistory.LastCopyTooLarge)
                ClipList.Children.Add(new TextBlock { Style = (Style)FindResource("Label"), Text = "上次复制的文字超过 50 万字符，未记入历史。", TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("FgDim"), Margin = new Thickness(4) });
            else if (ClipboardHistory.Items.Count == 0)
            {
                ClipList.Children.Add(new TextBlock { Style = (Style)FindResource("Label"), Text = "还没有复制过文字", Foreground = (Brush)FindResource("FgDim"), Margin = new Thickness(4, 2, 0, 2) });
                return;
            }
            foreach (var text in ClipboardHistory.Items.ToList())
            {
                var label = new TextBlock
                {
                    Style = (Style)FindResource("Label"), Text = ClipboardHistory.Preview(text, 120), TextWrapping = TextWrapping.Wrap,
                    MaxHeight = 36, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12,
                };
                var btn = new Button { Style = (Style)FindResource("CcRow"), Content = label, Margin = new Thickness(0, 1, 0, 1), Padding = new Thickness(6, 5, 6, 5) };
                btn.ToolTip = text.Length > 600 ? text[..600] + "…" : text;
                btn.Click += (s, e) =>
                {
                    ClipboardHistory.Use(text);
                    CcPopup.IsOpen = false;
                };
                btn.MouseRightButtonUp += (s, e) => { e.Handled = true; ClipboardHistory.Remove(text); };
                ClipList.Children.Add(btn);
            }
        }

        private void ClipClear_Click(object sender, RoutedEventArgs e) => ClipboardHistory.Clear();

        #endregion

        private void CcBtPage_Click(object sender, RoutedEventArgs e) => ShowCcPage(CcBtPage, animate: true);

        private void CcSoundPage_Click(object sender, RoutedEventArgs e)
        {
            ShowCcPage(CcSoundPage, animate: true);
            _mixerKeys = "";
            UpdateMixer();
        }

        private async void CcBtCircle_Click(object sender, RoutedEventArgs e)
        {
            await Bluetooth.SetAsync(!_btOn);
            UpdateBluetooth();
        }

        private void CcHotkeys_Click(object sender, RoutedEventArgs e) => Hotkeys.SetManualPaused(!Hotkeys.ManualPaused);

        /// <summary>A round switch of the control center: blue with a white symbol when on.</summary>
        private void ShowDisc(System.Windows.Shapes.Ellipse disc, TextBlock glyph, bool on, string onBrush = "Accent")
        {
            disc.Fill = (Brush)FindResource(on ? onBrush : "PinOffBg");
            glyph.Foreground = (Brush)FindResource(on ? "OnAccent" : "Fg");
        }

        private void UpdateCcSwitches()
        {
            bool known = Native.GetSystemPowerStatus(out var ps);
            bool saver = known && ps.SystemStatusFlag == 1;
            ShowDisc(CcSaverDisc, CcSaverGlyph, saver, "Warning");
            CcSaverSub.Text = !known ? "状态未知" : saver ? "已开启" : "已关闭";
        }

        #endregion

        private static void Run(string target, string? args = null)
        {
            try { Process.Start(new ProcessStartInfo(target, args ?? "") { UseShellExecute = true }); }
            catch (Exception ex) { Config.Log("Run failed: " + target + " " + ex.Message); }
        }

        #region CPU / memory / network speed

        private readonly SystemStats _stats = new();

        private void UpdateStats()
        {
            _stats.Sample();
            CpuText.Text = _stats.Cpu + "%";
            MemText.Text = _stats.Memory + "%";
            UpText.Text = "↑ " + SystemStats.Speed(_stats.Up);
            DownText.Text = "↓ " + SystemStats.Speed(_stats.Down);
            var hot = (Brush)FindResource("Warning");
            CpuText.Foreground = _stats.Cpu >= 85 ? hot : (Brush)FindResource("Fg");
            MemText.Foreground = _stats.Memory >= 90 ? hot : (Brush)FindResource("Fg");
            StatsBtn.ToolTip = $"CPU {_stats.Cpu}%\n内存 {_stats.UsedGb:0.0} / {_stats.TotalGb:0.0} GB（{_stats.Memory}%）\n"
                             + $"上传 {SystemStats.Speed(_stats.Up)}　下载 {SystemStats.Speed(_stats.Down)}\n点击打开任务管理器";
        }

        private void StatsBtn_Click(object sender, RoutedEventArgs e) => Run("taskmgr.exe");

        #endregion

        #region Brightness

        private bool _briBusy, _updatingBri;
        private DateTime _lastBriPoll = DateTime.MinValue;
        private int? _bri;

        /// <summary>Asks the display every few seconds (the brightness keys change it behind our back), off the UI thread.</summary>
        private void UpdateBrightness(bool now = false)
        {
            if (_briBusy || (!now && (DateTime.Now - _lastBriPoll).TotalSeconds < 3)) return;
            if (BriSlider.IsMouseCaptureWithin) return;
            _lastBriPoll = DateTime.Now;
            _briBusy = true;
            Brightness.GetAsync().ContinueWith(t => Dispatcher.BeginInvoke(() =>
            {
                _briBusy = false;
                if (t.IsFaulted || BriSlider.IsMouseCaptureWithin) return;
                ShowBrightness(t.Result);
            }));
        }

        private void ShowBrightness(int? value)
        {
            _bri = value;
            CcDisplay.Visibility = value == null ? Visibility.Collapsed : Visibility.Visible;
            if (value is not int v) return;
            BriPopupText.Text = v.ToString();
            _updatingBri = true;
            BriSlider.Value = v;
            _updatingBri = false;
        }

        private void SetBrightness(int v)
        {
            v = Math.Clamp(v, 0, 100);
            Brightness.Set(v);
            _lastBriPoll = DateTime.Now;   // don't read back the old value meanwhile
            ShowBrightness(v);
        }


        private void BriSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_updatingBri) return;
            SetBrightness((int)Math.Round(e.NewValue));
        }

        private void DisplaySettings_Click(object sender, RoutedEventArgs e) { CcPopup.IsOpen = false; Run("ms-settings:display"); }

        #endregion

        #region Bluetooth

        private bool _btOn;
        private long _nextBluetoothPoll;

        private async void UpdateBluetooth()
        {
            // A radio may be absent at sign-in or reappear after sleep.
            _nextBluetoothPoll = Environment.TickCount64 + 15_000;
            var on = await Bluetooth.IsOnAsync();
            CcBtRow.Visibility = BtBtn.Visibility = on == null ? Visibility.Collapsed : Visibility.Visible;
            if (on == null) return;
            _btOn = on == true;
            ShowDisc(CcBtDisc, CcBtGlyph, _btOn);
            CcBtSub.Text = _btOn ? "开启" : "关闭";
            BtGlyph.Foreground = (Brush)FindResource(_btOn ? "Fg" : "FgDim");
            BtSlash.Visibility = _btOn ? Visibility.Collapsed : Visibility.Visible;
            BtBtn.ToolTip = _btOn ? "蓝牙" : "蓝牙（已关闭）";
        }

        internal void OpenPanel(string name)
        {
            Peek();
            CloseAllPopups();
            if (name == "蓝牙") BtPopup.IsOpen = true;
            else OpenCc(name switch { "音量" => CcSoundPage, "Wi-Fi" => CcWifiPage, "剪贴板" => CcClipPage, _ => CcMain });
        }

        private void BtBtn_Click(object sender, RoutedEventArgs e)
        {
            bool open = !WasOpen(BtPopup);
            CloseAllPopups();
            BtPopup.IsOpen = open;
        }

        #endregion

        #region Clock

        private static readonly string[] WeekDays = { "周日", "周一", "周二", "周三", "周四", "周五", "周六" };

        private void UpdateClock()
        {
            var now = DateTime.Now;
            TimeText.Text = now.ToString("HH:mm");
            DateText.Text = $"{now.Month}月{now.Day}日 {WeekDays[(int)now.DayOfWeek]}";
        }

        // Win+N opens the notification center with the calendar.
        private void ClockBtn_Click(object sender, RoutedEventArgs e) => Native.SendKeys(0x5B, (byte)'N');

        #endregion

        #region Power

        private void PowerBtn_Click(object sender, RoutedEventArgs e) { CcPopup.IsOpen = BatPopup.IsOpen = false; PowerPopup.IsOpen = !WasOpen(PowerPopup); }
        private void Lock_Click(object sender, RoutedEventArgs e) { PowerPopup.IsOpen = false; Native.LockWorkStation(); }
        private void SignOut_Click(object sender, RoutedEventArgs e) { PowerPopup.IsOpen = false; Run("shutdown.exe", "/l"); }
        private void Sleep_Click(object sender, RoutedEventArgs e) { PowerPopup.IsOpen = false; Native.SetSuspendState(false, false, false); }
        private void Restart_Click(object sender, RoutedEventArgs e) { PowerPopup.IsOpen = false; Run("shutdown.exe", "/r /t 0"); }
        private void Shutdown_Click(object sender, RoutedEventArgs e) { PowerPopup.IsOpen = false; Run("shutdown.exe", "/s /t 0"); }
        private void RestartWinBar_Click(object sender, RoutedEventArgs e) { PowerPopup.IsOpen = false; ((App)Application.Current).Restart(); }
        private void ExitWinBar_Click(object sender, RoutedEventArgs e) { PowerPopup.IsOpen = false; ((App)Application.Current).ExitWinBar(); }

        private void Hibernate_Click(object sender, RoutedEventArgs e)
        {
            PowerPopup.IsOpen = false;
            if (!Native.SetSuspendState(true, false, false))
                MessageBox.Show("休眠不可用。可以用管理员身份运行 powercfg /hibernate on 开启休眠。", "WinBar");
        }

        #endregion

        #region Network

        private bool _netBusy;

        /// <summary>
        /// Enumerating virtual and physical adapters can take tens of milliseconds, so it runs on
        /// a background thread, at most every 15 s (a network change asks again at once).
        /// </summary>
        private void UpdateNetwork()
        {
            if (_netBusy || (DateTime.Now - _lastNetPoll).TotalSeconds < 15) return;
            _lastNetPoll = DateTime.Now;
            _netBusy = true;
            Task.Run(async () =>
            {
                NetworkInterface? active = null;
                try
                {
                    active = NetworkInterface.GetAllNetworkInterfaces()
                        .Where(n => n.OperationalStatus == OperationalStatus.Up
                                 && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
                                 && n.NetworkInterfaceType != NetworkInterfaceType.Tunnel
                                 && !IsVirtualAdapter(n.Description)
                                 && n.GetIPProperties().GatewayAddresses.Any(g => !g.Address.Equals(System.Net.IPAddress.Any)))
                        .OrderBy(n => n.NetworkInterfaceType == NetworkInterfaceType.Ethernet ? 0 : 1)
                        .FirstOrDefault();
                }
                catch { }
                bool wifi = active?.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
                return (Found: active != null, Wifi: wifi, Name: active?.Name ?? "", Ssid: wifi ? await QuerySsidAsync().ConfigureAwait(false) : null);
            }).ContinueWith(t => Dispatcher.BeginInvoke(() =>
            {
                _netBusy = false;
                if (t.IsFaulted) return;
                var (found, wifi, name, ssid) = t.Result;
                if (!found)
                {
                    ShowDisc(CcNetDisc, CcNetGlyph, false);
                    CcNetGlyph.Text = "";
                    CcNetTitle.Text = "网络";
                    CcNetSub.Text = "未连接";
                    return;
                }
                _ssid = ssid;
                ShowDisc(CcNetDisc, CcNetGlyph, true);
                CcNetGlyph.Text = wifi ? "" : "";
                CcNetTitle.Text = wifi ? "Wi-Fi" : "以太网";
                CcNetSub.Text = wifi ? _ssid ?? name : name;
            }));
        }

        // Select the physical network rather than virtual adapters and tunnels.
        internal static bool IsVirtualAdapter(string description)
        {
            string d = description.ToLowerInvariant();
            return new[] { "virtual", "hyper-v", "tunnel", "tap-", "wintun", "wireguard", "vmware", "virtualbox", "meta", "tun adapter", "loopback" }
                .Any(d.Contains);
        }

        private static async Task<string?> QuerySsidAsync()
        {
            try
            {
                int codePage = System.Globalization.CultureInfo.CurrentCulture.TextInfo.OEMCodePage;
                var encoding = System.Text.CodePagesEncodingProvider.Instance.GetEncoding(codePage);
                string output = await SystemProcess.RunAsync("netsh.exe", "wlan show interfaces",
                    TimeSpan.FromSeconds(3), encoding).ConfigureAwait(false);
                foreach (var raw in output.Split('\n'))
                {
                    var line = raw.Trim();
                    if (line.StartsWith("SSID", StringComparison.OrdinalIgnoreCase) && line.Contains(':'))
                        return line[(line.IndexOf(':') + 1)..].Trim();
                }
            }
            catch (Exception ex) { Config.Log("Wi-Fi status: " + ex.Message); }
            return null;
        }


        #endregion

        #region Volume

        private static string VolumeGlyph(int vol, bool muted) =>
            muted || vol == 0 ? "" : vol < 34 ? "" : vol < 67 ? "" : "";

        private void UpdateVolume()
        {
            var v = AudioController.Get();
            if (v == null)
            {
                VolGlyph.Text = "";
                VolText.Text = "";
                return;
            }
            var (vol, muted) = v.Value;
            VolGlyph.Text = VolumeGlyph(vol, muted);
            MuteGlyph.Text = VolGlyph.Text;
            VolText.Text = muted ? "静音" : vol.ToString();
            VolPopupText.Text = vol.ToString();
            if (!VolSlider.IsMouseCaptureWithin)
            {
                _updatingSlider = true;
                VolSlider.Value = vol;
                _updatingSlider = false;
            }
        }

        private void VolBtn_Click(object sender, RoutedEventArgs e) => OpenCc(CcMain);

        #region Microphone and per-program volumes

        private bool _updatingMixer;
        private string _mixerKeys = "";
        private readonly System.Collections.Generic.Dictionary<string, (Slider Slider, TextBlock Text, Image Icon, Line Slash, AppAudio App)> _mixerRows = new();

        /// <summary>Keeps the microphone row and the per-program rows current while the panel is open.</summary>
        private void UpdateMixer()
        {
            if (!CcPopup.IsOpen || CcSoundPage.Visibility != Visibility.Visible) return;
            _updatingMixer = true;
            try
            {
                var mic = AudioController.GetMic();
                MicRow.Visibility = mic == null ? Visibility.Collapsed : Visibility.Visible;
                if (mic is var (mv, mm))
                {
                    if (!MicSlider.IsMouseCaptureWithin) MicSlider.Value = mv;
                    MicText.Text = mm ? "静音" : mv.ToString();
                    MicSlash.Visibility = mm ? Visibility.Visible : Visibility.Collapsed;
                    MicGlyph.Foreground = (Brush)FindResource(mm ? "FgDim" : "Fg");
                    MicBtn.ToolTip = mm ? "麦克风已静音（点击取消静音）" : "麦克风（点击静音）";
                }

                var apps = AudioController.Apps();
                string keys = string.Join("|", apps.Select(a => a.Key));
                if (keys != _mixerKeys) { _mixerKeys = keys; BuildMixerRows(apps); return; }
                foreach (var app in apps)
                {
                    if (!_mixerRows.TryGetValue(app.Key, out var row)) continue;
                    _mixerRows[app.Key] = row with { App = app };
                    if (!row.Slider.IsMouseCaptureWithin) row.Slider.Value = app.Volume;
                    ShowAppState(row.Text, row.Icon, row.Slash, app);
                }
            }
            finally { _updatingMixer = false; }
        }

        private static void ShowAppState(TextBlock text, Image icon, Line slash, AppAudio app)
        {
            text.Text = app.Muted ? "静音" : app.Volume.ToString();
            icon.Opacity = app.Muted ? 0.45 : 1;
            slash.Visibility = app.Muted ? Visibility.Visible : Visibility.Collapsed;
        }

        private void BuildMixerRows(System.Collections.Generic.List<AppAudio> apps)
        {
            AppVolPanel.Children.Clear();
            _mixerRows.Clear();
            if (apps.Count == 0)
            {
                AppVolPanel.Children.Add(new TextBlock { Style = (Style)FindResource("Label"), Text = "没有正在发声的程序", Foreground = (Brush)FindResource("FgDim"), Margin = new Thickness(4, 2, 0, 4) });
                return;
            }
            foreach (var app in apps)
            {
                string key = app.Key;
                var icon = new Image { Width = 20, Height = 20 };
                RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
                if (app.ExePath != null) IconHelper.GetAsync(app.ExePath, 32, img => icon.Source = img);
                var glyph = new TextBlock { Style = (Style)FindResource("Glyph"), Text = "", Visibility = app.IsSystem || app.ExePath == null ? Visibility.Visible : Visibility.Collapsed };
                var slash = new Line { X1 = 1, Y1 = 19, X2 = 19, Y2 = 1, Stroke = (Brush)FindResource("Danger"), StrokeThickness = 1.6,
                                       StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                var mute = new Button { Style = (Style)FindResource("BarButton"), Width = 32, Height = 32, Padding = new Thickness(0), Content = new Grid { Children = { icon, glyph, slash } },
                                        ToolTip = app.Name + "（点击静音）", VerticalAlignment = VerticalAlignment.Bottom };
                var slider = new Slider { Style = (Style)FindResource("FlatSlider"), Width = 200, Minimum = 0, Maximum = 100, Value = app.Volume, VerticalAlignment = VerticalAlignment.Center };
                var name = new TextBlock { Style = (Style)FindResource("Label"), Text = app.Name, FontSize = 11, Foreground = (Brush)FindResource("FgDim"), MaxWidth = 200, TextTrimming = TextTrimming.CharacterEllipsis };
                var value = new TextBlock { Style = (Style)FindResource("Label"), Width = 28, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 6) };
                var middle = new StackPanel { Margin = new Thickness(8, 0, 8, 0), Children = { name, slider } };
                AppVolPanel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2), Children = { mute, middle, value } });
                _mixerRows[key] = (slider, value, icon, slash, app);
                ShowAppState(value, icon, slash, app);

                slider.ValueChanged += (s, e) =>
                {
                    if (_updatingMixer || !_mixerRows.TryGetValue(key, out var row)) return;
                    AudioController.SetAppVolume(row.App, (int)Math.Round(e.NewValue));
                    ShowAppState(row.Text, row.Icon, row.Slash, row.App);
                };
                mute.Click += (s, e) =>
                {
                    if (!_mixerRows.TryGetValue(key, out var row)) return;
                    AudioController.SetAppMute(row.App, !row.App.Muted);
                    ShowAppState(row.Text, row.Icon, row.Slash, row.App);
                };
            }
        }

        private void MicSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_updatingMixer) return;
            AudioController.SetMicVolume((int)Math.Round(e.NewValue));
            UpdateMixer();
        }

        private void MicMute_Click(object sender, RoutedEventArgs e)
        {
            if (AudioController.GetMic() is var (_, muted)) AudioController.SetMicMute(!muted);
            UpdateMixer();
        }

        #endregion

        private void VolBtn_MouseWheel(object sender, MouseWheelEventArgs e)
        {
            var v = AudioController.Get();
            if (v == null) return;
            AudioController.SetVolume(v.Value.volume + (e.Delta > 0 ? 2 : -2));
            UpdateVolume();
        }

        private void VolSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_updatingSlider) return;
            AudioController.SetVolume((int)Math.Round(e.NewValue));
            UpdateVolume();
        }

        private void Mute_Click(object sender, RoutedEventArgs e)
        {
            var v = AudioController.Get();
            if (v == null) return;
            AudioController.SetMute(!v.Value.muted);
            UpdateVolume();
        }

        private void SoundSettings_Click(object sender, RoutedEventArgs e) { CcPopup.IsOpen = false; Run("ms-settings:sound"); }

        #endregion

        #region Battery

        private void UpdateBattery()
        {
            if (!Native.GetSystemPowerStatus(out var ps)) return;
            bool noBattery = (ps.BatteryFlag & 128) != 0 || ps.BatteryLifePercent == 255;
            bool charging = ps.ACLineStatus == 1;
            bool saver = ps.SystemStatusFlag == 1;
            int pct = noBattery ? 100 : ps.BatteryLifePercent;
            bool low = !noBattery && pct <= 20 && !charging;

            BatText.Text = noBattery ? "电源" : pct + "%";
            BatFill.Width = Math.Max(2, 19.6 * pct / 100.0);
            BatFill.Background = (Brush)FindResource(
                low ? "Danger" : saver ? "Caution" : pct <= 40 && !charging ? "Warning" : "Success");
            BatBolt.Visibility = charging && !noBattery ? Visibility.Visible : Visibility.Collapsed;
            BatSaverGlyph.Visibility = saver ? Visibility.Visible : Visibility.Collapsed;
            BatBtn.Background = low ? new SolidColorBrush(Color.FromArgb(0x55, 0xFF, 0x45, 0x3A)) : Brushes.Transparent;
            BatText.Foreground = (Brush)FindResource(low ? "Danger" : "Fg");

            string status;
            if (noBattery) status = "未检测到电池，使用外接电源";
            else if (charging) status = pct >= 100 ? "已接通电源，已充满" : "正在充电";
            else if (ps.BatteryLifeTime > 0) status = $"使用电池，剩余约 {ps.BatteryLifeTime / 3600} 小时 {ps.BatteryLifeTime % 3600 / 60} 分钟";
            else status = "使用电池";
            BatBig.Text = noBattery ? "AC" : pct + "%";
            BatStatus.Text = status;
            BatBtn.ToolTip = (noBattery ? "" : $"电量 {pct}%，") + status + (saver ? "，节能模式已开启" : "");

            if (!BatPopup.IsOpen) return;
            SaverHint.Text = saver ? "已开启" : "已关闭";
            if (Native.PowerGetEffectiveOverlayScheme(out var overlay) == 0)
            {
                ModeEff.IsChecked = overlay == new Guid((string)ModeEff.Tag);
                ModePerf.IsChecked = overlay == new Guid((string)ModePerf.Tag);
                ModeBal.IsChecked = !ModeEff.IsChecked.Value && !ModePerf.IsChecked.Value;
            }
        }

        private void BatBtn_Click(object sender, RoutedEventArgs e)
        {
            CcPopup.IsOpen = PowerPopup.IsOpen = false;
            BatPopup.IsOpen = !WasOpen(BatPopup);
            UpdateBattery();
        }

        private void PowerMode_Click(object sender, RoutedEventArgs e)
        {
            if (sender is RadioButton rb && rb.Tag is string guid)
                Native.PowerSetActiveOverlayScheme(new Guid(guid));
            UpdateBattery();
        }

        private void PowerSettings_Click(object sender, RoutedEventArgs e)
        {
            BatPopup.IsOpen = CcPopup.IsOpen = false;
            Run("ms-settings:batterysaver");
        }

        #endregion

        #region Input method

        private IntPtr ImeTarget()
        {
            var fg = Native.GetForegroundWindow();
            return fg == IntPtr.Zero || Native.IsOwnWindow(fg) ? App.LastForeground : fg;
        }

        private void UpdateIme()
        {
            var hwnd = ImeTarget();
            if (hwnd == IntPtr.Zero) return;
            uint tid = Native.GetWindowThreadProcessId(hwnd, out _);
            int lang = (int)(Native.GetKeyboardLayout(tid).ToInt64() & 0xFFFF);
            string text;
            if (lang == 0x0804 || lang == 0x0404)
            {
                // The IME window belongs to the app in front: a plain SendMessage would freeze this bar
                // (and every animation of WinBar) for as long as that app is busy.
                var imeWnd = Native.ImmGetDefaultIMEWnd(hwnd);
                if (!Native.TrySend(imeWnd, Native.WM_IME_CONTROL, (IntPtr)Native.IMC_GETOPENSTATUS, out var open) ||
                    !Native.TrySend(imeWnd, Native.WM_IME_CONTROL, (IntPtr)Native.IMC_GETCONVERSIONMODE, out var mode)) return;
                text = open != IntPtr.Zero && ((int)mode & 1) != 0 ? "中" : "英";
            }
            else
            {
                try { text = new System.Globalization.CultureInfo(lang).TwoLetterISOLanguageName.ToUpperInvariant(); }
                catch { text = "EN"; }
            }
            ImeText.Text = text;
        }

        private void ImeBtn_Click(object sender, RoutedEventArgs e)
        {
            var hwnd = ImeTarget();
            var imeWnd = Native.ImmGetDefaultIMEWnd(hwnd);
            if (!Native.TrySend(imeWnd, Native.WM_IME_CONTROL, (IntPtr)Native.IMC_GETCONVERSIONMODE, out var mode)) return;
            Native.TrySend(imeWnd, Native.WM_IME_CONTROL, (IntPtr)Native.IMC_SETCONVERSIONMODE, out _, (IntPtr)((int)mode ^ 1));
            UpdateIme();
        }

        // Win+Space cycles input methods.
        private void ImeBtn_RightClick(object sender, MouseButtonEventArgs e) { e.Handled = true; Native.SendKeys(0x5B, 0x20); }

        #endregion
    }
}
