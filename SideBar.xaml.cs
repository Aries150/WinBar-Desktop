using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using ManagedShell;
using ManagedShell.AppBar;
using ManagedShell.Common.Helpers;
using ManagedShell.WindowsTasks;
using TrayIcon = ManagedShell.WindowsTray.NotifyIcon;
using Ellipse = System.Windows.Shapes.Ellipse;

namespace WinBar
{
    /// <summary>A pinned shortcut and/or a group of running windows that belong to the same program.</summary>
    internal class AppEntry
    {
        public string Key = "";
        public string Name = "";
        public string? LaunchPath;
        public string? Aumid;
        /// <summary>The entry in Config.Pinned this came from (a path or shell:AppsFolder\AUMID).</summary>
        public string? PinPath;
        public bool IsPinned;
        public bool IsFolder;
        public ImageSource? Icon;
        public readonly List<ApplicationWindow> Windows = new();
    }

    /// <summary>
    /// Transparent, non-reserving app bar on the left edge. The dock floats over windows whether
    /// pinned or not, so the work area never changes (changing it makes Windows re-lay out every
    /// maximized window). The strip detects full-screen apps and shows a hint while the dock is hidden.
    /// </summary>
    public class LeftStrip : FullScreenStrip
    {
        public const double ReservedWidth = 76;
        public const double DockGap = 7;

        public event Action? HintClicked;
        private readonly Border _hint;

        public LeftStrip(ShellManager shell, AppBarScreen screen)
            : base(shell, screen, App.Config.Dock switch
            {
                DockSide.Right => AppBarEdge.Right,
                DockSide.Bottom => AppBarEdge.Bottom,
                _ => AppBarEdge.Left,
            }, ReservedWidth)
        {
            Title = "WinBar Side Strip";
            var side = App.Config.Dock;
            bool right = side == DockSide.Right;
            AllowsTransparency = true;
            WindowStyle = WindowStyle.None;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            ResizeMode = ResizeMode.NoResize;
            SourceInitialized += (s, e) => Native.MakeNoActivate(new WindowInteropHelper(this).Handle);

            _hint = new Border
            {
                Width = 4, Height = 72, CornerRadius = new CornerRadius(2), Margin = right ? new Thickness(0, 0, 2, 0) : new Thickness(2, 0, 0, 0),
                Background = new SolidColorBrush(Color.FromArgb(0xB0, 0x2A, 0x2B, 0x30)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x50, 0xFF, 0xFF, 0xFF)), BorderThickness = new Thickness(0.5),
                HorizontalAlignment = right ? HorizontalAlignment.Right : HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
                Cursor = Cursors.Hand, ToolTip = right ? "侧栏（鼠标移到屏幕右边缘即可呼出）" : "侧栏（鼠标移到屏幕左边缘即可呼出）",
            };
            if (side == DockSide.Bottom)
            {
                _hint.Width = 72; _hint.Height = 4;
                _hint.Margin = new Thickness(0, 0, 0, 2);
                _hint.HorizontalAlignment = HorizontalAlignment.Center;
                _hint.VerticalAlignment = VerticalAlignment.Bottom;
                _hint.ToolTip = "侧栏（鼠标移到屏幕下边缘即可呼出）";
            }
            _hint.MouseLeftButtonUp += (s, e) => HintClicked?.Invoke();
            Content = _hint;
        }

        public void SetHintVisible(bool visible) => _hint.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>The floating acrylic dock, vertically centered and sized to its icons.</summary>
    public partial class SideBar : Window
    {
        private const double ItemHeight = 52;   // a cell along the dock (no margins between cells)
        private const double CrossSize = 60;    // a cell across the dock
        private const double DockPad = 4;       // glass around the cells, across the dock
        private const double IconSize = 40;
        private const double IconMaxSize = 48;  // Dock magnification peak; fits inside the fixed cell
        private const double IconInset = 9;     // icon's gap to the screen-edge side of its cell; it grows away from the edge
        private const double DotInset = 2;      // running dot, between the icon and the screen edge
        private const double MagnifyRange = ItemHeight * 2.6;
        private const double DockChrome = 190;  // divider, app library, background apps, pin, end padding

        private readonly ShellManager _shell;
        private readonly LeftStrip _strip;
        private readonly EdgeAutoHide _autoHide;
        private int _openMenus;
        private readonly DispatcherTimer _timer;
        private long _nextWindowAudit;
        private Action? _scheduleRefresh;
        internal static long WindowAudits, ButtonsMade, ButtonsReused;
        private readonly Dictionary<string, string> _lnkTargets = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<(AppEntry entry, Button button, Border indicator)> _rendered = new();
        private List<AppEntry> _entries = new();
        private bool _refreshing;
        private IntPtr[] _lastHandles = [];
        private string[] _lastPins = [];
        private ICollectionView? _trayView;
        private readonly List<FrameworkElement> _dockIcons = new();
        private double? _mouseY;   // cursor position along the dock (Y, or X for the bottom dock)
        private static bool Horizontal => App.Config.Dock == DockSide.Bottom;
        private bool _animating;
        private readonly DockPeek _peek = new();

        public SideBar(ShellManager shell, LeftStrip strip)
        {
            _shell = shell;
            _strip = strip;
            Instance = this;
            InitializeComponent();
            App.KeepOpen(this);
            EnableDropToPin();
            ApplyDockLayout();
            SourceInitialized += (s, e) =>
            {
                Native.MakeNoActivate(new WindowInteropHelper(this).Handle);
                Acrylic.Apply(this, Theme.DockTint, round: true, light: !Theme.Dark, noBorder: true);
            };
            SizeChanged += (s, e) => PlaceOnScreen();
            static double WorkLength() => Horizontal ? SystemParameters.WorkArea.Width : SystemParameters.WorkArea.Height;
            double lastWorkHeight = WorkLength();
            SystemParameters.StaticPropertyChanged += (s, e) =>
            {
                if (e.PropertyName != nameof(SystemParameters.WorkArea)) return;
                Dispatcher.BeginInvoke(() =>
                {
                    PlaceOnScreen();
                    // Only a change along the dock affects how many icons fit.
                    if (WorkLength() != lastWorkHeight)
                    {
                        lastWorkHeight = WorkLength();
                        Refresh(true);
                    }
                });
            };
            var side = App.Config.Dock;
            _autoHide = new EdgeAutoHide(this, strip, side switch
                {
                    DockSide.Right => EdgeAutoHide.Edge.Right,
                    DockSide.Bottom => EdgeAutoHide.Edge.Bottom,
                    _ => EdgeAutoHide.Edge.Left,
                },
                shownPos: () => side switch
                {
                    DockSide.Right => SystemParameters.PrimaryScreenWidth - ActualWidth - LeftStrip.DockGap,
                    DockSide.Bottom => SystemParameters.PrimaryScreenHeight - ActualHeight - LeftStrip.DockGap,
                    _ => LeftStrip.DockGap,
                },
                isTrigger: p => side switch
                {
                    DockSide.Right => p.X >= SystemParameters.PrimaryScreenWidth - 2,
                    DockSide.Bottom => p.Y >= SystemParameters.PrimaryScreenHeight - 2,
                    _ => p.X <= 1,
                },
                isBusy: () => _dragging || _preview != null || _openMenus > 0 || TrayPopup.IsOpen || OverflowPopup.IsOpen || WindowsPopup.IsOpen || TrayMenuOpen(),
                dwellMs: 100)
            {
                // At the bottom the dock covers no scroll bar or window button, so a maximized window in front
                // doesn't need the click-to-reveal guard; a game or a window covering the whole monitor still does.
                ClickOnlyOverMaximized = side != DockSide.Bottom,
            };
            InitPreviews();
            _autoHide.StateChanged += UpdatePinState;
            _autoHide.StateChanged += () => _peek.SetDockState(_autoHide.Revealed, _autoHide.Suppressed);
            strip.HintClicked += () => _autoHide.Reveal();
            strip.FullScreenChanged += full => { _autoHide.Suppressed = full; _peek.SetDockState(_autoHide.Revealed, full); };
            Closed += (s, e) => _peek.Close();
            foreach (var p in new[] { TrayPopup, OverflowPopup, WindowsPopup }) Motion.AttachDock(p);
            TrackClose(TrayPopup);
            TrackClose(OverflowPopup);
            ExpandedPanel.ContextMenu.Opened += async (s, e) =>
            {
                _openMenus++;
                await RefreshAutostartAsync();
            };
            ExpandedPanel.ContextMenu.Closed += (s, e) => _openMenus--;

            _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = RefreshInterval() };
            var changes = _shell.Tasks.GroupedWindows as System.Collections.Specialized.INotifyCollectionChanged;
            var update = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(90) };
            update.Tick += (_, _) =>
            {
                update.Stop();
                if (!TodoReminder.Locked && (IsVisible || App.Config.KeepVisible.Count != 0 || ObserveTransfers)) Refresh(false);
            };
            void Schedule(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
            {
                if (!update.IsEnabled) update.Start();
            }
            if (changes != null) changes.CollectionChanged += Schedule;
            _scheduleRefresh = () => { if (!update.IsEnabled) update.Start(); };
            _timer.Tick += (s, e) =>
            {
                if (TodoReminder.Locked) return;
                var delay = RefreshInterval();
                if (_timer.Interval != delay) _timer.Interval = delay;
                if (changes == null || Environment.TickCount64 >= _nextWindowAudit) Refresh(false);
                else { UpdateTrayCount(); UpdateStatus(); }
            };
            _timer.Start();
            IsVisibleChanged += (_, _) =>
            {
                _timer.Interval = RefreshInterval();
                if (IsVisible && IsLoaded) Refresh(false);
            };
            Closed += (_, _) =>
            {
                _timer.Stop();
                update.Stop();
                TrackTransfers([]);
                if (changes != null) changes.CollectionChanged -= Schedule;
                _pinWatcher?.Dispose();
                App.ForegroundChanged -= OnForegroundChanged;
                Instance = null;
            };
            App.ForegroundChanged += OnForegroundChanged;
            App.OutsideClick += () =>
            {
                // The click watcher polls, so a quick right-click on a tray icon can be seen only after the app's
                // menu has opened under the cursor, which looks like a click outside WinBar. Ignore that one.
                if (Environment.TickCount64 - _trayMenuAt > 400) TrayPopup.IsOpen = false;
                DismissDockDetails();
            };
            // In the constructor, not Loaded: an auto-hidden dock isn't loaded until it is first shown.
            WatchTaskbarPins();
            Loaded += (s, e) =>
            {
                Refresh(true);
                PlaceOnScreen();
                if (side == DockSide.Right) FaceLeft();
                else if (side == DockSide.Bottom) FaceUp();
            };

            var cvs = new CollectionViewSource { Source = shell.NotificationArea.TrayIcons };
            _trayView = cvs.View;
            _trayView.Filter = o => o is TrayIcon t && !t.IsHidden && !IsSystemTrayIcon(t);
            TrayItems.ItemsSource = _trayView;
        }

        // Recheck promptly for a visible dock or a pinned mini-icon. Hidden docks
        // catch up on reveal and still sample progress changes in the background.
        private TimeSpan RefreshInterval() =>
            TimeSpan.FromMilliseconds(IsVisible || App.Config.KeepVisible.Count != 0 ? 900 : RuntimeStats.Economy ? 10000 : 5000);

        // Volume / network / power are shown in the top bar already.
        private static bool IsSystemTrayIcon(TrayIcon t)
        {
            string g = t.GUID.ToString();
            return string.Equals(g, ManagedShell.WindowsTray.NotificationArea.VOLUME_GUID, StringComparison.OrdinalIgnoreCase)
                || string.Equals(g, ManagedShell.WindowsTray.NotificationArea.NETWORK_GUID, StringComparison.OrdinalIgnoreCase)
                || string.Equals(g, ManagedShell.WindowsTray.NotificationArea.POWER_GUID, StringComparison.OrdinalIgnoreCase);
        }

        private void OnForegroundChanged()
        {
            // Catch newly revealed Electron/Store windows even before the fallback audit.
            if (!_entries.Any(e => e.Windows.Any(w => w.Handle == App.LastForeground))) _scheduleRefresh?.Invoke();
            ClosePreview();
            // Tray icons' apps bring themselves (and back) to the front around their menus. Once a menu was
            // opened from the panel (StaysOpen), only a click outside WinBar closes it, as on Windows.
            if (!TrayPopup.StaysOpen && !TrayMenuOpen()) TrayPopup.IsOpen = false;
            OverflowPopup.IsOpen = false;
            WindowsPopup.IsOpen = false;
            UpdateActive();
        }

        #region Auto-hide / pin

        /// <summary>Starts auto-hide; the dock appears right away only when pinned.</summary>
        public void Start()
        {
            _autoHide.Start(App.Config.DockPinned);
            UpdatePinState();
            _peek.SetDockState(_autoHide.Revealed, _autoHide.Suppressed);
            if (ObserveTransfers && !IsLoaded) Refresh(false);
        }

        public bool Pinned
        {
            get => App.Config.DockPinned;
            set
            {
                if (App.Config.DockPinned == value) return;
                App.Config.DockPinned = value;
                App.Config.Save();
                _autoHide.Pinned = value;
            }
        }

        private void UpdatePinState()
        {
            PinTile.IsPinned = Pinned;
            PinBtn.ToolTip = Pinned ? "已固定：一直显示（点击改为自动隐藏）" : "自动隐藏（点击固定为一直显示）";
            _strip.SetHintVisible(!Pinned && !_autoHide.Revealed && !_autoHide.Suppressed);
            DockPinnedItem.IsChecked = Pinned;
            TopPinnedItem.IsChecked = App.Config.TopPinned;
            HideDesktopItem.IsChecked = App.Config.HideDesktopIcons;
            FencesItem.IsChecked = App.Config.DesktopFences;
            WallpaperItem.IsChecked = App.Config.WallpaperEnabled;
            DockLeftItem.IsChecked = App.Config.Dock == DockSide.Left;
            DockRightItem.IsChecked = App.Config.Dock == DockSide.Right;
            DockBottomItem.IsChecked = App.Config.Dock == DockSide.Bottom;
            LookAutoItem.IsChecked = Theme.Appearance == "auto";
            LookLightItem.IsChecked = Theme.Appearance == "light";
            LookDarkItem.IsChecked = Theme.Appearance == "dark";
        }

        private void LookItem_Click(object sender, RoutedEventArgs e)
        {
            Theme.Set((string)((MenuItem)sender).Tag);
            UpdatePinState();
        }

        private async System.Threading.Tasks.Task RefreshAutostartAsync()
        {
            AutoStartItem.IsEnabled = false;
            if (!Autostart.IsInstalled) return;
            try
            {
                AutoStartItem.IsChecked = await Autostart.IsEnabledAsync();
                AutoStartItem.IsEnabled = true;
            }
            catch (Exception ex)
            {
                AutoStartItem.IsChecked = false;
                Config.Log("Autostart status: " + ex.Message);
            }
        }

        private async void AutoStartItem_Click(object sender, RoutedEventArgs e)
        {
            AutoStartItem.IsEnabled = false;
            try { AutoStartItem.IsChecked = await Autostart.SetEnabledAsync(AutoStartItem.IsChecked); }
            catch (Exception ex)
            {
                Config.Log("Autostart change: " + ex.Message);
                MessageBox.Show("无法更改开机自启动：" + ex.Message, "WinBar");
                await RefreshAutostartAsync();
                return;
            }
            AutoStartItem.IsEnabled = true;
        }

        /// <summary>Shown briefly over a game (Win key).</summary>
        public void Peek() => _autoHide.Peek();

        private void Pin_Click(object sender, RoutedEventArgs e) => Pinned = !Pinned;
        internal bool PressingLaunchpad => LaunchBtn.IsPressed || (LaunchBtn.IsMouseOver && Mouse.LeftButton == MouseButtonState.Pressed);
        private void Launch_Click(object sender, RoutedEventArgs e) => Launchpad.Toggle();

        // The edge is fixed when the strip window is created, so switching sides restarts WinBar.
        private void DockSideItem_Click(object sender, RoutedEventArgs e)
        {
            var side = Enum.Parse<DockSide>((string)((MenuItem)sender).Tag);
            if (side == App.Config.Dock) { UpdatePinState(); return; }
            App.Config.DockAtBottom = side == DockSide.Bottom;
            if (side != DockSide.Bottom) App.Config.DockOnRight = side == DockSide.Right;
            App.Config.Save();
            ((App)Application.Current).Restart();
        }

        private void WallpaperItem_Click(object sender, RoutedEventArgs e)
        {
            App.Config.WallpaperEnabled = WallpaperItem.IsChecked;
            App.Config.Save();
            App.StartWallpaper();
        }

        private void WallpaperNext_Click(object sender, RoutedEventArgs e) => WallpaperRotation.Next();

        private void WallpaperPick_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择壁纸",
                Filter = VideoWallpaper.Filter,
                InitialDirectory = VideoWallpaper.Folder,
            };
            if (dlg.ShowDialog() != true) return;
            App.Config.WallpaperVideo = dlg.FileName;
            App.Config.WallpaperEnabled = true;
            App.Config.Save();
            App.StartWallpaper();
        }

        private void WallpaperFolder_Click(object sender, RoutedEventArgs e)
        {
            System.IO.Directory.CreateDirectory(VideoWallpaper.Folder);
            if (!Launchpad.OpenInFileManager(VideoWallpaper.Folder)) Process.Start("explorer.exe", VideoWallpaper.Folder);
        }

        private void HideDesktopItem_Click(object sender, RoutedEventArgs e)
        {
            App.Config.HideDesktopIcons = HideDesktopItem.IsChecked;
            App.Config.Save();
            DesktopIcons.SetVisible(!App.Config.HideDesktopIcons && !App.Config.DesktopFences);
        }

        private void FencesItem_Click(object sender, RoutedEventArgs e) => DesktopFences.SetEnabled(FencesItem.IsChecked);
        private void DockPinnedItem_Click(object sender, RoutedEventArgs e) => Pinned = DockPinnedItem.IsChecked;
        private void TopPinnedItem_Click(object sender, RoutedEventArgs e) => App.TopBar!.Pinned = TopPinnedItem.IsChecked;

        /// <summary>Right-edge dock: popups open toward the screen centre (leftwards).</summary>
        private void FaceLeft()
        {
            foreach (var p in new[] { TrayPopup, OverflowPopup, WindowsPopup })
            {
                p.Placement = PlacementMode.Left;
                p.HorizontalOffset = -14;
            }
        }

        /// <summary>Bottom dock: popups and menus open upwards.</summary>
        private void FaceUp()
        {
            // Centered above the button. The popup's border keeps an 8 px shadow margin on its right and bottom.
            foreach (var p in new[] { TrayPopup, OverflowPopup, WindowsPopup })
            {
                p.Placement = PlacementMode.Custom;
                p.HorizontalOffset = p.VerticalOffset = 0;
                p.CustomPopupPlacementCallback = (popup, target, offset) =>
                {
                    double scale = VisualTreeHelper.GetDpi(this).DpiScaleY;
                    return new[]
                    {
                        new CustomPopupPlacement(new Point((target.Width - popup.Width + 8 * scale) / 2, -popup.Height - 6 * scale),
                            PopupPrimaryAxis.Horizontal),
                    };
                };
            }
        }

        // Only the position along the edge; the other axis belongs to the auto-hide slide.
        private void PlaceOnScreen()
        {
            var area = SystemParameters.WorkArea;
            if (Horizontal) Left = area.Left + Math.Max(0, (area.Width - ActualWidth) / 2);
            else Top = area.Top + Math.Max(0, (area.Height - ActualHeight) / 2);
        }

        /// <summary>
        /// Sizes the cells for the dock's edge: a row at the bottom, a column at the sides. Icons sit near the
        /// screen edge, with the running dot between them and the edge, like the macOS Dock.
        /// </summary>
        private void ApplyDockLayout()
        {
            if (Horizontal)
            {
                SizeToContent = SizeToContent.Width;
                Width = double.NaN;
                Height = CrossSize + 2 * DockPad;
                RootPanel.Orientation = AppsPanel.Orientation = Orientation.Horizontal;
                RootPanel.Margin = new Thickness(8, DockPad, 6, DockPad);
                SepBottom.Width = 1;
                SepBottom.Height = 34;
            }
            else
            {
                SizeToContent = SizeToContent.Height;
                Height = double.NaN;
                Width = CrossSize + 2 * DockPad;
                RootPanel.Margin = new Thickness(DockPad, 8, DockPad, 6);
                SepBottom.Width = 34;
                SepBottom.Height = 1;
            }
            Anchor(SepBottom, IconInset + 3);
            SepBottom.Margin = Horizontal ? new Thickness(8, 0, 8, IconInset + 3) : Along(SepBottom.Margin, 8);
            SizeCell(LaunchBtn, ItemHeight);
            SizeCell(TrayBtn, ItemHeight);
            SizeCell(PinBtn, 38);
            Anchor(LaunchTile, IconInset);
            Anchor(TrayTile, IconInset);
            Anchor(PinTile, IconInset + 7);
        }

        /// <summary>A cell: <paramref name="along"/> along the dock, the dock's full depth across it.</summary>
        private static void SizeCell(FrameworkElement el, double along)
        {
            if (Horizontal) { el.Width = along; el.Height = CrossSize; }
            else { el.Width = CrossSize; el.Height = along; }
        }

        /// <summary>Places an element against the screen-edge side of its cell, <paramref name="inset"/> away from it.</summary>
        private static void Anchor(FrameworkElement el, double inset)
        {
            switch (App.Config.Dock)
            {
                case DockSide.Bottom:
                    el.HorizontalAlignment = HorizontalAlignment.Center; el.VerticalAlignment = VerticalAlignment.Bottom;
                    el.Margin = new Thickness(0, 0, 0, inset); break;
                case DockSide.Right:
                    el.HorizontalAlignment = HorizontalAlignment.Right; el.VerticalAlignment = VerticalAlignment.Center;
                    el.Margin = new Thickness(0, 0, inset, 0); break;
                default:
                    el.HorizontalAlignment = HorizontalAlignment.Left; el.VerticalAlignment = VerticalAlignment.Center;
                    el.Margin = new Thickness(inset, 0, 0, 0); break;
            }
        }

        /// <summary>Adds a gap along a vertical dock to a margin set by <see cref="Anchor"/>.</summary>
        private static Thickness Along(Thickness m, double gap) => new(m.Left, gap, m.Right, gap);

        #endregion

        #region App list

        private const string AppsFolder = @"shell:AppsFolder\";

        /// <summary>Store and MSIX apps live under WindowsApps; their exe can't be launched directly.</summary>
        private static bool IsPackaged(ApplicationWindow w) =>
            !string.IsNullOrEmpty(w.AppUserModelID) &&
            (w.IsUWP || (w.WinFileName ?? "").Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase));

        private string KeyFor(ApplicationWindow w) =>
            IsPackaged(w) ? w.AppUserModelID.ToLowerInvariant() : (w.WinFileName ?? "").ToLowerInvariant();

        private readonly Dictionary<string, string> _appNames = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Display name of a packaged app, from the shell's Apps folder.</summary>
        private string AppName(string aumid)
        {
            if (_appNames.TryGetValue(aumid, out var n)) return n;
            n = aumid;
            try
            {
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!)!;
                dynamic item = shell.NameSpace("shell:AppsFolder").ParseName(aumid);
                if (item != null) n = (string)item.Name;
            }
            catch { }
            return _appNames[aumid] = n;
        }

        private static readonly string TaskbarPins = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");
        private FileSystemWatcher? _pinWatcher;

        /// <summary>
        /// Apps newly pinned to the Windows taskbar are added to the dock as well. Each taskbar pin is
        /// taken over once, so unpinning it from the dock afterwards sticks.
        /// </summary>
        private void SyncTaskbarPins()
        {
            if (!Directory.Exists(TaskbarPins)) return;
            bool changed = false;
            foreach (var lnk in Directory.GetFiles(TaskbarPins, "*.lnk"))
            {
                if (App.Config.SeenTaskbarPins.Contains(lnk, StringComparer.OrdinalIgnoreCase)) continue;
                App.Config.SeenTaskbarPins.Add(lnk);
                if (!App.Config.Pinned.Contains(lnk, StringComparer.OrdinalIgnoreCase)) App.Config.Pinned.Add(lnk);
                changed = true;
            }
            if (changed) App.Config.Save();
        }

        private void WatchTaskbarPins()
        {
            SyncTaskbarPins();
            if (!Directory.Exists(TaskbarPins)) return;
            _pinWatcher = new FileSystemWatcher(TaskbarPins, "*.lnk") { EnableRaisingEvents = true };
            FileSystemEventHandler changed = (s, e) => Dispatcher.BeginInvoke(() => { SyncTaskbarPins(); Refresh(true); });
            _pinWatcher.Error += (_, _) => Dispatcher.BeginInvoke(() =>
            {
                if (Instance != this || App.Exiting) return;
                _pinWatcher?.Dispose();
                WatchTaskbarPins();
                Refresh(true);
            });
            _pinWatcher.Created += changed;
            _pinWatcher.Renamed += (s, e) => changed(s, e);
        }

        private string ResolveLnk(string lnk)
        {
            if (_lnkTargets.TryGetValue(lnk, out var t)) return t;
            string target = "";
            try
            {
                var type = Type.GetTypeFromProgID("WScript.Shell");
                dynamic sh = Activator.CreateInstance(type!)!;
                dynamic sc = sh.CreateShortcut(lnk);
                target = (string)sc.TargetPath ?? "";
            }
            catch { }
            _lnkTargets[lnk] = target;
            return target;
        }

        #region Pinning from the desktop panels and the launcher

        /// <summary>The dock, for the menus elsewhere that pin to it.</summary>
        internal static SideBar? Instance { get; private set; }

        /// <summary>Pin a reference. A folder opens as a stack, its contents stay in place.</summary>
        internal static bool CanPin(string path) =>
            path.StartsWith(AppsFolder, StringComparison.OrdinalIgnoreCase) || File.Exists(path) || Directory.Exists(path);

        /// <summary>Same app: same path, or shortcuts / exes that lead to the same program.</summary>
        private string PinKey(string path)
        {
            if (path.StartsWith(AppsFolder, StringComparison.OrdinalIgnoreCase)) return path[AppsFolder.Length..].ToLowerInvariant();
            if (path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) && ResolveLnk(path) is { Length: > 0 } t) return t.ToLowerInvariant();
            return path.ToLowerInvariant();
        }

        internal bool IsPinnedPath(string path)
        {
            string key = PinKey(path);
            return App.Config.Pinned.Any(p => p.Equals(path, StringComparison.OrdinalIgnoreCase) || PinKey(p) == key);
        }

        internal void PinPath(string path)
        {
            if (!CanPin(path) || IsPinnedPath(path)) return;
            App.Config.Pinned.Add(path);
            App.Config.Save();
            Refresh(true);
        }

        internal void UnpinPath(string path)
        {
            string key = PinKey(path);
            if (App.Config.Pinned.RemoveAll(p => p.Equals(path, StringComparison.OrdinalIgnoreCase) || PinKey(p) == key) == 0) return;
            App.Config.Save();
            Refresh(true);
        }

        /// <summary>"固定到 Dock" / "从 Dock 取消固定" for a menu elsewhere; null when the item can't go on the dock.</summary>
        internal static MenuItem? PinMenuItem(string path)
        {
            if (Instance is not { } dock || !CanPin(path)) return null;
            bool pinned = dock.IsPinnedPath(path);
            var mi = new MenuItem { Header = pinned ? "从 Dock 取消固定" : "固定到 Dock" };
            mi.Click += (s, e) => { if (pinned) dock.UnpinPath(path); else dock.PinPath(path); };
            return mi;
        }

        /// <summary>The paths a drag carries: an icon from a desktop panel or the launcher, or files from Explorer.</summary>
        private static List<string> DroppedPaths(IDataObject data)
        {
            if (data.GetDataPresent(DesktopFences.DragFormat) && data.GetData(DesktopFences.DragFormat) is string paths)
                return paths.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
            if (data.GetDataPresent(Launchpad.ItemDragFormat) && data.GetData(Launchpad.ItemDragFormat) is string p)
                return new List<string> { p };
            if (data.GetDataPresent(DataFormats.FileDrop) && data.GetData(DataFormats.FileDrop) is string[] files)
                return files.ToList();
            return new List<string>();
        }

        /// <summary>Dropping an app (or any file) on the dock pins it there.</summary>
        private void EnableDropToPin()
        {
            AllowDrop = true;
            DragOver += (s, e) =>
            {
                if (_dragging) return;   // the dock's own reorder
                // Whatever the source allows (the launcher only offers Move): the item itself never moves.
                var allowed = e.AllowedEffects;
                var effect = (allowed & DragDropEffects.Link) != 0 ? DragDropEffects.Link
                           : (allowed & DragDropEffects.Copy) != 0 ? DragDropEffects.Copy : DragDropEffects.Move;
                e.Effects = DroppedPaths(e.Data).Any(CanPin) ? effect : DragDropEffects.None;
                e.Handled = true;
            };
            Drop += (s, e) =>
            {
                if (_dragging) return;
                e.Handled = true;
                var paths = DroppedPaths(e.Data).Where(CanPin).ToList();
                if (paths.Count == 0) return;
                foreach (var p in paths)
                    if (!IsPinnedPath(p)) App.Config.Pinned.Add(p);
                App.Config.Save();
                Refresh(true);
            };
        }

        #endregion

        private AppEntry EntryForPinned(string path)
        {
            if (path.StartsWith(AppsFolder, StringComparison.OrdinalIgnoreCase))
            {
                string aumid = path[AppsFolder.Length..];
                return new AppEntry
                {
                    Key = aumid.ToLowerInvariant(), Name = AppName(aumid), Aumid = aumid, PinPath = path,
                    IsPinned = true, Icon = DockIcons.Get(path),
                };
            }
            bool folder = Directory.Exists(path);
            bool isLnk = !folder && path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase);
            string target = isLnk ? ResolveLnk(path) : path;
            return new AppEntry
            {
                Key = (string.IsNullOrEmpty(target) ? path : target).ToLowerInvariant(),
                Name = folder ? new DirectoryInfo(path).Name : isLnk ? Path.GetFileNameWithoutExtension(path) : FriendlyName(path),
                IsFolder = folder,
                LaunchPath = path,
                PinPath = path,
                IsPinned = true,
                Icon = DockIcons.Get(path),
            };
        }

        private static string FriendlyName(string exe)
        {
            try
            {
                var desc = FileVersionInfo.GetVersionInfo(exe).FileDescription;
                if (!string.IsNullOrWhiteSpace(desc)) return desc;
            }
            catch { }
            return Path.GetFileNameWithoutExtension(exe);
        }

        private void Refresh(bool force)
        {
            // ManagedShell decides once per window whether it belongs on the taskbar and caches that.
            // Apps that create their window hidden or cloaked and show it later (Electron, Store and
            // Office apps) would then stay missing, so re-evaluate every window on each refresh.
            if (_dragging || _refreshing) return;
            using var sample = RuntimeStats.Dock.Start();
            _nextWindowAudit = Environment.TickCount64 + (RuntimeStats.Economy ? 9000 : 4500);
            WindowAudits++;
            var windows = new List<ApplicationWindow>();
            _refreshing = true;
            try
            {
                foreach (var w in (_shell.Tasks.GroupedWindows.SourceCollection ?? _shell.Tasks.GroupedWindows).Cast<ApplicationWindow>().ToArray())
                {
                    w.SetShowInTaskbar();
                    if (w.ShowInTaskbar) windows.Add(w);
                }
            }
            finally { _refreshing = false; }
            if (!force && windows.Count == _lastHandles.Length && App.Config.Pinned.SequenceEqual(_lastPins)
                && windows.Select(w => w.Handle).SequenceEqual(_lastHandles))
            { UpdateTrayCount(); UpdateStatus(); return; }
            _lastHandles = windows.Select(w => w.Handle).ToArray();
            TrackTransfers(windows);
            _lastPins = App.Config.Pinned.ToArray();

            var entries = App.Config.Pinned.Where(CanPin)
                .Select(EntryForPinned).ToList();
            foreach (var w in windows)
            {
                string key = KeyFor(w);
                var entry = entries.FirstOrDefault(e => e.Key == key && key != "");
                if (entry == null)
                {
                    bool packaged = IsPackaged(w);
                    bool hasExe = !packaged && !string.IsNullOrEmpty(w.WinFileName) && File.Exists(w.WinFileName);
                    entry = new AppEntry
                    {
                        Key = key,
                        Name = packaged ? AppName(w.AppUserModelID) : !string.IsNullOrEmpty(w.WinFileDescription) ? w.WinFileDescription : w.Title,
                        LaunchPath = hasExe ? w.WinFileName : null,
                        Aumid = packaged ? w.AppUserModelID : null,
                        Icon = (hasExe ? DockIcons.Get(w.WinFileName) : packaged ? DockIcons.ForApp(w.AppUserModelID) : null) ?? DockIcons.From(w.Icon),
                    };
                    entries.Add(entry);
                }
                entry.Windows.Add(w);
            }
            if (_completed.Count != 0) _completed.IntersectWith(windows);
            _entries = entries;
            Render(!force);
            UpdateTrayCount();
        }

        internal static bool SameButton(AppEntry a, AppEntry b) =>
            a.Key == b.Key && a.Key.Length != 0 && a.Name == b.Name && a.PinPath == b.PinPath &&
            a.LaunchPath == b.LaunchPath && a.Aumid == b.Aumid && a.IsPinned == b.IsPinned && a.IsFolder == b.IsFolder &&
            ReferenceEquals(a.Icon, b.Icon) && a.Windows.SequenceEqual(b.Windows, ReferenceEqualityComparer.Instance);

        private void Render(bool incremental = false)
        {
            // The dock grows with the number of apps until it would no longer fit on screen.
            double maxHeight = (Horizontal ? SystemParameters.WorkArea.Width : SystemParameters.WorkArea.Height) - 24 - DockChrome;
            int capacity = Math.Max(1, (int)(maxHeight / ItemHeight));
            bool overflow = _entries.Count > capacity;
            int visible = overflow ? capacity - 1 : _entries.Count;

            // Keep the existing handlers only when they still point to exactly the same
            // window objects. Rebuild on drag, explicit refresh and overflow transitions.
            incremental &= !overflow && OverflowPanel.Children.Count == 0 && AppsPanel.Children.Count == _rendered.Count;
            var reuse = new Dictionary<AppEntry, (Button Button, Border Indicator)>();
            if (incremental)
            {
                foreach (var (entry, button, indicator) in _rendered)
                {
                    int index = _entries.FindIndex(e => SameButton(entry, e) && !reuse.ContainsKey(e));
                    if (index >= 0)
                    {
                        _entries[index] = entry;
                        reuse.Add(entry, (button, indicator));
                    }
                    else
                    {
                        if (_previewAnchor == button) ClosePreview();
                        AppsPanel.Children.Remove(button);
                        _dots.Remove(entry);
                        _boxes.Remove(entry);
                    }
                }
            }
            else
            {
                ClosePreview();
                AppsPanel.Children.Clear();
                OverflowPanel.Children.Clear();
                _dots.Clear();
                _boxes.Clear();
            }
            _rendered.Clear();
            _dockIcons.Clear();
            for (int i = 0; i < _entries.Count; i++)
            {
                var entry = _entries[i];
                Button btn;
                Border ind;
                FrameworkElement icon;
                if (reuse.TryGetValue(entry, out var old))
                {
                    (btn, ind, icon) = (old.Button, old.Indicator, _boxes[entry]);
                    ButtonsReused++;
                }
                else
                {
                    (btn, ind, icon) = MakeAppButton(entry);
                    ButtonsMade++;
                }
                _rendered.Add((entry, btn, ind));
                if (i < visible)
                {
                    if (i >= AppsPanel.Children.Count || AppsPanel.Children[i] != btn)
                    {
                        if (btn.Parent == AppsPanel) AppsPanel.Children.Remove(btn);
                        AppsPanel.Children.Insert(i, btn);
                    }
                    _dockIcons.Add(icon);
                }
                else OverflowPanel.Children.Add(btn);
            }

            if (overflow)
            {
                var tile = new Border
                {
                    Width = IconSize, Height = IconSize, CornerRadius = new CornerRadius(10),
                    Background = (Brush)FindResource("PinOffBg"),
                    BorderBrush = (Brush)FindResource("Stroke"), BorderThickness = new Thickness(0.75),
                    Child = new TextBlock { Style = (Style)FindResource("Label"), Text = $"+{_entries.Count - visible}", FontSize = 13,
                                            HorizontalAlignment = HorizontalAlignment.Center },
                };
                Anchor(tile, IconInset);
                var cell = new Grid { Children = { tile } };
                SizeCell(cell, ItemHeight);
                var more = new Button
                {
                    Style = (Style)FindResource("DockItem"),
                    ToolTip = $"还有 {_entries.Count - visible} 个应用",
                    Content = cell,
                };
                more.Click += (s, e) =>
                {
                    OverflowPopup.PlacementTarget = more;
                    OverflowPopup.IsOpen = !PopupWasOpen(OverflowPopup);
                };
                AppsPanel.Children.Add(more);
            }
            UpdateActive();
            _peek.SetEntries(_entries.Where(e => App.Config.KeepVisible.Contains(e.Key)).ToList(), this);
            foreach (var key in _attention.Keys.Where(key => !_entries.Any(e => e.Key == key)).ToArray())
                _attention.Remove(key);
            UpdateStatus();
        }

        #region App status (busy / needs attention / done)

        internal enum Status { None, Busy, Paused, Error, Attention, Done }

        private readonly Dictionary<AppEntry, Ellipse> _dots = new();
        private readonly HashSet<ApplicationWindow> _completed = new(ReferenceEqualityComparer.Instance);

        internal static Ellipse StatusDot(double size, Thickness margin) => new()
        {
            Width = size, Height = size, Margin = margin, IsHitTestVisible = false, Visibility = Visibility.Collapsed,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
            Stroke = new SolidColorBrush(Color.FromArgb(0xCC, 0x20, 0x20, 0x24)), StrokeThickness = 1.5,
        };

        // TBPF_* are flags, not ordered severity levels. A missing progress bar can
        // also mean a cancellation, a window close, or a switch to another task.
        internal static Status ResolveStatus(int progress, bool flashing, bool completed)
        {
            if ((progress & 4) != 0) return Status.Error;
            if (flashing) return Status.Attention;
            if ((progress & 8) != 0) return Status.Paused;
            if ((progress & 3) != 0) return Status.Busy;
            return completed ? Status.Done : Status.None;
        }

        internal static bool IsComplete(int flags, int value, bool wasComplete, bool active)
            => !active && (flags == 2 && value == 100 || flags == 0 && wasComplete);

        private Status UpdateStatusOf(AppEntry entry)
        {
            int flags = 0;
            bool flashing = false, done = false;
            foreach (var w in entry.Windows)
            {
                var state = (int)w.ProgressState;
                flashing |= w.State == ApplicationWindow.WindowState.Flashing;
                if (IsComplete(state, w.ProgressValue, _completed.Contains(w), w.Handle == App.LastForeground))
                {
                    _completed.Add(w);
                    done = true;
                }
                else _completed.Remove(w);
                if (state != 2 || w.ProgressValue != 100) flags |= state;
            }
            return ResolveStatus(flags, flashing, done);
        }

        internal static void Paint(Ellipse dot, Status s)
        {
            if (dot.Tag is Status previous && previous == s) return;
            dot.Tag = s;
            dot.Visibility = s == Status.None ? Visibility.Collapsed : Visibility.Visible;
            dot.Fill = new SolidColorBrush(s switch
            {
                Status.Busy => Color.FromRgb(0x4C, 0xC2, 0xFF),
                Status.Paused => Color.FromRgb(0xFE, 0xBC, 0x2E),
                Status.Error => Color.FromRgb(0xFF, 0x5F, 0x57),
                Status.Attention => Color.FromRgb(0xFF, 0x9F, 0x0A),
                _ => Color.FromRgb(0x28, 0xC8, 0x40),
            });
        }

        private void UpdateStatus()
        {
            foreach (var entry in _entries)
            {
                var s = UpdateStatusOf(entry);
                if (_dots.TryGetValue(entry, out var dot)) Paint(dot, s);
                NudgeForAttention(entry, s);
                _peek.Paint(entry, s);
            }
            _peek.UpdateActive();
        }

        #endregion

        private (Button, Border, FrameworkElement) MakeAppButton(AppEntry entry)
        {
            // macOS style: a small dot between the icon and the screen edge marks a running app.
            var indicator = new Border
            {
                Width = 4, Height = 4, CornerRadius = new CornerRadius(2.5),
                Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 3, ShadowDepth = 0, Opacity = 0.55 },
            };
            Anchor(indicator, DotInset);
            // The baked tile carries a shadow margin around the 40 px tile itself.
            double bleed = IconSize * (DockIcons.Canvas / 256 - 1) / 2;
            var image = new Image { Source = entry.Icon, Margin = new Thickness(-bleed) };
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
            // The icon box is scaled (not resized) during magnification, so a frame of it costs no layout;
            // it grows away from the screen edge. The status dot rides on its corner.
            var box = new Grid
            {
                Width = IconSize, Height = IconSize, Children = { image },
                RenderTransform = new TransformGroup { Children = { new ScaleTransform(1, 1), new TranslateTransform() } },
                RenderTransformOrigin = App.Config.Dock switch
                {
                    DockSide.Bottom => new Point(0.5, 1),
                    DockSide.Right => new Point(1, 0.5),
                    _ => new Point(0, 0.5),
                },
            };
            box.Children.Add(_dots[entry] = StatusDot(10, new Thickness(0, -2, -2, 0)));
            Anchor(box, IconInset);
            var grid = new Grid { Children = { box, indicator } };
            SizeCell(grid, ItemHeight);

            var btn = new Button { Style = (Style)FindResource("DockItem"), Content = grid };
            _boxes[entry] = box;
            btn.MouseEnter += (s, e) => Hover(entry, btn);
            btn.MouseLeave += (s, e) => { HideLabel(); LeavePreview(btn); };
            btn.PreviewMouseWheel += (_, e) => CycleWindows(entry, e);
            btn.Click += (s, e) =>
            {
                HideLabel();
                if (entry.Windows.Count == 0 && !entry.IsFolder) { _launching[entry.Key] = DateTime.Now.AddSeconds(LaunchBounceSeconds); BounceWhileLaunching(entry.Key, box); }
                Activate(entry, btn);
            };
            // Rebuilt while still starting (another window came or went): keep bouncing.
            if (entry.Windows.Count == 0 && _launching.TryGetValue(entry.Key, out var until) && until > DateTime.Now)
                Dispatcher.BeginInvoke(() => BounceWhileLaunching(entry.Key, box), DispatcherPriority.Loaded);
            btn.MouseRightButtonUp += (s, e) => { ClosePreview(); ShowAppMenu(entry, btn); e.Handled = true; };
            btn.PreviewMouseLeftButtonDown += (s, e) => { _press = (btn, entry); _pressAt = e.GetPosition(AppsPanel); };
            btn.PreviewMouseMove += DockDrag_Move;
            btn.PreviewMouseLeftButtonUp += DockDrag_Up;
            btn.LostMouseCapture += (s, e) => { if (_dragging && _press?.Button == btn) EndDrag(commit: false); };
            return (btn, indicator, box);
        }

        private static ScaleTransform ScaleOf(FrameworkElement box) => (ScaleTransform)((TransformGroup)box.RenderTransform).Children[0];
        private static TranslateTransform ShiftOf(FrameworkElement box) => (TranslateTransform)((TransformGroup)box.RenderTransform).Children[1];

        #region Bouncing (launching, wants attention)

        private const double LaunchBounceSeconds = 8;   // stop bouncing if the app shows nothing by then
        private readonly Dictionary<AppEntry, FrameworkElement> _boxes = new();
        private readonly Dictionary<string, DateTime> _launching = new();
        private readonly Dictionary<string, (DateTime At, int Times)> _attention = new();

        /// <summary>One hop away from the screen edge and back, like a Mac dock icon (render-only).</summary>
        private static void Hop(FrameworkElement box, double height, int ms, Action? done = null)
        {
            double dir = App.Config.Dock == DockSide.Left ? 1 : -1;
            var a = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(ms) };
            a.KeyFrames.Add(new EasingDoubleKeyFrame(height * dir, KeyTime.FromPercent(0.45), new QuadraticEase { EasingMode = EasingMode.EaseOut }));
            a.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromPercent(1), new QuadraticEase { EasingMode = EasingMode.EaseIn }));
            if (done != null) a.Completed += (s, e) => done();
            ShiftOf(box).BeginAnimation(App.Config.Dock == DockSide.Bottom ? TranslateTransform.YProperty : TranslateTransform.XProperty, a);
        }

        /// <summary>Keeps hopping while the app starts: until it has a window, the icon is rebuilt or time runs out.</summary>
        private void BounceWhileLaunching(string key, FrameworkElement box)
        {
            bool stillStarting() =>
                box.IsLoaded && _launching.TryGetValue(key, out var until) && until > DateTime.Now
                && !_entries.Any(e => e.Key == key && e.Windows.Count > 0);
            if (!stillStarting()) { if (!box.IsLoaded) return; _launching.Remove(key); return; }
            Hop(box, 16, 560, () => { if (stillStarting()) BounceWhileLaunching(key, box); else _launching.Remove(key); });
        }

        /// <summary>
        /// An app that flashes its taskbar button (a message, a finished download) makes its icon hop a
        /// few times, again every 10 s while it waits, three rounds at most.
        /// </summary>
        private void NudgeForAttention(AppEntry entry, Status s)
        {
            if (s != Status.Attention) { _attention.Remove(entry.Key); return; }
            var now = DateTime.Now;
            if (_attention.TryGetValue(entry.Key, out var last) && (last.Times >= 3 || now - last.At < TimeSpan.FromSeconds(10))) return;
            if (!_boxes.TryGetValue(entry, out var box) || !_dockIcons.Contains(box)) return;
            _attention[entry.Key] = (now, last.Times + 1);
            Hop(box, 14, 480, () => Hop(box, 9, 420, () => Hop(box, 4, 340)));
        }

        #endregion

        #region Name label

        private Popup? _label;
        private TextBlock? _labelText;

        /// <summary>The app's name in a small bubble beside the icon, at once (a tooltip waits and follows the pointer).</summary>
        private void ShowLabel(Button btn, string text)
        {
            if (_dragging || OverflowPopup.IsOpen || WindowsPopup.IsOpen || TrayPopup.IsOpen || _openMenus > 0) return;
            if (_label == null)
            {
                _labelText = new TextBlock { Style = (Style)FindResource("Label"), FontSize = 12.5, MaxWidth = 320, TextTrimming = TextTrimming.CharacterEllipsis };
                _label = new Popup
                {
                    AllowsTransparency = true, Placement = PlacementMode.Custom, IsHitTestVisible = false, PopupAnimation = PopupAnimation.None,
                    Child = new Border
                    {
                        Background = (Brush)FindResource("PopupBg"), BorderBrush = (Brush)FindResource("PopupEdge"), BorderThickness = new Thickness(0.75),
                        CornerRadius = new CornerRadius(7), Padding = new Thickness(10, 4, 10, 5), Margin = new Thickness(8),
                        Effect = (System.Windows.Media.Effects.Effect)FindResource("PopupShadow"), Child = _labelText,
                    },
                };
                // Outside the magnified icon, centred on it; the 8 px margin is the shadow's room.
                _label.CustomPopupPlacementCallback = (popup, target, offset) =>
                {
                    const double gap = 2;
                    var p = App.Config.Dock switch
                    {
                        DockSide.Bottom => new Point((target.Width - popup.Width) / 2, -popup.Height - gap),
                        DockSide.Right => new Point(-popup.Width - gap, (target.Height - popup.Height) / 2),
                        _ => new Point(target.Width + gap, (target.Height - popup.Height) / 2),
                    };
                    return new[] { new CustomPopupPlacement(p, PopupPrimaryAxis.None) };
                };
            }
            _labelText!.Text = text;
            _label.PlacementTarget = btn;
            if (_label.IsOpen) _label.IsOpen = false;   // re-place it on the new icon
            _label.IsOpen = true;
        }

        private void HideLabel() { if (_label != null) _label.IsOpen = false; }

        #endregion

        #region Drag to rearrange

        private (Button Button, AppEntry Entry)? _press;
        private Point _pressAt;
        private bool _dragging, _dragRemove;
        private int _dragFrom, _dragTo, _dragCount;

        private static double AlongOf(Point p) => Horizontal ? p.X : p.Y;
        private static double AcrossOf(Point p) => Horizontal ? p.Y : p.X;

        private static TranslateTransform CellShift(UIElement el)
        {
            if (el.RenderTransform is TranslateTransform t) return t;
            el.RenderTransform = t = new TranslateTransform();
            return t;
        }

        private static void SlideTo(UIElement el, double to, int ms = 150)
        {
            var dp = Horizontal ? TranslateTransform.XProperty : TranslateTransform.YProperty;
            CellShift(el).BeginAnimation(dp, new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms))
                { EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut } });
        }

        /// <summary>
        /// Pressing an icon and moving along the dock lifts it: it follows the pointer and the others step
        /// aside; dropping it there keeps the new order. Pulled well off the dock, a pinned app is unpinned
        /// (it turns see-through first). A running app dropped among the pinned ones gets pinned there.
        /// </summary>
        private void DockDrag_Move(object sender, MouseEventArgs e)
        {
            if (_press is not { } press || press.Button != sender || e.LeftButton != MouseButtonState.Pressed) return;
            var p = e.GetPosition(AppsPanel);
            if (!_dragging)
            {
                if (Math.Abs(AlongOf(p) - AlongOf(_pressAt)) < 6 && Math.Abs(AcrossOf(p) - AcrossOf(_pressAt)) < 6) return;
                _dragFrom = AppsPanel.Children.IndexOf(press.Button);
                _dragCount = _dockIcons.Count;
                if (_dragFrom < 0 || _dragFrom >= _dragCount) { _press = null; return; }   // in the overflow list
                _dragging = true;
                ClosePreview();
                _dragTo = _dragFrom;
                _dragRemove = false;
                _mouseY = null;
                StartMagnify();
                System.Windows.Controls.Panel.SetZIndex(press.Button, 10);
                if (!press.Button.IsMouseCaptured) press.Button.CaptureMouse();
            }
            e.Handled = true;

            double along = AlongOf(p) - AlongOf(_pressAt);
            CellShift(press.Button).BeginAnimation(Horizontal ? TranslateTransform.XProperty : TranslateTransform.YProperty, null);
            if (Horizontal) CellShift(press.Button).X = along; else CellShift(press.Button).Y = along;

            double across = AcrossOf(p), depth = Horizontal ? AppsPanel.ActualHeight : AppsPanel.ActualWidth;
            double outside = across < 0 ? -across : across - depth;
            bool remove = press.Entry.IsPinned && outside > 50;
            if (remove != _dragRemove)
            {
                _dragRemove = remove;
                press.Button.Opacity = remove ? 0.4 : 1;
                press.Button.ToolTip = remove ? "松开即从侧栏取消固定" : null;
            }

            int to = remove ? _dragFrom : Math.Clamp((int)Math.Floor(AlongOf(p) / ItemHeight), 0, _dragCount - 1);
            if (to == _dragTo) return;
            _dragTo = to;
            for (int i = 0; i < _dragCount; i++)
            {
                if (i == _dragFrom) continue;
                double shift = _dragFrom < to && i > _dragFrom && i <= to ? -ItemHeight
                             : to < _dragFrom && i >= to && i < _dragFrom ? ItemHeight : 0;
                SlideTo(AppsPanel.Children[i], shift);
            }
        }

        private void DockDrag_Up(object sender, MouseButtonEventArgs e)
        {
            if (!_dragging) { _press = null; return; }   // a plain click goes on to the button
            e.Handled = true;
            EndDrag(commit: true);
        }

        private void EndDrag(bool commit)
        {
            var press = _press;
            _press = null;
            _dragging = false;
            if (press is { } pr && pr.Button.IsMouseCaptured) pr.Button.ReleaseMouseCapture();
            if (commit && press is { } p) CommitDrag(p.Entry);
            Refresh(true);   // rebuilds the cells, dropping the drag offsets
        }

        private void CommitDrag(AppEntry moved)
        {
            if (_dragRemove)
            {
                App.Config.Pinned.RemoveAll(x => string.Equals(x, moved.PinPath, StringComparison.OrdinalIgnoreCase));
                App.Config.Save();
                return;
            }
            if (_dragTo == _dragFrom) return;
            var order = _entries.Take(_dragCount).ToList();
            order.RemoveAt(_dragFrom);
            order.Insert(_dragTo, moved);

            string? pinPath = moved.PinPath;
            if (!moved.IsPinned)
            {
                // Dropped in front of a pinned app: pin it there.
                int lastPinned = order.FindLastIndex(x => x.IsPinned);
                pinPath = _dragTo < lastPinned ? moved.LaunchPath ?? (moved.Aumid != null ? AppsFolder + moved.Aumid : null) : null;
                if (pinPath == null) return;
            }
            var pinned = order.Where(x => x.IsPinned || x == moved).Select(x => x == moved ? pinPath! : x.PinPath!).ToList();
            // Pins not on the dock right now (overflow, missing file) keep their place after these.
            pinned.AddRange(App.Config.Pinned.Where(x => !pinned.Contains(x, StringComparer.OrdinalIgnoreCase)));
            App.Config.Pinned = pinned;
            App.Config.Save();
        }

        #endregion

        #region Dock magnification

        private void AppsPanel_MouseMove(object sender, MouseEventArgs e)
        {
            if (_dragging) return;
            var pos = e.GetPosition(AppsPanel);
            _mouseY = Horizontal ? pos.X : pos.Y;
            StartMagnify();
        }

        private void AppsPanel_MouseLeave(object sender, MouseEventArgs e)
        {
            _mouseY = null;
            StartMagnify();
        }

        private void StartMagnify()
        {
            if (_animating) return;
            _animating = true;
            CompositionTarget.Rendering += MagnifyFrame;
        }

        // Each frame eases every icon toward a size given by its distance from the cursor.
        // Icons grow inside their fixed cells, so the dock itself never resizes.
        private void MagnifyFrame(object? sender, EventArgs e)
        {
            bool settled = true;
            for (int i = 0; i < _dockIcons.Count; i++)
            {
                var scale = ScaleOf(_dockIcons[i]);
                double target = IconSize;
                if (_mouseY is double y)
                {
                    double d = Math.Abs(y - (i * ItemHeight + ItemHeight / 2));
                    if (d < MagnifyRange) target += (IconMaxSize - IconSize) * (Math.Cos(Math.PI * d / MagnifyRange) + 1) / 2;
                }
                double now = scale.ScaleX * IconSize;
                double size = now + (target - now) * 0.3;
                if (Math.Abs(target - size) < 0.2) size = target;
                else settled = false;
                scale.ScaleX = scale.ScaleY = size / IconSize;
            }
            if (settled)
            {
                CompositionTarget.Rendering -= MagnifyFrame;
                _animating = false;
            }
        }

        #endregion

        private void UpdateActive()
        {
            foreach (var (entry, btn, ind) in _rendered)
            {
                bool running = entry.Windows.Count > 0;
                bool active = entry.Windows.Any(w => w.Handle == App.LastForeground);
                ind.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
                ind.Width = ind.Height = active ? 5 : 4;
                ind.Background = (Brush)FindResource(active ? "Fg" : "FgDim");
            }
            _peek.UpdateActive();
        }

        internal static Button AnchorForDetails(Button clicked, bool fromOverflow, UIElement? overflowButton) =>
            fromOverflow && overflowButton is Button more ? more : clicked;

        internal void Activate(AppEntry entry, Button btn)
        {
            ClosePreview();
            // An overflow button is unmounted when its popup closes. Anchor any
            // next sheet on the visible overflow tile instead of a detached visual.
            btn = AnchorForDetails(btn, OverflowPopup.IsOpen, OverflowPopup.PlacementTarget);
            OverflowPopup.IsOpen = false;
            if (entry.IsFolder && !Private) { ShowStack(entry, btn); return; }
            if (entry.Windows.Count == 0) { Launch(entry); return; }
            if (entry.Windows.Count == 1)
            {
                var w = entry.Windows[0];
                if (w.Handle == Native.GetForegroundWindow() && !w.IsMinimized) w.Minimize();
                else BringToFront(w);
                return;
            }
            if (!TryPreview(entry, btn)) ShowWindowList(entry, btn);
        }

        internal IEnumerable<LaunchSearch.Item> WindowActions(string text)
        {
            Refresh(false);
            foreach (var entry in _entries)
            foreach (var window in entry.Windows.ToArray())
            {
                var handle = window.Handle;
                Native.GetWindowThreadProcessId(handle, out uint owner);
                var title = string.IsNullOrWhiteSpace(window.Title) ? entry.Name : window.Title;
                if (owner == 0 || !(title + " " + entry.Name).Contains(text, StringComparison.OrdinalIgnoreCase)) continue;
                yield return new LaunchSearch.Item(title, "window:" + handle, Run: () =>
                {
                    Native.GetWindowThreadProcessId(handle, out uint current);
                    if (owner == current && window.Handle == handle && Native.IsWindowVisible(handle)) BringToFront(window);
                }, Glyph: "\uE737");
            }
        }

        private static void BringToFront(ApplicationWindow w)
        {
            w.BringToFront();
            if (Native.GetForegroundWindow() != w.Handle) Native.ForceForeground(w.Handle);
        }

        private static void Launch(AppEntry entry)
        {
            try
            {
                if (entry.LaunchPath != null && System.IO.Directory.Exists(entry.LaunchPath) && Launchpad.OpenInFileManager(entry.LaunchPath)) { }
                else if (entry.LaunchPath != null)
                    AppLauncher.Open(entry.LaunchPath);
                else if (entry.Aumid != null)
                    AppLauncher.Open(Launchpad.AppsFolder + entry.Aumid);
            }
            catch (Exception ex) { Config.Log("Launch failed: " + ex.Message); }
        }

        private void ShowWindowList(AppEntry entry, Button btn)
        {
            WindowsPanel.Width = 300;
            WindowsPanel.Children.Clear();
            foreach (var w in entry.Windows)
            {
                var row = new DockPanel();
                var img = new Image { Source = w.Icon ?? entry.Icon, Width = 16, Height = 16, Margin = new Thickness(0, 0, 10, 0) };
                DockPanel.SetDock(img, Dock.Left);
                row.Children.Add(img);
                row.Children.Add(new TextBlock { Style = (Style)FindResource("Label"), Text = Private ? $"窗口 {WindowsPanel.Children.Count + 1}" : w.Title, TextTrimming = TextTrimming.CharacterEllipsis });
                var item = new Button { Style = (Style)FindResource("MenuItemButton"), Content = row, HorizontalContentAlignment = HorizontalAlignment.Stretch };
                item.Click += (s, e) => { WindowsPopup.IsOpen = false; BringToFront(w); };
                WindowsPanel.Children.Add(item);
            }
            WindowsPopup.PlacementTarget = btn;
            WindowsPopup.IsOpen = true;
        }

        internal void ShowAppMenu(AppEntry entry, Button btn)
        {
            var menu = new ContextMenu { PlacementTarget = btn, Placement = App.Config.Dock switch
            {
                DockSide.Right => PlacementMode.Left,
                DockSide.Bottom => PlacementMode.Top,
                _ => PlacementMode.Right,
            } };
            menu.Items.Add(new MenuItem { Header = entry.Name, IsEnabled = false });
            menu.Items.Add(new Separator());
            if (entry.LaunchPath != null || entry.Aumid != null)
            {
                var open = new MenuItem { Header = entry.IsFolder ? "在文件管理器中打开" : entry.Windows.Count > 0 ? "打开新窗口" : "打开" };
                open.Click += (s, e) => Launch(entry);
                menu.Items.Add(open);
            }
            if (entry.IsPinned)
            {
                var unpin = new MenuItem { Header = "从侧栏取消固定" };
                unpin.Click += (s, e) =>
                {
                    App.Config.Pinned.RemoveAll(p => string.Equals(p, entry.PinPath, StringComparison.OrdinalIgnoreCase));
                    App.Config.Save();
                    Refresh(true);
                };
                menu.Items.Add(unpin);
            }
            else if ((entry.LaunchPath ?? (entry.Aumid != null ? AppsFolder + entry.Aumid : null)) is { } pinPath)
            {
                var pin = new MenuItem { Header = "固定到侧栏" };
                pin.Click += (s, e) => { App.Config.Pinned.Add(pinPath); App.Config.Save(); Refresh(true); };
                menu.Items.Add(pin);
            }
            if (entry.Key != "")
            {
                var keep = new MenuItem { Header = "侧栏收起时仍显示", IsCheckable = true, IsChecked = App.Config.KeepVisible.Contains(entry.Key) };
                keep.Click += (s, e) =>
                {
                    App.Config.KeepVisible.Remove(entry.Key);
                    if (keep.IsChecked) App.Config.KeepVisible.Add(entry.Key);
                    App.Config.Save();
                    Refresh(true);
                };
                menu.Items.Add(keep);
            }
            if (entry.Windows.Count > 0)
            {
                var close = new MenuItem { Header = entry.Windows.Count > 1 ? "关闭所有窗口" : "关闭窗口" };
                close.Click += (s, e) => { foreach (var w in entry.Windows.ToList()) w.Close(); };
                menu.Items.Add(close);
            }
            menu.Opened += (s, e) => _openMenus++;
            menu.Closed += (s, e) => _openMenus--;
            menu.IsOpen = true;
        }

        #endregion

        #region Tray

        private void UpdateTrayCount()
        {
            _trayView?.Refresh();
            int n = _trayView?.Cast<object>().Count() ?? 0;
            TrayCount.Text = n > 0 ? n.ToString() : "";
            TrayBadge.Visibility = n > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void TrayBtn_Click(object sender, RoutedEventArgs e)
        {
            _trayView?.Refresh();
            TrayPopup.IsOpen = !PopupWasOpen(TrayPopup);
            TrayBtn.Background = TrayPopup.IsOpen ? (Brush)FindResource("Pressed") : Brushes.Transparent;
        }

        private void TrayPopup_Closed(object sender, EventArgs e)
        {
            TrayBtn.Background = Brushes.Transparent;
            TrayPopup.StaysOpen = false;
        }

        // Pressing the button that opened a popup closes the popup first (the press is outside it), and the
        // button still gets the click on release, which would open it again. So a click right after the popup
        // went away counts as "it was open": the click closes it. (Closed comes only after the fade, so the
        // instant IsOpen turns false is what's recorded.)
        private readonly Dictionary<Popup, long> _popupClosedAt = new();

        private void TrackClose(Popup p) =>
            DependencyPropertyDescriptor.FromProperty(Popup.IsOpenProperty, typeof(Popup))
                .AddValueChanged(p, (s, e) => { if (!p.IsOpen) _popupClosedAt[p] = Environment.TickCount64; });

        private bool PopupWasOpen(Popup p) =>
            p.IsOpen || (_popupClosedAt.TryGetValue(p, out long t) && Environment.TickCount64 - t < 500);

        private static TrayIcon? IconOf(object sender) => (sender as FrameworkElement)?.DataContext as TrayIcon;

        private static void SetPlacement(object sender, TrayIcon icon)
        {
            if (sender is FrameworkElement fe && PresentationSource.FromVisual(fe) != null)
            {
                var pt = fe.PointToScreen(new Point(0, 0));
                var dpi = VisualTreeHelper.GetDpi(fe);
                icon.Placement = new ManagedShell.Interop.NativeMethods.Rect
                {
                    Left = (int)pt.X, Top = (int)pt.Y,
                    Right = (int)(pt.X + fe.ActualWidth * dpi.DpiScaleX), Bottom = (int)(pt.Y + fe.ActualHeight * dpi.DpiScaleY),
                };
            }
        }

        private void TrayIcon_MouseEnter(object sender, MouseEventArgs e)
        {
            if (IconOf(sender) is { } icon) { SetPlacement(sender, icon); icon.IconMouseEnter(MouseHelper.GetCursorPositionParam()); }
        }

        private void TrayIcon_MouseLeave(object sender, MouseEventArgs e) => IconOf(sender)?.IconMouseLeave(MouseHelper.GetCursorPositionParam());
        private void TrayIcon_MouseMove(object sender, MouseEventArgs e) => IconOf(sender)?.IconMouseMove(MouseHelper.GetCursorPositionParam());

        private void TrayIcon_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (IconOf(sender) is { } icon)
            {
                // The app's menu takes the focus, which would close a StaysOpen=False popup under it.
                // Keep the icon panel up; a click outside WinBar (e.g. on a menu item) still closes it.
                if (e.ChangedButton == MouseButton.Right) TrayPopup.StaysOpen = true;
                // Some apps open their menu on the press already (and swallow the release).
                Native.GetWindowThreadProcessId(icon.HWnd, out _trayMenuPid);
                _trayMenuAt = Environment.TickCount64;
                SetPlacement(sender, icon);
                icon.IconMouseDown(e.ChangedButton, MouseHelper.GetCursorPositionParam(), System.Windows.Forms.SystemInformation.DoubleClickTime);
            }
        }

        private void TrayIcon_MouseUp(object sender, MouseButtonEventArgs e)
        {
            if (IconOf(sender) is { } icon)
            {
                // The icon's app is about to show its own menu (or window): keep the dock out while it is up.
                Native.GetWindowThreadProcessId(icon.HWnd, out _trayMenuPid);
                _trayMenuAt = Environment.TickCount64;
                icon.IconMouseUp(e.ChangedButton, MouseHelper.GetCursorPositionParam(), System.Windows.Forms.SystemInformation.DoubleClickTime);
            }
            e.Handled = true;
        }

        private uint _trayMenuPid;
        private long _trayMenuAt;

        /// <summary>
        /// True while a menu opened from a tray icon is still up. The app's menu takes the focus, which closes
        /// the tray popup, so without this the dock would slide away from under the menu.
        /// </summary>
        private bool TrayMenuOpen()
        {
            if (_trayMenuPid == 0) return false;
            if (Environment.TickCount64 - _trayMenuAt < 1000) return true;   // the menu may take some time to appear
            bool open = Native.IsWindowVisible(Native.FindWindow("#32768", null));   // a standard Win32 popup menu
            if (!open)
            {
                Native.GetCursorPos(out var pt);
                var under = Native.GetAncestor(Native.WindowFromPoint(pt), 2 /*GA_ROOT*/);
                Native.GetWindowThreadProcessId(under, out uint underPid);
                var fg = Native.GetForegroundWindow();
                Native.GetWindowThreadProcessId(fg, out uint fgPid);
                bool fgMenu = fgPid == _trayMenuPid && Native.IsWindowVisible(fg)
                              && (Native.GetWindowLongPtr(fg, Native.GWL_EXSTYLE).ToInt64() & 0x8 /*WS_EX_TOPMOST*/) != 0;
                open = underPid == _trayMenuPid || fgMenu;   // a custom-drawn menu (Qt, WeChat, ...)
            }
            if (!open) _trayMenuPid = 0;
            return open;
        }

        #endregion

        #region Context menu

        private void TaskMgr_Click(object sender, RoutedEventArgs e) => Process.Start(new ProcessStartInfo("taskmgr.exe") { UseShellExecute = true });
        private void Settings_Click(object sender, RoutedEventArgs e) => SettingsWindow.ShowSettings();
        private void TaskbarSettings_Click(object sender, RoutedEventArgs e) => Process.Start(new ProcessStartInfo("ms-settings:taskbar") { UseShellExecute = true });
        private void Exit_Click(object sender, RoutedEventArgs e) => ((App)Application.Current).ExitWinBar();
        private void Restart_Click(object sender, RoutedEventArgs e) => ((App)Application.Current).Restart();

        #endregion
    }
}
