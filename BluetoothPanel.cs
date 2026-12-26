using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Windows.Devices.Enumeration;

namespace WinBar
{
    /// <summary>
    /// Bluetooth at a glance: the switch, the paired devices (click to connect or disconnect) and adding a new one.
    /// Used by the top bar's Bluetooth button and by the control center. Looks follow 资料/Apple/DESIGN.md: one
    /// blue for everything that acts, capsule buttons that shrink to 95 % when pressed, hairlines, no decoration.
    /// </summary>
    public sealed class BluetoothPanel : StackPanel
    {
        private readonly ToggleButton _switch;
        private readonly Button _back, _add;
        private readonly TextBlock _state, _nearbyState;
        private readonly StackPanel _devices = new(), _nearby = new(), _nearbySection = new(), _pin = new();
        private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromSeconds(3) };
        private readonly DispatcherTimer _searchEnd = new() { Interval = TimeSpan.FromSeconds(40) };

        private readonly Dictionary<Guid, string> _notes = new();   // "正在连接…" and what went wrong, per device
        private readonly HashSet<Guid> _busy = new();
        private readonly Dictionary<string, (DeviceInformation Info, string? Note)> _found = new();
        private List<Bluetooth.Device> _paired = new();
        private IDisposable? _search;
        private TaskCompletionSource<bool>? _pinAnswer;
        private string _shown = "";
        private bool _loading, _pairing;
        private bool? _on;
        private Guid? _details;
        private FrameworkElement? _detailRow;

        /// <summary>The back arrow (inside the control center) was pressed.</summary>
        public event Action? Back;
        /// <summary>Windows' settings are about to open: the popup around this panel should close.</summary>
        public event Action? Leaving;

        public bool ShowBack
        {
            get => _back.Visibility == Visibility.Visible;
            set => _back.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        }

        public BluetoothPanel()
        {
            // Action Blue for every control in here, the switch included.
            var blue = Frozen(0x00, 0x66, 0xCC);
            Resources["Accent"] = blue;
            Resources["Success"] = blue;
            Resources["Link"] = Theme.Dark ? Frozen(0x29, 0x97, 0xFF) : blue;

            Resources[typeof(ScrollBar)] = SlimScrollBar;

            _switch = new ToggleButton { Style = Res<Style>("Switch"), VerticalAlignment = VerticalAlignment.Center, ToolTip = "打开或关闭蓝牙" };
            _switch.Click += async (s, e) =>
            {
                await Bluetooth.SetAsync(_switch.IsChecked == true);
                await Task.Delay(300);
                await Load();
            };
            _back = new Button
            {
                Style = Res<Style>("BarButton"), Padding = new Thickness(4, 2, 4, 2), Margin = new Thickness(0, 0, 8, 0),
                ToolTip = "返回", Visibility = Visibility.Collapsed, Content = Glyph("", 11),
            };
            _back.Click += (s, e) => Back?.Invoke();
            _state = Text("", 12, dim: true);
            _state.Margin = new Thickness(0, 2, 0, 0);
            Children.Add(Row(_back, new StackPanel { Children = { Text("蓝牙", 17, strong: true), _state } }, _switch));
            Children.Add(Hairline(12, 12));

            _nearbyState = Text("", 12, dim: true);
            _nearbyState.TextWrapping = TextWrapping.Wrap;
            _nearbyState.Margin = new Thickness(0, 0, 0, 4);
            foreach (var part in new UIElement[] { Hairline(8, 12), _nearbyState, _pin, _nearby }) _nearbySection.Children.Add(part);
            _nearbySection.Visibility = Visibility.Collapsed;
            var scroll = new ScrollViewer
            {
                // The scroll bar and the rows' hover plate reach into the panel's own margin, so the text stays aligned.
                MaxHeight = 380, VerticalScrollBarVisibility = ScrollBarVisibility.Visible, Margin = new Thickness(-8, 0, -12, 0),
                Content = new StackPanel { Margin = new Thickness(8, 0, 4, 0), Children = { _devices, _nearbySection } },
            };
            Children.Add(scroll);

            Children.Add(Hairline(8, 12));
            _add = new Button { Style = PrimaryPill, Content = "添加新设备" };
            _add.Click += (s, e) => { if (_search == null) StartSearch(); else StopSearch(hide: true); };
            var settings = new Button { Style = LinkStyle, Content = "蓝牙设置…" };
            settings.Click += (s, e) => OpenSettings();
            Children.Add(Row(_add, null, settings));

            _refresh.Tick += async (s, e) => await Load();
            _searchEnd.Tick += (s, e) => StopSearch(hide: false);
            IsVisibleChanged += async (s, e) =>
            {
                if (IsVisible)
                {
                    Bluetooth.Changed += RadioChanged;
                    scroll.ScrollToTop();
                    foreach (var id in _notes.Keys.Where(id => !_busy.Contains(id)).ToList()) _notes.Remove(id);
                    _refresh.Start();
                    await Load();
                }
                else
                {
                    _details = null;
                    Bluetooth.Changed -= RadioChanged;
                    _refresh.Stop();
                    StopSearch(hide: true);
                }
            };
        }

        private void RadioChanged() => Dispatcher.BeginInvoke(async () => await Load());

        #region Paired devices

        private async Task Load()
        {
            if (_loading) return;
            _loading = true;
            try
            {
                _on = await Bluetooth.IsOnAsync();
                _paired = _on == true ? await Bluetooth.PairedAsync() : new();
            }
            finally { _loading = false; }
            if (_on != true) StopSearch(hide: true);
            _switch.IsEnabled = _on != null;
            _switch.IsChecked = _on == true;
            _add.IsEnabled = _on == true;
            Render();
        }

        private void Render()
        {
            int connected = _paired.Count(d => d.Connected);
            _state.Text = _on == null ? "蓝牙暂不可用" : _on == false ? "已关闭" : connected > 0 ? $"已连接 {connected} 个设备" : "没有连接设备";
            // Rebuilding under the pointer would drop the hover and a press in progress: only when something changed.
            string now = $"{_on}:{_details}:" + string.Join("|", _paired.Select(d =>
                $"{d.Container}{d.Name}{d.ClassicId}{d.LeId}{d.Category}{d.Connected}{d.Battery}{_notes.GetValueOrDefault(d.Container)}{_busy.Contains(d.Container)}" +
                $"{d.CanDisconnectOnLogin}{App.Config.DisconnectAudioOnLogin.Contains(d.Container)}"));
            if (now == _shown) return;
            _shown = now;

            _devices.Children.Clear();
            _detailRow = null;
            if (_on != true)
                _devices.Children.Add(Text(_on == null ? "请检查蓝牙适配器和系统权限，稍后将自动重试" : "打开蓝牙后可以连接耳机、键盘等设备", 12, dim: true));
            else if (_paired.Count == 0)
                _devices.Children.Add(Text("还没有配对过设备", 12, dim: true));
            Section("已连接", _paired.Where(d => d.Connected).ToList());
            Section("我的设备", _paired.Where(d => !d.Connected).ToList());
        }

        private void Section(string title, List<Bluetooth.Device> devices)
        {
            if (devices.Count == 0) return;
            var head = Text(title, 12, dim: true);
            head.Margin = new Thickness(0, _devices.Children.Count > 0 ? 12 : 0, 0, 4);
            _devices.Children.Add(head);
            foreach (var d in devices)
            {
                string? note = _notes.GetValueOrDefault(d.Container) ?? (!d.Connected ? null : d.Battery is int b ? $"电量 {b}%" : "已连接");
                // Windows can only drop audio devices; a mouse or keyboard is switched off on the device.
                string? action = _busy.Contains(d.Container) ? null : !d.Connected ? "连接" : d.IsAudio ? "断开" : null;
                bool enabled = d.CanDisconnectOnLogin && App.Config.DisconnectAudioOnLogin.Contains(d.Container);
                if (enabled && !_notes.ContainsKey(d.Container) && _details != d.Container)
                    note = note == null ? "登录时断开" : note + " · 登录时断开";
                var row = DeviceRow(d.Name, d.Category, d.Connected, note, action, () => Toggle(d));
                if (d.CanDisconnectOnLogin) AddAudioRow(d, row, enabled);
                else _devices.Children.Add(row);
            }
        }

        private void AddAudioRow(Bluetooth.Device d, FrameworkElement row, bool enabled)
        {
            bool expanded = _details == d.Container;
            var icon = Glyph("\uE946", 16);
            icon.Foreground = (Brush)Resources["Link"];
            var info = new Button
            {
                Style = Res<Style>("BarButton"), Content = icon, Padding = new Thickness(0),
                Width = 30, Height = 30, VerticalAlignment = VerticalAlignment.Center, Cursor = Cursors.Hand,
                Background = expanded ? Res<Brush>("SelectedBg") : Brushes.Transparent, ToolTip = $"{d.Name} 的连接设置"
            };
            System.Windows.Automation.AutomationProperties.SetName(info, (string)info.ToolTip);
            info.Click += (_, _) =>
            {
                _details = expanded ? null : d.Container;
                Render();
                if (!expanded) Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => _detailRow?.BringIntoView());
            };
            DockPanel.SetDock(info, Dock.Right);
            _devices.Children.Add(new DockPanel { Children = { info, row } });
            if (!expanded) return;

            var toggle = new ToggleButton
            {
                Style = Res<Style>("Switch"), IsChecked = enabled, Cursor = Cursors.Hand,
                Width = 40, Height = 24, ToolTip = $"{d.Name} · 登录时自动断开"
            };
            System.Windows.Automation.AutomationProperties.SetName(toggle, (string)toggle.ToolTip);
            toggle.Click += (_, _) =>
            {
                if (toggle.IsChecked == true) App.Config.DisconnectAudioOnLogin.Add(d.Container);
                else
                {
                    App.Config.DisconnectAudioOnLogin.Remove(d.Container);
                    BluetoothLogin.Skip(d.Container);
                }
                App.Config.Save();
                Render();
            };
            var hint = Text("WinBar 自启后 30 秒内，若已连接就尝试断开一次。保留配对，可手动重连。", 12, dim: true);
            hint.TextWrapping = TextWrapping.Wrap;
            hint.Margin = new Thickness(0, 4, 0, 0);
            var details = new StackPanel { Children = { Row(Text("登录时自动断开", 13, strong: true), null, toggle), hint } };
            _detailRow = new Border { CornerRadius = new CornerRadius(10), Background = Res<Brush>("ControlBg"),
                Padding = new Thickness(12, 8, 12, 10), Margin = new Thickness(0, 2, 2, 6), Child = details };
            _devices.Children.Add(_detailRow);
        }

        private async void Toggle(Bluetooth.Device d)
        {
            if (!_busy.Add(d.Container)) return;
            BluetoothLogin.Skip(d.Container);
            _notes[d.Container] = d.Connected ? "正在断开…" : "正在连接…";
            Render();
            bool ok = d.Connected ? await Bluetooth.DisconnectAsync(d) : await Bluetooth.ConnectAsync(d);
            _busy.Remove(d.Container);
            if (ok) _notes.Remove(d.Container);
            else _notes[d.Container] = d.Connected ? "没能断开"
                : d.IsAudio ? "没连上，请确认设备已开机并在附近"
                : d.Category.Contains("Phone") ? "请在手机的蓝牙列表里点这台电脑"
                : "没连上，请打开设备或按一下任意键";
            await Load();
            Render();
        }

        #endregion

        #region New devices

        private void StartSearch()
        {
            if (_pairing) return;
            _found.Clear();
            _nearby.Children.Clear();
            _nearbyState.Text = "正在搜索… 请让设备进入配对模式";
            _nearbySection.Visibility = Visibility.Visible;
            _add.Content = "停止搜索";
            try { _search = Bluetooth.Discover(d => Dispatcher.BeginInvoke(() => Found(d))); }
            catch (Exception ex) { Config.Log("Bluetooth search: " + ex.Message); StopSearch(hide: false); return; }
            _searchEnd.Start();
            ShowNearby();
        }

        private void ShowNearby() => Dispatcher.BeginInvoke(() => _nearbySection.BringIntoView(), DispatcherPriority.Background);

        private void StopSearch(bool hide)
        {
            _searchEnd.Stop();
            _search?.Dispose();
            _search = null;
            _add.Content = "添加新设备";
            if (hide)
            {
                _pinAnswer?.TrySetResult(false);
                _nearbySection.Visibility = Visibility.Collapsed;
            }
            else _nearbyState.Text = _found.Count > 0 ? "附近的设备" : "没有找到可配对的设备";
        }

        /// <summary>
        /// One entry per name: a headset shows up over classic Bluetooth and LE (there under several changing
        /// addresses), and classic is the one that carries sound.
        /// </summary>
        private void Found(DeviceInformation d)
        {
            if (_search == null) return;
            string key = d.Name.Trim();
            if (key.StartsWith("LE-", StringComparison.Ordinal)) key = key[3..];   // Sony's name for the LE side
            if (_found.TryGetValue(key, out var known) && (known.Info.Id == d.Id || !d.Id.StartsWith("Bluetooth#", StringComparison.Ordinal))) return;
            bool first = _found.Count == 0;
            _found[key] = (d, null);
            RenderNearby();
            if (first) ShowNearby();
        }

        private void RenderNearby()
        {
            _nearby.Children.Clear();
            foreach (var (key, (info, note)) in _found.OrderBy(f => f.Value.Info.Name, StringComparer.CurrentCultureIgnoreCase))
                _nearby.Children.Add(DeviceRow(info.Name, Bluetooth.CategoryOf(info), false, note, _pairing ? null : "配对", () => Pair(key)));
        }

        private async void Pair(string key)
        {
            if (_pairing || !_found.TryGetValue(key, out var item)) return;
            _pairing = true;
            StopSearch(hide: false);   // searching slows the pairing down
            _add.IsEnabled = false;
            _found[key] = (item.Info, "正在配对…");
            RenderNearby();

            var status = await Bluetooth.PairAsync(item.Info,
                confirmPin: pin => Dispatcher.InvokeAsync(() => AskPin(item.Info.Name, pin)).Task.Unwrap(),
                showPin: pin => Dispatcher.BeginInvoke(() => ShowPin($"在“{item.Info.Name}”上输入这个配对码，然后按回车", pin, ask: false)));

            _pairing = false;
            _pin.Children.Clear();
            if (status is DevicePairingResultStatus.Paired or DevicePairingResultStatus.AlreadyPaired) _found.Remove(key);
            else _found[key] = (item.Info, status switch
            {
                DevicePairingResultStatus.PairingCanceled or DevicePairingResultStatus.RejectedByHandler => "已取消",
                DevicePairingResultStatus.AuthenticationFailure => "配对码不对",
                DevicePairingResultStatus.RequiredHandlerNotRegistered => "需要输入配对码，请到蓝牙设置里添加",
                _ => "没有配对成功，请让设备重新进入配对模式",
            });
            RenderNearby();
            if (_found.Count == 0) _nearbySection.Visibility = Visibility.Collapsed;
            if (IsVisible) await Load();
        }

        private Task<bool> AskPin(string name, string pin)
        {
            if (!IsVisible) return Task.FromResult(false);
            _pinAnswer = new TaskCompletionSource<bool>();
            ShowPin($"“{name}”上显示的是这个配对码吗？", pin, ask: true);
            return _pinAnswer.Task;
        }

        private void ShowPin(string text, string pin, bool ask)
        {
            _pin.Children.Clear();
            var label = Text(text, 12, dim: true);
            label.TextWrapping = TextWrapping.Wrap;
            var code = Text(pin, 28, strong: true);
            code.Margin = new Thickness(0, 4, 0, 8);
            _pin.Children.Add(label);
            _pin.Children.Add(code);
            if (ask)
            {
                var yes = new Button { Style = PrimaryPill, Content = "配对" };
                var no = new Button { Style = SecondaryPill, Content = "取消", Margin = new Thickness(8, 0, 0, 0) };
                yes.Click += (s, e) => { _pin.Children.Clear(); _pinAnswer?.TrySetResult(true); };
                no.Click += (s, e) => { _pin.Children.Clear(); _pinAnswer?.TrySetResult(false); };
                _pin.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8), Children = { yes, no } });
            }
            Dispatcher.BeginInvoke(() => _pin.BringIntoView(), DispatcherPriority.Background);
        }

        #endregion

        private void OpenSettings()
        {
            Leaving?.Invoke();
            try { Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true }); }
            catch (Exception ex) { Config.Log("Bluetooth settings: " + ex.Message); }
        }

        #region Pieces

        private static SolidColorBrush Frozen(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        private static T Res<T>(string key) => (T)Application.Current.FindResource(key);

        private static TextBlock Text(string text, double size, bool strong = false, bool dim = false)
        {
            var t = new TextBlock { Style = Res<Style>(strong ? "LabelStrong" : "Label"), Text = text, FontSize = size, TextTrimming = TextTrimming.CharacterEllipsis };
            if (dim) t.Foreground = Res<Brush>("FgDim");
            return t;
        }

        private static TextBlock Glyph(string text, double size) => new() { Style = Res<Style>("Glyph"), Text = text, FontSize = size };

        private static Border Hairline(double above, double below) =>
            new() { Height = 1, Margin = new Thickness(0, above, 0, below), Background = Res<Brush>("Stroke") };

        private static DockPanel Row(UIElement left, UIElement? middle, UIElement right)
        {
            var row = new DockPanel { LastChildFill = middle != null };
            DockPanel.SetDock(left, Dock.Left);
            DockPanel.SetDock(right, Dock.Right);
            row.Children.Add(left);
            row.Children.Add(right);
            if (middle != null) row.Children.Add(middle);
            return row;
        }

        private FrameworkElement DeviceRow(string name, string category, bool connected, string? note, string? action, Action click)
        {
            var disc = new Grid { Width = 32, Height = 32, Margin = new Thickness(0, 0, 12, 0) };
            disc.Children.Add(new Ellipse { Fill = connected ? (Brush)Resources["Accent"] : Res<Brush>("PinOffBg") });
            var glyph = Glyph(GlyphOf(category), 15);
            if (connected) glyph.Foreground = Res<Brush>("OnAccent");
            disc.Children.Add(glyph);

            var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { Text(name, 14, strong: connected) } };
            if (note != null)
            {
                var sub = Text(note, 12, dim: true);
                sub.TextWrapping = TextWrapping.Wrap;
                texts.Children.Add(sub);
            }
            var act = Text(action ?? "", 14);
            act.Foreground = (Brush)Resources["Link"];
            act.Margin = new Thickness(12, 0, 4, 0);
            act.Visibility = action == null ? Visibility.Collapsed : Visibility.Hidden;   // hidden keeps its room: the name doesn't reflow on hover
            var row = Row(disc, texts, act);
            // Same box with or without an action, so a row doesn't move when it gets busy.
            if (action == null) { row.Margin = new Thickness(0, 6, 4, 6); return row; }

            var button = new Button
            {
                Style = Res<Style>("BarButton"), Content = row, HorizontalContentAlignment = HorizontalAlignment.Stretch, Cursor = Cursors.Hand,
                Padding = new Thickness(8, 6, 4, 6), Margin = new Thickness(-8, 0, 0, 0),
            };
            button.MouseEnter += (s, e) => act.Visibility = Visibility.Visible;
            button.MouseLeave += (s, e) => act.Visibility = Visibility.Hidden;
            button.Click += (s, e) => click();
            return button;
        }

        private static string GlyphOf(string category) =>
            category.Contains("Headset") ? ""
            : category.Contains("Headphone") ? ""
            : category.StartsWith("Audio", StringComparison.Ordinal) ? ""
            : category.Contains("Mouse") ? ""
            : category.Contains("Keyboard") ? ""
            : category.Contains("Gam") ? ""
            : category.Contains("Phone") ? ""
            : category.StartsWith("Computer", StringComparison.Ordinal) ? ""
            : "";

        private static Style? _primary, _secondary, _link;
        private static Style PrimaryPill => _primary ??= ButtonStyle("{DynamicResource Accent}", "{DynamicResource Accent}", "White", 16);
        private static Style SecondaryPill => _secondary ??= ButtonStyle("Transparent", "{DynamicResource Link}", "{DynamicResource Link}", 16);
        private static Style LinkStyle => _link ??= ButtonStyle("Transparent", "Transparent", "{DynamicResource Link}", 4);

        /// <summary>macOS scroller: a thin rounded thumb without track or arrows, gone when everything fits.</summary>
        private static Style? _slim;
        private static Style SlimScrollBar => _slim ??= (Style)XamlReader.Parse(
@"<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='ScrollBar'>
  <Setter Property='Width' Value='8'/>
  <Setter Property='MinWidth' Value='8'/>
  <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='ScrollBar'>
    <Grid Background='Transparent'>
      <Track x:Name='PART_Track' IsDirectionReversed='True'>
        <Track.Thumb><Thumb MinHeight='28'><Thumb.Template><ControlTemplate TargetType='Thumb'>
          <Grid Background='Transparent'><Border x:Name='Bar' Width='4' CornerRadius='2' HorizontalAlignment='Center' Background='{DynamicResource Track}'/></Grid>
          <ControlTemplate.Triggers>
            <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='Bar' Property='Width' Value='6'/><Setter TargetName='Bar' Property='CornerRadius' Value='3'/></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate></Thumb.Template></Thumb></Track.Thumb>
      </Track>
    </Grid>
    <ControlTemplate.Triggers><Trigger Property='IsEnabled' Value='False'><Setter Property='Opacity' Value='0'/></Trigger></ControlTemplate.Triggers>
  </ControlTemplate></Setter.Value></Setter>
</Style>");

        private static Style ButtonStyle(string fill, string edge, string text, int padding) => (Style)XamlReader.Parse(
$@"<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='Button'>
  <Setter Property='Focusable' Value='False'/>
  <Setter Property='Cursor' Value='Hand'/>
  <Setter Property='FontFamily' Value='{{DynamicResource UiFont}}'/>
  <Setter Property='FontSize' Value='14'/>
  <Setter Property='Foreground' Value='{text}'/>
  <Setter Property='VerticalAlignment' Value='Center'/>
  <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='Button'>
    <Border x:Name='Bd' Background='{fill}' BorderBrush='{edge}' BorderThickness='1' CornerRadius='16' Height='32' Padding='{padding},0' RenderTransformOrigin='0.5,0.5'>
      <ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/>
    </Border>
    <ControlTemplate.Triggers>
      <Trigger Property='IsPressed' Value='True'><Setter TargetName='Bd' Property='RenderTransform'><Setter.Value><ScaleTransform ScaleX='0.95' ScaleY='0.95'/></Setter.Value></Setter></Trigger>
      <Trigger Property='IsEnabled' Value='False'><Setter TargetName='Bd' Property='Opacity' Value='0.4'/></Trigger>
    </ControlTemplate.Triggers>
  </ControlTemplate></Setter.Value></Setter>
</Style>");

        #endregion
    }
}
