using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using static WinBar.LaunchSearch;

namespace WinBar
{
    /// <summary>
    /// App library opened from the dock or Ctrl+Space: tabs mirror the desktop groups, a search box
    /// filters everything and hands unmatched queries to Everything's window. Red closes, yellow hides, green
    /// toggles full screen, like a macOS window.
    /// </summary>
    public partial class Launchpad : Window
    {
        private const string AllAppsTab = "全部应用";
        private const double TileW = 104, TileH = 100;

        private static Launchpad? _instance;
        // The UI thread owns this snapshot. A scan never modifies the previous results in place.
        private static List<Item> _allApps = new();
        private static bool _scanningApps, _rescanRequested;
        private static long _nextAppScan;

        private string _tab = "";
        private int _page, _cols = 8, _rows = 4;
        private bool _full;
        private int _busy;   // own dialogs open: losing focus to them must not hide the library
        private List<Item> _shown = new();
        private readonly Dictionary<string, (Button Button, LinkedListNode<string> Node)> _tiles = new(StringComparer.OrdinalIgnoreCase);
        private readonly LinkedList<string> _recentTiles = new();

        private void TrimTiles(int keep)
        {
            while (_tiles.Count > keep)
            {
                _tiles.Remove(_recentTiles.Last!.Value);
                _recentTiles.RemoveLast();
            }
        }
        private readonly DispatcherTimer _everythingTimer, _searchDelay;
        private readonly LaunchpadMotion _motion;
        private bool _placed, _groupsDirty, _appsDirty, _hiding, _closed;

        private int PageSize => _cols * _rows;

        internal static readonly string UserDesktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        internal static readonly string PublicDesktop = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
        internal const string RecycleBin = "::{645FF040-5081-101B-9F08-00AA002F954E}";

        private static readonly (string Name, string Path)[] VirtualItems =
        {
            ("此电脑", "::{20D04FE0-3AEA-1069-A2D8-08002B30309D}"),
            ("回收站", RecycleBin),
            ("控制面板", "::{26EE0668-A00A-44D7-9371-BEB064C98683}"),
        };

        public Launchpad() : this(scan: true) { }

        internal Launchpad(bool scan)
        {
            InitializeComponent();
            _motion = new LaunchpadMotion(Root);
            SourceInitialized += (s, e) => Acrylic.Apply(this, Theme.SheetTint, round: true, light: !Theme.Dark);
            // Let the Dock button handle its own click exactly once. Other input,
            // including the hotkey, can immediately reopen a dismissing window.
            Deactivated += (_, _) => { if (SideBar.Instance?.PressingLaunchpad != true) Outside(); };
            void Outside() { if (_busy == 0) Hide(); }
            App.OutsideClick += Outside;
            PreviewKeyDown += OnKey;

            _everythingTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _everythingTimer.Tick += (s, e) => { UpdateEverything(); WarmAllApps(); };
            IsVisibleChanged += (s, e) =>
            {
                if (IsVisible) return;
                _everythingTimer.Stop();
                TrimTiles(Math.Max(96, PageSize));
                DesktopFences.Refresh();
            };
            _searchDelay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
            _searchDelay.Tick += (s, e) => { _searchDelay.Stop(); _page = 0; _sel = Search.Text.Trim().Length > 0 ? 0 : -1; Render(); };
            Closed += (_, _) =>
            {
                _closed = true;
                _motion.Stop();
                App.OutsideClick -= Outside;
                _everythingTimer.Stop();
                _searchDelay.Stop();
                _diskQuery = null;
                if (_instance == this) _instance = null;
                DesktopFences.Refresh();
            };

            if (scan) { WarmAllApps(); SeedGroups(); }
            BuildTabs();
        }

        /// <summary>Ctrl+Space and the Dock button toggle the requested state, even in mid-transition.</summary>
        public static void Toggle()
        {
            var lp = _instance ??= new Launchpad();
            if (lp._busy != 0 || lp._closed) return;
            if (lp.IsVisible && !lp._hiding) { lp.Hide(); return; }
            lp.OpenLibrary();
        }

        private void OpenLibrary()
        {
            _hiding = false;
            // Refresh shared data before showing the window so keyboard input never
            // acts on an old selection. Avoid moving the acrylic window after Show.
            if (_groupsDirty) { _groupsDirty = false; BuildTabs(_tab, keepSearch: true); }
            else if (_appsDirty || QuickActions.IsQuery(Search.Text.Trim())) Render();
            if (!_placed)
            {
                Root.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                CenterOnScreen(Root.DesiredSize);
                _placed = true;
            }
            if (!IsVisible) Show();
            Native.ForceForeground(new WindowInteropHelper(this).Handle);
            Activate();
            Search.Focus();
            Search.SelectAll();
            if (_hiding || _closed) return;
            _motion.Play(true, Animate, () =>
            {
                if (_closed || _hiding || !IsVisible) return;
                if (_appsDirty) Render();
                UpdateEverything();
                WarmAllApps();
                _everythingTimer.Start();
            });
        }

        private static bool Animate => SystemParameters.ClientAreaAnimation && !App.Exiting;

        /// <summary>The groups were changed elsewhere (the desktop panels): rebuild tabs on the next show.</summary>
        internal static void GroupsChanged()
        {
            if (_instance is not { } lp) return;
            if (lp.IsVisible && !lp._hiding) lp.BuildTabs(lp._tab, keepSearch: true); else lp._groupsDirty = true;
        }

        internal static void ForgetExists(string? path = null) => LaunchSearch.ForgetExists(path);

        internal static void ForgetQuery()
        {
            if (_instance is not { } lp) return;
            lp.Search.Clear();
            lp._searchDelay.Stop();
            lp.CancelSearch();
            lp._diskHits.Clear();
            lp._sel = -1;
            lp._page = 0;
            lp._appsDirty = true;
            if (lp.IsVisible && !lp._hiding) lp.Render();
        }

        /// <summary>Builds the (hidden) library ahead of its first use: app scan, tabs, first page and its icons.</summary>
        public static void Prewarm()
        {
            try
            {
                if (_instance != null) return;
                var lp = _instance = new Launchpad();
                lp.UpdateEverything();
                new WindowInteropHelper(lp).EnsureHandle();
                lp.Root.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            }
            catch (Exception ex) { Config.Log("Launchpad prewarm: " + ex.Message); }
        }

        public new void Hide() => Dismiss(close: false);

        private void Dismiss(bool close)
        {
            if (!IsVisible || _hiding || _closed || App.Exiting) return;
            _hiding = true;
            if (_diskPending || _searchDelay.IsEnabled)
            {
                _searchDelay.Stop();
                CancelSearch();
                _appsDirty = true;
            }
            _everythingTimer.Stop();
            _motion.Play(false, Animate, () =>
            {
                // Hide can raise Deactivated synchronously. Guard it until it returns.
                if (close) Close(); else base.Hide();
                _hiding = false;
            });
        }

        private void CenterOnScreen(Size size)
        {
            var wa = SystemParameters.WorkArea;
            Left = wa.Left + (wa.Width - size.Width) / 2;
            Top = wa.Top + (wa.Height - size.Height) / 2;
        }

        #region Window buttons

        private void Red_Click(object sender, RoutedEventArgs e) => Dismiss(close: true);
        private void Yellow_Click(object sender, RoutedEventArgs e) => Hide();

        private void Green_Click(object sender, RoutedEventArgs e)
        {
            _full = !_full;
            GreenBtn.ToolTip = _full ? "退出全屏" : "全屏";
            GreenBtn.Content = _full ? "\uE73F" : "\uE740";
            if (_full)
            {
                var wa = SystemParameters.WorkArea;
                SizeToContent = SizeToContent.Manual;
                Left = wa.Left; Top = wa.Top; Width = wa.Width; Height = wa.Height;
                // Header 38 + tabs ~52 + pager 36 + padding 28.
                _cols = Math.Max(4, (int)((wa.Width - 40) / TileW));
                _rows = Math.Max(2, (int)((wa.Height - 160) / TileH));
            }
            else
            {
                _cols = 8; _rows = 4;
                SizeToContent = SizeToContent.WidthAndHeight;
            }
            Grid.Columns = _cols;
            Grid.Rows = _rows;
            Grid.Width = _cols * TileW;
            Grid.Height = _rows * TileH;
            _page = 0;
            Render();
            if (!_full) { UpdateLayout(); CenterOnScreen(RenderSize); }
        }

        private void Header_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (!_full && e.OriginalSource is not TextBox && e.ButtonState == MouseButtonState.Pressed) DragMove();
        }

        #endregion

        #region Groups

        internal const string AppsFolder = LaunchSearch.AppsFolder;

        internal static string DisplayName(string path)
        {
            if (App.Config.ItemNames.TryGetValue(path, out var custom)) return custom;
            foreach (var (name, p) in VirtualItems)
                if (p == path) return name;
            if (path.StartsWith(AppsFolder, StringComparison.OrdinalIgnoreCase))
                return _allApps.FirstOrDefault(i => i.Path.Equals(path, StringComparison.OrdinalIgnoreCase))?.Name ?? path[AppsFolder.Length..];
            string ext = System.IO.Path.GetExtension(path);
            return ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase) || ext.Equals(".url", StringComparison.OrdinalIgnoreCase)
                ? System.IO.Path.GetFileNameWithoutExtension(path)
                : System.IO.Path.GetFileName(path);
        }

        internal static bool Exists(string path) => LaunchSearch.Exists(path);

        /// <summary>Everything on the desktop: files and folders of both desktops plus the shell icons.</summary>
        private static List<string> DesktopEntries()
        {
            var list = VirtualItems.Select(v => v.Path).ToList();
            foreach (var dir in new[] { UserDesktop, PublicDesktop })
            {
                if (string.IsNullOrEmpty(dir)) continue;
                try
                {
                    foreach (var e in new DirectoryInfo(dir).EnumerateFileSystemInfos())
                    {
                        if ((e.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
                        if (e.Name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                        list.Add(e.FullName);
                        RememberFile(e);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { Config.Log("Desktop scan: " + ex.Message); }
            }
            return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>Populate the configured inbox from this user's desktop, then add only new entries.</summary>
        internal static bool SeedGroups()
        {
            var cfg = App.Config;
            if (!LaunchGroupStore.MergeDesktop(cfg, DesktopEntries())) return false;
            cfg.Save();
            return true;
        }

        internal static LaunchGroup Inbox() => LaunchGroupStore.Inbox(App.Config);

        private LaunchGroup? CurrentGroup => App.Config.LaunchGroups!.FirstOrDefault(g => g.Name == _tab);

        /// <summary>Do not wait for Shell.Application on the UI thread, even during the first search.</summary>
        private static void WarmAllApps(bool force = false)
        {
            if (_scanningApps) { _rescanRequested |= force; return; }
            if (!force && Environment.TickCount64 < _nextAppScan) return;
            var dispatcher = Application.Current.Dispatcher;
            _scanningApps = true;
            bool first = _allApps.Count == 0;
            var thread = new System.Threading.Thread(() =>
            {
                List<Item>? result = null;
                try
                {
                    var seen = new Dictionary<string, Item>(StringComparer.OrdinalIgnoreCase);
                    string[] skip = { "uninstall", "卸载", "help", "帮助", "readme", "website", "官网", "manual", "documentation" };
                    bool Skip(string name) => skip.Any(s => name.Contains(s, StringComparison.OrdinalIgnoreCase));
                    var zh = System.Globalization.CultureInfo.GetCultureInfo("zh-CN").CompareInfo;
                    List<Item> Snapshot() => seen.Values.DistinctBy(i => i.Path, StringComparer.OrdinalIgnoreCase)
                        .OrderBy(i => i.Name, Comparer<string>.Create((a, b) => zh.Compare(a, b))).ToList();

                    var roots = new[] { Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
                        Environment.GetFolderPath(Environment.SpecialFolder.Programs) };
                    foreach (var f in ScanShortcuts(roots))
                    {
                        string name = System.IO.Path.GetFileNameWithoutExtension(f);
                        if (!Skip(name)) seen.TryAdd(name, new Item(name, f));
                    }
                    if (first && seen.Count > 0)
                    {
                        var shortcuts = Snapshot();
                        dispatcher.BeginInvoke(() => PublishApps(shortcuts));
                    }
                    try
                    {
                        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!)!;
                        foreach (dynamic app in shell.NameSpace("shell:AppsFolder").Items())
                        {
                            try
                            {
                                string name = app.Name, id = app.Path;
                                if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(id) || Skip(name)) continue;
                                // Prefer shortcuts to duplicate Store apps, but keep distinct IDs with one name.
                                if (!seen.ContainsKey(name)) seen[name] = new Item(name, AppsFolder + id);
                                else if (!seen[name].Path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                                    seen[name + "\0" + id] = new Item(name, AppsFolder + id);
                            }
                            catch (Exception ex) { Config.Log("Apps folder item: " + ex.Message); }
                        }
                    }
                    catch (Exception ex) { Config.Log("Apps folder: " + ex.Message); }
                    result = Snapshot();
                }
                catch (Exception ex) { Config.Log("App scan: " + ex.Message); }
                finally
                {
                    if (!dispatcher.HasShutdownStarted) dispatcher.BeginInvoke(() =>
                    {
                        _scanningApps = false;
                        _nextAppScan = Environment.TickCount64 + (result?.Count > 0 ? 180_000 : 15_000);
                        if (result != null) PublishApps(result);
                        if (_rescanRequested) { _rescanRequested = false; WarmAllApps(force: true); }
                    });
                }
            }) { IsBackground = true, Name = "AppScan" };
            thread.SetApartmentState(System.Threading.ApartmentState.STA);
            thread.Start();
        }

        internal static IEnumerable<string> ScanShortcuts(IEnumerable<string> roots)
        {
            var pending = new Stack<string>(roots.Where(r => !string.IsNullOrEmpty(r)).Reverse());
            while (pending.TryPop(out var dir))
            {
                FileSystemInfo[] contents;
                try { contents = new DirectoryInfo(dir).GetFileSystemInfos(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Config.Log("Start menu scan: " + ex.Message);
                    continue;
                }
                foreach (var entry in contents)
                {
                    if (entry is DirectoryInfo)
                    {
                        if ((entry.Attributes & FileAttributes.ReparsePoint) == 0) pending.Push(entry.FullName);
                    }
                    else if (entry.Extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase)) yield return entry.FullName;
                }
            }
        }

        internal static void PathsChanged()
        {
            if (_instance is not { } lp) return;
            if (!lp.IsVisible || lp._motion.Running || lp._hiding || lp._searchDelay.IsEnabled)
            {
                lp._appsDirty = true;
                return;
            }
            var selected = lp.SelectedOrFirst()?.Path;
            lp.Render();
            if (selected != null) lp.RestoreSelection(selected);
        }

        private void RestoreSelection(string path)
        {
            int index = _shown.FindIndex(i => i.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
            if (index < 0) return;
            _sel = index;
            if (_page != index / PageSize) { _page = index / PageSize; Render(); }
            else ShowSelection();
        }

        private static void PublishApps(List<Item> snapshot)
        {
            if (_allApps.SequenceEqual(snapshot)) return;
            _allApps = snapshot;
            PathsChanged();
            DesktopFences.Refresh();
        }

        private void BuildTabs(string? select = null, bool keepSearch = false)
        {
            Tabs.Children.Clear();
            RadioButton? toCheck = null;
            foreach (var name in App.Config.LaunchGroups!.Select(g => g.Name).Append(AllAppsTab))
            {
                var rb = new RadioButton { Style = (Style)FindResource("Segment"), Content = name, GroupName = "LaunchTabs", Margin = new Thickness(2, 0, 2, 0) };
                rb.Checked += (s, e) =>
                {
                    _tab = name;
                    if (keepSearch && Search.Text.Length > 0) { Render(); return; }
                    _page = 0; _sel = -1;
                    if (Search.Text.Length > 0) Search.Text = ""; else Render();
                };
                if (name != AllAppsTab)
                {
                    // Dropping a tile on a tab moves it into that group (or adds it, coming from 全部应用).
                    rb.AllowDrop = true;
                    rb.DragOver += (s, e) => { e.Effects = e.Data.GetDataPresent(DragFormat) && name != _tab ? DragDropEffects.Move : DragDropEffects.None; e.Handled = true; };
                    rb.Drop += (s, e) => { if (e.Data.GetData(DragFormat) is string path) MoveToGroup(path, name); };
                }
                rb.MouseRightButtonUp += (s, e) => { ShowTabMenu(rb, name); e.Handled = true; };
                if (name != AllAppsTab)
                    rb.MouseDoubleClick += (s, e) => { if (Group(name) is { } g) RenameGroup(g); };
                Tabs.Children.Add(rb);
                if (name == (select ?? _tab)) toCheck = rb;
            }
            // "+" at the end of the tabs adds a group.
            var plus = new Button
            {
                Style = (Style)FindResource("BarButton"), Width = 28, Height = 26, Padding = new Thickness(0), Margin = new Thickness(4, 0, 0, 0),
                ToolTip = "新建分组（右键分组标签可重命名、排序、删除）",
                Content = new TextBlock { Style = (Style)FindResource("Glyph"), Text = "", FontSize = 11, Foreground = (Brush)FindResource("FgDim") },
            };
            plus.Click += (s, e) => NewGroup();
            Tabs.Children.Add(plus);
            (toCheck ?? (RadioButton)Tabs.Children[0]).IsChecked = true;
            keepSearch = false; // future tab changes made by the user clear the query as usual
        }

        private List<Item> ItemsOf(string tab)
        {
            if (tab == AllAppsTab) return _allApps;
            var g = App.Config.LaunchGroups!.FirstOrDefault(x => x.Name == tab);
            return g == null ? new() : g.Items.Distinct(StringComparer.OrdinalIgnoreCase).Where(Exists).Select(p => new Item(DisplayName(p), p)).ToList();
        }

        #endregion

        #region Grid

        private string _rendered = "";
        private void Render()
        {
            using var sample = RuntimeStats.Search.Start();
            _rendered = Search.Text.Trim();
            _appsDirty = false;
            string q = Search.Text.Trim();
            if (QuickActions.IsQuery(q))
            {
                _shown = QuickActions.Results(q);
                _diskPending = _diskFailed = false;
            }
            else if (q.Length > 0)
            {
                var known = App.Config.LaunchGroups!.SelectMany(g => g.Items)
                    .Select(p => new Item(DisplayName(p), p, GroupReference: true)).Concat(_allApps);
                _shown = Match(q, known, _diskQuery == q ? _diskHits : Enumerable.Empty<Item>(), defer: IsVisible);
                if (_diskQuery != q) QueryDisk(q);
            }
            else
            {
                _shown = ItemsOf(_tab);
                _diskQuery = null;   // the next search asks Everything again
                _diskPending = false;
            }

            int pages = Math.Max(1, (_shown.Count + PageSize - 1) / PageSize);
            _page = Math.Clamp(_page, 0, pages - 1);
            PageText.Text = $"{_page + 1} / {pages}";
            Pager.Visibility = pages > 1 ? Visibility.Visible : Visibility.Hidden;
            ShowPageDots(pages);
            ActionHint.Visibility = pages == 1 && QuickActions.IsQuery(q) && _shown.Count > 0 ?
                Visibility.Visible : Visibility.Collapsed;
            if (ActionHint.Visibility == Visibility.Visible)
                ActionHint.Text = q[0] switch
                {
                    '>' or '＞' => "在 > 后粘贴完整路径，打开文件夹或定位文件",
                    '@' or '＠' => "回车切换窗口",
                    '+' or '＋' => "回车保存到本机　不自动上传",
                    _ => "回车复制结果"
                };

            Grid.Children.Clear();
            IconHelper.NewBatch();
            EmptyText.Visibility = q.Length > 0 && _shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            EmptyText.Text = QuickActions.IsQuery(q) ? QuickActions.Hint(q) : _diskPending ? "正在全盘搜索…"
                : _diskFailed && _diskLoading ? "Everything 正在加载索引，稍等片刻再搜，或按回车在 Everything 中搜索"
                : _diskFailed ? "Everything 暂时没有回应（可能正在更新索引），稍后再试或按回车在 Everything 中搜索"
                : "没有找到，按回车在 Everything 中搜索";
            foreach (var item in _shown.Skip(_page * PageSize).Take(PageSize))
                Grid.Children.Add(Tile(item));
            // Keep the panel size stable on short pages.
            while (Grid.Children.Count < PageSize) Grid.Children.Add(new Border { Width = TileW, Height = TileH });
            ShowSelection();

            if (_diskPending && _diskQuery == q && _queryStart != 0)
                _localMilliseconds ??= Stopwatch.GetElapsedTime(_queryStart).TotalMilliseconds;
            // Keep at most four normal pages or one full-screen page of live WPF controls.
            TrimTiles(Math.Max(128, PageSize));
            foreach (var item in _shown.Skip((_page + 1) * PageSize).Take(Math.Min(PageSize, 32)))
                if (item.Run == null) IconHelper.Prefetch(item.Path, 96);
        }

        private const int MaxPageDots = 12;

        /// <summary>One dot per page, the current one bright; a click goes to that page.</summary>
        private void ShowPageDots(int pages)
        {
            bool dots = pages <= MaxPageDots;
            PageDots.Visibility = dots ? Visibility.Visible : Visibility.Collapsed;
            PageArrows.Visibility = dots ? Visibility.Collapsed : Visibility.Visible;
            if (!dots) return;
            PageDots.Children.Clear();
            for (int i = 0; i < pages; i++)
            {
                int page = i;
                var dot = new Border
                {
                    Width = 18, Height = 18, Background = Brushes.Transparent, Cursor = Cursors.Hand,
                    Child = new System.Windows.Shapes.Ellipse
                    {
                        Width = 7, Height = 7, Fill = (Brush)FindResource(i == _page ? "Fg" : "FgFaint"),
                        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    },
                };
                dot.MouseLeftButtonUp += (s, e) => Page(page - _page);
                PageDots.Children.Add(dot);
            }
        }

        /// <summary>Tiles are built once per path and reused across pages, tabs and searches.</summary>
        private Button Tile(Item item)
        {
            if (item.Run != null)
            {
                var action = new Button
                {
                    Style = (Style)FindResource("BarButton"), Width = TileW, Height = TileH, ToolTip = item.Name,
                    Padding = new Thickness(0), Content = new StackPanel
                    {
                        Children =
                        {
                            new TextBlock { Style = (Style)FindResource("Glyph"), Text = item.Glyph, FontSize = 32,
                                TextAlignment = TextAlignment.Center, Foreground = (Brush)FindResource("Accent") },
                            new TextBlock { Style = (Style)FindResource("Label"), Text = item.Name, Width = 92,
                                FontSize = 12, TextWrapping = TextWrapping.Wrap, Height = 34, TextTrimming = TextTrimming.CharacterEllipsis,
                                Margin = new Thickness(0,8,0,0), TextAlignment = TextAlignment.Center }
                        }
                    }
                };
                action.Click += (_, _) => { if (Search.Text.Trim() == _rendered && _shown.Contains(item)) Launch(item); };
                return action;
            }
            if (_tiles.TryGetValue(item.Path, out var entry))
            {
                var cached = entry.Button;
                _recentTiles.Remove(entry.Node);
                if (cached.Tag is Item previous && item.Disk == previous.Disk)
                {
                    _recentTiles.AddFirst(entry.Node);
                    cached.Tag = item;
                    cached.ToolTip = item.Path.StartsWith("::") ? item.Name : item.Name + "\n" + item.Path;
                    ((TextBlock)((StackPanel)cached.Content).Children[1]).Text = item.Name;
                    return cached;
                }
                _tiles.Remove(item.Path);
            }

            var label = new TextBlock
            {
                Style = (Style)FindResource("Label"), Text = item.Name, FontSize = 12,
                TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis,
                MaxHeight = 34, Width = 92, Margin = new Thickness(0, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Center,
            };
            var icon = new Image { Width = 44, Height = 44 };
            RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
            IconHelper.GetAsync(item.Path, 96, img => icon.Source = img);
            var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 10, 0, 0) };
            if (item.Disk && item.Path.Length > 1 && item.Path[1] == ':')
            {
                // Drive letter badge on the icon's corner, so it's clear which disk a hit is on.
                var badge = new Border
                {
                    Background = (Brush)FindResource("BadgeBg"), CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(3, 0, 3, 0), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(0, 0, -8, -2),
                    Child = new TextBlock { Style = (Style)FindResource("Label"), Text = char.ToUpperInvariant(item.Path[0]) + ":", FontSize = 9.5 },
                };
                panel.Children.Add(new Grid { Width = 44, Height = 44, Children = { icon, badge } });
            }
            else panel.Children.Add(icon);
            panel.Children.Add(label);

            var btn = new Button
            {
                Style = (Style)FindResource("BarButton"), Width = TileW, Height = TileH, Padding = new Thickness(0),
                VerticalContentAlignment = VerticalAlignment.Top, Content = panel, Tag = item,
                ToolTip = item.Path.StartsWith("::") ? item.Name : item.Name + "\n" + item.Path,
            };
            // Like Explorer: a click selects, a double-click opens.
            btn.Click += (s, e) => Select((Item)btn.Tag);
            btn.MouseDoubleClick += (s, e) => { if (e.ChangedButton == MouseButton.Left) Launch((Item)btn.Tag); };
            btn.MouseRightButtonUp += (s, e) => { Select((Item)btn.Tag); ShowItemMenu(btn, (Item)btn.Tag); e.Handled = true; };
            EnableDrag(btn);
            _tiles[item.Path] = (btn, _recentTiles.AddFirst(item.Path));
            return btn;
        }

        #region Keyboard

        private int _sel = -1;   // index into _shown, -1 = nothing selected
        private Button? _selTile;
        private static Brush SelBrush => (Brush)Application.Current.FindResource("SelectedBg");

        private void OnKey(object sender, KeyEventArgs e)
        {
            bool searching = Search.Text.Length > 0;
            if (QuickActions.IsQuery(Search.Text.Trim()) && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) return;
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && !Keyboard.Modifiers.HasFlag(ModifierKeys.Alt))
            {
                // Ctrl+C/X act on the selected item unless text is selected in the search box;
                // Ctrl+V pastes files when the clipboard has some, text otherwise.
                bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
                var sel = _sel >= 0 && _sel < _shown.Count ? _shown[_sel] : null;
                switch (e.Key)
                {
                    case Key.Z when !searching: DesktopFences.Undo(shift); break;
                    case Key.Y when !searching: DesktopFences.Undo(true); break;
                    case Key.C when shift && sel != null: CopyPath(sel.Path); break;
                    case Key.C when !shift && sel != null && Search.SelectionLength == 0 && IsFile(sel.Path): CopyFiles(sel.Path, cut: false); break;
                    case Key.X when !shift && sel != null && Search.SelectionLength == 0 && IsFile(sel.Path): CopyFiles(sel.Path, cut: true); break;
                    case Key.V when !shift && PasteFromClipboard(): break;
                    default: return;
                }
                e.Handled = true;
                return;
            }
            switch (e.Key)
            {
                case Key.Escape:
                    if (searching) Search.Text = ""; else Hide();
                    break;
                case Key.PageDown: Page(+1); break;
                case Key.PageUp: Page(-1); break;
                case Key.Up: MoveSelection(-_cols); break;
                case Key.Down: MoveSelection(+_cols); break;
                case Key.Tab: MoveSelection((Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? -1 : +1); break;
                // ← → walk the results whenever something is selected (search results always are);
                // Shift+← → still select text in the box, and Ctrl+← → (handled above) still jump words.
                case Key.Left or Key.Right when (Keyboard.Modifiers & ModifierKeys.Shift) != 0: return;
                case Key.Left or Key.Right when searching && (_shown.Count == 0 ||
                    Search.Text.TrimStart() is ['+' or '＋' or '=' or '＝', ..]): return;
                case Key.Left when _sel >= 0: MoveSelection(-1); break;
                case Key.Right when _sel >= 0: MoveSelection(+1); break;
                case Key.Left: Page(-1); break;
                case Key.Right: Page(+1); break;
                default: return;
            }
            e.Handled = true;
        }

        private void MoveSelection(int delta)
        {
            if (_shown.Count == 0) return;
            _sel = _sel < 0 ? 0 : Math.Clamp(_sel + delta, 0, _shown.Count - 1);
            int page = _sel / PageSize;
            if (page != _page) { _page = page; Render(); }
            else ShowSelection();
        }

        private void ShowSelection()
        {
            _selTile?.ClearValue(BackgroundProperty);
            _selTile = null;
            int i = _sel - _page * PageSize;
            if (_sel < 0 || i < 0 || i >= Grid.Children.Count || Grid.Children[i] is not Button b) return;
            b.Background = SelBrush;
            _selTile = b;
        }

        private void Select(Item item)
        {
            int i = _shown.FindIndex(x => x.Path.Equals(item.Path, StringComparison.OrdinalIgnoreCase));
            if (i < 0) return;
            _sel = i;
            ShowSelection();
            Search.Focus();   // keys (Enter, Ctrl+C, arrows) keep working after a click
        }

        private Item? SelectedOrFirst() =>
            _sel >= 0 && _sel < _shown.Count ? _shown[_sel] : Search.Text.Trim().Length > 0 && _shown.Count > 0 ? _shown[0] : null;

        private void Reveal(Item item)
        {
            RevealInFileManager(item.Path);
            Hide();
        }

        #endregion

        #region Drag to reorder

        private const string DragFormat = "WinBar.LaunchItem";
        internal const string ItemDragFormat = DragFormat;
        private Point _dragStart;
        private Button? _dragFrom;

        /// <summary>Group tiles can be dragged onto another tile (reorder) or onto a tab (move to that group).</summary>
        private void EnableDrag(Button btn)
        {
            btn.AllowDrop = true;
            btn.PreviewMouseLeftButtonDown += (s, e) => { _dragStart = e.GetPosition(this); _dragFrom = btn; };
            btn.PreviewMouseMove += (s, e) =>
            {
                if (e.LeftButton != MouseButtonState.Pressed || _dragFrom != btn || Search.Text.Length > 0) return;
                var d = e.GetPosition(this) - _dragStart;
                if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance * 2 &&
                    Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance * 2) return;
                _dragFrom = null;
                btn.ReleaseMouseCapture();
                _busy++;
                try
                {
                    btn.Opacity = 0.4;
                    DragDrop.DoDragDrop(btn, new DataObject(DragFormat, ((Item)btn.Tag).Path), DragDropEffects.Move);
                }
                finally { btn.Opacity = 1; _busy--; }
            };
            btn.DragOver += (s, e) =>
            {
                bool ok = e.Data.GetData(DragFormat) is string p && _tab != AllAppsTab && Search.Text.Length == 0
                          && !p.Equals(((Item)btn.Tag).Path, StringComparison.OrdinalIgnoreCase);
                e.Effects = ok ? DragDropEffects.Move : DragDropEffects.None;
                e.Handled = true;
            };
            btn.Drop += (s, e) =>
            {
                if (e.Data.GetData(DragFormat) is string p) Reorder(p, ((Item)btn.Tag).Path);
                e.Handled = true;
            };
        }

        private LaunchGroup? Group(string name) => App.Config.LaunchGroups!.FirstOrDefault(g => g.Name == name);

        private static int IndexOf(List<string> items, string path) =>
            items.FindIndex(x => x.Equals(path, StringComparison.OrdinalIgnoreCase));

        /// <summary>Puts <paramref name="path"/> where <paramref name="target"/> is in the current group.</summary>
        private void Reorder(string path, string target)
        {
            if (Group(_tab) is not { } g) return;
            int from = IndexOf(g.Items, path), to = IndexOf(g.Items, target);
            if (from < 0 || to < 0 || from == to) return;
            var item = g.Items[from];
            g.Items.RemoveAt(from);
            g.Items.Insert(to, item);
            App.Config.Save();
            Render();
        }

        private void MoveToGroup(string path, string groupName)
        {
            if (Group(groupName) is not { } target || groupName == _tab) return;
            if (Group(_tab) is { } source && IndexOf(source.Items, path) is var i and >= 0) source.Items.RemoveAt(i);
            if (IndexOf(target.Items, path) < 0) target.Items.Add(path);
            App.Config.Save();
            Render();
        }

        #endregion

        private int _queryVersion;
        private string? _diskQuery;
        private bool _diskPending, _diskFailed, _diskLoading;
        private List<Item> _diskHits = new();

        /// <summary>Asks Everything for files and folders anywhere on disk; re-renders when the answer arrives.</summary>
        internal sealed record SearchTiming(double LocalMs, double TotalMs, double SortMs, bool Responded, int DiskCount);
        internal static SearchTiming? LastSearch { get; private set; }
        private long _inputAt, _queryStart;
        private double? _localMilliseconds;
        private bool _multiCharacterInput;
        private bool _waitingForResult;

        private void CancelSearch()
        {
            _queryVersion++;
            _diskQuery = null;
            _diskPending = false;
            _waitingForResult = false;
            EverythingSearch.Cancel();
        }

        private async void QueryDisk(string q)
        {
            int version = ++_queryVersion;
            long started = _inputAt == 0 ? Stopwatch.GetTimestamp() : _inputAt;
            _inputAt = 0;
            _queryStart = started;
            _localMilliseconds = null;
            bool Expired() => version != _queryVersion || _diskQuery != q;
            _diskQuery = q;
            _diskHits = new();
            _diskPending = true;
            _diskFailed = false;
            _diskLoading = false;
            // A paste or a multi-character IME commit already arrived in one edit. Give local
            // results a chance to render, but don't pay a second typing delay for that case.
            if (_multiCharacterInput)
                await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.Background);
            else
            {
                int remaining = 105 - (int)Math.Min(105, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                await Task.Delay(Math.Max(1, remaining));
            }
            if (Expired()) return;
            var hits = await EverythingSearch.QueryAsync(ToEverything(q), 1000);
            if (Expired()) return;   // a newer search superseded this one
            _diskFailed = hits == null;
            if (_diskFailed && EverythingSearch.IsRunning)
            {
                bool loading = !await EverythingSearch.IsIndexReadyAsync();
                if (Expired()) return;
                _diskLoading = loading;
            }
            hits ??= new();
            string text = ParseQuery(q).Text;
            var start = Stopwatch.GetTimestamp();
            var ranked = await Task.Run(() => hits
                .TakeWhile(_ => version == System.Threading.Volatile.Read(ref _queryVersion))
                .Select(h => new Item(System.IO.Path.GetFileName(h.Path.TrimEnd('\\')) is { Length: > 0 } n ? n : h.Path,
                    h.Path, Disk: true, Folder: h.Folder))
                .OrderBy(i => Relevance(i, text)).ThenByDescending(i => SearchMemory.Frecency(i.Path)).ThenBy(i => i.Path.Length)
                .Take(240).ToList());
            if (Expired()) return;
            var sortMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            string? selected = SelectedOrFirst()?.Path;
            _diskPending = false;
            _diskHits = ranked;
            Render();
            if (selected != null) RestoreSelection(selected);
            if (Expired()) return;
            LastSearch = new SearchTiming(_localMilliseconds ?? 0, Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                sortMs, !_diskFailed, ranked.Count);
            // A pending Enter never executes an unseen result. Ask for an explicit second Enter.
            if (_waitingForResult && IsVisible && !_hiding && Search.Text.Trim() == q)
            {
                _waitingForResult = false;
                if (_shown.Count > 0) { _sel = 0; ShowSelection(); }
            }
        }

        private void Page(int delta)
        {
            int pages = Math.Max(1, (_shown.Count + PageSize - 1) / PageSize);
            int next = Math.Clamp(_page + delta, 0, pages - 1);
            if (next == _page) return;
            _page = next;
            if (_sel >= 0) _sel = _page * PageSize;   // keyboard selection follows the page
            Render();
        }

        private void Grid_MouseWheel(object sender, MouseWheelEventArgs e) => Page(e.Delta < 0 ? +1 : -1);
        private void PrevPage_Click(object sender, RoutedEventArgs e) => Page(-1);
        private void NextPage_Click(object sender, RoutedEventArgs e) => Page(+1);

        private void Launch(Item item)
        {
            if (item.Run != null)
            {
                if (_rendered != Search.Text.Trim() || _hiding || App.Exiting || !IsVisible) return;
                Search.Text = "";
                // Finish this transition before opening a popup or changing the foreground window.
                _motion.Play(false, false, () => { });
                _hiding = true;
                Search.Clear();
                _searchDelay.Stop();
                CancelSearch();
                _page = 0;
                _sel = -1;
                _appsDirty = true;
                base.Hide();
                _hiding = false;
                Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                {
                    try { item.Run(); }
                    catch (Exception ex) { MessageBox.Show("操作未完成：" + ex.Message, "WinBar"); }
                });
                return;
            }
            SearchMemory.Record(item.Path, item.Name, ParseQuery(Search.Text).Text);
            Open(item.Path);
            Hide();
        }

        internal static void Open(string path)
        {
            try
            {
                if (path.StartsWith("::") || path.StartsWith(AppsFolder, StringComparison.OrdinalIgnoreCase)) AppLauncher.Open(path);
                else if (Directory.Exists(path) && OpenInFileManager(path)) { }
                // A shortcut to a folder would otherwise go through the shell's folder handler (Explorer).
                else if (path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) && LnkTarget(path) is { } dir
                         && Directory.Exists(dir) && OpenInFileManager(dir)) { }
                else AppLauncher.Open(path, System.IO.Path.GetDirectoryName(path) ?? "");
            }
            catch (Exception ex) { Config.Log($"Launch {path}: {ex.Message}"); }
        }

        /// <summary>
        /// Opens a folder in OneCommander, using the command line its own "Open in OneCommander" folder menu
        /// entry registers (so it follows OneCommander wherever it is installed). False when it isn't installed,
        /// and the caller falls back to the shell (Explorer).
        /// </summary>
        internal static bool OpenInFileManager(string folder) => StartOneCommander(folder, folder);

        internal static bool OpenFolder(string folder)
        {
            if (OpenInFileManager(folder)) return true;
            using var process = Process.Start(ExplorerFolderCommand(folder));
            return process != null;
        }

        internal static ProcessStartInfo ExplorerFolderCommand(string folder) =>
            new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
                { UseShellExecute = false, ArgumentList = { folder } };

        private static string? LnkTarget(string lnk)
        {
            try
            {
                dynamic sh = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
                return (string?)sh.CreateShortcut(lnk).TargetPath is { Length: > 0 } t ? t : null;
            }
            catch { return null; }
        }

        /// <summary>
        /// "Open file location": OneCommander given a file path opens its folder with the file selected.
        /// Falls back to Explorer's /select when OneCommander isn't installed.
        /// </summary>
        internal static void RevealInFileManager(string path)
        {
            try
            {
                string p = path.TrimEnd('\\');
                string? dir = System.IO.Path.GetDirectoryName(p);
                if (dir != null && StartOneCommander(p, dir)) return;
                Process.Start("explorer.exe", $"/select,\"{path}\"");
            }
            catch (Exception ex) { Config.Log($"Reveal {path}: {ex.Message}"); }
        }

        private static bool StartOneCommander(string folder, string workDir)
        {
            try
            {
                using var key = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(@"Directory\shell\OpenInOneCommander\command");
                if (key?.GetValue(null) is not string command) return false;
                // e.g.  C:\Program Files\OneCommander\OneCommander.exe -"%1"   (exe may or may not be quoted)
                int end = command.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
                if (end < 0) return false;
                end += 4;
                string exe = command[..end].Trim().Trim('"');
                if (!File.Exists(exe)) return false;
                string rest = command[end..].TrimStart('"');
                // A trailing backslash (C:\) would escape the closing quote; double it.
                string arg = folder.EndsWith('\\') ? folder + "\\" : folder;
                rest = rest.Contains("%1") ? rest.Replace("%1", arg) : $"{rest} \"{arg}\"";
                // Do not keep a removable drive busy as the launcher's working directory.
                if (Path.GetPathRoot(workDir) == workDir) workDir = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory;
                using var process = Process.Start(new ProcessStartInfo(exe, rest.Trim()) { UseShellExecute = false, WorkingDirectory = workDir });
                return process != null;
            }
            catch (Exception ex) { Config.Log($"OneCommander {folder}: {ex.Message}"); return false; }
        }

        private void ShowItemMenu(Button target, Item item)
        {
            var menu = new ContextMenu { PlacementTarget = target };
            Add(menu, "打开", () => Launch(item)).FontFamily = (FontFamily)FindResource("UiFontMedium");
            if (SideBar.PinMenuItem(item.Path) is { } pin) menu.Items.Add(pin);
            if (IsFile(item.Path))
            {
                Add(menu, "复制", () => CopyFiles(item.Path, cut: false)).InputGestureText = "Ctrl+C";
                Add(menu, "剪切", () => CopyFiles(item.Path, cut: true)).InputGestureText = "Ctrl+X";
                if (Directory.Exists(item.Path))
                {
                    var paste = Add(menu, "粘贴到此文件夹", () => PasteInto(item.Path));
                    paste.InputGestureText = "Ctrl+V";
                    paste.IsEnabled = Clipboard.ContainsFileDropList();
                }
            }
            Add(menu, "复制文件地址", () => CopyPath(item.Path)).InputGestureText = "Ctrl+Shift+C";
            menu.Items.Add(new Separator());
            if (!item.Path.StartsWith("::") && !item.Path.StartsWith(AppsFolder, StringComparison.OrdinalIgnoreCase))
            {
                Add(menu, "打开文件位置", () => { RevealInFileManager(item.Path); Hide(); });
                Add(menu, "以管理员身份运行", () =>
                {
                    try { AppLauncher.Open(item.Path, elevate: true); Hide(); }
                    catch { /* UAC declined */ }
                });
            }

            menu.Items.Add(new Separator());
            var groups = App.Config.LaunchGroups!;
            bool InGroup(LaunchGroup g) => g.Items.Contains(item.Path, StringComparer.OrdinalIgnoreCase);

            // Copy: the item stays where it is and also shows up in the chosen group.
            var add = new MenuItem { Header = "添加到分组" };
            foreach (var g in groups)
            {
                var mi = Add(add, g.Name, () => { g.Items.Add(item.Path); App.Config.Save(); Render(); });
                mi.IsChecked = InGroup(g);
                mi.IsEnabled = !InGroup(g);
            }
            Add(add, "新建分组…", () => { if (NewGroup() is { } g) { g.Items.Add(item.Path); App.Config.Save(); Render(); } });
            menu.Items.Add(add);

            var move = new MenuItem { Header = "移动到分组" };
            foreach (var g in groups)
            {
                var mi = Add(move, g.Name, () =>
                {
                    foreach (var other in groups) other.Items.RemoveAll(p => p.Equals(item.Path, StringComparison.OrdinalIgnoreCase));
                    g.Items.Add(item.Path);
                    App.Config.Save();
                    Render();
                });
                mi.IsChecked = InGroup(g);
            }
            menu.Items.Add(move);

            if (CurrentGroup is { } current && InGroup(current) && Search.Text.Length == 0)
                Add(menu, $"从“{current.Name}”中移除", () =>
                {
                    current.Items.RemoveAll(p => p.Equals(item.Path, StringComparison.OrdinalIgnoreCase));
                    App.Config.Save();
                    Render();
                });

            if (SearchMemory.Known(item.Path))
                Add(menu, "忘记此项目的搜索记录", () =>
                {
                    if (!SearchMemory.Forget(path => path.Equals(item.Path, StringComparison.OrdinalIgnoreCase)))
                        MessageBox.Show("记录未能写入磁盘，请检查数据目录。", "WinBar");
                    Render();
                });
            menu.Items.Add(new Separator());
            Add(menu, "重命名…", () =>
            {
                var name = Prompt("重命名", "显示名称（留空恢复原名）", item.Name)?.Trim();
                if (name == null) return;
                App.Config.ItemNames.Remove(item.Path);
                if (name.Length > 0) App.Config.ItemNames[item.Path] = name;
                App.Config.Save();
                Render();
            });
            menu.IsOpen = true;
        }

        /// <summary>Right-click on a group tab: everything that edits the groups themselves.</summary>
        private void ShowTabMenu(FrameworkElement tab, string name)
        {
            var menu = new ContextMenu { PlacementTarget = tab };
            Add(menu, "新建分组…", () => NewGroup());
            if (Group(name) is { } g)
            {
                var groups = App.Config.LaunchGroups!;
                int i = groups.IndexOf(g);
                Add(menu, "重命名…", () => RenameGroup(g));
                Add(menu, "添加文件…", () => AddFiles(g));
                menu.Items.Add(new Separator());
                Add(menu, "左移", () => MoveGroup(g, -1)).IsEnabled = i > 0;
                Add(menu, "右移", () => MoveGroup(g, +1)).IsEnabled = i < groups.Count - 1;
                menu.Items.Add(new Separator());
                if (g.Name != App.Config.LaunchInbox) Add(menu, "删除分组（内容移到“" + App.Config.LaunchInbox + "”）", () => DeleteGroup(g));
            }
            menu.IsOpen = true;
        }

        private void MoveGroup(LaunchGroup g, int delta)
        {
            var groups = App.Config.LaunchGroups!;
            int i = groups.IndexOf(g), j = i + delta;
            if (i < 0 || j < 0 || j >= groups.Count) return;
            groups.RemoveAt(i);
            groups.Insert(j, g);
            App.Config.Save();
            BuildTabs(_tab);
        }

        #endregion

        #region Blank-area menu (mirrors the desktop's right-click menu)

        #region Clipboard

        /// <summary>A real file or folder on disk (not a shell location or a Store app).</summary>
        internal static bool IsFile(string path) =>
            !path.StartsWith("::") && !path.StartsWith(AppsFolder, StringComparison.OrdinalIgnoreCase)
            && (File.Exists(path) || Directory.Exists(path));

        internal static void SetFileList(DataObject data, IEnumerable<string> paths)
        {
            var files = new System.Collections.Specialized.StringCollection();
            files.AddRange(paths.ToArray());
            if (files.Count > 0) data.SetFileDropList(files);
        }

        internal static void CopyFiles(string path, bool cut) => CopyFiles(new[] { path }, cut);

        /// <summary>Puts files on the clipboard the way Explorer does, so they can be pasted anywhere.</summary>
        internal static void CopyFiles(IEnumerable<string> paths, bool cut)
        {
            var data = new DataObject();
            SetFileList(data, paths);
            // Explorer reads "Preferred DropEffect" to tell cut (move) from copy.
            data.SetData("Preferred DropEffect", new MemoryStream(BitConverter.GetBytes(cut ? 2 : 5)));
            try { Clipboard.SetDataObject(data, true); }
            catch (Exception ex) { Config.Log("Clipboard: " + ex.Message); }
        }

        internal static void CopyPath(string path) => CopyPaths(new[] { path });

        internal static void CopyPaths(IEnumerable<string> paths)
        {
            try { Clipboard.SetText(string.Join(Environment.NewLine, paths.Select(p => p.StartsWith("::") ? "shell:" + p : p))); }
            catch (Exception ex) { Config.Log("Clipboard: " + ex.Message); }
        }

        /// <summary>
        /// Ctrl+V with files on the clipboard: into the selected folder, next to the selected file, or,
        /// with nothing selected in a group, into that group as launcher items.
        /// </summary>
        private bool PasteFromClipboard()
        {
            if (!Clipboard.ContainsFileDropList()) return false;
            if (_sel >= 0 && _sel < _shown.Count && IsFile(_shown[_sel].Path))
            {
                var p = _shown[_sel].Path;
                PasteInto(Directory.Exists(p) ? p : System.IO.Path.GetDirectoryName(p)!);
                return true;
            }
            if (Search.Text.Length == 0 && Group(_tab) is { } g)
            {
                foreach (var f in Clipboard.GetFileDropList().Cast<string>())
                    if (IndexOf(g.Items, f) < 0) g.Items.Add(f);
                App.Config.Save();
                Render();
                return true;
            }
            return false;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern uint GetClipboardSequenceNumber();
        private static readonly HashSet<uint> ActiveCuts = new();

        /// <summary>Copies or moves (after a cut) the clipboard's files into a folder, with Explorer's progress and conflict dialogs.</summary>
        internal static void PasteInto(string folder, Action<string[]>? onCompleted = null)
        {
            uint sequence = GetClipboardSequenceNumber();
            var files = Clipboard.GetFileDropList().Cast<string>().ToList();
            if (files.Count == 0) return;
            bool move = Clipboard.GetData("Preferred DropEffect") is MemoryStream ms && ms.Length >= 4
                        && (BitConverter.ToInt32(ms.ToArray(), 0) & 2) != 0;
            if (GetClipboardSequenceNumber() != sequence || (move && !ActiveCuts.Add(sequence))) return;
            var dispatcher = Application.Current.Dispatcher;
            var t = new System.Threading.Thread(() =>
            {
                var completed = ShellPaste.Execute(folder, files, move);
                if (dispatcher.HasShutdownStarted) return;
                dispatcher.BeginInvoke(() =>
                {
                    if (move)
                    {
                        ActiveCuts.Remove(sequence);
                        // Keep cuts available after cancellation and leave a newer clipboard untouched.
                        if (sequence != 0 && completed.Length == files.Count && GetClipboardSequenceNumber() == sequence)
                        {
                            try { Clipboard.Clear(); }
                            catch (Exception ex) { Config.Log("Clipboard after move: " + ex.Message); }
                        }
                    }
                    if (completed.Length != 0) onCompleted?.Invoke(completed);
                });
            }) { IsBackground = true, Name = "Shell paste" };
            t.SetApartmentState(System.Threading.ApartmentState.STA);
            t.Start();
        }

        #endregion

        private static MenuItem Add(ItemsControl parent, string header, Action click)
        {
            var mi = new MenuItem { Header = header };
            mi.Click += (s, e) => click();
            parent.Items.Add(mi);
            return mi;
        }

        private void Root_RightClick(object sender, MouseButtonEventArgs e)
        {
            if (e.OriginalSource is DependencyObject d && FindParent<Button>(d) != null) return;   // tiles have their own menu
            e.Handled = true;
            var menu = new ContextMenu { PlacementTarget = Root };
            var group = CurrentGroup;

            var create = new MenuItem { Header = "新建" };
            Add(create, "文件夹", () => CreateNew("新建文件夹", null));
            create.Items.Add(new Separator());
            foreach (var (ext, label, template) in ShellNewTypes())
                Add(create, label, () => CreateNew("新建 " + label + ext, template));
            menu.Items.Add(create);

            Add(menu, "新建项目组…", () => NewGroup());
            if (group != null)
            {
                Add(menu, $"添加文件到“{group.Name}”…", () => AddFiles(group));
                Add(menu, "重命名此分组…", () => RenameGroup(group));
                if (group.Name != App.Config.LaunchInbox) Add(menu, "删除此分组（内容移到“" + App.Config.LaunchInbox + "”）", () => DeleteGroup(group));
            }
            menu.Items.Add(new Separator());

            Add(menu, "刷新", () => { WarmAllApps(force: true); ForgetExists(); SeedGroups(); TrimTiles(0); BuildTabs(_tab, keepSearch: true); });
            Add(menu, "打开桌面文件夹", () => { Open(UserDesktop); Hide(); });
            Add(menu, "在终端中打开", () =>
            {
                try { using var wt = Process.Start(new ProcessStartInfo("wt.exe") { ArgumentList = { "-d", UserDesktop }, UseShellExecute = false }); }
                catch
                {
                    try { AppLauncher.Open(System.IO.Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"), UserDesktop); }
                    catch (Exception ex) { Config.Log("Terminal: " + ex.Message); }
                }
                Hide();
            });
            menu.Items.Add(new Separator());
            Add(menu, "显示设置", () => { Open("ms-settings:display"); Hide(); });
            Add(menu, "个性化", () => { Open("ms-settings:personalization"); Hide(); });
            menu.IsOpen = true;
        }

        private static T? FindParent<T>(DependencyObject d) where T : DependencyObject
        {
            for (var cur = d; cur != null; cur = cur is Visual ? VisualTreeHelper.GetParent(cur) : LogicalTreeHelper.GetParent(cur))
                if (cur is T t) return t;
            return null;
        }

        /// <summary>The file types listed under the desktop's "新建" menu (registry ShellNew keys).</summary>
        private static IEnumerable<(string Ext, string Label, string? Template)> ShellNewTypes()
        {
            foreach (var ext in new[] { ".txt", ".md", ".docx", ".xlsx", ".pptx", ".zip" })
            {
                using var extKey = Registry.ClassesRoot.OpenSubKey(ext);
                string? progId = extKey?.GetValue("") as string;
                var shellNew = extKey?.OpenSubKey("ShellNew") ?? (progId != null ? extKey?.OpenSubKey(progId + "\\ShellNew") : null);
                string? template = shellNew?.GetValue("FileName") as string;
                bool nullFile = shellNew?.GetValueNames().Contains("NullFile", StringComparer.OrdinalIgnoreCase) == true;
                shellNew?.Dispose();
                // Plain text is always offered, even where the new Notepad dropped its ShellNew entry.
                if (template == null && !nullFile && ext != ".txt") continue;
                string label = ext switch
                {
                    ".txt" => "文本文档", ".md" => "Markdown 文档", ".docx" => "Word 文档",
                    ".xlsx" => "Excel 工作表", ".pptx" => "PowerPoint 演示文稿", _ => "压缩文件",
                };
                if (template != null && !System.IO.Path.IsPathRooted(template))
                    template = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "ShellNew", template);
                yield return (ext, label, template != null && File.Exists(template) ? template : null);
            }
        }

        private void CreateNew(string defaultName, string? template)
        {
            var name = Prompt("新建", "名称", defaultName);
            if (string.IsNullOrWhiteSpace(name) || name.Trim().IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0) return;
            string path = System.IO.Path.Combine(UserDesktop, name.Trim());
            try
            {
                if (File.Exists(path) || Directory.Exists(path)) { Prompt("新建", "已存在同名项目", name, readOnly: true); return; }
                if (defaultName == "新建文件夹") Directory.CreateDirectory(path);
                else if (template != null) File.Copy(template, path);
                else File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None).Dispose();
            }
            catch (Exception ex) { Config.Log("Create: " + ex.Message); return; }

            foreach (var g in App.Config.LaunchGroups!) g.Items.RemoveAll(p => p.Equals(path, StringComparison.OrdinalIgnoreCase));
            (CurrentGroup ?? Inbox()).Items.Add(path);
            App.Config.Save();
            Render();
        }

        private LaunchGroup? NewGroup()
        {
            var name = Prompt("新建项目组", "分组名称", "新项目")?.Trim();
            if (string.IsNullOrEmpty(name) || name == AllAppsTab || App.Config.LaunchGroups!.Any(g => g.Name == name)) return null;
            var group = new LaunchGroup { Name = name };
            App.Config.LaunchGroups!.Add(group);
            App.Config.Save();
            BuildTabs(name);
            return group;
        }

        private void RenameGroup(LaunchGroup group)
        {
            var name = Prompt("重命名分组", "分组名称", group.Name)?.Trim();
            if (string.IsNullOrEmpty(name) || name == group.Name || name == AllAppsTab || App.Config.LaunchGroups!.Any(g => g.Name == name)) return;
            if (App.Config.LaunchInbox == group.Name) App.Config.LaunchInbox = name;
            group.Name = name;
            App.Config.Save();
            BuildTabs(name);
        }

        private void DeleteGroup(LaunchGroup group)
        {
            if (!LaunchGroupStore.Delete(App.Config, group)) return;
            App.Config.Save();
            BuildTabs(App.Config.LaunchInbox);
        }

        private void AddFiles(LaunchGroup group)
        {
            var dlg = new OpenFileDialog { Title = $"添加到“{group.Name}”", Multiselect = true };
            _busy++;
            try { if (dlg.ShowDialog(this) != true) return; }
            finally { _busy--; Activate(); }
            foreach (var f in dlg.FileNames)
                if (!group.Items.Contains(f, StringComparer.OrdinalIgnoreCase)) group.Items.Add(f);
            App.Config.Save();
            Render();
        }

        /// <summary>Small acrylic text prompt; returns null when cancelled.</summary>
        private string? Prompt(string title, string label, string value, bool readOnly = false)
        {
            var box = new TextBox { Text = value, Style = (Style)FindResource("SearchBox"), Height = 34, MinWidth = 300, IsReadOnly = readOnly };
            var ok = new Button { Style = (Style)FindResource("BarButton"), Content = new TextBlock { Style = (Style)FindResource("Label"), Text = "确定" }, Height = 30, Padding = new Thickness(18, 0, 18, 0), Background = (Brush)FindResource("Hover") };
            var cancel = new Button { Style = (Style)FindResource("BarButton"), Content = new TextBlock { Style = (Style)FindResource("Label"), Text = "取消" }, Height = 30, Padding = new Thickness(18, 0, 18, 0), Margin = new Thickness(0, 0, 8, 0) };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0), Children = { cancel, ok } };
            var panel = new StackPanel { Margin = new Thickness(20, 16, 20, 16) };
            panel.Children.Add(new TextBlock { Style = (Style)FindResource("Label"), Text = label, Margin = new Thickness(0, 0, 0, 8), Foreground = (Brush)FindResource("FgDim") });
            panel.Children.Add(box);
            panel.Children.Add(buttons);

            var win = new Window
            {
                Title = title, Owner = this, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
                SizeToContent = SizeToContent.WidthAndHeight, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Background = Brushes.Transparent, Content = new Border { Background = new SolidColorBrush(Color.FromArgb(0x0A, 255, 255, 255)), Child = panel },
            };
            win.SourceInitialized += (s, e) => Acrylic.Apply(win, Theme.SheetTint, round: true, light: !Theme.Dark);
            ok.Click += (s, e) => win.DialogResult = true;
            cancel.Click += (s, e) => win.DialogResult = false;
            box.KeyDown += (s, e) => { if (e.Key == Key.Enter) win.DialogResult = true; else if (e.Key == Key.Escape) win.DialogResult = false; };
            win.Loaded += (s, e) =>
            {
                box.Focus();
                // Select the name without its extension, like Explorer's rename.
                int dot = value.LastIndexOf('.');
                box.Select(0, dot > 0 ? dot : value.Length);
            };
            _busy++;
            try { return win.ShowDialog() == true && !readOnly ? box.Text : null; }
            finally { _busy--; Activate(); }
        }

        #endregion

        #region Search / Everything / Geek

        private void Search_TextChanged(object sender, TextChangedEventArgs e)
        {
            _inputAt = Stopwatch.GetTimestamp();
            _multiCharacterInput = e.Changes.Any(change => change.AddedLength > 1);
            CancelSearch();
            _searchDelay.Stop();
            _searchDelay.Start();
        }

        private void Search_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            if (_searchDelay.IsEnabled) { _searchDelay.Stop(); _page = 0; _sel = Search.Text.Trim().Length > 0 ? 0 : -1; Render(); }
            string q = Search.Text.Trim();
            // Enter opens the selected result, Ctrl+Enter shows it in its folder; nothing found → Everything.
            if (SelectedOrFirst() is { } item)
            {
                if (item.Run == null && !IsShellItem(item.Path) && (Keyboard.Modifiers & ModifierKeys.Control) != 0) Reveal(item); else Launch(item);
            }
            else if (_diskPending) { _waitingForResult = true; EmptyText.Text = "正在搜索，结果出现后按回车打开"; }
            else if (q.Length > 0 && !QuickActions.IsQuery(q)) OpenEverything(q);
        }

        private bool _updatingEverything;
        private string? _everythingIconPath;

        private async void UpdateEverything()
        {
            if (_updatingEverything || _closed) return;
            _updatingEverything = true;
            try
            {
                var (exe, on) = await Task.Run(() => (EverythingSearch.ExePath(), EverythingSearch.IsRunning));
                if (_closed) return;
                if (exe != _everythingIconPath)
                {
                    _everythingIconPath = exe;
                    EverythingIcon.Source = null;
                    if (exe != null) IconHelper.GetAsync(exe, 32, icon =>
                    {
                        if (!_closed && _everythingIconPath == exe) EverythingIcon.Source = icon;
                    });
                }
                string status = on ? "已连接" : exe == null ? "未安装" : "未启动";
                if (EverythingState.Text == status) return;
                EverythingDot.Fill = new SolidColorBrush(on ? Color.FromRgb(0x34, 0xC7, 0x59) : Color.FromRgb(0x8A, 0x8A, 0x8A));
                EverythingState.Text = status;
                EverythingBtn.ToolTip = on ? "在 Everything 窗口中搜索当前内容" : "点击启动 Everything";
            }
            finally { _updatingEverything = false; }
        }

        private void Everything_Click(object sender, RoutedEventArgs e) => OpenEverything(Search.Text.Trim());

        /// <summary>Hides the library and opens Everything's own window with the query.</summary>
        private void OpenEverything(string query)
        {
            if (QuickActions.IsQuery(query)) return;
            if (!EverythingSearch.OpenWindow(ToEverything(query)))
            {
                EverythingState.Text = "未安装";
                return;
            }
            Hide();
        }

        private static string? FindGeek()
        {
            var saved = App.Config.GeekPath;
            if (saved != null && File.Exists(saved)) return saved;
            var roots = new[]
            {
                UserDesktop, PublicDesktop,
                Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
                Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            };
            foreach (var root in roots.Where(Directory.Exists))
            {
                try
                {
                    // Hidden files included: the portable copy on the desktop is stored as a hidden "._cache_Geek…" exe.
                    var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true, AttributesToSkip = 0 };
                    var hit = Directory.EnumerateFiles(root, "*", options)
                        .FirstOrDefault(f => System.IO.Path.GetFileName(f).Contains("geek", StringComparison.OrdinalIgnoreCase)
                                             && (f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)));
                    if (hit != null) return hit;
                }
                catch { }
            }
            return null;
        }

        private string? PickGeek()
        {
            var dlg = new OpenFileDialog { Title = "选择 Geek Uninstaller 程序", Filter = "程序 (*.exe;*.lnk)|*.exe;*.lnk" };
            _busy++;
            try { if (dlg.ShowDialog(this) != true) return null; }
            finally { _busy--; }
            App.Config.GeekPath = dlg.FileName;
            App.Config.Save();
            return dlg.FileName;
        }

        private void Geek_Click(object sender, RoutedEventArgs e)
        {
            var path = FindGeek() ?? PickGeek();
            if (path == null) return;
            if (App.Config.GeekPath != path) { App.Config.GeekPath = path; App.Config.Save(); }
            Launch(new Item("Geek", path));
        }

        private void Geek_RightClick(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            if (PickGeek() is { } path) Launch(new Item("Geek", path));
        }

        #endregion
    }
}
