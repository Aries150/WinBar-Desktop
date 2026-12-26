using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace WinBar
{
    /// <summary>
    /// The notifications widget's body: Windows' notification centre as a short strip of rows, as many as
    /// fit (two at the default size), newest first. The mouse wheel rolls them a row at a time and
    /// stops at the oldest one; a new notification, or the title bar's button, rolls back
    /// to the top. A click opens the app that sent it, the × removes it (from Windows' notification
    /// centre as well).
    /// </summary>
    internal sealed class NotificationWidget : Grid
    {
        internal const double RowH = 50;
        /// <summary>The panel body's height for two rows.</summary>
        internal const double DefaultBodyH = 2 * RowH + 10;

        private readonly Action<int> _onCount;
        private readonly StackPanel _list = new();
        // A canvas lets the list keep its full height: in a fixed-height panel WPF would cut the list to the
        // panel's box before the roll moves it, and every row past the first screen would come out blank.
        private readonly Canvas _window = new() { ClipToBounds = true, VerticalAlignment = VerticalAlignment.Top };
        private readonly TranslateTransform _shift = new();
        private readonly TextBlock _empty;
        private readonly DispatcherTimer _clock;
        private int _index;

        /// <summary>Told whether the newest notification is in view (the title bar's "newest" button hides then).</summary>
        public event Action<bool>? AtTopChanged;

        /// <summary>Rolls back to the newest notification.</summary>
        public void ScrollToTop()
        {
            Step(-_index, wrap: false);
        }
        private uint _newest;

        private static Brush Res(string key) => (Brush)Application.Current.FindResource(key);
        private static FontFamily Font(string key) => (FontFamily)Application.Current.FindResource(key);

        /// <param name="onCount">Told the number of notifications (for the title).</param>
        public NotificationWidget(Action<int> onCount)
        {
            _onCount = onCount;
            Margin = new Thickness(8, 2, 8, 8);
            ClipToBounds = true;
            Background = Brushes.Transparent;

            _list.RenderTransform = _shift;
            _list.VerticalAlignment = VerticalAlignment.Top;
            _empty = new TextBlock
            {
                Foreground = Res("FgFaint"), FontFamily = Font("UiFont"), FontSize = 12, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(8, 6, 8, 0), VerticalAlignment = VerticalAlignment.Top,
            };
            _window.Children.Add(_list);
            Children.Add(_window);
            Children.Add(_empty);

            _clock = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
            _clock.Tick += (s, e) =>
            {
                foreach (var (label, stamp) in _timestamps)
                {
                    string value = Ago(stamp);
                    if (label.Text != value) label.Text = value;
                }
            };

            PreviewMouseWheel += (s, e) => { e.Handled = true; Step(e.Delta > 0 ? -1 : +1, wrap: false); };
            SizeChanged += (s, e) => { _window.Height = Visible * RowH; _list.Width = ActualWidth; Step(0, wrap: false); };

            Loaded += (s, e) =>
            {
                NotificationFeed.Subscribe(OnFeed);
                _clock.Start();
                Rebuild();
            };
            Unloaded += (s, e) =>
            {
                NotificationFeed.Unsubscribe(OnFeed);
                _clock.Stop();
                _list.Children.Clear();
                _timestamps.Clear();
                _expanded.Clear();
                _newest = 0;
            };
        }

        private void OnFeed()
        {
            var items = NotificationFeed.Items;
            uint newest = items.Count > 0 ? items[0].Id : 0;
            bool arrived = newest != 0 && newest != _newest && _newest != 0;
            _newest = newest;
            Rebuild();
            if (arrived)
            {
                // Something new: back to the top, with a short glow on the first row.
                _index = 0;
                Step(0, wrap: false);
                if (_list.Children.Count > 0 && _list.Children[0] is Border first)
                {
                    var glow = new SolidColorBrush(((SolidColorBrush)Res("Accent")).Color) { Opacity = 0 };
                    first.Background = glow;
                    var a = new DoubleAnimation(0, 0.28, TimeSpan.FromMilliseconds(260)) { AutoReverse = true, RepeatBehavior = new RepeatBehavior(2) };
                    a.Completed += (s, e) => first.Background = first.IsMouseOver ? Res("Hover") : Brushes.Transparent;
                    glow.BeginAnimation(Brush.OpacityProperty, a);
                }
            }
        }

        // A few pixels of slack: borders and layout rounding leave the body a hair under two whole rows.
        private int Visible => Math.Max(1, (int)Math.Floor((ActualHeight + 12) / RowH));

        /// <summary>Rolls by <paramref name="by"/> rows (0 just re-clamps); past the end goes back to the top when wrapping.</summary>
        private void Step(int by, bool wrap)
        {
            int last = Math.Max(0, _list.Children.Count - Visible);
            int to = _index + by;
            if (to > last) to = wrap ? 0 : last;
            if (to < 0) to = 0;
            if (to == _index && by != 0 && !wrap) return;
            bool wasTop = _index == 0;
            _index = to;
            if (wasTop != (_index == 0)) AtTopChanged?.Invoke(_index == 0);
            _shift.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(-_index * RowH, TimeSpan.FromMilliseconds(to == 0 && by > 0 ? 420 : 320)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut } });
        }

        private readonly HashSet<string> _expanded = new(StringComparer.OrdinalIgnoreCase);

        private readonly List<(TextBlock Label, DateTimeOffset Stamp)> _timestamps = new();

        private void Rebuild()
        {
            _list.Children.Clear();
            _timestamps.Clear();
            var items = NotificationFeed.Items;
            if (!App.Config.GroupNotifications)
            {
                _expanded.Clear();
                foreach (var item in items) _list.Children.Add(Row(item));
            }
            else
            {
                var groups = items.GroupBy(i => string.IsNullOrEmpty(i.Aumid) ? i.App : i.Aumid, StringComparer.OrdinalIgnoreCase).ToArray();
                _expanded.IntersectWith(groups.Select(g => g.Key));
                foreach (var group in groups)
                {
                    var first = group.First();
                    if (group.Count() == 1) { _list.Children.Add(Row(first)); continue; }
                    bool open = _expanded.Contains(group.Key);
                    var button = new Button
                    {
                        Style = (Style)Application.Current.FindResource("BarButton"),
                        HorizontalContentAlignment = HorizontalAlignment.Left, Height = RowH,
                        Content = new StackPanel { Orientation = Orientation.Horizontal, Children =
                        {
                            AppIcon(first), new TextBlock { Text = $"{first.App}  ·  {group.Count()} 条  {(open ? "收起" : "展开")}",
                                Foreground = Res("Fg"), VerticalAlignment = VerticalAlignment.Center, FontSize = 12 }
                        }}
                    };
                    button.Click += (_, _) =>
                    {
                        if (!_expanded.Add(group.Key)) _expanded.Remove(group.Key);
                        Rebuild();
                    };
                    _list.Children.Add(button);
                    if (open) foreach (var item in group) _list.Children.Add(Row(item));
                }
            }
            _empty.Text = NotificationFeed.Status switch
            {
                NotificationFeed.State.Starting => "正在读取通知…",
                NotificationFeed.State.Denied => "Windows 不允许读取通知。点这里打开设置，在“通知访问权限”里允许应用访问通知。",
                NotificationFeed.State.Unavailable => "暂时读不到通知中心。",
                _ => items.Count == 0 ? "没有通知" : "",
            };
            _empty.Visibility = _empty.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            _empty.Cursor = NotificationFeed.Status == NotificationFeed.State.Denied ? Cursors.Hand : null;
            _empty.MouseLeftButtonUp -= OpenSettings;
            if (NotificationFeed.Status == NotificationFeed.State.Denied) _empty.MouseLeftButtonUp += OpenSettings;
            Step(0, wrap: false);
            _onCount(items.Count);
        }

        private static void OpenSettings(object sender, MouseButtonEventArgs e)
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:privacy-notifications") { UseShellExecute = true }); }
            catch { /* settings page missing */ }
        }

        internal static FrameworkElement AppIcon(NotificationFeed.Item item)
        {
            // Keep the text at the same offset for both logos and fallback initials.
            const double size = 30, columnWidth = 38;
            FrameworkElement icon = item.Icon != null
                ? new Image { Source = item.Icon, Stretch = Stretch.Uniform }
                : new Border
                {
                    CornerRadius = new CornerRadius(7), Background = Res("ControlBg"),
                    Child = new TextBlock
                    {
                        Text = item.App.Length > 0 ? item.App[..1] : "·", Foreground = Res("FgDim"), FontFamily = Font("UiFont"), FontWeight = FontWeights.SemiBold, FontSize = 13,
                        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    },
                };
            icon.Width = icon.Height = size;
            icon.VerticalAlignment = VerticalAlignment.Center;
            icon.Margin = new Thickness(0, 0, columnWidth - size, 0);
            icon.SnapsToDevicePixels = true;
            RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
            return icon;
        }

        private FrameworkElement Row(NotificationFeed.Item item)
        {
            var icon = AppIcon(item);
            var title = new TextBlock
            {
                Text = item.Title, Foreground = Res("Fg"), FontFamily = Font("UiFont"), FontWeight = FontWeights.SemiBold, FontSize = 13,
                TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap,
            };
            var time = new TextBlock
            {
                Text = Ago(item.Time), Foreground = Res("FgDim"), FontFamily = Font("UiFont"), FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 1, 0, 0),
            };
            _timestamps.Add((time, item.Time));
            var close = new TextBlock
            {
                Style = (Style)Application.Current.FindResource("Glyph"), Text = "", FontSize = 10, Foreground = Res("FgDim"),
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 1, 0, 0), Cursor = Cursors.Hand,
                Visibility = Visibility.Collapsed, ToolTip = "删除这条通知",
            };
            var top = new Grid { ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition { Width = GridLength.Auto } } };
            Grid.SetColumn(time, 1);
            Grid.SetColumn(close, 2);
            top.Children.Add(title);
            top.Children.Add(time);
            top.Children.Add(close);

            var body = new TextBlock
            {
                Text = item.Body.Length > 0 ? item.Body : item.Title != item.App ? item.App : "", Foreground = Res("FgDim"), FontFamily = Font("UiFont"), FontSize = 12,
                TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap, Margin = new Thickness(0, 1, 0, 0),
            };
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { top, body } };

            var grid = new Grid { ColumnDefinitions = { new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition() } };
            Grid.SetColumn(text, 1);
            grid.Children.Add(icon);
            grid.Children.Add(text);

            var row = new Border
            {
                Height = RowH, Padding = new Thickness(8, 0, 8, 0), CornerRadius = new CornerRadius(12), Background = Brushes.Transparent,
                Child = grid, Cursor = Cursors.Hand,
            };
            if (body.Text.Length == 0) body.Visibility = Visibility.Collapsed;
            // The whole text, only when the row cuts it short; below the row, so it never covers the next one.
            if (item.Body.Length > 24 || item.Title.Length > 18)
            {
                row.ToolTip = new TextBlock { Text = item.Body.Length > 0 ? $"{item.Title}\n{item.Body}" : item.Title, TextWrapping = TextWrapping.Wrap, MaxWidth = 320 };
                ToolTipService.SetInitialShowDelay(row, 900);
                ToolTipService.SetPlacement(row, System.Windows.Controls.Primitives.PlacementMode.Bottom);
            }
            row.MouseEnter += (s, e) => { row.Background = Res("Hover"); close.Visibility = Visibility.Visible; time.Visibility = Visibility.Collapsed; };
            row.MouseLeave += (s, e) => { row.Background = Brushes.Transparent; close.Visibility = Visibility.Collapsed; time.Visibility = Visibility.Visible; };
            close.RenderTransformOrigin = new Point(0.5, 0.5);
            close.RenderTransform = new ScaleTransform(1, 1);
            close.MouseLeftButtonDown += (s, e) => { e.Handled = true; close.RenderTransform = new ScaleTransform(0.95, 0.95); };
            close.MouseLeave += (s, e) => close.RenderTransform = new ScaleTransform(1, 1);
            close.MouseLeftButtonUp += (s, e) =>
            {
                e.Handled = true;
                var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(180));
                fade.Completed += (s2, e2) => NotificationFeed.Remove(item);
                row.BeginAnimation(OpacityProperty, fade);
            };
            row.MouseLeftButtonUp += (s, e) =>
            {
                if (e.Handled || item.Aumid == null) return;
                e.Handled = true;
                Launchpad.Open(Launchpad.AppsFolder + item.Aumid);
            };
            return row;
        }

        private static string Ago(DateTimeOffset t)
        {
            var d = DateTimeOffset.Now - t;
            if (d.TotalMinutes < 1) return "刚刚";
            if (d.TotalMinutes < 60) return $"{(int)d.TotalMinutes} 分钟前";
            if (d.TotalHours < 24 && t.LocalDateTime.Date == DateTime.Today) return $"{(int)d.TotalHours} 小时前";
            if (t.LocalDateTime.Date == DateTime.Today.AddDays(-1)) return "昨天 " + t.LocalDateTime.ToString("HH:mm");
            return t.LocalDateTime.ToString("M/d HH:mm");
        }
    }
}
