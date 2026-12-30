using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace WinBar
{
    /// <summary>
    /// The desktop groups as Fences-style panels: a translucent box per group with its name on a title bar
    /// and the icons laid out inside. The title drags the panel anywhere (it snaps to the others' edges),
    /// the edges resize it, a double click on the title rolls it up (a rolled-up panel unrolls while the
    /// pointer is on it). A click selects an icon, a double click opens it; icons drag within a panel, to
    /// another panel, or out of WinBar as files. The window covers the free desktop but is see-through and
    /// click-through everywhere except the panels.
    /// </summary>
    internal sealed partial class DesktopHome : Window
    {
        private const double TileW = 82, TileH = 84, IconPx = 40;
        private const double TitleH = 30, Pad = 6;
        private const double DefaultW = 4 * TileW + 2 * Pad + 4, DefaultH = TitleH + 2 * TileH + 2 * Pad;
        private const double MinW = 2 * TileW + 2 * Pad, MinH = TitleH + TileH + 2 * Pad;
        private const double Gap = 14, Snap = 10;

        // macOS desktop widgets: big rounded cards in the light or dark appearance.
        private static Brush Res(string key) => (Brush)Application.Current.FindResource(key);
        private static Brush PanelBg => Res("WidgetBg");
        private static Brush PanelHoverBg => Res("WidgetHoverBg");
        private static Brush PanelEdge => Res("WidgetEdge");
        private static Brush DropEdge => Res("Accent");
        private static Brush HoverBg => Res("Hover");
        private static Brush SelectedBg => Res("SelectedBg");
        private static Brush Dim => Res("FgDim");
        private static Brush Text => Res("Fg");
        private const double Radius = 20;
        private static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

        private readonly Canvas _canvas = new();
        private readonly Dictionary<string, Fence> _panels = new();
        private Rect _area;
        private IntPtr _hwnd;
        private readonly HashSet<Border> _selected = new();
        private DesktopItem[]? _dragged;
        private ContextMenu? _menu;

        private sealed class Fence
        {
            public LaunchGroup Group = null!;
            public Border Root = null!;
            public ScrollViewer Body = null!;
            public WrapPanel Tiles = null!;
            public TextBlock Chevron = null!;
            public TextBlock Title = null!;
            public Thumb Header = null!;
            public TextBlock Empty = null!;   // only group panels have an empty-state label
            public Dictionary<string, (string Name, Border Tile)> Icons = new(StringComparer.OrdinalIgnoreCase);
            public TodoWidget? Todo;   // set on the to-do panel
            public DesktopStatus? Status;
            public CodexQuotaWidget? Quota;
            public Rect Box;
            public bool Unrolled;   // a rolled-up panel shown whole while the pointer is on it
            public double RowSnap;  // > 0: the body's height goes in whole rows of this height (notifications)
        }

        public DesktopHome()
        {
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            ShowActivated = false;
            ResizeMode = ResizeMode.NoResize;
            Title = "WinBar 桌面";
            UseLayoutRounding = true;
            TextOptions.SetTextRenderingMode(this, TextRenderingMode.Grayscale);
            Content = _canvas;
            AllowDrop = true;
            SourceInitialized += (s, e) =>
            {
                _hwnd = new WindowInteropHelper(this).Handle;
                // Unlike the bars, the desktop takes the keyboard when clicked (Delete, Ctrl+C…), as Explorer's
                // desktop does. StayOnDesktop keeps it under the other windows when it becomes active. A tool
                // window still stays out of Alt+Tab.
                long ex = Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE).ToInt64();
                Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, new IntPtr(ex | 0x80 /*WS_EX_TOOLWINDOW*/));
                DesktopFences.StayOnDesktop(this);
            };
            PreviewKeyDown += OnKey;
            // Leave the draft intact while its date is being selected.
            PreviewMouseLeftButtonDown += (s, e) =>
            {
                foreach (var p in _panels.Values) p.Todo?.PointerDown();
            };
        }

        #region Keyboard

        private string? _lastGroup;   // the panel clicked last, for pasting

        private void TakeKeyboard()
        {
            if (Keyboard.FocusedElement is TextBox box && box.IsMouseOver && IsActive) return;   // a click inside the text being typed
            if (!IsActive) { Native.ForceForeground(_hwnd); Activate(); }
            Keyboard.Focus(this);
        }

        private void OnKey(object sender, KeyEventArgs e)
        {
            if (e.OriginalSource is DependencyObject source && FindTextBox(source)) return;
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0, shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            if (ctrl && key is Key.Z or Key.Y && !e.IsRepeat)
            {
                DesktopFences.Undo(key == Key.Y || shift);
                e.Handled = true;
                return;
            }
            if (ctrl && key == Key.A && _lastGroup != null && _panels.TryGetValue(_lastGroup, out var panel))
            {
                SelectAll(panel);
                e.Handled = true;
                return;
            }
            if (ctrl && key == Key.V) { DesktopFences.Paste(_lastGroup); e.Handled = true; return; }
            if (key == Key.Escape) { ClearSelection(); e.Handled = true; return; }
            if (_selected.Count == 0 || !IsVisible || e.IsRepeat) return;
            var items = SelectedItems();
            if (items.Length == 0) return;
            var paths = UniquePaths(items);
            switch (key)
            {
                case Key.Delete when !shift:
                    DesktopFences.RecycleItems(items);
                    break;
                case Key.Delete when items.Length == 1:
                    DesktopFences.DeletePermanently(paths[0]);
                    break;
                case Key.C when ctrl && shift:
                    Launchpad.CopyPaths(paths);
                    break;
                case Key.C or Key.X when ctrl && paths.All(Launchpad.IsFile):
                    Launchpad.CopyFiles(paths, cut: key == Key.X);
                    break;
                case Key.F2 when items.Length == 1:
                    DesktopFences.RenameItem(paths[0]);
                    break;
                case Key.Enter when items.Length == 1:
                    Launchpad.Open(paths[0]);
                    break;
                default: return;
            }
            e.Handled = true;
        }

        #endregion

        internal IntPtr Handle => _hwnd;

        /// <summary>Keep existing widgets in the visual tree, including their drafts, focus and scroll offsets.</summary>
        internal void Bind(IReadOnlyList<LaunchGroup> groups, Rect area)
        {
            ClearSelection();
            _dragged = null;
            _area = area;
            Left = area.Left; Top = area.Top; Width = area.Width; Height = area.Height;
            IconHelper.NewBatch();

            var live = new HashSet<string>();
            Fence BindPanel(string key, LaunchGroup group, Rect box, PanelKind kind)
            {
                live.Add(key);
                var visibility = kind != PanelKind.Group && App.Config.PresentationPrivacy ? Visibility.Hidden : Visibility.Visible;
                if (_panels.TryGetValue(key, out var existing))
                {
                    if (existing.Group == group)
                    {
                        if (box != existing.Box && !existing.Root.IsMouseCaptureWithin)
                        {
                            existing.Box = box;
                            Place(existing);
                        }
                        existing.Root.Visibility = visibility;
                        existing.Chevron.Text = group.Collapsed ? "" : "";
                        if (!existing.Root.IsMouseCaptureWithin && !existing.Unrolled) Place(existing);
                        if (kind == PanelKind.Group) UpdateIcons(existing);
                        return existing;
                    }
                    _canvas.Children.Remove(existing.Root);
                }
                var panel = MakePanel(group, box, kind);
                panel.Root.Visibility = visibility;
                _panels[key] = panel;
                _canvas.Children.Add(panel.Root);
                return panel;
            }

            groups = groups.Where(g => !g.HiddenOnDesktop).ToList();
            var placed = new List<Rect>();
            foreach (var g in groups.Where(g => g.Box is { Length: 4 }))
                placed.Add(Clamp(new Rect(g.Box![0], g.Box[1], g.Box[2], g.Box[3])));
            int auto = 0;
            foreach (var g in groups)
            {
                Rect box = g.Box is { Length: 4 } b ? Clamp(new Rect(b[0], b[1], b[2], b[3])) : FreeSlot(placed, ref auto);
                if (g.Box == null) placed.Add(box);
                BindPanel(g.Name, g, box, PanelKind.Group);
            }

            var todo = App.Config.TodoPanel;
            Fence? todoPanel = null;
            if (!todo.HiddenOnDesktop)
            {
                Rect box = todo.Box is { Length: 4 } t ? Clamp(new Rect(t[0], t[1], t[2], t[3])) : RightSlot(placed);
                todoPanel = BindPanel(TodoKey, todo, box, PanelKind.Todo);
            }

            // Notifications: under the to-do widget by default.
            var notify = App.Config.NotifyPanel;
            if (!notify.HiddenOnDesktop)
            {
                double h = TitleH + NotificationWidget.DefaultBodyH;
                // Stored heights describe just the original notification rows. Toggling the footer
                // or loading a layout from an earlier version must not lose rows or grow it twice.
                Rect box = notify.Box is { Length: 4 } n ? new Rect(n[0], n[1], n[2], n[3])
                    : todoPanel is { } t ? new Rect(t.Box.X, t.Box.Bottom + Gap, t.Box.Width, h)
                    : RightSlot(placed) with { Height = h };
                box.Height += QuotaHeight;
                box = Clamp(SnapRows(box, _area.Height), NotifyMinH);
                var p = BindPanel(NotifyKey, notify, box, PanelKind.Notify);
                p.RowSnap = NotificationWidget.RowH;
                p.Quota!.Visibility = App.Config.HideCodexQuota ? Visibility.Collapsed : Visibility.Visible;
            }
            foreach (var key in _panels.Keys.Where(key => !live.Contains(key)).ToArray())
            {
                _canvas.Children.Remove(_panels[key].Root);
                _panels.Remove(key);
            }
            if (_lastGroup != null && !live.Contains(_lastGroup)) _lastGroup = null;
        }

        private const string TodoKey = "\u0001todo", NotifyKey = "\u0001notify";
        /// <summary>The notifications panel: one row at the least.</summary>
        private static double QuotaHeight => App.Config.HideCodexQuota ? 0 : CodexQuotaWidget.PanelHeight;
        private static double NotifyMinH => TitleH + NotificationWidget.DefaultBodyH - NotificationWidget.RowH + QuotaHeight;

        /// <summary>The notifications panel's height rounded to whole rows.</summary>
        private static Rect SnapRows(Rect r, double available)
        {
            const double row = NotificationWidget.RowH;
            double chrome = NotifyMinH - row;
            double maximum = Math.Max(1, Math.Floor((available - chrome) / row));
            r.Height = chrome + Math.Clamp(Math.Round((r.Height - chrome) / row), 1, maximum) * row;
            return r;
        }
        private enum PanelKind { Group, Todo, Notify }

        #region Geometry

        private Rect Clamp(Rect r, double minH = MinH)
        {
            double w = Math.Clamp(r.Width, MinW, Math.Max(MinW, _area.Width));
            double h = Math.Clamp(r.Height, minH, Math.Max(minH, _area.Height));
            double x = Math.Clamp(r.X, 0, Math.Max(0, _area.Width - w));
            double y = Math.Clamp(r.Y, 0, Math.Max(0, _area.Height - h));
            return new Rect(x, y, w, h);
        }

        /// <summary>
        /// The first default-sized slot, top to bottom down the left edge and then the next column, that
        /// doesn't overlap a panel already placed (the left side stays clear of desktop icons' old spot).
        /// </summary>
        private Rect FreeSlot(List<Rect> placed, ref int from)
        {
            int rows = Math.Max(1, (int)((_area.Height + Gap) / (DefaultH + Gap)));
            for (int i = from; i < from + 200; i++)
            {
                var r = new Rect((i / rows) * (DefaultW + Gap), (i % rows) * (DefaultH + Gap), DefaultW, DefaultH);
                if (r.Right > _area.Width && i > 0) break;
                if (placed.Any(o => o.IntersectsWith(Inflate(r, -1)))) continue;
                from = i + 1;
                return r;
            }
            return Clamp(new Rect(0, 0, DefaultW, DefaultH));
        }

        /// <summary>The first default-sized slot down the right edge (then the column to its left) clear of the other panels.</summary>
        private Rect RightSlot(List<Rect> placed)
        {
            int rows = Math.Max(1, (int)((_area.Height + Gap) / (DefaultH + Gap)));
            for (int i = 0; i < 200; i++)
            {
                var r = new Rect(_area.Width - DefaultW - (i / rows) * (DefaultW + Gap), (i % rows) * (DefaultH + Gap), DefaultW, DefaultH);
                if (r.X < 0) break;
                if (!placed.Any(o => o.IntersectsWith(Inflate(r, -1)))) return r;
            }
            return Clamp(new Rect(_area.Width - DefaultW, 0, DefaultW, DefaultH));
        }

        private static Rect Inflate(Rect r, double d) { r.Inflate(d, d); return r; }

        /// <summary>Pulls an edge within <see cref="Snap"/> of another panel's edge (or the gap beside it) onto it.</summary>
        private Rect SnapToOthers(Fence self, Rect r, bool move)
        {
            double bestX = Snap, bestY = Snap, dx = 0, dy = 0;
            void TryX(double from, double to) { double d = Math.Abs(to - from); if (d < bestX) { bestX = d; dx = to - from; } }
            void TryY(double from, double to) { double d = Math.Abs(to - from); if (d < bestY) { bestY = d; dy = to - from; } }
            var edgesX = new List<double> { 0, _area.Width };
            var edgesY = new List<double> { 0, _area.Height };
            foreach (var o in _panels.Values.Where(p => p != self).Select(p => p.Box))
            {
                edgesX.AddRange(new[] { o.Left, o.Right, o.Left - Gap, o.Right + Gap });
                edgesY.AddRange(new[] { o.Top, o.Bottom, o.Top - Gap, o.Bottom + Gap });
            }
            foreach (var x in edgesX) { if (move) TryX(r.Left, x); TryX(r.Right, x); }
            foreach (var y in edgesY) { if (move) TryY(r.Top, y); TryY(r.Bottom, y); }
            if (move) r.Offset(dx, dy);
            else { r.Width = Math.Max(MinW, r.Width + dx); r.Height = Math.Max(self.Quota != null ? NotifyMinH : MinH, r.Height + dy); }
            return r;
        }

        private void Place(Fence p)
        {
            if (p.Status != null) p.Chevron.Visibility = p.Box.Width < 235 ? Visibility.Hidden : Visibility.Visible;
            Canvas.SetLeft(p.Root, p.Box.X);
            Canvas.SetTop(p.Root, p.Box.Y);
            p.Root.Width = p.Box.Width;
            if (p.Root.HasAnimatedProperties) p.Root.BeginAnimation(HeightProperty, null);
            p.Root.Height = p.Group.Collapsed && !p.Unrolled ? TitleH : p.Box.Height;
            p.Status?.SetExpanded(!p.Group.Collapsed || p.Unrolled);
            p.Quota?.SetExpanded(!p.Group.Collapsed || p.Unrolled);
        }

        private void Save(Fence p)
        {
            if (App.Config.LayoutLocked) return;
            double height = p.Box.Height - (p.Quota != null ? QuotaHeight : 0);
            p.Group.Box = new[] { Math.Round(p.Box.X), Math.Round(p.Box.Y), Math.Round(p.Box.Width), Math.Round(height) };
            App.Config.Save();
        }

        #endregion

        #region Panel

        private Fence MakePanel(LaunchGroup g, Rect box, PanelKind kind = PanelKind.Group)
        {
            bool isTodo = kind == PanelKind.Todo, isNotify = kind == PanelKind.Notify;
            var p = new Fence { Group = g, Box = box };

            // Title bar: drags the panel, double click rolls it up, right click has the group's menu.
            var name = new TextBlock
            {
                Text = g.Name, FontSize = 13, Foreground = Text,
                FontFamily = (FontFamily)Application.Current.FindResource("UiFontMedium"),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom,
                TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(16, 0, 30, 2),
            };
            p.Title = name;
            p.Chevron = new TextBlock
            {
                FontFamily = (FontFamily)Application.Current.FindResource("IconFont"), FontSize = 10, Foreground = Dim,
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 16, 4), Opacity = 0,
                Text = g.Collapsed ? "" : "",
            };
            var titleFace = new FrameworkElementFactory(typeof(Border));
            titleFace.SetValue(Border.BackgroundProperty, Brushes.Transparent);
            var title = p.Header = new Thumb
            {
                Height = TitleH, Cursor = Cursors.SizeAll,
                Template = new ControlTemplate(typeof(Thumb)) { VisualTree = titleFace },
                ToolTip = $"{g.Name}\n拖动移动，双击折叠/展开",
            };
            var titleBar = new Grid
            {
                Height = TitleH, VerticalAlignment = VerticalAlignment.Top, Background = Brushes.Transparent,
                Children = { name, p.Chevron, title },
            };

            title.DragStarted += (s, e) => System.Windows.Controls.Panel.SetZIndex(p.Root, 5);
            title.DragDelta += (s, e) =>
            {
                if (App.Config.LayoutLocked) return;
                p.Box = Clamp(SnapToOthers(p, new Rect(p.Box.X + e.HorizontalChange, p.Box.Y + e.VerticalChange, p.Box.Width, p.Box.Height), move: true), isNotify ? NotifyMinH : MinH);
                Canvas.SetLeft(p.Root, p.Box.X);
                Canvas.SetTop(p.Root, p.Box.Y);
            };
            title.DragCompleted += (s, e) => { System.Windows.Controls.Panel.SetZIndex(p.Root, 0); Save(p); };
            title.MouseDoubleClick += (s, e) => { e.Handled = true; ToggleCollapsed(p); };
            title.MouseRightButtonUp += (s, e) => { e.Handled = true; ShowMenu(title, p, kind); };

            // Icons.
            p.Tiles = new WrapPanel { ItemWidth = TileW, ItemHeight = TileH, Margin = new Thickness(Pad, Pad - 2, Pad, Pad), Background = Brushes.Transparent };
            UIElement body;
            if (isTodo)
            {
                name.Visibility = Visibility.Collapsed;
                p.Chevron.Margin = new Thickness(0, 0, 90, 6);
                p.Status = new DesktopStatus();
                body = p.Todo = new TodoWidget(n => title.ToolTip = (n > 0 ? $"待办  {n}" : "待办") + "\n拖动移动，双击折叠/展开", TakeKeyboard);
            }
            else if (isNotify)
            {
                var feed = new NotificationWidget(n => name.Text = n > 0 ? $"通知  {n}" : "通知");
                titleBar.Children.Add(NewestButton(feed));
                p.Quota = new CodexQuotaWidget { Visibility = App.Config.HideCodexQuota ? Visibility.Collapsed : Visibility.Visible };
                Grid.SetRow(p.Quota, 1);
                body = new Grid
                {
                    RowDefinitions = { new RowDefinition(), new RowDefinition { Height = GridLength.Auto } },
                    Children = { feed, p.Quota },
                };
            }
            else
            {
                p.Empty = new TextBlock { Text = "把图标拖到这里", Foreground = Dim, FontSize = 12, IsHitTestVisible = false,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 10, 0, 0) };
                body = new Grid
                {
                    Background = Brushes.Transparent,
                    Children = { p.Tiles, p.Empty },
                };
                UpdateIcons(p);
            }
            p.Body = new ScrollViewer
            {
                Content = body, VerticalScrollBarVisibility = isNotify ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Hidden, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Focusable = false, Margin = new Thickness(0, isTodo ? DesktopStatus.HeaderHeight : TitleH, 0, 0),
            };
            p.Body.MouseRightButtonUp += (s, e) =>
            {
                if (e.Handled || e.OriginalSource is DependencyObject d && FindTextBox(d)) return;
                e.Handled = true;
                ShowMenu(p.Body, p, kind);
            };
            p.Body.PreviewMouseLeftButtonDown += (s, e) =>
            {
                if (isNotify || isTodo) ClearSelection();
                if (isNotify) return;
                if (isTodo) { if (!(e.OriginalSource is DependencyObject d && FindTextBox(d))) TakeKeyboard(); return; }
                _lastGroup = p.Group.Name;
                TakeKeyboard();
                if (e.OriginalSource == p.Tiles || e.OriginalSource == body) BeginBox(p, e);
            };

            var grid = new Grid { Children = { p.Body, titleBar } };
            if (p.Status != null) grid.Children.Add(p.Status);
            AddResizers(grid, p);
            p.Root = new Border
            {
                CornerRadius = new CornerRadius(Radius), Background = PanelBg, BorderBrush = PanelEdge, BorderThickness = new Thickness(0.75),
                Child = grid, ClipToBounds = true, AllowDrop = true,
            };
            // Round the title bar's top corners along with the panel.
            p.Root.Loaded += (s, e) => ClipRound(p.Root, grid);
            p.Root.SizeChanged += (s, e) => ClipRound(p.Root, grid);

            p.Root.MouseEnter += (s, e) =>
            {
                p.Root.Background = PanelHoverBg;
                p.Chevron.Opacity = 1;
                if (p.Group.Collapsed && !p.Unrolled) { p.Unrolled = true; AnimateHeight(p, p.Box.Height); }
            };
            p.Root.MouseLeave += (s, e) =>
            {
                p.Root.Background = PanelBg;
                p.Chevron.Opacity = 0;
                if (p.Group.Collapsed && p.Unrolled && !p.Root.IsMouseCaptureWithin && _menu == null)
                {
                    DeselectPanel(p);
                    p.Unrolled = false;
                    AnimateHeight(p, TitleH);
                }
            };

            if (isTodo || isNotify) { Place(p); return p; }
            p.Root.DragEnter += (s, e) => { if (IsDesktopDrag(e)) p.Root.BorderBrush = DropEdge; };
            p.Root.DragLeave += (s, e) => p.Root.BorderBrush = PanelEdge;
            p.Root.DragOver += (s, e) => { e.Effects = IsDesktopDrag(e) ? DragDropEffects.Move : DragDropEffects.None; e.Handled = true; };
            p.Root.Drop += (s, e) =>
            {
                p.Root.BorderBrush = PanelEdge;
                e.Handled = true;
                e.Effects = IsDesktopDrag(e) ? DragDropEffects.Move : DragDropEffects.None;
                if (e.Effects == DragDropEffects.Move)
                    DesktopFences.MoveItems(_dragged!, p.Group.Name, TileAt(p, e.GetPosition(p.Tiles)));
            };

            Place(p);
            return p;
        }

        /// <summary>
        /// The notifications panel's "newest" pill on the title bar, shown while the strip is scrolled away
        /// from the top: the system's one blue for the action, pill shape, scale(0.95) while pressed.
        /// </summary>
        private static FrameworkElement NewestButton(NotificationWidget feed)
        {
            var accent = Res("Accent");
            var pill = new Border
            {
                CornerRadius = new CornerRadius(11), Height = 22, Padding = new Thickness(9, 0, 10, 0), Background = Res("ControlBg"),
                BorderBrush = Res("Stroke"), BorderThickness = new Thickness(0.5), Cursor = Cursors.Hand,
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 40, 1),
                RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new ScaleTransform(1, 1),
                Visibility = Visibility.Collapsed, Opacity = 0, ToolTip = "回到最新的通知",
                Child = new StackPanel
                {
                    Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        new TextBlock { Style = (Style)Application.Current.FindResource("Glyph"), Text = "\uE74A", FontSize = 10, Foreground = accent, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 1, 5, 0) },
                        new TextBlock { Text = "最新", FontSize = 12, Foreground = accent, FontFamily = (FontFamily)Application.Current.FindResource("UiFont"), VerticalAlignment = VerticalAlignment.Center },
                    },
                },
            };
            void Press(double k) => pill.RenderTransform = new ScaleTransform(k, k);
            pill.MouseLeftButtonDown += (s, e) => { e.Handled = true; Press(0.95); };
            pill.MouseLeave += (s, e) => Press(1);
            pill.MouseLeftButtonUp += (s, e) => { e.Handled = true; Press(1); feed.ScrollToTop(); };
            feed.AtTopChanged += atTop =>
            {
                var fade = new DoubleAnimation(atTop ? 0 : 1, TimeSpan.FromMilliseconds(160));
                if (atTop) fade.Completed += (s, e) => { if (pill.Opacity == 0) pill.Visibility = Visibility.Collapsed; };
                else pill.Visibility = Visibility.Visible;
                pill.BeginAnimation(OpacityProperty, fade);
            };
            return pill;
        }

        private static bool FindTextBox(DependencyObject? d)
        {
            for (; d != null; d = d is Visual || d is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
                if (d is TextBox) return true;
            return false;
        }

        private static void ClipRound(Border root, FrameworkElement inner)
        {
            if (root.ActualWidth <= 2 || root.ActualHeight <= 2) return;
            inner.Clip = new RectangleGeometry(new Rect(0, 0, root.ActualWidth - 1.5, root.ActualHeight - 1.5), Radius - 1, Radius - 1);
        }

        private static void AnimateHeight(Fence p, double to)
        {
            p.Status?.SetExpanded(to > TitleH);
            p.Quota?.SetExpanded(to > TitleH);
            p.Root.BeginAnimation(HeightProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(140)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        }

        private void ToggleCollapsed(Fence p)
        {
            p.Group.Collapsed = !p.Group.Collapsed;
            if (p.Group.Collapsed) DeselectPanel(p);
            p.Chevron.Text = p.Group.Collapsed ? "" : "";
            p.Unrolled = false;
            App.Config.Save();
            AnimateHeight(p, p.Group.Collapsed ? TitleH : p.Box.Height);
        }

        /// <summary>Invisible grips along the right and bottom edges and the corner.</summary>
        private void AddResizers(Grid grid, Fence p)
        {
            Thumb Grip(Cursor cursor, HorizontalAlignment h, VerticalAlignment v, double w, double ht, bool dx, bool dy)
            {
                var face = new FrameworkElementFactory(typeof(Border));
                face.SetValue(Border.BackgroundProperty, Brushes.Transparent);
                var t = new Thumb
                {
                    Cursor = cursor, HorizontalAlignment = h, VerticalAlignment = v, Width = w, Height = ht,
                    Template = new ControlTemplate(typeof(Thumb)) { VisualTree = face },
                };
                t.DragDelta += (s, e) =>
                {
                    if (App.Config.LayoutLocked || p.Group.Collapsed && !p.Unrolled) return;
                    var r = new Rect(p.Box.X, p.Box.Y, Math.Max(MinW, p.Box.Width + (dx ? e.HorizontalChange : 0)), Math.Max(p.RowSnap > 0 ? NotifyMinH : MinH, p.Box.Height + (dy ? e.VerticalChange : 0)));
                    r = SnapToOthers(p, r, move: false);
                    r.Width = Math.Min(r.Width, _area.Width - r.X);
                    r.Height = Math.Min(r.Height, _area.Height - r.Y);
                    p.Box = r;
                    Place(p);
                };
                t.DragCompleted += (s, e) =>
                {
                    // Notifications settle on whole rows once the edge is let go.
                    if (p.RowSnap > 0) { p.Box = SnapRows(p.Box, _area.Height - p.Box.Y); Place(p); }
                    Save(p);
                };
                return t;
            }
            grid.Children.Add(Grip(Cursors.SizeWE, HorizontalAlignment.Right, VerticalAlignment.Stretch, 6, double.NaN, true, false));
            grid.Children.Add(Grip(Cursors.SizeNS, HorizontalAlignment.Stretch, VerticalAlignment.Bottom, double.NaN, 6, false, true));
            grid.Children.Add(Grip(Cursors.SizeNWSE, HorizontalAlignment.Right, VerticalAlignment.Bottom, 14, 14, true, true));
        }

        #endregion

        #region Icons

        private void ClearSelection()
        {
            foreach (var tile in _selected) tile.Background = tile.IsMouseOver ? HoverBg : Brushes.Transparent;
            _selected.Clear();
        }

        private void DeselectPanel(Fence p)
        {
            foreach (var (_, tile) in p.Icons.Values)
                if (_selected.Remove(tile)) tile.Background = Brushes.Transparent;
        }

        internal void ClickIcon(Border tile, bool ctrl)
        {
            if (!ctrl) ClearSelection();
            if (_selected.Add(tile)) tile.Background = SelectedBg;
            else
            {
                _selected.Remove(tile);
                tile.Background = tile.IsMouseOver ? HoverBg : Brushes.Transparent;
            }
        }

        // Defer a click on an existing selection until mouse-up. Crossing the drag threshold
        // instead must keep the entire selection, even after Ctrl has been released.
        internal bool PressIcon(Border tile, bool ctrl)
        {
            if (_selected.Contains(tile)) return true;
            ClickIcon(tile, ctrl);
            return false;
        }

        internal DesktopItem[] SelectedItems() =>
            _panels.Values.Where(p => !p.Group.Collapsed || p.Unrolled)
                .SelectMany(p => p.Icons.Where(kv => _selected.Contains(kv.Value.Tile))
                    .Select(kv => new DesktopItem(p.Group, kv.Key))).ToArray();

        private static string[] UniquePaths(DesktopItem[] items) =>
            items.Select(i => i.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        // Only a drag originating in this window can change a group or recycle a file.
        // Never take a path to delete from an incoming OLE data object.
        private bool IsDesktopDrag(DragEventArgs e) =>
            _dragged != null && e.Data.GetDataPresent(DesktopFences.DragFormat);

        internal static DataObject IconDragData(DesktopItem[] items)
        {
            var paths = UniquePaths(items);
            var data = new DataObject();
            data.SetData(DesktopFences.DragFormat, string.Join('\n', paths));
            Launchpad.SetFileList(data, paths.Where(Launchpad.IsFile));
            return data;
        }

        private void DragSelection(Border source)
        {
            var items = SelectedItems();
            if (items.Length == 0 || !_selected.Contains(source)) return;
            var tiles = _selected.ToArray();
            try
            {
                var data = IconDragData(items);
                foreach (var tile in tiles) tile.Opacity = 0.4;
                _dragged = items;
                DragDrop.DoDragDrop(source, data, DragDropEffects.Move | DragDropEffects.Copy | DragDropEffects.Link);
            }
            catch (Exception ex) { Config.Log("Fence drag: " + ex.Message); }
            finally
            {
                _dragged = null;
                foreach (var tile in tiles) tile.Opacity = 1;
            }
        }

        // The bin itself is a drop target. The panel's wider reorder hit boxes (and any icons
        // clipped by scrolling or a collapsed header) must never be enough to trigger a deletion.
        private void EnableRecycleDrop(Border tile)
        {
            tile.AllowDrop = true;
            void Reset() => tile.Background = _selected.Contains(tile) ? SelectedBg : tile.IsMouseOver ? HoverBg : Brushes.Transparent;
            void Feedback(object sender, DragEventArgs e)
            {
                bool accept = IsDesktopDrag(e) && DesktopFences.CanRemove(_dragged!);
                e.Effects = accept ? DragDropEffects.Move : DragDropEffects.None;
                e.Handled = true;
                if (accept) tile.Background = DropEdge;
                else Reset();
            }
            tile.DragEnter += Feedback;
            tile.DragOver += Feedback;
            tile.DragLeave += (s, e) => { Reset(); e.Handled = true; };
            tile.Drop += (s, e) =>
            {
                Feedback(s, e);
                Reset();
                if (e.Effects == DragDropEffects.Move) DesktopFences.RecycleItems(_dragged!);
            };
        }

        private void UpdateIcons(Fence p)
        {
            var children = p.Tiles.Children;
            var next = new Dictionary<string, (string Name, Border Tile)>(p.Icons.Count, StringComparer.OrdinalIgnoreCase);
            foreach (string path in p.Group.Items)
            {
                if (next.ContainsKey(path) || !Launchpad.Exists(path)) continue;
                string name = Launchpad.DisplayName(path);
                var tile = p.Icons.TryGetValue(path, out var old) && old.Name == name && (string)old.Tile.Tag == path
                    ? old.Tile : Tile(path, name, p);
                next.Add(path, (name, tile));
            }
            foreach (var (path, old) in p.Icons)
                if (!next.TryGetValue(path, out var current) || current.Tile != old.Tile)
                    children.Remove(old.Tile);
            int index = 0;
            foreach (var (_, tile) in next.Values)
            {
                if (index >= children.Count || children[index] != tile)
                {
                    if (tile.Parent != null) children.Remove(tile);
                    children.Insert(index, tile);
                }
                index++;
            }
            if (next.Count != p.Icons.Count || p.Empty.Visibility == Visibility.Visible)
            {
                p.Empty.Visibility = next.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                p.Header.ToolTip = $"{p.Group.Name}（{next.Count} 项）\n拖动移动，双击折叠/展开";
            }
            p.Icons = next;
        }

        private Border Tile(string path, string name, Fence p)
        {
            var icon = new Image { Width = IconPx, Height = IconPx, HorizontalAlignment = HorizontalAlignment.Center };
            RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
            FrameworkElement visual = icon;
            if (IsPreviewable(path))
            {
                // Pictures and videos show their content, like Explorer: the thumbnail at its own proportions,
                // with rounded corners and a thin light edge so dark pictures stand out from the panel.
                icon.Width = icon.Height = double.NaN;
                icon.MaxWidth = IconPx + 8;
                icon.MaxHeight = IconPx;
                icon.Stretch = Stretch.Uniform;
                visual = new Border
                {
                    Child = icon, CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(1), ClipToBounds = true,
                    BorderBrush = Frozen(Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF)),
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom,
                };
                IconHelper.GetThumbAsync(path, 128, img => icon.Source = img);
            }
            else IconHelper.GetAsync(path, 48, img => icon.Source = img);
            var iconBox = new Grid { Height = IconPx, Margin = new Thickness(0, 7, 0, 0), Children = { visual } };
            var label = new TextBlock
            {
                Text = name, FontSize = 11.5, Foreground = Text, FontFamily = (FontFamily)Application.Current.FindResource("UiFont"),
                TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis,
                MaxHeight = 31, Width = TileW - 8, Margin = new Thickness(0, 5, 0, 0), HorizontalAlignment = HorizontalAlignment.Center,
            };
            var tile = new Border
            {
                Width = TileW - 4, Height = TileH - 4, CornerRadius = new CornerRadius(10), Background = Brushes.Transparent, Tag = path,
                Child = new StackPanel { Children = { iconBox, label } },
                ToolTip = path.StartsWith("::") || path.StartsWith(Launchpad.AppsFolder, StringComparison.OrdinalIgnoreCase) ? name : name + "\n" + path,
            };
            tile.MouseEnter += (s, e) => { if (!_selected.Contains(tile)) tile.Background = HoverBg; };
            tile.MouseLeave += (s, e) => { if (!_selected.Contains(tile)) tile.Background = Brushes.Transparent; };
            if (path.Equals(Launchpad.RecycleBin, StringComparison.OrdinalIgnoreCase)) EnableRecycleDrop(tile);

            // A click selects, a double click opens (like desktop icons); moving while pressed drags instead.
            Point down = default;
            bool ctrl = false, pendingClick = false, openOnRelease = false;
            tile.MouseLeftButtonDown += (s, e) =>
            {
                e.Handled = true;
                ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
                if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && RangeSelect(p, tile, ctrl)) return;
                _anchor = tile;
                // A quick press to drag the last Ctrl-clicked icon can also have ClickCount == 2.
                openOnRelease = !ctrl && e.ClickCount == 2 && _selected.Count == 1 && _selected.Contains(tile);
                pendingClick = PressIcon(tile, ctrl);
                down = e.GetPosition(this);
                tile.CaptureMouse();
            };
            tile.MouseLeftButtonUp += (s, e) =>
            {
                if (!tile.IsMouseCaptured) return;
                tile.ReleaseMouseCapture();
                if (pendingClick && _selected.Contains(tile))
                {
                    if (openOnRelease) Launchpad.Open(path);
                    else ClickIcon(tile, ctrl);
                }
                e.Handled = true;
            };
            tile.MouseMove += (s, e) =>
            {
                if (!tile.IsMouseCaptured || e.LeftButton != MouseButtonState.Pressed) return;
                var d = e.GetPosition(this) - down;
                if (Math.Abs(d.X) < 6 && Math.Abs(d.Y) < 6) return;
                tile.ReleaseMouseCapture();
                DragSelection(tile);
            };
            tile.MouseRightButtonUp += (s, e) =>
            {
                e.Handled = true;
                _lastGroup = p.Group.Name;
                if (!_selected.Contains(tile)) ClickIcon(tile, false);
                TakeKeyboard();
                ShowItemMenu(tile, SelectedItems());
            };
            return tile;
        }

        private static readonly HashSet<string> PreviewExts = new(StringComparer.OrdinalIgnoreCase)
        {
            ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".heic", ".heif", ".tif", ".tiff", ".ico", ".jfif", ".avif",
            ".mp4", ".mkv", ".mov", ".avi", ".wmv", ".webm", ".m4v", ".flv", ".ts",
        };

        private static bool IsPreviewable(string path) =>
            Launchpad.IsFile(path) && PreviewExts.Contains(System.IO.Path.GetExtension(path));

        private static string? TileAt(Fence p, Point at)
        {
            foreach (var child in p.Tiles.Children.OfType<Border>())
            {
                if (child.Tag is not string path) continue;
                var r = new Rect(child.TranslatePoint(new Point(0, 0), p.Tiles), child.RenderSize);
                r.Inflate(2, 2);
                if (r.Contains(at)) return path;
            }
            return null;
        }

        #endregion

        #region Menus

        private ContextMenu NewMenu(FrameworkElement target)
        {
            _menu = new ContextMenu { PlacementTarget = target };
            var m = _menu;
            m.Closed += (s, e) => { if (_menu == m) _menu = null; };
            return m;
        }

        private static MenuItem Add(ItemsControl parent, string header, Action click)
        {
            var mi = new MenuItem { Header = header };
            mi.Click += (s, e) => click();
            parent.Items.Add(mi);
            return mi;
        }

        private void ShowGroupMenu(FrameworkElement target, Fence p)
        {
            string name = p.Group.Name;
            var menu = NewMenu(target);
            Add(menu, p.Group.Collapsed ? "展开" : "折叠到标题栏", () => ToggleCollapsed(p));
            Add(menu, "重命名分组…", () => DesktopFences.RenameGroup(name));
            Add(menu, "新建分组…", () => DesktopFences.NewGroup());
            Add(menu, "在桌面上隐藏此分组（启动台里保留）", () => DesktopFences.SetShown(name, false));
            var shown = new MenuItem { Header = "桌面显示的分组" };
            foreach (var g in App.Config.LaunchGroups ?? new())
            {
                var gn = g.Name;
                var on = !g.HiddenOnDesktop;
                var mi = Add(shown, gn, () => DesktopFences.SetShown(gn, !on));
                mi.IsChecked = on;
            }
            shown.Items.Add(new Separator());
            Add(shown, "待办", () => SetTodoShown(App.Config.TodoPanel.HiddenOnDesktop)).IsChecked = !App.Config.TodoPanel.HiddenOnDesktop;
            Add(shown, "通知", () => SetNotifyShown(App.Config.NotifyPanel.HiddenOnDesktop)).IsChecked = !App.Config.NotifyPanel.HiddenOnDesktop;
            menu.Items.Add(shown);
            if (name != App.Config.LaunchInbox) Add(menu, $"删除分组（图标移到“{App.Config.LaunchInbox}”）", () => DesktopFences.DeleteGroup(name));
            menu.Items.Add(new Separator());
            var create = new MenuItem { Header = "新建" };
            Add(create, "文件夹", () => DesktopFences.CreateNew(name, folder: true));
            Add(create, "文本文档", () => DesktopFences.CreateNew(name, folder: false));
            menu.Items.Add(create);
            menu.Items.Add(new Separator());
            if (Clipboard.ContainsFileDropList())
                Add(menu, "粘贴到这个分组", () => DesktopFences.Paste(name)).InputGestureText = "Ctrl+V";
            Add(menu, "全选本组", () => { TakeKeyboard(); SelectAll(p); }).InputGestureText = "Ctrl+A";
            Add(menu, "按类型整理本组", () => { LayoutHistory.Organize(p.Group); App.Config.Save(); DesktopFences.Refresh(); Launchpad.GroupsChanged(); });
            Add(menu, "撤销布局", () => DesktopFences.Undo()).IsEnabled = App.Config.Layout.Count > 0;
            Add(menu, "重做布局", () => DesktopFences.Undo(true)).IsEnabled = App.Config.Layout.CanRedo;
            Add(menu, "刷新", () => DesktopFences.Rescan());
            Add(menu, "重新自动排列所有分组", () =>
            {
                foreach (var g in App.Config.LaunchGroups ?? new()) g.Box = null;
                App.Config.TodoPanel.Box = null;
                App.Config.NotifyPanel.Box = null;
                App.Config.Save();
                DesktopFences.Refresh();
            }).IsEnabled = !App.Config.LayoutLocked;
            Add(menu, "打开桌面文件夹", () => Launchpad.Open(Launchpad.UserDesktop));
            Add(menu, "关闭桌面分组（恢复系统图标）", () => DesktopFences.SetEnabled(false));
            menu.IsOpen = true;
        }

        private void ShowMenu(FrameworkElement target, Fence p, PanelKind kind)
        {
            if (kind == PanelKind.Todo) ShowTodoMenu(target, p);
            else if (kind == PanelKind.Notify) ShowNotifyMenu(target, p);
            else ShowGroupMenu(target, p);
        }

        private void ShowNotifyMenu(FrameworkElement target, Fence p)
        {
            var menu = NewMenu(target);
            Add(menu, p.Group.Collapsed ? "展开" : "折叠到标题栏", () => ToggleCollapsed(p));
            Add(menu, "按应用折叠", () =>
            {
                App.Config.GroupNotifications = !App.Config.GroupNotifications;
                App.Config.Save();
                NotificationFeed.RefreshView();
            }).IsChecked = App.Config.GroupNotifications;
            Add(menu, "显示 Codex 额度", () =>
            {
                App.Config.HideCodexQuota = !App.Config.HideCodexQuota;
                App.Config.Save();
                DesktopFences.Refresh();
            }).IsChecked = !App.Config.HideCodexQuota;
            int count = NotificationFeed.Items.Count;
            Add(menu, count > 0 ? $"清除全部通知（{count} 条）" : "清除全部通知", NotificationFeed.ClearAll).IsEnabled = count > 0;
            Add(menu, "通知设置…", () =>
            {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:notifications") { UseShellExecute = true }); }
                catch { /* settings page missing */ }
            });
            menu.Items.Add(new Separator());
            Add(menu, "在桌面上隐藏通知", () => SetNotifyShown(false));
            menu.IsOpen = true;
        }

        /// <summary>Shows or hides the notifications widget.</summary>
        internal static void SetNotifyShown(bool shown)
        {
            App.Config.NotifyPanel.HiddenOnDesktop = !shown;
            App.Config.Save();
            DesktopFences.Refresh();
        }

        private void ShowTodoMenu(FrameworkElement target, Fence p)
        {
            var menu = NewMenu(target);
            Add(menu, p.Group.Collapsed ? "展开" : "折叠到标题栏", () => ToggleCollapsed(p));
            Add(menu, "Google 日历设置…", () => SettingsWindow.ShowSettings("Google 日历"));
            if (GoogleAccount.Connected)
                Add(menu, "立即同步", () => _ = GoogleAgenda.Refresh()).IsEnabled = !GoogleAgenda.Busy;
            int finished = TodoStore.Finished.Count();
            var clear = Add(menu, finished > 0 ? $"清除本地已完成（{finished} 项）" : "清除本地已完成", TodoStore.ClearFinished);
            clear.IsEnabled = finished > 0;
            menu.Items.Add(new Separator());
            Add(menu, "在桌面上隐藏待办", () => SetTodoShown(false));
            menu.IsOpen = true;
        }

        /// <summary>Shows or hides the to-do widget (the items are kept).</summary>
        internal static void SetTodoShown(bool shown)
        {
            App.Config.TodoPanel.HiddenOnDesktop = !shown;
            App.Config.Save();
            DesktopFences.Refresh();
        }

        private void ShowItemMenu(FrameworkElement target, DesktopItem[] items)
        {
            if (items.Length == 0) return;
            var menu = NewMenu(target);
            var paths = UniquePaths(items);
            string path = paths[0];
            bool single = items.Length == 1;
            if (single)
            {
                var open = Add(menu, "打开", () => Launchpad.Open(path));
                open.FontFamily = (FontFamily)Application.Current.FindResource("UiFontMedium");
                open.InputGestureText = "Enter";
                if (SideBar.PinMenuItem(path) is { } pin) menu.Items.Add(pin);
                if (!LaunchSearch.IsShellItem(path))
                {
                    Add(menu, "打开文件位置", () => Launchpad.RevealInFileManager(path));
                    Add(menu, "以管理员身份运行", () =>
                    {
                        try { AppLauncher.Open(path, elevate: true); }
                        catch { /* UAC declined */ }
                    });
                }
            }
            else menu.Items.Add(new MenuItem { Header = $"已选中 {items.Length} 项", IsEnabled = false });
            menu.Items.Add(new Separator());
            bool files = paths.All(Launchpad.IsFile);
            if (files)
            {
                Add(menu, "复制", () => Launchpad.CopyFiles(paths, cut: false)).InputGestureText = "Ctrl+C";
                Add(menu, "剪切", () => Launchpad.CopyFiles(paths, cut: true)).InputGestureText = "Ctrl+X";
            }
            Add(menu, "复制文件地址", () => Launchpad.CopyPaths(paths)).InputGestureText = "Ctrl+Shift+C";
            menu.Items.Add(new Separator());
            var move = new MenuItem { Header = "移动到分组" };
            foreach (var g in App.Config.LaunchGroups!)
            {
                var name = g.Name;
                var mi = Add(move, name, () => DesktopFences.MoveItems(items, name));
                mi.IsChecked = items.All(i => i.Group == g);
                mi.IsEnabled = !mi.IsChecked;
            }
            move.Items.Add(new Separator());
            Add(move, "新建分组…", () => { if (DesktopFences.NewGroup() is { } name) DesktopFences.MoveItems(items, name); });
            menu.Items.Add(move);
            if (single) Add(menu, "重命名…", () => DesktopFences.RenameItem(path)).InputGestureText = "F2";
            if (DesktopFences.CanRemove(items))
            {
                menu.Items.Add(new Separator());
                int count = paths.Count(DesktopFences.OnDesktop);
                string label = count == paths.Length ? "移到回收站" : count == 0 ? "从分组中移除"
                    : $"回收 {count} 项，其余仅从分组移除";
                Add(menu, label, () => DesktopFences.RecycleItems(items)).InputGestureText = "Delete";
                if (single && files && count == 1)
                    Add(menu, "彻底删除…", () => DesktopFences.DeletePermanently(path)).InputGestureText = "Shift+Delete";
            }
            menu.IsOpen = true;
        }

        internal void OnOutsideClick()
        {
            if (_menu != null) _menu.IsOpen = false;
            ClearSelection();
            foreach (var p in _panels.Values) p.Todo?.OnOutsideClick();
        }

        #endregion
    }
}
