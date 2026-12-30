using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace WinBar
{
    // Tasks exposes a calendar day only. Use local wall time, independent of the widget's visible range.
    internal static class TodoReminder
    {
        private static readonly DispatcherTimer Timer = new() { Interval = TimeSpan.FromSeconds(15) };
        private static readonly string FilePath = Path.Combine(Config.Dir, "todo-reminders.txt");
        private static readonly HashSet<string> Sent = new();
        private static DateOnly _day;
        private static Window? _banner;
        private static volatile bool _locked;
        internal static bool Locked => _locked;
        internal static bool Quiet => _locked || App.Config.Quiet || App.Config.PresentationPrivacy ||
            (App.Config.QuietGames && Hotkeys.PausedFor != null);
        internal static void Silence()
        {
            _banner?.Close();
            GoogleSyncNotice.Reset();
        }

        public static void Start()
        {
            SystemEvents.SessionSwitch += OnSessionSwitch;
            Timer.Tick += Tick;
            Timer.Start();
            Check();
        }

        public static void Stop()
        {
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            Timer.Stop();
            Timer.Tick -= Tick;
            _banner?.Close();
        }

        private static void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            if (e.Reason == SessionSwitchReason.SessionLock)
            {
                _locked = true;
                Application.Current?.Dispatcher.BeginInvoke(() =>
                {
                    if (App.Exiting) return;
                    ((App)Application.Current).PausePointer(true);
                    Silence();
                    ClipboardHistory.CancelCapture();
                    if (App.Config.ClearClipboardOnLock) ClipboardHistory.Clear();
                    App.TopBar?.PrivacyChanged();
                });
            }
            if (e.Reason == SessionSwitchReason.SessionUnlock)
            {
                _locked = false;
                Application.Current?.Dispatcher.BeginInvoke(() =>
                {
                    if (App.Exiting) return;
                    ((App)Application.Current).PausePointer(false);
                    App.TopBar?.PrivacyChanged();
                });
            }
        }

        private static void Tick(object? sender, EventArgs e) => Check();

        internal static Dictionary<string, string> Pending(DateTime now, IEnumerable<TodoStore.Item> items,
            HashSet<string> sent)
        {
            var result = new Dictionary<string, string>();
            if (now.Hour < 12) return result;
            var day = DateOnly.FromDateTime(now);
            foreach (var item in items)
            {
                if (item.Done || item.Day != day) continue;
                string key = Key(item, day);
                if (!sent.Contains(key)) result[key] = item.Text;
            }
            return result;
        }

        private static string Key(TodoStore.Item item, DateOnly day)
        {
            string id = item.GoogleId != null ? "google:" + item.GoogleId : "local:" + item.LocalId;
            return day.DayNumber + "-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)));
        }

        internal static void Transfer(TodoStore.Item local, TodoStore.Item remote)
        {
            if (local.Day == _day && Sent.Contains(Key(local, _day)) && Sent.Add(Key(remote, _day)))
                SaveHistory();
        }

        private static void SaveHistory()
        {
            Directory.CreateDirectory(Config.Dir);
            File.WriteAllLines(FilePath + ".tmp", Sent);
            File.Move(FilePath + ".tmp", FilePath, true);
        }

        private static void Check()
        {
            try
            {
                var now = DateTime.Now;
                var day = DateOnly.FromDateTime(now);
                if (_day != day)
                {
                    _banner?.Close();
                    Sent.Clear();
                    _day = day;
                    if (File.Exists(FilePath))
                        Sent.UnionWith(File.ReadLines(FilePath).Where(k => k.StartsWith(day.DayNumber + "-", StringComparison.Ordinal)));
                }
                if (now.Hour < 12 || Quiet) return;
                TodoStore.EnsureLocalIds();
                // Wait for in-flight updates instead of alerting on stale cached tasks.
                var items = GoogleAgenda.Busy ? TodoStore.Open : TodoStore.Open.Concat(GoogleAgenda.Tasks);
                var pending = Pending(now, items, Sent);
                if (pending.Count == 0) return;
                Show(pending.Values.ToArray());
                Sent.UnionWith(pending.Keys);
                SaveHistory();
            }
            catch (Exception ex) { Config.Log("Todo reminder: " + ex.GetType().Name); }
        }

        private static void Show(string[] titles)
        {
            if (_banner?.Tag is string[] previous) titles = previous.Concat(titles).ToArray();
            _banner?.Close();
            var area = SystemParameters.WorkArea;
            Brush Color(string key) => (Brush)Application.Current.FindResource(key);
            var window = new Window
            {
                Title = "WinBar 待办提醒", Tag = titles, WindowStyle = WindowStyle.None, ShowActivated = false,
                AllowsTransparency = true, Background = Brushes.Transparent, ShowInTaskbar = false,
                ResizeMode = ResizeMode.NoResize, Topmost = true, SizeToContent = SizeToContent.Height,
                FontFamily = (FontFamily)Application.Current.FindResource("UiFont"),
                Width = 328, Left = area.Right - 346, Top = area.Top + 48
            };
            window.SourceInitialized += (_, _) => Native.MakeNoActivate(new WindowInteropHelper(window).Handle);
            var close = new Button { Content = "×", ToolTip = "关闭提醒", Foreground = Color("FgDim"),
                Style = (Style)Application.Current.FindResource("BarButton"), Width = 24, Height = 24, FontSize = 17 };
            close.Click += (_, _) => window.Close();
            DockPanel.SetDock(close, Dock.Right);
            var body = new StackPanel();
            body.Children.Add(new DockPanel { Children = { close, new TextBlock {
                Text = $"待办提醒  ·  今天 {titles.Length} 项", FontSize = 13, FontWeight = FontWeights.SemiBold,
                Foreground = Color("Accent"), VerticalAlignment = VerticalAlignment.Center } } });
            foreach (string title in titles.Take(4))
                body.Children.Add(new TextBlock { Text = title, FontSize = 15, Foreground = Color("Fg"),
                    TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 4, 0, 0), ToolTip = title });
            if (titles.Length > 4)
                body.Children.Add(new TextBlock { Text = $"还有 {titles.Length - 4} 项", Foreground = Color("FgDim") });
            window.Content = new Border { Background = Color("PopupBg"), BorderBrush = Color("PopupEdge"),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(16),
                Padding = new Thickness(16, 10, 12, 16), Child = body };
            var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
            timeout.Tick += (_, _) => { if (!window.IsMouseOver) window.Close(); };
            window.Closed += (_, _) => { timeout.Stop(); _banner = null; };
            window.Show();
            _banner = window;
            timeout.Start();
        }
    }
}
