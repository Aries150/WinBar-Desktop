using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using static WinBar.RadioPanelStyle;

namespace WinBar;

// Fixed above the scrolling agenda. Only the clock and meter buttons participate
// in hit testing so the date remains a drag / double-click target on the desktop.
internal sealed class DesktopStatus : Grid
{
    internal const double HeaderHeight = 63;
    private readonly DispatcherTimer _clock = new(DispatcherPriority.Background);
    private readonly SystemStats _stats = new();
    private readonly NetworkHistory _traffic = new();
    private readonly TextBlock _day = Text("", 16, true), _weekday = Text("", 12, dim: true), _time = Text("", 18, true);
    private readonly TextBlock _cpu = Text("—", 12, true), _memory = Text("—", 12, true);
    private readonly TextBlock _down = Text("—", 12, true), _up = Text("—", 12, true);
    private readonly Button _calendar, _resources, _network;
    private readonly Grid _meters = new();
    private bool _expanded = true, _sampling, _readingOwners;
    private long _ownersDue, _closedAt;
    private int _generation;
    private DateTime _minute;

    internal NetworkPanel NetPanel { get; } = new();
    internal Popup NetPopup { get; }
    private static bool Private => TodoReminder.Locked || App.Config.PresentationPrivacy || App.Exiting;

    internal DesktopStatus()
    {
        Name = "AgendaStatus";
        Height = HeaderHeight;
        VerticalAlignment = VerticalAlignment.Top;
        RowDefinitions.Add(new() { Height = new GridLength(32) });
        RowDefinitions.Add(new());
        _day.FontWeight = _time.FontWeight = FontWeights.SemiBold;
        _weekday.Margin = new Thickness(8, 1, 0, 0);
        var date = new StackPanel
        {
            IsHitTestVisible = false, Orientation = Orientation.Horizontal, Margin = new Thickness(16, 6, 0, 0),
            Children = { _day, _weekday }
        };
        _calendar = ActionButton("CalendarButton", "打开日历和通知", _time, () => Native.SendKeys(0x5B, (byte)'N'));
        _calendar.HorizontalAlignment = HorizontalAlignment.Right;
        _calendar.Margin = new Thickness(0, 5, 10, 0);
        _calendar.Padding = new Thickness(6, 0, 6, 0);
        Children.Add(_calendar);
        SetZIndex(_calendar, 1);
        Children.Add(date);

        _resources = ActionButton("ResourcesButton", "打开任务管理器",
            Pair("CPU", _cpu, "内存", _memory), () => Run("taskmgr.exe"));
        _network = ActionButton("TrafficButton", "查看网速详情", Pair("↓", _down, "↑", _up), ToggleNetwork);
        _meters.ColumnDefinitions.Add(new() { Width = new GridLength(46, GridUnitType.Star) });
        _meters.ColumnDefinitions.Add(new() { Width = new GridLength(54, GridUnitType.Star) });
        _meters.Margin = new Thickness(9, 1, 9, 5);
        _meters.Children.Add(_resources);
        _meters.Children.Add(_network);
        SetColumn(_network, 1);
        _meters.Children.Add(new Border { HorizontalAlignment = HorizontalAlignment.Right, Width = 1, Height = 11,
            Background = Res<Brush>("Stroke"), IsHitTestVisible = false });
        var rule = Hairline(0, 0);
        rule.VerticalAlignment = VerticalAlignment.Bottom;
        rule.Margin = new Thickness(15, 0, 15, 2);
        SetRow(_meters, 1);
        SetRow(rule, 1);
        Children.Add(_meters);
        Children.Add(rule);

        NetPopup = new Popup
        {
            PlacementTarget = this, Placement = PlacementMode.Left, AllowsTransparency = true, StaysOpen = false,
            Child = new Border
            {
                Background = Res<Brush>("PopupBg"), CornerRadius = new CornerRadius(18),
                BorderBrush = Res<Brush>("PopupEdge"), BorderThickness = new Thickness(0.75),
                Padding = new Thickness(17, 12, 17, 16), Margin = new Thickness(12, 0, 12, 12),
                Effect = Res<DropShadowEffect>("PopupShadow"), Child = NetPanel
            }
        };
        Motion.Attach(NetPopup);
        NetPanel.Monitor += () => { NetPopup.IsOpen = false; Run("resmon.exe"); };
        NetPopup.Closed += (_, _) => { _closedAt = Environment.TickCount64; NetPanel.Owners(null, Private); };
        _clock.Tick += (_, _) => Tick();
        Loaded += (_, _) => Sync();
        Unloaded += (_, _) => Stop();
        IsVisibleChanged += (_, _) => Sync();
        SizeChanged += (_, _) =>
        {
            bool narrow = ActualWidth < 243;
            _weekday.FontSize = narrow ? 10.5 : 12;
            _weekday.Margin = new Thickness(narrow ? 4 : 8, 1, 0, 0);
            _time.FontSize = narrow ? 15 : 18;
            _day.FontSize = narrow ? 13 : 16;
            date.Margin = new Thickness(narrow ? 11 : 16, 6, 0, 0);
            _calendar.Margin = new Thickness(0, 5, narrow ? 5 : 10, 0);
            _meters.Margin = new Thickness(narrow ? 4 : 9, 1, narrow ? 4 : 9, 5);
            foreach (Button btn in new[] { _resources, _network })
                foreach (Viewbox box in ((UniformGrid)btn.Content).Children)
                {
                    var stack = (StackPanel)box.Child;
                    stack.Orientation = narrow ? Orientation.Vertical : Orientation.Horizontal;
                    var label = (TextBlock)stack.Children[0];
                    label.FontSize = narrow ? 10 : label.Text.Length > 1 ? 11.5 : 14;
                    label.HorizontalAlignment = HorizontalAlignment.Center;
                    label.Margin = new Thickness(0, 0, narrow ? 0 : 4, 0);
                }
        };
        ShowClock(DateTime.Now);
    }

    private static Button ActionButton(string name, string tip, UIElement child, Action click)
    {
        var button = new Button
        {
            Name = name, Style = Res<Style>("BarButton"), Cursor = Cursors.Hand, ToolTip = tip,
            Content = child, Padding = new Thickness(3, 0, 3, 0),
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetName(button, tip);
        button.Click += (_, _) => { if (!Private) click(); };
        return button;
    }

    private static UniformGrid Pair(string first, TextBlock one, string second, TextBlock two)
    {
        static Viewbox Cell(string label, TextBlock value)
        {
            var caption = Text(label, label.Length > 1 ? 11.5 : 14, dim: true);
            caption.Margin = new Thickness(0, 0, 4, 0);
            return new Viewbox
            {
                StretchDirection = StretchDirection.DownOnly,
                Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { caption, value } }
            };
        }
        return new UniformGrid { Columns = 2, Children = { Cell(first, one), Cell(second, two) } };
    }

    private static void Run(string tool)
    {
        try { Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, tool)) { UseShellExecute = true }); }
        catch (Exception e) { Config.Log("Desktop meter: " + e.GetType().Name); }
    }

    internal void ShowClock(DateTime instant)
    {
        var minute = instant.Date.AddMinutes(instant.Hour * 60 + instant.Minute);
        if (minute == _minute) return;
        _minute = minute;
        _day.Text = $"{instant.Month}月{instant.Day}日";
        _weekday.Text = "周" + "日一二三四五六"[(int)instant.DayOfWeek];
        _time.Text = instant.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        AutomationProperties.SetName(_calendar, $"{_day.Text} {_weekday.Text} {_time.Text}，打开日历和通知");
    }

    internal void ShowResources(int cpu, int memory, double used, double total)
    {
        _cpu.Text = $"{cpu}%";
        _memory.Text = $"{memory}%";
        _cpu.Foreground = Res<Brush>(cpu >= 85 ? "Warning" : "Fg");
        _memory.Foreground = Res<Brush>(memory >= 90 ? "Warning" : "Fg");
        _resources.ToolTip = $"CPU {cpu}%\n内存 {used:0.0} / {total:0.0} GB（{memory}%）\n点击打开任务管理器";
        AutomationProperties.SetName(_resources, $"CPU {cpu}%，内存 {memory}%，打开任务管理器");
    }

    internal void ShowTraffic(double down, double up)
    {
        _down.Text = SystemStats.Speed(down);
        _up.Text = SystemStats.Speed(up);
        AutomationProperties.SetName(_network, $"下载 {_down.Text}，上传 {_up.Text}，查看网速详情");
    }

    internal void SetExpanded(bool expanded)
    {
        if (_expanded == expanded) return;
        _expanded = expanded;
        _meters.Visibility = expanded ? Visibility.Visible : Visibility.Hidden;
        Sync();
    }

    private void Stop()
    {
        ++_generation;
        _clock.Stop();
        NetPopup.IsOpen = false;
    }

    private void Sync()
    {
        Stop();
        if (!IsLoaded || !IsVisible || App.Exiting) return;
        Tick();
        _clock.Start();
    }

    private void Tick()
    {
        var now = DateTime.Now;
        ShowClock(now);
        _clock.Interval = _expanded ? TimeSpan.FromSeconds(1) : TimeSpan.FromMilliseconds(60030 - now.Second * 1000 - now.Millisecond);
        if (!_expanded || Private) { NetPopup.IsOpen = false; return; }
        _stats.Sample();
        ShowResources(_stats.Cpu, _stats.Memory, _stats.UsedGb, _stats.TotalGb);
        SampleTraffic();
    }

    private void ToggleNetwork()
    {
        if (NetPopup.IsOpen || Environment.TickCount64 - _closedAt < 180) { NetPopup.IsOpen = false; return; }
        NetPanel.Render(_traffic);
        NetPanel.Owners(null, false);
        NetPopup.IsOpen = true;
        _ownersDue = 0;
        UpdateOwners();
    }

    private async void SampleTraffic()
    {
        if (_sampling) return;
        _sampling = true;
        int generation = _generation;
        try
        {
            var counts = await Task.Run(() => NetworkHistory.Read(NetworkHistory.RecentAdapters()));
            if (Private || _generation != generation || !_expanded) return;
            _traffic.Append(Environment.TickCount64, counts);
            if (_traffic.Latest is not { } latest) return;
            ShowTraffic(latest.Down, latest.Up);
            if (!NetPopup.IsOpen) return;
            NetPanel.Render(_traffic);
            UpdateOwners();
        }
        catch (Exception ex) { Config.Log("Traffic: " + ex.GetType().Name); }
        finally { _sampling = false; }
    }

    private async void UpdateOwners()
    {
        if (_readingOwners || Private || !NetPopup.IsOpen || Environment.TickCount64 < _ownersDue) return;
        _readingOwners = true;
        _ownersDue = Environment.TickCount64 + 3000;
        int generation = _generation;
        try
        {
            var owners = await Task.Run(TcpOwners.Read);
            if (NetPopup.IsOpen && _generation == generation && !Private) NetPanel.Owners(owners, false);
        }
        catch (Exception ex) { Config.Log("Connections: " + ex.GetType().Name); }
        finally { _readingOwners = false; }
    }
}
