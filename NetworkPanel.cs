using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using static WinBar.RadioPanelStyle;

namespace WinBar;

internal sealed class NetworkPanel : StackPanel
{
    private readonly TextBlock _down = Text("—", 19, true), _up = Text("—", 19, true);
    private readonly TextBlock _peak = Text("", 11, dim: true);
    private readonly StackPanel _adapters = new(), _apps = new();
    private readonly Polyline _rx = Line(), _tx = Line();
    private readonly TextBlock _heading = Text("已建立的 TCP 连接", 12, true);
    internal event Action? Monitor;
    private const double W = 308, H = 72;

    public NetworkPanel()
    {
        ApplyPanelStyle(this);
        Width = 320;
        _rx.Stroke = (Brush)Resources["Link"];
        _tx.Stroke = Res<Brush>("Success");
        var monitor = new Button { Style = LinkStyle, Content = "资源监视器…", FontSize = 12 };
        monitor.Click += (_, _) => Monitor?.Invoke();
        Children.Add(Row(Text("网络活动", 16, true), null, monitor));
        var metrics = new System.Windows.Controls.Primitives.UniformGrid { Columns = 2, Margin = new Thickness(0, 11, 0, 12) };
        metrics.Children.Add(Metric("↓  下载", _rx.Stroke, _down));
        metrics.Children.Add(Metric("↑  上传", _tx.Stroke, _up));
        Children.Add(metrics);
        var chart = new Canvas { Width = W, Height = H, ClipToBounds = true };
        for (int i = 1; i < 4; ++i)
            chart.Children.Add(new Line { X1 = 0, X2 = W, Y1 = H * i / 4, Y2 = H * i / 4, Stroke = Res<Brush>("Stroke"), StrokeThickness = 0.6 });
        chart.Children.Add(_tx);
        chart.Children.Add(_rx);
        Children.Add(new Border { Background = Res<Brush>("ControlBg"), CornerRadius = new CornerRadius(10), Padding = new Thickness(6), Child = chart });
        var legend = Row(Text("近 30 秒 · 待办展开时采样", 11, dim: true), null, _peak);
        legend.Margin = new Thickness(1, 5, 1, 0);
        Children.Add(legend);
        Children.Add(Hairline(13, 10));
        Children.Add(_adapters);
        Children.Add(Hairline(10, 10));
        Children.Add(_heading);
        Children.Add(_apps);
        var note = Text("连接数不代表网速。各程序的实时速率请看资源监视器。", 11, dim: true);
        note.Margin = new Thickness(0, 10, 0, 0);
        note.TextWrapping = TextWrapping.Wrap;
        note.TextTrimming = TextTrimming.None;
        Children.Add(note);
    }

    private static Polyline Line() => new()
    {
        StrokeThickness = 2, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
        StrokeLineJoin = PenLineJoin.Round
    };

    private static StackPanel Metric(string name, Brush accent, TextBlock value)
    {
        var title = Text(name, 12, true);
        title.Foreground = accent;
        return new StackPanel { Children = { title, value } };
    }

    internal void Render(NetworkHistory history)
    {
        if (history.Latest is not { } current) return;
        _down.Text = NetworkHistory.Format(current.Down);
        _up.Text = NetworkHistory.Format(current.Up);
        double peak = history.Points.Max(p => Math.Max(p.Up, p.Down));
        _peak.Text = $"峰值 {NetworkHistory.Format(peak)}";
        _rx.Points.Clear();
        _tx.Points.Clear();
        double Scale(double x) => H - 2 - x / Math.Max(1024, peak) * (H - 6);
        foreach (var p in history.Points)
        {
            double x = W - 1 - (current.Time - p.Time) * (W - 2) / 30000.0;
            _rx.Points.Add(new Point(x, Scale(p.Down)));
            _tx.Points.Add(new Point(x, Scale(p.Up)));
        }
        _adapters.Children.Clear();
        if (current.Adapters.Length == 0) _adapters.Children.Add(Text("没有已连接的物理网卡", 12, dim: true));
        foreach (var nic in current.Adapters.OrderByDescending(x => x.Down + x.Up).Take(3))
        {
            var title = Text(nic.Name, 13, true);
            title.MaxWidth = 124;
            var rates = Text($"↓ {SystemStats.Speed(nic.Down)}   ↑ {SystemStats.Speed(nic.Up)}", 12);
            var line = Row(title, null, rates);
            line.Margin = new Thickness(0, 2, 0, 2);
            if (nic.LinkSpeed > 0) line.ToolTip = $"链路速率 {nic.LinkSpeed / 1_000_000.0:0.#} Mbps";
            _adapters.Children.Add(line);
        }
    }

    internal void Owners(TcpOwners.Owner[]? owners, bool privacy)
    {
        _apps.Children.Clear();
        if (privacy || owners == null || owners.Length == 0)
        {
            _apps.Children.Add(Text(privacy ? "演示隐私保护中" : owners == null ? "正在读取…" : "暂无可显示的连接", 12, dim: true));
            return;
        }
        foreach (var owner in owners)
        {
            var name = Text(owner.Name, 12.5);
            name.MaxWidth = 230;
            var row = Row(name, null, Text(owner.Connections.ToString(), 12.5, dim: true));
            row.Margin = new Thickness(0, 5, 1, 0);
            _apps.Children.Add(row);
        }
    }
}
