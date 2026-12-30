using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Windows.Devices.WiFi;
using static WinBar.RadioPanelStyle;

namespace WinBar;

// One view for the bar, the control center and the launcher. Only a visible panel scans.
internal sealed class WiFiPanel : StackPanel
{
    private readonly Func<bool, Task<WiFi.Snapshot>> _read;
    private readonly Func<WiFi.Network, Task<WiFiConnectionStatus>> _connect;
    private readonly ToggleButton _power;
    private readonly Button _back, _refresh, _settings;
    private readonly TextBlock _state, _section;
    private readonly StackPanel _current = new(), _rows = new();
    private readonly ScrollViewer _scroll;
    private bool _loading, _changing, _pending, _rescan;
    private int _session;
    private string? _notice;
    private WiFi.Snapshot? _shown;
    internal event Action? Back;
    internal event Action? LinkChanged;
    internal event Action<string>? OpenSystem;

    internal bool ShowBack
    {
        get => _back.Visibility == Visibility.Visible;
        set => _back.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
    }

    public WiFiPanel() : this(WiFi.ReadAsync, WiFi.ConnectAsync) { }

    internal WiFiPanel(Func<bool, Task<WiFi.Snapshot>> read, Func<WiFi.Network, Task<WiFiConnectionStatus>> connect)
    {
        _read = read;
        _connect = connect;
        ApplyPanelStyle(this);
        _back = IconButton("\uE76B", "返回控制中心");
        _back.Margin = new Thickness(-4, 0, 6, 0);
        _back.Click += (_, _) => Back?.Invoke();
        ShowBack = false;
        _power = new ToggleButton { Style = Res<Style>("Switch"), Cursor = Cursors.Hand,
            ToolTip = "打开或关闭 Wi-Fi", VerticalAlignment = VerticalAlignment.Center, IsEnabled = false };
        AutomationProperties.SetName(_power, "Wi-Fi");
        _power.Click += async (_, _) => await ChangeAsync(null);
        _state = Text("正在读取…", 12, dim: true);
        _state.Margin = new Thickness(0, 2, 8, 0);
        Children.Add(Row(_back, new StackPanel { Children = { Text("Wi-Fi", 17, strong: true), _state } }, _power));
        Children.Add(Hairline(12, 8));
        Children.Add(_current);
        _section = Text("附近的网络", 12, dim: true);
        _section.TextWrapping = TextWrapping.Wrap;
        _refresh = IconButton("\uE72C", "重新扫描");
        _refresh.Click += async (_, _) => { _notice = null; await LoadAsync(true); };
        var section = new DockPanel { Margin = new Thickness(0, 0, -4, 2) };
        DockPanel.SetDock(_refresh, Dock.Right);
        section.Children.Add(_refresh);
        section.Children.Add(_section);
        Children.Add(section);
        _rows.Margin = new Thickness(8, 0, 4, 0);
        _scroll = new ScrollViewer
        {
            MaxHeight = 310, Margin = new Thickness(-8, 0, -12, 0),
            VerticalScrollBarVisibility = ScrollBarVisibility.Visible, Content = _rows
        };
        Children.Add(_scroll);
        Children.Add(Hairline(8, 10));
        var system = new Button { Style = LinkStyle, Content = "系统网络列表…", ToolTip = "输入新密码或连接隐藏网络" };
        system.Click += (_, _) => OpenSystem?.Invoke("ms-availablenetworks:");
        _settings = new Button { Style = LinkStyle, Content = "Wi-Fi 设置…" };
        _settings.Click += (_, _) => OpenSystem?.Invoke(_shown?.Status == WiFi.State.Denied
            ? "ms-settings:privacy-location" : "ms-settings:network-wifi");
        Children.Add(Row(system, null, _settings));

        IsVisibleChanged += (_, _) =>
        {
            _session++;
            _notice = null;
            if (IsVisible)
            {
                WiFi.Changed += OnNetworksChanged;
                _scroll.ScrollToTop();
                _ = LoadAsync(true);
            }
            else
            {
                WiFi.Changed -= OnNetworksChanged;
                _pending = _rescan = false;
                _shown = null;
                _state.Text = "正在读取…";
                _state.ToolTip = null;
                _section.Text = "附近的网络";
                _current.Children.Clear();
                _rows.Children.Clear();
                _power.IsEnabled = false;
            }
        };
    }

    private static Button IconButton(string glyph, string name)
    {
        var button = new Button { Style = Res<Style>("BarButton"), Content = Glyph(glyph, 12),
            Padding = new Thickness(5), ToolTip = name, Cursor = Cursors.Hand };
        AutomationProperties.SetName(button, name);
        return button;
    }

    private void OnNetworksChanged() => Dispatcher.BeginInvoke(NetworkChanged);

    internal void NetworkChanged()
    {
        if (!IsVisible) return;
        if (!_changing) _notice = null;
        _ = LoadAsync(false);
    }

    // WinRT can report the scan while it is still completing. Coalesce those notifications.
    // Leaving the page or choosing a network invalidates the previous result.
    private async Task LoadAsync(bool rescan)
    {
        if (!IsVisible) return;
        _pending = true;
        _rescan |= rescan;
        if (_changing || _loading) return;
        _loading = true;
        try
        {
            while (_pending && IsVisible && !_changing)
            {
                int session = _session;
                bool scan = _rescan;
                _pending = _rescan = false;
                _refresh.IsEnabled = false;
                var cached = await _read(false);
                if (session != _session) continue;
                scan &= cached.Status == WiFi.State.Ready;
                Render(cached, scan);
                if (!scan) continue;
                var fresh = await _read(true);
                if (session == _session) Render(fresh);
            }
        }
        finally
        {
            _loading = false;
            _refresh.IsEnabled = !_changing;
        }
    }

    internal void Render(WiFi.Snapshot data, bool scanning = false)
    {
        _power.IsChecked = data.Status is WiFi.State.Ready or WiFi.State.Denied or WiFi.State.ScanFailed;
        _power.IsEnabled = !_changing && data.Status != WiFi.State.Unavailable;
        _refresh.Visibility = data.Status == WiFi.State.Off ? Visibility.Collapsed : Visibility.Visible;
        _refresh.Opacity = scanning ? 0.4 : 1;
        _settings.Content = data.Status == WiFi.State.Denied ? "位置权限…" : "Wi-Fi 设置…";
        var connected = data.Networks.FirstOrDefault(n => n.Connected);
        _state.Text = _notice ?? data.Status switch
        {
            WiFi.State.Unavailable => "Wi-Fi 暂不可用",
            WiFi.State.Denied => "无法读取附近的网络",
            WiFi.State.ScanFailed => "扫描未完成",
            WiFi.State.Off => "已关闭",
            _ => connected != null ? "已连接" : "未连接"
        };
        _state.ToolTip = _notice;
        _section.Text = data.Status switch
        {
            WiFi.State.Unavailable => "请检查无线网卡，或打开系统网络列表。",
            WiFi.State.Denied => "请在 Windows 允许位置访问，或直接打开系统网络列表。",
            WiFi.State.ScanFailed => "请重新扫描，或打开系统网络列表。",
            WiFi.State.Off => "打开 Wi-Fi 后可查看附近的网络。",
            _ when scanning => "正在搜索附近的网络…",
            _ when data.Networks.Count == 0 => "附近没有找到网络",
            _ when connected == null => "附近的网络",
            _ when data.Networks.Count == 1 => "没有其他可用网络",
            _ => "其他网络"
        };
        // A refresh with identical rows must not steal a click in progress.
        bool same = _shown != null && _shown.Status == data.Status && _shown.Networks.Count == data.Networks.Count &&
            _shown.Networks.Zip(data.Networks).All(pair => pair.First.Ssid == pair.Second.Ssid &&
                pair.First.Secured == pair.Second.Secured && pair.First.Connected == pair.Second.Connected &&
                pair.First.Bars == pair.Second.Bars);
        _shown = data;
        if (same) return;
        _current.Children.Clear();
        _rows.Children.Clear();
        if (connected != null)
        {
            _current.Children.Add(NetworkRow(connected));
            _current.Children.Add(Hairline(8, 8));
        }
        foreach (var n in data.Networks.Where(n => !n.Connected)) _rows.Children.Add(NetworkRow(n));
    }

    private FrameworkElement NetworkRow(WiFi.Network n)
    {
        var disc = new Grid { Width = 30, Height = 30, Margin = new Thickness(0, 0, 10, 0) };
        disc.Children.Add(new Ellipse { Fill = n.Connected ? (Brush)Resources["Accent"] : Res<Brush>("PinOffBg") });
        var wifi = Glyph(n.Bars switch { >= 4 => "\uE701", 3 => "\uE874", 2 => "\uE873", _ => "\uE872" }, 14);
        if (n.Connected) wifi.Foreground = Res<Brush>("OnAccent");
        disc.Children.Add(wifi);
        var name = Text(n.Ssid, 14, strong: n.Connected);
        name.MaxHeight = 22;
        string security = n.Secured ? "加密" : "开放";
        string info = $"{n.Ssid} · {security} · 信号 {n.Bars}/5";
        if (n.Connected)
        {
            var leave = new Button { Style = LinkStyle, Content = "断开", Margin = new Thickness(8, 0, -4, 0) };
            AutomationProperties.SetName(leave, "断开 " + n.Ssid);
            leave.Click += async (_, _) => await ChangeAsync(n);
            var active = Row(disc, name, leave);
            active.ToolTip = info;
            active.MouseRightButtonUp += async (_, e) => { e.Handled = true; await ChangeAsync(n); };
            return active;
        }
        var status = n.Secured ? Glyph("\uE72E", 12) : Text("开放", 11);
        status.Foreground = Res<Brush>("FgDim");
        var action = Text("连接", 13);
        action.Foreground = (Brush)Resources["Link"];
        action.Visibility = Visibility.Hidden;
        var end = new Grid { Margin = new Thickness(8, 0, 4, 0), Children = { status, action } };
        status.HorizontalAlignment = HorizontalAlignment.Right;
        var button = new Button
        {
            Content = Row(disc, name, end), Style = Res<Style>("BarButton"),
            HorizontalContentAlignment = HorizontalAlignment.Stretch, Cursor = Cursors.Hand,
            Padding = new Thickness(8, 5, 4, 5), Margin = new Thickness(-8, 0, 0, 0),
            ToolTip = info + (n.Secured ? "\n需要新密码时由 Windows 处理" : "")
        };
        AutomationProperties.SetName(button, "连接 " + info);
        button.MouseEnter += (_, _) => { status.Visibility = Visibility.Hidden; action.Visibility = Visibility.Visible; };
        button.MouseLeave += (_, _) => { status.Visibility = Visibility.Visible; action.Visibility = Visibility.Hidden; };
        button.Click += async (_, _) =>
        {
            // A new scan can return different WinRT handles for the very same rows.
            var latest = _shown?.Networks.FirstOrDefault(x => x.Ssid == n.Ssid && x.Secured == n.Secured && !x.Connected);
            if (latest != null) await ChangeAsync(latest);
        };
        return button;
    }

    private async Task ChangeAsync(WiFi.Network? network)
    {
        if (_changing || !IsVisible) return;
        int session = ++_session;
        _changing = true;
        _notice = null;
        _power.IsEnabled = _refresh.IsEnabled = _current.IsEnabled = _rows.IsEnabled = false;
        bool enable = _power.IsChecked == true;
        _state.Text = network == null ? "正在切换…" : (network.Connected ? "正在断开 " : "正在连接 ") + network.Ssid + "…";
        try
        {
            if (network == null)
            {
                bool ok = await WiFi.SetAsync(enable);
                if (ok) await Task.Delay(500);
                else if (session == _session) _notice = "请在 Wi-Fi 设置中切换";
            }
            else if (network.Connected)
            {
                if (WiFi.Disconnect()) await Task.Delay(500);
                else _notice = "断开失败，请重试";
            }
            else
            {
                var result = await _connect(network);
                if (session != _session) return;
                switch (result)
                {
                    case WiFiConnectionStatus.Success: break;
                    case WiFiConnectionStatus.NetworkNotAvailable: _notice = "网络已不在范围内"; break;
                    case WiFiConnectionStatus.Timeout: _notice = "连接超时，请重试"; break;
                    case WiFiConnectionStatus.AccessRevoked: _notice = "无法访问网络，请检查系统权限"; break;
                    default:
                        if (network.Secured) OpenSystem?.Invoke("ms-availablenetworks:");
                        else _notice = "连接失败，请重试";
                        break;
                }
            }
        }
        finally
        {
            _changing = false;
            _current.IsEnabled = _rows.IsEnabled = true;
            LinkChanged?.Invoke();
            if (IsVisible) await LoadAsync(network == null && enable);
        }
    }
}
