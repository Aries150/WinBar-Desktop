using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace WinBar
{
    // One non-activating notice per outage. Dismissing it leaves the retry action in the widget.
    internal static class GoogleSyncNotice
    {
        private static Window? _window;
        private static bool _dismissed;

        public static void Reset()
        {
            _window?.Close();
            _dismissed = false;
        }

        public static void Show(string error)
        {
            if (TodoReminder.Quiet || _window != null || _dismissed) return;
            var area = SystemParameters.WorkArea;
            Brush Color(string key) => (Brush)Application.Current.FindResource(key);
            var window = new Window
            {
                Title = "WinBar Google 同步", WindowStyle = WindowStyle.None, ShowActivated = false,
                AllowsTransparency = true, Background = Brushes.Transparent, ShowInTaskbar = false,
                ResizeMode = ResizeMode.NoResize, Topmost = true, SizeToContent = SizeToContent.Height,
                FontFamily = (FontFamily)Application.Current.FindResource("UiFont"),
                Width = 328, Left = area.Right - 346
            };
            // Keep the top-right corner free for the midday to-do reminder.
            window.SizeChanged += (_, _) => window.Top = Math.Max(area.Top, area.Bottom - window.ActualHeight - 18);
            window.SourceInitialized += (_, _) => Native.MakeNoActivate(new WindowInteropHelper(window).Handle);
            var style = (Style)Application.Current.FindResource("BarButton");
            var close = new Button { Content = "×", ToolTip = "关闭提示", Foreground = Color("FgDim"),
                Style = style, Width = 24, Height = 24, FontSize = 17, Padding = new Thickness(0) };
            close.Click += (_, _) => window.Close();
            DockPanel.SetDock(close, Dock.Right);
            var detail = new TextBlock { Text = error, TextWrapping = TextWrapping.Wrap, Foreground = Color("Fg"),
                FontSize = 13, Margin = new Thickness(0, 4, 4, 10) };
            var settings = new Button { Content = "账号设置", Style = style, Height = 28 };
            settings.Click += (_, _) => { window.Close(); SettingsWindow.ShowSettings("Google 日历"); };
            var retry = new Button { Content = "重新连接", Style = style, Height = 28, MinWidth = 84,
                Foreground = Color("Accent"), Background = Color("SelectedBg"), Margin = new Thickness(6, 0, 0, 0) };
            retry.Click += (_, _) => _ = GoogleAgenda.Refresh();
            var body = new StackPanel();
            body.Children.Add(new DockPanel { Children = { close, new TextBlock {
                Text = "Google 同步未完成", Foreground = Color("Fg"), FontSize = 14,
                FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center } } });
            body.Children.Add(detail);
            body.Children.Add(new StackPanel { Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right, Children = { settings, retry } });
            window.Content = new Border { Background = Color("PopupBg"), BorderBrush = Color("PopupEdge"),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(16),
                Padding = new Thickness(16, 10, 12, 12), Child = body };

            var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
            timeout.Tick += (_, _) => { if (!window.IsMouseOver) window.Close(); };
            void Update()
            {
                timeout.Stop();
                retry.IsEnabled = !GoogleAgenda.Busy;
                retry.Content = GoogleAgenda.Busy ? "连接中…" : "重新连接";
                if (GoogleAgenda.Error is { } message) detail.Text = message;
                if (!GoogleAgenda.Busy) timeout.Start();
            }
            window.Closed += (_, _) =>
            {
                GoogleAgenda.Changed -= Update;
                timeout.Stop();
                _window = null;
                _dismissed = true;
            };
            window.Show();
            _window = window;
            GoogleAgenda.Changed += Update;
            Update();
        }
    }
}
