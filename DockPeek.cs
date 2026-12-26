using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;

namespace WinBar
{
    /// <summary>
    /// A slim column at the dock's screen edge with the apps marked "侧栏收起时仍显示". It is visible only
    /// while the dock is hidden, so those apps (and their status dots) stay one click away.
    /// </summary>
    internal sealed class DockPeek : Window
    {
        private const double IconSize = 22;
        private const double Cell = 32;
        private readonly StackPanel _panel = new() { Margin = new Thickness(5, 4, 5, 4) };
        private readonly Dictionary<string, (Button Button, Ellipse Dot, Border Indicator, AppEntry Entry)> _items = new();
        private bool _dockShown, _fullScreen;
        private static bool Horizontal => App.Config.Dock == DockSide.Bottom;

        public DockPeek()
        {
            Title = "WinBar Dock Peek";
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            Background = Brushes.Transparent;
            // A fixed width: sized to content, Windows widens the window to its minimum (~135 px),
            // turning the slim column into a wide box. The bottom dock's row sets its width in SetEntries.
            if (Horizontal)
            {
                Height = Cell + 10;
                _panel.Orientation = Orientation.Horizontal;
                _panel.Margin = new Thickness(4, 5, 4, 5);
            }
            else
            {
                Width = Cell + 10;
                SizeToContent = SizeToContent.Height;
            }
            TextOptions.SetTextRenderingMode(this, TextRenderingMode.Grayscale);
            Content = new Border { Background = new SolidColorBrush(Color.FromArgb(0x0A, 0xFF, 0xFF, 0xFF)), Child = _panel };
            SourceInitialized += (s, e) =>
            {
                Native.MakeNoActivate(new WindowInteropHelper(this).Handle);
                Acrylic.Apply(this, Theme.PanelTint, round: true, light: !Theme.Dark);
            };
            SizeChanged += (s, e) => Place();
        }

        public void SetEntries(List<AppEntry> entries, SideBar owner)
        {
            _panel.Children.Clear();
            _items.Clear();
            bool right = App.Config.Dock == DockSide.Right;
            if (Horizontal) Width = entries.Count * (Cell + 2) + 8;
            foreach (var entry in entries)
            {
                var image = new Image { Source = entry.Icon, Width = IconSize, Height = IconSize };
                RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
                var dot = SideBar.StatusDot(7, new Thickness(0, 1, 1, 0));
                var indicator = Horizontal
                    ? new Border
                    {
                        Width = 5, Height = 2, CornerRadius = new CornerRadius(1),
                        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom,
                        Margin = new Thickness(0, 0, 0, -3),
                    }
                    : new Border
                    {
                        Width = 2, Height = 5, CornerRadius = new CornerRadius(1), VerticalAlignment = VerticalAlignment.Center,
                        HorizontalAlignment = right ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                        Margin = right ? new Thickness(0, 0, -3, 0) : new Thickness(-3, 0, 0, 0),
                    };
                var grid = new Grid { Width = Cell, Height = Cell, Children = { image, indicator, dot } };
                var btn = new Button
                {
                    Style = (Style)FindResource("BarButton"), Padding = new Thickness(0), Margin = Horizontal ? new Thickness(1, 0, 1, 0) : new Thickness(0, 1, 0, 1),
                    Content = grid, ToolTip = entry.Name,
                };
                btn.Click += (s, e) => owner.Activate(entry, btn);
                btn.MouseRightButtonUp += (s, e) => { owner.ShowAppMenu(entry, btn); e.Handled = true; };
                _panel.Children.Add(btn);
                _items[entry.Key] = (btn, dot, indicator, entry);
            }
            UpdateActive();
            UpdateVisibility();
        }

        public void Paint(AppEntry entry, SideBar.Status status)
        {
            if (_items.TryGetValue(entry.Key, out var item)) SideBar.Paint(item.Dot, status);
        }

        public void UpdateActive()
        {
            foreach (var (_, dot, indicator, entry) in _items.Values)
            {
                bool running = entry.Windows.Count > 0, active = entry.Windows.Any(w => w.Handle == App.LastForeground);
                indicator.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
                if (Horizontal) indicator.Width = active ? 12 : 5;
                else indicator.Height = active ? 12 : 5;
                indicator.Background = (Brush)FindResource(active ? "Accent" : "FgDim");
            }
        }

        /// <summary>Shown only while the dock is hidden and no full-screen app is running.</summary>
        public void SetDockState(bool dockShown, bool fullScreen)
        {
            _dockShown = dockShown;
            _fullScreen = fullScreen;
            UpdateVisibility();
        }

        private void UpdateVisibility()
        {
            bool show = _items.Count > 0 && !_dockShown && !_fullScreen;
            if (show && !IsVisible) { Show(); Place(); }
            else if (!show && IsVisible) Hide();
        }

        private void Place()
        {
            var area = SystemParameters.WorkArea;
            if (Horizontal)
            {
                Left = area.Left + Math.Max(0, (area.Width - ActualWidth) / 2);
                Top = SystemParameters.PrimaryScreenHeight - ActualHeight - 4;
                return;
            }
            Left = App.Config.Dock == DockSide.Right ? SystemParameters.PrimaryScreenWidth - ActualWidth - 4 : 4;
            Top = area.Top + Math.Max(0, (area.Height - ActualHeight) / 2);
        }
    }
}
