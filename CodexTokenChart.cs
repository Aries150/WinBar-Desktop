using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace WinBar;

// Both views use the same local days. Hover previews a day, clicking pins it.
// A minute refresh preserves the selected date, even across midnight.
internal sealed class CodexTokenChart : Grid
{
    private readonly TextBlock _total = Text("", 21, true), _day = Text("", 11, dim: true);
    private readonly TextBlock _sum = Text("", 11, dim: true);
    private readonly TextBlock _input = Text("", 11, dim: true), _output = Text("", 11, dim: true);
    private readonly TextBlock _message = Text("", 11, dim: true);
    private readonly Grid _content = new();
    private readonly UniformGrid _bars = new() { Columns = 7, Rows = 1 };
    private readonly Column[] _columns = new Column[7];
    private readonly UniformGrid _heat = new() { Columns = 10, Rows = 3, Visibility = Visibility.Collapsed };
    private readonly Tile[] _tiles = new Tile[TokenDay.Month];
    private readonly UniformGrid _foot = new() { Rows = 1, Columns = 2, Margin = new Thickness(0, 0, 0, 4) };
    private readonly Grid _legend = new() { Margin = new Thickness(1, 0, 1, 3), Visibility = Visibility.Collapsed };
    private readonly TextBlock _range = Text("", 10.5, dim: true);
    private readonly StackPanel _scale = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 0, 0, 0) };
    private TokenDay[] _days = [];
    private DateOnly? _selected, _hovered;
    private bool _partial, _month;
    private int _highlight = -1;
    internal string SelectedTotal => _total.Text;
    internal string PeriodTotal => _sum.Text;
    internal Button DayAt(int index) => _month ? _tiles[index].Button : _columns[index].Button;
    private sealed record Column(Button Button, Border Bar, TextBlock Value, TextBlock Date);
    private sealed record Tile(Button Button, Border Face, TextBlock Date, Border Ring);
    private static T Res<T>(string key) => (T)Application.Current.FindResource(key);
    private static TextBlock Text(string text, double size, bool strong = false, bool dim = false) =>
        new() { Text = text, FontSize = size, Foreground = Res<Brush>(dim ? "FgDim" : "Fg"),
            VerticalAlignment = VerticalAlignment.Center, FontWeight = strong ? FontWeights.SemiBold : FontWeights.Normal };

    public CodexTokenChart()
    {
        _content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(31) });
        _content.RowDefinitions.Add(new RowDefinition());
        _content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(24) });
        _total.FontFamily = new FontFamily("Segoe UI");
        _total.FontWeight = FontWeights.SemiBold;
        _day.Margin = new Thickness(6, 4, 0, 0);
        _sum.Margin = new Thickness(7, 4, 0, 0);
        var title = new Grid();
        title.ColumnDefinitions.Add(new());
        title.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        title.Children.Add(Fit(new StackPanel { Orientation = Orientation.Horizontal, Children = { _total, _day } }, HorizontalAlignment.Left));
        var sum = Fit(_sum, HorizontalAlignment.Right);
        SetColumn(sum, 1);
        title.Children.Add(sum);
        _content.Children.Add(title);
        for (int i = 0; i < 7; i++)
        {
            var label = Text("", 10);
            var date = Text("", 10, dim: true);
            var bar = new Border { Width = 17, CornerRadius = new CornerRadius(3), VerticalAlignment = VerticalAlignment.Bottom };
            var body = new Grid();
            body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(14) });
            body.RowDefinitions.Add(new RowDefinition());
            body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(16) });
            var value = Fit(label);
            var stamp = Fit(date);
            SetRow(bar, 1);
            SetRow(stamp, 2);
            body.Children.Add(value);
            body.Children.Add(bar);
            body.Children.Add(stamp);
            var button = new Button
            {
                Style = Res<Style>("BarButton"), Padding = new Thickness(1, 0, 1, 0), Cursor = Cursors.Hand,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
                Content = body
            };
            BindDay(button, i);
            _columns[i] = new(button, bar, label, date);
            _bars.Children.Add(button);
        }
        SetRow(_bars, 1);
        SetRow(_heat, 1);
        _content.Children.Add(_bars);
        _content.Children.Add(_heat);
        _bars.MouseLeave += (_, _) => ClearHover();
        _heat.MouseLeave += (_, _) => ClearHover();
        _foot.Children.Add(Fit(_input, HorizontalAlignment.Left));
        _foot.Children.Add(Fit(_output, HorizontalAlignment.Right));
        SetRow(_foot, 2);
        _content.Children.Add(_foot);
        _legend.ColumnDefinitions.Add(new());
        _legend.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _legend.Children.Add(Fit(_range, HorizontalAlignment.Left));
        var scale = Fit(_scale, HorizontalAlignment.Right);
        SetColumn(scale, 1);
        _legend.Children.Add(scale);
        SetRow(_legend, 2);
        _content.Children.Add(_legend);
        _message.HorizontalAlignment = HorizontalAlignment.Center;
        Children.Add(_content);
        Children.Add(_message);
        SizeChanged += (_, _) => Render();
        IsVisibleChanged += (_, _) => { if (!IsVisible) ClearHover(); };
    }

    private void BindDay(Button button, int index)
    {
        button.MouseEnter += (_, _) =>
        {
            if (index >= _days.Length) return;
            _hovered = _days[index].Day;
            ShowDay();
        };
        button.Click += (_, _) =>
        {
            if (index >= _days.Length) return;
            var day = _days[index].Day;
            _selected = index == _days.Length - 1 || _selected == day ? null : day;
            ShowDay();
        };
        ToolTipService.SetInitialShowDelay(button, 650);
        ToolTipService.SetPlacement(button, PlacementMode.Bottom);
    }

    private void ClearHover()
    {
        if (!_hovered.HasValue) return;
        _hovered = null;
        ShowDay();
    }

    // No record has its own neutral colour. The six blues distinguish an
    // observed zero and five positive levels relative to the period's peak.
    private static readonly Brush[] Dark = Palette(0x333439, 0x20324B, 0x1D416C, 0x1B5697, 0x0E6ACD, 0x439FFF, 0x88CBFF);
    private static readonly Brush[] Light = Palette(0xE4E5E9, 0xDDEEFF, 0xC6E3FF, 0x97CEFF, 0x60ACFB, 0x0968CF, 0x034698);
    private static Brush[] Palette(params int[] colors) => colors.Select(rgb =>
    {
        var brush = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        brush.Freeze();
        return (Brush)brush;
    }).ToArray();

    internal static int Level(TokenDay day, long peak) => day.Records == 0 ? 0 : day.Total == 0 ? 1 :
        1 + Math.Clamp((int)Math.Ceiling(5 * Math.Sqrt((double)day.Total / Math.Max(1, peak))), 1, 5);

    private void CreateTiles()
    {
        for (int i = 0; i < _tiles.Length; ++i)
        {
            var date = Text("", 10);
            var face = new Border { CornerRadius = new CornerRadius(3.5), Child = Fit(date) };
            var ring = new Border
            {
                BorderThickness = new Thickness(1.2), CornerRadius = new CornerRadius(5),
                Padding = new Thickness(.5), Child = face
            };
            var button = new Button
            {
                Style = Res<Style>("BarButton"), Padding = new Thickness(0), Cursor = Cursors.Hand, Content = ring,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch
            };
            BindDay(button, i);
            _heat.Children.Add(button);
            _tiles[i] = new(button, face, date, ring);
        }
    }

    private static Viewbox Fit(UIElement element, HorizontalAlignment alignment = HorizontalAlignment.Center) =>
        new() { Child = element, HorizontalAlignment = alignment, StretchDirection = StretchDirection.DownOnly };

    internal static string Short(long n, bool compact = false) =>
        n >= 100_000_000 ? (n / 100_000_000m).ToString(compact ? "0.#" : "0.##") + "亿" :
        n >= 10000 ? (n / 10000m).ToString(compact ? "0" : "0.##") + "万" : n.ToString(CultureInfo.InvariantCulture);

    private static string Exact(long n) => n.ToString("N0", CultureInfo.InvariantCulture);
    private static string Detail(TokenDay d) => d.Records == 0 ? $"{d.Day:M月d日} · 无记录" :
        $"{d.Day:M月d日} · {Exact(d.Total)} Token\n输入 {Exact(d.Input)}，其中缓存 {Exact(d.Cached)}\n输出 {Exact(d.Output)}";

    internal void Update(QuotaSnapshot snapshot, DateTimeOffset now, bool month)
    {
        int span = month ? TokenDay.Month : TokenDay.Week;
        if (month != _month) _hovered = null;
        _month = month;
        _days = snapshot.Days.Length < span ? [] :
            snapshot.Days.Length == span ? snapshot.Days : snapshot.Days[^span..];
        _partial = snapshot.Unavailable || snapshot.ArchiveUnavailable;
        string? state = snapshot.Missing ? "未找到 Codex 会话目录" :
            snapshot.Unavailable && _days.Length == 0 ? "暂时无法读取用量" :
            snapshot.Loading || !snapshot.ArchiveIncluded || _days.Length < span ? $"正在汇总近 {span} 天的用量…" :
            !_days.Any(day => day.Records > 0) ? _partial ? "暂时无法读取用量" : $"近 {span} 天无逐次用量记录" : null;
        _content.Visibility = state == null ? Visibility.Visible : Visibility.Collapsed;
        _message.Visibility = state == null ? Visibility.Collapsed : Visibility.Visible;
        _message.Text = state ?? "";
        _heat.Visibility = month ? Visibility.Visible : Visibility.Collapsed;
        _bars.Visibility = month ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetName(this, $"近 {span} 天每日 Token " + (month ? "热力图" : "柱状图"));
        if (_selected is { } d && d < DateOnly.FromDateTime(now.LocalDateTime).AddDays(1 - span)) _selected = null;
        Render();
    }

    private void Render()
    {
        if (_days.Length == 0 || _content.Visibility != Visibility.Visible) return;
        bool narrow = ActualWidth < 236;
        _total.FontSize = narrow ? 16 : 21;
        long sum = _days.Sum(d => d.Total);
        _sum.Text = (_partial ? "部分 " : "合计 ") + Short(sum, narrow);
        _sum.FontSize = narrow ? 10 : 11;
        _sum.ToolTip = $"{_days.Length} 天合计 {Exact(sum)} Token" + (_partial ? "\n部分记录暂时无法读取" : "");
        _sum.Foreground = Res<Brush>(_partial ? "Warning" : "FgDim");
        long peak = Math.Max(1, _days.Max(d => d.Total));
        if (_month) DrawHeatmap(peak);
        else DrawBars(peak, narrow);
        _highlight = -1;
        ShowDay();
    }

    private void DrawHeatmap(long peak)
    {
        if (_heat.Children.Count == 0) CreateTiles();
        bool tiny = ActualWidth < 206;
        var colors = Theme.Dark ? Dark : Light;
        _range.Text = $"{_days[0].Day:M/d} – {_days[^1].Day:M/d}";
        _scale.Children.Clear();
        void Swatch(int level)
        {
            _scale.Children.Add(new Border
            {
                Width = tiny ? 5 : 9, Height = tiny ? 6 : 9, Background = colors[level],
                CornerRadius = new CornerRadius(2), Margin = new Thickness(1)
            });
        }
        if (!tiny)
        {
            Swatch(0);
            _scale.Children.Add(new TextBlock
            {
                Text = "无记录", Foreground = Res<Brush>("FgDim"), FontSize = 10,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(3, 0, 10, 0)
            });
        }
        _scale.Children.Add(Text("少 ", 10, dim: true));
        for (int level = 1; level < colors.Length; ++level) Swatch(level);
        _scale.Children.Add(Text(" 多", 10, dim: true));
        for (int i = 0; i < _tiles.Length; ++i)
        {
            var tile = _tiles[i];
            var day = _days[i];
            int level = Level(day, peak);
            tile.Face.Background = colors[level];
            tile.Date.Foreground = level == 0 ? Res<Brush>("FgDim") :
                (Theme.Dark ? level < 5 : level >= 5) ? Brushes.White : Brushes.Black;
            tile.Date.FontSize = tiny ? 9 : 10.5;
            tile.Date.Text = day.Day.Day == 1 && ActualWidth >= 280 ? day.Day.ToString("M/d") : day.Day.Day.ToString();
            tile.Ring.Padding = new Thickness(tiny ? 0 : .5);
            tile.Ring.BorderBrush = Brushes.Transparent;
            tile.Button.ToolTip = Detail(day);
            AutomationProperties.SetName(tile.Button, Detail(day));
            AutomationProperties.SetItemStatus(tile.Button, "");
        }
    }

    private void DrawBars(long peak, bool narrow)
    {
        var accent = Res<Brush>("Accent");
        for (int i = 0; i < _columns.Length; ++i)
        {
            var c = _columns[i];
            var d = _days[i];
            c.Bar.Background = accent;
            c.Bar.Width = narrow ? 11 : 18;
            c.Bar.Height = d.Total > 0 ? Math.Max(2, 29d * d.Total / peak) : 0;
            c.Value.Text = d.Records == 0 ? "—" : Short(d.Total, true);
            c.Value.Visibility = ActualWidth < 200 ? Visibility.Hidden : Visibility.Visible;
            c.Date.Text = i == 6 ? "今天" : d.Day.ToString(narrow ? "d日" : "M/d");
            c.Button.ToolTip = Detail(d);
            AutomationProperties.SetName(c.Button, Detail(d));
            Highlight(i, false);
        }
    }

    private void Highlight(int index, bool on)
    {
        if (_month) _tiles[index].Ring.BorderBrush = on ? Res<Brush>("Fg") : Brushes.Transparent;
        else
        {
            var c = _columns[index];
            c.Bar.Opacity = on ? 1 : .36;
            c.Value.Foreground = Res<Brush>(on ? "Accent" : "Fg");
            c.Date.Foreground = Res<Brush>(on ? "Accent" : "FgDim");
        }
        AutomationProperties.SetItemStatus(DayAt(index), on ? "已选中" : "");
    }

    private void ShowDay()
    {
        if (_days.Length == 0 || _content.Visibility != Visibility.Visible) return;
        bool legend = _month && _hovered == null && _selected == null;
        _legend.Visibility = legend ? Visibility.Visible : Visibility.Collapsed;
        _foot.Visibility = legend ? Visibility.Collapsed : Visibility.Visible;
        var date = _hovered ?? _selected ?? _days[^1].Day;
        int index = date.DayNumber - _days[0].Day.DayNumber;
        if (index < 0 || index >= _days.Length) index = _days.Length - 1;
        if (index == _highlight) return;
        if (_highlight >= 0) Highlight(_highlight, false);
        _highlight = index;
        Highlight(index, true);
        var current = _days[index];
        _total.Text = current.Records == 0 ? "—" : ActualWidth < 236 ? Short(current.Total) : Exact(current.Total);
        _day.Text = index == _days.Length - 1 ? "今天" : current.Day.ToString("M/d");
        _total.ToolTip = Detail(current);
        _input.Text = current.Records == 0 ? "当日无记录" : (ActualWidth >= 286 ? "输入（含缓存）" : "输入 ") + Exact(current.Input);
        _output.Text = current.Records == 0 ? "" : "输出 " + Exact(current.Output);
        _input.ToolTip = _output.ToolTip = Detail(current);
    }
}
