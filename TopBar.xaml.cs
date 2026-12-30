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
        private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
        private readonly DispatcherTimer _imeTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
        private bool _updatingSlider;
        private bool _wifiLinked;
        private bool? _wifiOn;
        private DateTime _lastNetPoll = DateTime.MinValue;

        private static bool DetailsPrivate => App.Config.PresentationPrivacy || TodoReminder.Locked;
        private readonly EdgeAutoHide _autoHide;
        private int _openMenus;
        private readonly ContextMenu _hotkeyMenu = new() { Placement = PlacementMode.Bottom };
        private (MouseButton Button, int Time)? _hotkeyDismissal;
        private bool _hotkeyRightPressed;

        // The view can be laid out on an ordinary WPF host without touching
        // radios, system services, the user's clipboard or the Explorer shell.
        internal TopBar(Window strip)
        {
            InitializeComponent();
            VolPopup.CustomPopupPlacementCallback = (popup, target, _) =>
                [new CustomPopupPlacement(new Point((target.Width - popup.Width) / 2, target.Height + 10), PopupPrimaryAxis.Horizontal)];
            VolPopup.Opened += (_, _) =>
            {
                // A click on another button after this belongs to a new gesture,
                // even if that button's previous popup closed less than 300 ms ago.
                _closedAt.Clear();
                VolumeHud.DismissVolume();
            };
            _hotkeyMenu.PlacementTarget = HotkeyBtn;
            _hotkeyMenu.AddHandler(Mouse.PreviewMouseDownOutsideCapturedElementEvent,
                new MouseButtonEventHandler(HotkeyMenu_OutsideDown), handledEventsToo: true);
            var placement = new TopBarPlacement(this, strip, () => Native.GetSystemMetrics(0 /* SM_CXSCREEN */));

            // Revealed by resting on the top edge near the middle (not the whole edge: maximized
            // windows keep their tabs and title bars up there), for a little longer than the dock.
            _autoHide = new EdgeAutoHide(this, strip, EdgeAutoHide.Edge.Top,
                shownPos: () => (TopStrip.StripHeight - ActualHeight) / 2,
                isTrigger: placement.IsTrigger,
                isBusy: () => _openMenus > 0 || _hotkeyMenu.IsOpen || PowerPopup.IsOpen || VolPopup.IsOpen || CcPopup.IsOpen || BatPopup.IsOpen || WpPopup.IsOpen || BtPopup.IsOpen || IslandPopup.IsOpen,
                dwellMs: 200);
            SizeChanged += (_, e) => { if (e.HeightChanged) _autoHide.Reposition(); };
            InitIsland(strip);
            foreach (var p in new[] { PowerPopup, CcPopup, BatPopup, WpPopup, BtPopup, IslandPopup })
                p.Closed += (_, _) =>
                {
                    if (!VolPopup.IsOpen) _closedAt[p] = Environment.TickCount64;
                };
            CcPopup.Closed += (s, e) =>
            {
                _ccClosedPage = new UIElement[] { CcMain, CcBtPage, CcSoundPage, CcWifiPage, CcClipPage }
                    .FirstOrDefault(p => p.Visibility == Visibility.Visible);
                ShowCcPage(CcMain, animate: false);
            };
        }

        public TopBar(TopStrip strip) : this((Window)strip)
        {
            App.KeepOpen(this);
            SourceInitialized += (s, e) =>
            {
                Native.MakeNoActivate(new WindowInteropHelper(this).Handle);
                Acrylic.Apply(this, Theme.BarTint, round: true, light: !Theme.Dark, noBorder: true);
            };
            strip.FullScreenChanged += full => { _autoHide.Suppressed = full; UpdateIslandVisibility(); };
            foreach (var p in new[] { PowerPopup, VolPopup, CcPopup, BatPopup, WpPopup, BtPopup, IslandPopup }) Motion.Attach(p);
            WallpaperRotation.Changed += () => Dispatcher.BeginInvoke(() => { if (WpPopup.IsOpen) FillWallpapers(); });
            PillMenu.Opened += (s, e) => { VolPopup.IsOpen = false; _openMenus++; TopPinnedItem.IsChecked = Pinned; };
            PillMenu.Closed += (s, e) => _openMenus--;

            _timer.Tick += (s, e) => UpdateAll();
            _imeTimer.Tick += (s, e) => UpdateIme();
            // Nothing to keep current while the bar is tucked away: the timers run only while it shows.
            IsVisibleChanged += (s, e) =>
            {
                if (IsVisible) { UpdateAll(); UpdateIme(); _timer.Start(); _imeTimer.Start(); }
                else { VolPopup.IsOpen = false; _timer.Stop(); _imeTimer.Stop(); }
            };

            NetworkChange.NetworkAddressChanged += AddressChanged;
            WiFi.PowerChanged += WifiPowerChanged;
            Closed += (_, _) =>
            {
                App.ForegroundChanged -= RefreshImeTarget;
                NetworkChange.NetworkAddressChanged -= AddressChanged;
                WiFi.PowerChanged -= WifiPowerChanged;
            };
            App.ForegroundChanged += CloseAllPopups;
            App.ForegroundChanged += RefreshImeTarget;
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
            CcWifiPage.Back += () => ShowCcPage(CcMain, animate: true);
            CcWifiPage.LinkChanged += RefreshNetwork;
            CcWifiPage.OpenSystem += uri => { CloseAllPopups(); Run(uri); };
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
                HotkeyBtn.ToolTip = $"检测到游戏 {game}，WinBar 快捷键已自动暂停，离开游戏后恢复\n点击查看游戏识别设置，再次点击收起";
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

        // WPF can dismiss the context menu on press before the button sees
        // that same press. Match the input event, not a delay after closing.
        private void HotkeyMenu_OutsideDown(object sender, MouseButtonEventArgs e)
        {
            _hotkeyDismissal = (e.ChangedButton, e.Timestamp);
            _hotkeyRightPressed = false;
        }

        private void HotkeyBtn_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton is not (MouseButton.Left or MouseButton.Right)) return;
            bool dismiss = _hotkeyMenu.IsOpen || _hotkeyDismissal == (e.ChangedButton, e.Timestamp);
            _hotkeyDismissal = null;
            _hotkeyRightPressed = !dismiss && e.ChangedButton == MouseButton.Right;
            if (!dismiss) return;
            e.Handled = true; // Also keep a left press from changing the manual pause.
            _hotkeyMenu.IsOpen = false;
        }

        private void HotkeyBtn_Click(object sender, RoutedEventArgs e)
        {
            if (_hotkeyMenu.IsOpen || Hotkeys.PausedFor != null && !Hotkeys.ManualPaused)
                ToggleHotkeyMenu();
            else Hotkeys.SetManualPaused(!Hotkeys.ManualPaused);
        }

        private void HotkeyBtn_RightClick(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            // A release alone may be the second half of a menu dismissal.
            if (!_hotkeyRightPressed) return;
            _hotkeyRightPressed = false;
            ToggleHotkeyMenu();
        }

        private void ToggleHotkeyMenu()
        {
            var menu = _hotkeyMenu;
            if (menu.IsOpen) { menu.IsOpen = false; return; }
            CloseAllPopups();
            menu.Items.Clear();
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

        public void Start()
        {
            _autoHide.Start(App.Config.TopPinned);
            ConfigureIsland();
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

        /// <summary>Shown briefly over a game (Win key).</summary>
        public void Peek() => _autoHide.Peek();

        private void Pin_Click(object sender, RoutedEventArgs e) => Pinned = !Pinned;
        private void TopPinnedItem_Click(object sender, RoutedEventArgs e) => Pinned = TopPinnedItem.IsChecked;

        // A popup with StaysOpen=False closes itself on the mouse press outside it, so clicking the
        // button that opened it would close it and then open it again on release. A popup that
        // closed just now counts as still open, so that click closes it instead.
        private readonly Dictionary<Popup, long> _closedAt = new();
        private UIElement? _ccClosedPage;
        private bool WasOpen(Popup p) =>
            p.IsOpen || (_closedAt.TryGetValue(p, out var t) && Environment.TickCount64 - t < 300);

        private void CloseAllPopups() => _hotkeyMenu.IsOpen = PowerPopup.IsOpen = VolPopup.IsOpen = CcPopup.IsOpen = BatPopup.IsOpen = WpPopup.IsOpen = BtPopup.IsOpen = IslandPopup.IsOpen = false;

        private void UpdateAll()
        {
            UpdateBrightness();
            UpdateMixer();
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
            var anchor = page == CcWifiPage ? WifiBtn : CcBtn;
            bool wasOpen = WasOpen(CcPopup) && CcPopup.PlacementTarget == anchor;
            var shown = CcPopup.IsOpen ? (page.Visibility == Visibility.Visible ? page : null) : _ccClosedPage;
            if (wasOpen && shown == page) { CcPopup.IsOpen = false; return; }
            VolPopup.IsOpen = PowerPopup.IsOpen = BatPopup.IsOpen = BtPopup.IsOpen = WpPopup.IsOpen = false;
            CcPopup.PlacementTarget = anchor;
            CcWifiPage.ShowBack = anchor == CcBtn;
            ShowCcPage(page, animate: wasOpen);
            UpdateVolume();
            UpdateCcSwitches();
            UpdateBrightness(now: true);
            CcPopup.IsOpen = true;
            if (page == CcSoundPage) { _mixerKeys = ""; UpdateMixer(); }
            if (page == CcClipPage) ShowClipboard();
        }

        private void ShowCcPage(UIElement page, bool animate)
        {
            if (page != CcClipPage) ClipList.Children.Clear();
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
        private void WifiBtn_Click(object sender, RoutedEventArgs e) => OpenCc(CcWifiPage);
        private void CcNet_Click(object sender, RoutedEventArgs e) => ShowCcPage(CcWifiPage, animate: true);

        #region Clipboard history

        private void CcClipPage_Click(object sender, RoutedEventArgs e)
        {
            ShowCcPage(CcClipPage, animate: true);
            ShowClipboard();
        }

        internal void PrivacyChanged()
        {
            SideBar.Instance?.DismissDockDetails();
            CloseAllPopups();
            ConfigureIsland();
            SettingsWindow.RefreshTasksPrivacy();
            if (DetailsPrivate) CcNetSub.Text = "已隐藏";
            RefreshNetwork();
            ClipList.Children.Clear();
            UpdateClipTile();
        }

        private void UpdateClipTile() =>
            CcClipSub.Text = App.Config.PresentationPrivacy || TodoReminder.Locked ? "已隐藏" :
                ClipboardHistory.LastCopyTooLarge ? "文字过长，未记入历史" :
                ClipboardHistory.ImageTooLarge ? "图片过大或格式不支持" :
                ClipboardHistory.Timeline.FirstOrDefault()?.Summary ?? "暂无记录";

        private void ShowClipboard()
        {
            ClipList.Children.Clear();
            if (App.Config.PresentationPrivacy || TodoReminder.Locked)
            {
                ClipList.Children.Add(new TextBlock { Text = "隐私保护中", Foreground = (Brush)FindResource("FgDim") });
                return;
            }
            string? hint = ClipboardHistory.LastCopyTooLarge ? "文字超过 50 万字符，未记入历史。" :
                ClipboardHistory.ImageTooLarge ? "图片过大或格式不支持，未记入历史。" :
                ClipboardHistory.Timeline.Count == 0 ? "暂无记录" : null;
            if (hint != null)
                ClipList.Children.Add(new TextBlock { Style = (Style)FindResource("Label"), Text = hint, TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("FgDim"), Margin = new Thickness(4) });
            foreach (var entry in ClipboardHistory.Timeline)
            {
                var label = new TextBlock
                {
                    Style = (Style)FindResource("Label"), Text = entry.Text is { } text ? ClipboardHistory.Preview(text, 120) : entry.Summary,
                    TextWrapping = TextWrapping.Wrap, MaxHeight = 36, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var row = new DockPanel();
                if (entry.Image is { } image)
                    row.Children.Add(new Border
                    {
                        Width = 64, Height = 44, CornerRadius = new CornerRadius(7), Background = (Brush)FindResource("PinOffBg"),
                        Margin = new Thickness(0, 0, 10, 0), Child = new Image { Source = image.Preview, Stretch = Stretch.Uniform }
                    });
                row.Children.Add(label);
                var btn = new Button { Style = (Style)FindResource("CcRow"), Content = row, Margin = new Thickness(0, 1, 0, 1), Padding = new Thickness(6, 5, 6, 5) };
                btn.ToolTip = entry.Text is { Length: > 600 } t ? t[..600] + "…" : entry.Text ?? entry.Summary;
                btn.Click += async (s, e) =>
                {
                    btn.IsEnabled = false;
                    bool ok = await ClipboardHistory.Use(entry);
                    if (btn.Parent != ClipList) return;
                    if (ok) CcPopup.IsOpen = false;
                    else { btn.IsEnabled = true; label.Text = "剪贴板已变化或被占用，请重试"; }
                };
                btn.MouseRightButtonUp += (s, e) => { e.Handled = true; ClipboardHistory.Remove(entry); };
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

        private void CcCatSwitch_Click(object sender, RoutedEventArgs e)
        {
            SettingsWindow.SetTypingCat(CcCatSwitch.IsChecked == true);
            UpdateCcSwitches();
        }

        /// <summary>A round switch of the control center: blue with a white symbol when on.</summary>
        private void ShowDisc(System.Windows.Shapes.Ellipse disc, TextBlock glyph, bool on, string onBrush = "Accent")
        {
            disc.Fill = (Brush)FindResource(on ? onBrush : "PinOffBg");
            glyph.Foreground = (Brush)FindResource(on ? "OnAccent" : "Fg");
        }

        private void UpdateCcSwitches()
        {
            CcCatTile.Visibility = App.Config.ShowTypingCat ? Visibility.Visible : Visibility.Collapsed;
            CcCatSwitch.IsChecked = App.Config.ShowTypingCat;
            CcCatSwitch.IsEnabled = !App.SafeMode;
            CcCatSub.Text = App.SafeMode ? "安全模式下暂停显示"
                : App.Config.PresentationPrivacy ? "演示保护中"
                : App.Config.ShowTypingCat ? App.Config.TypingCatOnLeft ? "左下角" : "右下角"
                : "跟着你敲键盘";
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
            long sampledAt = Environment.TickCount64;
            Brightness.GetAsync().ContinueWith(t => Dispatcher.BeginInvoke(() =>
            {
                _briBusy = false;
                if (t.IsFaulted || BriSlider.IsMouseCaptureWithin) return;
                ShowBrightness(t.Result, sampledAt);
            }));
        }

        private void ShowBrightness(int? value, long sampledAt = long.MaxValue)
        {
            _bri = value;
            CcDisplay.Visibility = value == null ? Visibility.Collapsed : Visibility.Visible;
            if (value is not int v) return;
            VolumeHud.Observe(VolumeHud.Kind.Brightness, v, sampledAt: sampledAt);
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

        #region Power

        private void PowerBtn_Click(object sender, RoutedEventArgs e) { VolPopup.IsOpen = CcPopup.IsOpen = BatPopup.IsOpen = false; PowerPopup.IsOpen = !WasOpen(PowerPopup); }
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

        private void AddressChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(() =>
        {
            RefreshNetwork();
            CcWifiPage.NetworkChanged();
        });

        private void WifiPowerChanged() => Dispatcher.BeginInvoke(RefreshNetwork);

        private void RefreshNetwork()
        {
            NetworkHistory.InvalidateAdapters();
            _lastNetPoll = DateTime.MinValue;
            if (IsVisible) UpdateNetwork();
        }

        private async void ReadWifiPower()
        {
            _wifiOn = await WiFi.IsOnAsync();
            UpdateWifiIcon();
        }

        private void UpdateWifiIcon()
        {
            bool off = _wifiOn == false;
            WifiGlyph.Foreground = (Brush)FindResource(off || !_wifiLinked ? "FgDim" : "Fg");
            WifiSlash.Visibility = off ? Visibility.Visible : Visibility.Collapsed;
            WifiBtn.ToolTip = off ? "Wi-Fi（已关闭）" : _wifiLinked ? "Wi-Fi（已连接）"
                : _wifiOn == true ? "Wi-Fi（未连接）" : "Wi-Fi 网络";
        }

        /// <summary>
        /// Enumerating virtual and physical adapters can take tens of milliseconds, so it runs on
        /// a background thread, at most every 15 s (a network change asks again at once).
        /// </summary>
        private void UpdateNetwork()
        {
            if (TodoReminder.Locked || _netBusy || (DateTime.Now - _lastNetPoll).TotalSeconds < 15) return;
            _lastNetPoll = DateTime.Now;
            _netBusy = true;
            ReadWifiPower();
            bool showName = !DetailsPrivate;
            Task.Run(async () =>
            {
                NetworkInterface? active = null;
                bool linked = false;
                try
                {
                    var interfaces = NetworkHistory.RecentAdapters();
                    linked = interfaces.Any(n => n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211);
                    active = interfaces
                        .Where(n => n.GetIPProperties().GatewayAddresses.Any(g => !g.Address.Equals(System.Net.IPAddress.Any)))
                        .OrderBy(n => n.NetworkInterfaceType == NetworkInterfaceType.Ethernet ? 0 : 1)
                        .FirstOrDefault();
                }
                catch { }
                bool wifi = active?.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
                return (Found: active != null, Wifi: wifi, Name: active?.Name ?? "", Ssid: wifi && showName ? await QuerySsidAsync().ConfigureAwait(false) : null, Linked: linked);
            }).ContinueWith(t => Dispatcher.BeginInvoke(() =>
            {
                _netBusy = false;
                if (t.IsFaulted) return;
                var (found, wifi, name, ssid, linked) = t.Result;
                _wifiLinked = linked;
                UpdateWifiIcon();
                if (!found)
                {
                    ShowDisc(CcNetDisc, CcNetGlyph, false);
                    CcNetGlyph.Text = "";
                    CcNetTitle.Text = "网络";
                    CcNetSub.Text = "未连接";
                    return;
                }
                ShowDisc(CcNetDisc, CcNetGlyph, true);
                CcNetGlyph.Text = wifi ? "" : "";
                CcNetTitle.Text = wifi ? "Wi-Fi" : "以太网";
                CcNetSub.Text = DetailsPrivate ? "已连接" : wifi ? ssid ?? name : name;
            }));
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

        // Both volume controls use one output and the same guarded readback.
        internal sealed record SpeakerControls(Func<(int volume, bool muted)?> Read, Action<int> SetVolume, Action<bool> SetMute);
        internal SpeakerControls Speakers { get; init; } = new(AudioController.Get, AudioController.SetVolume, AudioController.SetMute);

        private void UpdateVolume()
        {
            var state = Speakers.Read();
            if (state is { } v) VolumeHud.Observe(VolumeHud.Kind.Volume, v.volume, v.muted);
            DisplayVolume(state);
        }

        internal void DisplayVolume((int volume, bool muted)? state)
        {
            bool available = state.HasValue;
            VolMute.IsEnabled = MuteBtn.IsEnabled = VolSlider.IsEnabled = available;
            VolAdjust.Visibility = VolPercent.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
            VolUnavailable.Visibility = available ? Visibility.Collapsed : Visibility.Visible;
            var (vol, muted) = state ?? (0, true);
            VolMuteGlyph.Text = MuteGlyph.Text = VolGlyph.Text = VolumeGlyph(vol, muted);
            VolText.Text = !available ? "" : muted ? "静音" : vol.ToString();
            VolPopupText.Text = available ? vol.ToString() : "—";
            VolPercent.Text = muted ? "静音" : $"{vol}%";
            VolMute.ToolTip = MuteBtn.ToolTip = muted && available ? "取消静音" : "静音";
            VolAdjust.Opacity = muted ? 0.5 : 1;
            _updatingSlider = true;
            try
            {
                if (!VolSlider.IsMouseCaptureWithin) VolSlider.Value = vol;
                if (!VolAdjust.IsMouseCaptureWithin) VolAdjust.Value = vol;
            }
            finally { _updatingSlider = false; }
        }

        // Let the button see the panel's original state until Click. No input
        // capture, timestamp matching, or cooldown between independent clicks.
        private void VolBtn_Click(object sender, RoutedEventArgs e)
        {
            if (VolPopup.IsOpen) { VolPopup.IsOpen = false; return; }
            CloseAllPopups();
            UpdateVolume();
            VolPopup.IsOpen = true;
        }

        // App already dismisses popups on clicks outside WinBar. For its own
        // windows keep the button and the card (including the slider) active.
        internal void DismissVolumeOutside(IntPtr hit, Native.POINT cursor)
        {
            if (!VolPopup.IsOpen) return;
            bool Inside(FrameworkElement element) =>
                element.IsVisible && PresentationSource.FromVisual(element) is HwndSource source &&
                source.Handle == hit && new Rect(element.RenderSize).Contains(
                    element.PointFromScreen(new Point(cursor.X, cursor.Y)));
            if (!Inside(VolBtn) && !Inside(VolCard)) VolPopup.IsOpen = false;
        }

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
            e.Handled = true;
            if (e.Delta == 0 || Speakers.Read() is not { } v) return;
            Speakers.SetVolume(Math.Clamp(v.volume + (e.Delta > 0 ? 2 : -2), 0, 100));
            UpdateVolume();
        }

        private void VolSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_updatingSlider) return;
            Speakers.SetVolume((int)Math.Round(e.NewValue));
            UpdateVolume();
        }

        private void Mute_Click(object sender, RoutedEventArgs e)
        {
            if (Speakers.Read() is not { } v) return;
            Speakers.SetMute(!v.muted);
            UpdateVolume();
        }

        private void SoundSettings_Click(object sender, RoutedEventArgs e) { CcPopup.IsOpen = false; Run("ms-settings:sound"); }

        #endregion

        #region Battery

        private void UpdateBattery()
        {
            if (!Native.GetSystemPowerStatus(out var ps)) return;
            bool noBattery = !PowerActivity.HasBattery(ps);
            bool plugged = ps.ACLineStatus == 1;
            bool charging = PowerActivity.Charging(ps);
            bool saver = ps.SystemStatusFlag == 1;
            int pct = noBattery ? 100 : ps.BatteryLifePercent;
            bool low = !noBattery && pct <= 20 && !plugged;

            BatText.Text = noBattery ? "电源" : pct + "%";
            BatFill.Width = Math.Max(2, 19.6 * pct / 100.0);
            BatFill.Background = (Brush)FindResource(
                low ? "Danger" : saver ? "Caution" : pct <= 40 && !charging ? "Warning" : "Success");
            BatBolt.Visibility = charging && !noBattery ? Visibility.Visible : Visibility.Collapsed;
            BatSaverGlyph.Visibility = saver ? Visibility.Visible : Visibility.Collapsed;
            BatBtn.Background = low ? new SolidColorBrush(Color.FromArgb(0x55, 0xFF, 0x45, 0x3A)) : Brushes.Transparent;
            BatText.Foreground = (Brush)FindResource(low ? "Danger" : "Fg");

            string status;
            if (noBattery) status = ps.BatteryFlag != 255 && (ps.BatteryFlag & 128) != 0 ? "未检测到电池" : "暂时无法读取电量";
            else if (plugged) status = pct >= 100 ? "已接通电源，已充满" : charging ? "正在充电" : "已接通电源，未充电";
            else if (ps.ACLineStatus != 0) status = "电源状态未知";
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
            VolPopup.IsOpen = CcPopup.IsOpen = PowerPopup.IsOpen = false;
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

        private bool _imeReading;
        private int _imeGeneration;
        private void RefreshImeTarget()
        {
            _imeGeneration++;
            if (IsVisible) UpdateIme();
        }

        private async void UpdateIme()
        {
            if (_imeReading || !IsVisible || TodoReminder.Locked || App.Exiting) return;
            var hwnd = ImeTarget();
            if (hwnd == IntPtr.Zero) return;
            uint tid = Native.GetWindowThreadProcessId(hwnd, out _);
            int lang = (int)(Native.GetKeyboardLayout(tid).ToInt64() & 0xFFFF);
            int generation = _imeGeneration;
            if (lang is 0x0804 or 0x0404)
            {
                // Foreign windows may hang. A single in-flight query bounds work and
                // discards stale replies after a focus change or a manual toggle.
                _imeReading = true;
                try
                {
                    var text = await Task.Run(() =>
                    {
                        var ime = Native.ImmGetDefaultIMEWnd(hwnd);
                        if (ime == IntPtr.Zero ||
                            !Native.TrySend(ime, Native.WM_IME_CONTROL, (IntPtr)Native.IMC_GETOPENSTATUS, out var open) ||
                            !Native.TrySend(ime, Native.WM_IME_CONTROL, (IntPtr)Native.IMC_GETCONVERSIONMODE, out var mode)) return null;
                        return open != IntPtr.Zero && ((int)mode & 1) != 0 ? "中" : "英";
                    });
                    if (text != null && generation == _imeGeneration && IsVisible && hwnd == ImeTarget()) ImeText.Text = text;
                }
                finally { _imeReading = false; }
            }
            else
            {
                try { ImeText.Text = System.Globalization.CultureInfo.GetCultureInfo(lang).TwoLetterISOLanguageName.ToUpperInvariant(); }
                catch (System.Globalization.CultureNotFoundException) { ImeText.Text = "EN"; }
            }
        }

        private async void ImeBtn_Click(object sender, RoutedEventArgs e)
        {
            var hwnd = ImeTarget();
            if (hwnd == IntPtr.Zero || !ImeBtn.IsEnabled) return;
            ImeBtn.IsEnabled = false;
            _imeGeneration++;
            try
            {
                var ime = Native.ImmGetDefaultIMEWnd(hwnd);
                var mode = await Task.Run(() => Native.TrySend(ime, Native.WM_IME_CONTROL,
                    (IntPtr)Native.IMC_GETCONVERSIONMODE, out var value) ? (IntPtr?)value : null);
                if (mode == null || ImeTarget() != hwnd || TodoReminder.Locked || App.Exiting) return;
                await Task.Run(() => Native.TrySend(ime, Native.WM_IME_CONTROL,
                    (IntPtr)Native.IMC_SETCONVERSIONMODE, out _, (IntPtr)((int)mode.Value ^ 1)));
            }
            finally { ImeBtn.IsEnabled = true; RefreshImeTarget(); }
        }

        // Win+Space cycles input methods.
        private void ImeBtn_RightClick(object sender, MouseButtonEventArgs e) { e.Handled = true; Native.SendKeys(0x5B, 0x20); }

        #endregion
    }
}
