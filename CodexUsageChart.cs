using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Media;

namespace WinBar;

// X is elapsed time, not the sample index. The plot covers the entire selected interval,
// leaving the unobserved time before the first point and after the last one blank.
internal sealed class CodexUsageChart : FrameworkElement
{
    internal readonly record struct Vertex(QuotaPoint Sample, double X, bool Start)
    {
        // WPF's Y grows downwards. Keep 100% at the top and zero at the
        // baseline regardless of the visible portion of a billing cycle.
        internal double Y(double top, double bottom) => Level(Sample, top, bottom);
    }
    private static double Level(QuotaPoint point, double top, double bottom) =>
        bottom - (double)point.Remaining / 100 * (bottom - top);

    internal readonly record struct ResetMark(QuotaChange Kind, QuotaPoint Before, QuotaPoint After,
        double Left, double X, double Right)
    {
        internal string Label => Kind switch
        {
            QuotaChange.Scheduled => "按期重置",
            QuotaChange.Early => "提前恢复",
            _ => "额度回升"
        };
        internal string Detail
        {
            get
            {
                string times = $"{Before.Time.LocalDateTime:M/d HH:mm}   {Before.Remaining:0.##}%   →   " +
                    $"{After.Time.LocalDateTime:M/d HH:mm}   {After.Remaining:0.##}%";
                string note = Kind switch
                {
                    QuotaChange.Scheduled => $"原定 {Before.Reset!.Value.LocalDateTime:M/d HH:mm} 重置，已记录到新周期",
                    QuotaChange.Early => $"早于原定的 {Before.Reset!.Value.LocalDateTime:M/d HH:mm}，记录未注明原因\n箭头标在首次读到新余额的时间",
                    _ => "箭头标在首次读到回升的时间，无法确认是否重置"
                };
                return $"{Label}\n{times}\n{note}";
            }
        }
    }
    private Vertex[] _points = [];
    private readonly List<ResetMark> _marks = new();
    internal string Legend { get; private set; } = "";
    internal string LegendDetail { get; private set; } = "";
    private DateTimeOffset _now;
    private bool _week;
    private string? _message;
    private int _hover = -1, _hoverMark = -1;
    private DrawingGroup? _plot;
    private (Size Size, double Dpi, int Mark, bool SingleLabel) _plotKey;
    private double? _pointer;
    internal readonly record struct Reading(double X, DateTimeOffset Time, string Label, string Value, string? Detail = null);
    internal Reading? Selection { get; private set; }
    internal event Action? SelectionChanged;
    private static readonly Typeface Face = new((FontFamily)Application.Current.FindResource("UiFont"),
        FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    public CodexUsageChart()
    {
        ClipToBounds = true;
        SizeChanged += (_, _) => { if (_pointer is double x) Inspect(x); };
        IsVisibleChanged += (_, _) => { if (!IsVisible) ClearSelection(); };
    }

    internal static Vertex[] Plot(QuotaPoint[] points, DateTimeOffset now, bool week, List<ResetMark>? marks = null)
    {
        var range = TimeSpan.FromDays(week ? 7 : 1);
        var start = now - range;
        double X(DateTimeOffset time) => (time - start).TotalSeconds / range.TotalSeconds;
        var result = new List<Vertex>(points.Length);
        marks?.Clear();
        QuotaPoint? previous = null;
        foreach (var p in points)
        {
            // Some resumed sessions echo an already expired window before
            // receiving fresh limits. It cannot stand in for either endpoint.
            if (p.Reset <= p.Time || p.Time > now) continue;
            if (p.Time < start) { previous = p; continue; }
            var kind = previous is { } last ? p.ChangeFrom(last) : QuotaChange.None;
            if (marks != null && kind != QuotaChange.None && previous is { } before)
            {
                // A 24h view can include a reset whose last pre-reset record
                // is just offscreen. Keep that context out of the blue series.
                var at = kind == QuotaChange.Scheduled && before.Reset is { } due && due < p.Time ? due : p.Time;
                if (at >= start)
                    marks.Add(new(kind, before, p, Math.Max(0, X(before.Time)), X(at), X(p.Time)));
            }
            result.Add(new Vertex(p, X(p.Time), result.Count == 0 || kind != QuotaChange.None));
            previous = p;
        }
        return result.ToArray();
    }

    internal void Update(QuotaPoint[] points, DateTimeOffset now, bool week, string? message)
    {
        _plot = null;
        _points = Plot(points, now, week, _marks);
        _now = now;
        _week = week;
        _message = message ?? (_points.Length == 0 ? (week ? "近 7 天无记录" : "近 24 小时无记录") : null);
        if (_message != null) _marks.Clear();
        Legend = _marks.Count switch
        {
            0 => "",
            1 => _marks[0].Label,
            _ when _marks.All(m => m.Kind == _marks[0].Kind) => $"{_marks[0].Label} {_marks.Count} 次",
            _ when _marks.Any(m => m.Kind == QuotaChange.Recovery) => $"额度变化 {_marks.Count} 次",
            _ => $"重置 {_marks.Count} 次"
        };
        LegendDetail = _marks.Count == 0 ? "" :
            string.Join("\n\n", _marks.TakeLast(3).Select(m => m.Detail)) +
            "\n\n灰色虚线连接两次记录，期间没有采样。";
        AutomationProperties.SetHelpText(this, LegendDetail);
        _hover = _hoverMark = -1;
        if (_pointer is double x && _message == null) Inspect(x);
        else ClearSelection();
        InvalidateVisual();
    }

    private double LeftPad => ActualWidth >= 196 ? 35 : 28;
    private double PlotWidth => Math.Max(1, ActualWidth - LeftPad - 5);

    internal static int HitMark(IReadOnlyList<ResetMark> marks, double x, double width)
    {
        double nearest = 4.5;
        int found = -1;
        for (int i = 0; i < marks.Count; i++)
        {
            var m = marks[i];
            double distance = Math.Abs(x - m.X) * width;
            if (distance <= nearest) { nearest = distance; found = i; }
            else if (found < 0 && x > m.Left && x < m.Right) found = i;
        }
        return found;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Inspect(e.GetPosition(this).X);
    }

    // Match the nearest actual observation, never a fabricated interpolation.
    // The card draws the selection immediately, independent of desktop tooltips.
    internal void Inspect(double position)
    {
        if (_points.Length == 0 || _message != null || position < LeftPad - 4 || position > ActualWidth)
        {
            ClearSelection();
            return;
        }
        _pointer = position;
        double x = (position - LeftPad) / PlotWidth;
        int mark = HitMark(_marks, x, PlotWidth);
        if (mark >= 0)
        {
            var m = _marks[mark];
            double anchor = LeftPad + m.X * PlotWidth;
            if (_hoverMark == mark && Selection?.X == anchor) return;
            _hoverMark = mark;
            _hover = -1;
            var time = m.Kind == QuotaChange.Scheduled ? m.Before.Reset!.Value : m.After.Time;
            SetReading(new(anchor, time, m.Label, $"{m.Before.Remaining:0.##}% → {m.After.Remaining:0.##}%", m.Detail));
            return;
        }
        _hoverMark = -1;
        int low = 0, high = _points.Length - 1;
        while (low < high)
        {
            int mid = (low + high) / 2;
            if (_points[mid].X < x) low = mid + 1; else high = mid;
        }
        if (low > 0 && Math.Abs(x - _points[low - 1].X) < Math.Abs(x - _points[low].X)) low--;
        double actual = LeftPad + _points[low].X * PlotWidth;
        if (_hover == low && Selection?.X == actual) return;
        _hover = low;
        var p = _points[low].Sample;
        SetReading(new(actual, p.Time, "剩余", $"{p.Remaining:0.##}%"));
    }

    private void SetReading(Reading? reading)
    {
        Selection = reading;
        AutomationProperties.SetItemStatus(this, reading is { } r
            ? r.Detail ?? $"{r.Time.LocalDateTime:M/d HH:mm:ss}  {r.Label} {r.Value}" : "");
        SelectionChanged?.Invoke();
        InvalidateVisual();
    }

    internal void ClearSelection()
    {
        _pointer = null;
        _hover = _hoverMark = -1;
        if (Selection != null) SetReading(null);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        ClearSelection();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double w = ActualWidth, h = ActualHeight;
        if (w < 64 || h < 30) return;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));
        // Moving the pointer should cost a binary search and a marker, not a
        // rebuild of every label and thousands of samples on every pixel.
        var key = (RenderSize, VisualTreeHelper.GetDpi(this).PixelsPerDip, _hoverMark, _points.Length == 1 && _hover < 0);
        if (_plot == null || _plotKey != key)
        {
            _plotKey = key;
            var next = new DrawingGroup();
            using (var canvas = next.Open()) DrawPlot(canvas);
            next.Freeze();
            _plot = next;
        }
        dc.DrawDrawing(_plot);
        if (_message != null || _points.Length == 0 || _hoverMark >= 0) return;
        var blue = (Brush)FindResource("Accent");
        var point = _points[_hover >= 0 ? _hover : _points.Length - 1];
        double bottom = h - 18;
        var marker = new Point(LeftPad + point.X * PlotWidth, point.Y(8, bottom));
        if (_hover >= 0)
        {
            dc.PushOpacity(.55);
            dc.DrawLine(new Pen(blue, 1), new Point(marker.X, 0), new Point(marker.X, bottom));
            dc.Pop();
            dc.PushOpacity(.22);
            dc.DrawEllipse(blue, null, marker, 7, 7);
            dc.Pop();
        }
        dc.DrawEllipse(blue, new Pen((Brush)FindResource("OnAccent"), 1.1), marker, 3, 3);
    }

    private void DrawPlot(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        var dim = (Brush)FindResource("FgDim");
        var text = (Brush)FindResource("Fg");
        var blue = (SolidColorBrush)FindResource("Accent");
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        void Label(string s, double x, double y, double align, double size = 10, Brush? color = null)
        {
            var label = new FormattedText(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                Face, size, color ?? dim, dpi);
            dc.DrawText(label, new Point(x - label.Width * align, y - label.Height / 2));
        }
        if (_message != null || _points.Length == 0)
        {
            Label(_message ?? "正在读取…", w / 2, h / 2, .5, 11);
            return;
        }

        double top = 8, bottom = h - 18, left = LeftPad;
        Point Screen(Vertex v) => new(left + v.X * PlotWidth, v.Y(top, bottom));

        var rule = new Pen((Brush)FindResource("Stroke"), 1);
        foreach (double y in new[] { top, (top + bottom) / 2, bottom })
            dc.DrawLine(rule, new Point(left, y), new Point(w - 5, y));
        Label("100%", left - 5, top, 1, w < 196 ? 9 : 10);
        if (bottom - top >= 30) Label("50%", left - 5, (top + bottom) / 2, 1, w < 196 ? 9 : 10);
        Label("0%", left - 5, bottom, 1, w < 196 ? 9 : 10);
        string At(double fraction) => _now.AddDays(-fraction * (_week ? 7 : 1)).LocalDateTime
            .ToString(_week ? "M/d" : "HH:mm", CultureInfo.InvariantCulture);
        Label(_week || w < 228 ? At(1) : $"昨天 {At(1)}", left, h - 7, 0);
        if (w >= 190) Label(At(.5), left + PlotWidth / 2, h - 7, .5);
        Label("现在", w - 1, h - 7, 1);

        var pen = new Pen(blue, 1.9) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        var color = blue.Color;
        var fill = new LinearGradientBrush(Color.FromArgb(70, color.R, color.G, color.B),
            Color.FromArgb(3, color.R, color.G, color.B), 90);
        if (_marks.Count > 0) DrawResets(dc, top, bottom, left, PlotWidth);
        int start = 0;
        while (start < _points.Length)
        {
            int stop = start + 1;
            while (stop < _points.Length && !_points[stop].Start) stop++;
            Point first = Screen(_points[start]), last = Screen(_points[stop - 1]);
            if (stop > start + 1)
            {
                var path = new StreamGeometry();
                using (var g = path.Open())
                {
                    g.BeginFigure(first, isFilled: true, isClosed: false);
                    for (int i = start + 1; i < stop; i++) g.LineTo(Screen(_points[i]), true, false);
                    g.LineTo(new Point(last.X, bottom), false, false);
                    g.LineTo(new Point(first.X, bottom), false, false);
                }
                path.Freeze();
                dc.DrawGeometry(fill, pen, path);
            }
            else dc.DrawEllipse(blue, null, first, 2.2, 2.2);
            if (start != 0) dc.DrawEllipse(blue, null, first, 2.1, 2.1);
            start = stop;
        }
        if (_points.Length == 1 && _marks.Count == 0 && _hover < 0) Label("仅 1 条记录", left + PlotWidth / 2, (top + bottom) / 2, .5, 10, text);
    }

    private void DrawResets(DrawingContext dc, double top, double bottom, double left, double width)
    {
        var green = (Brush)FindResource("Success");
        var guide = new Pen((Brush)FindResource("FgDim"), 1.1)
        {
            DashStyle = new DashStyle([1.6, 2.8], 0), DashCap = PenLineCap.Round
        };
        var rise = new Pen(green, 1.55) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        for (int i = 0; i < _marks.Count; i++)
        {
            var m = _marks[i];
            double x = left + width * m.X, y0 = Level(m.Before, top, bottom), y1 = Level(m.After, top, bottom);
            double x0 = left + width * m.Left, x1 = left + width * m.Right;
            // Dashes are annotation only. The blue line and area still stop at
            // real observations, with no synthetic samples in the hover data.
            dc.PushOpacity(i == _hoverMark ? 1 : .75);
            if (x - x0 > 1) dc.DrawLine(guide, new Point(x0, y0), new Point(x, y0));
            if (x1 - x > 1) dc.DrawLine(guide, new Point(x, y1), new Point(x1, y1));
            dc.Pop();
            if (y0 - y1 >= 10)
            {
                // Leave room for the new observation's blue endpoint.
                var tip = new Point(x, y1 + (x1 - x < 3 ? 4 : 0));
                dc.DrawLine(rise, new Point(x, y0), tip);
                dc.DrawLine(rise, tip, new Point(x - 2.65, tip.Y + 2.8));
                dc.DrawLine(rise, tip, new Point(x + 2.65, tip.Y + 2.8));
            }
            else
            {
                // If a new period was already partly spent when first seen,
                // mark its boundary without drawing a fictitious rise to 100%.
                dc.DrawLine(new Pen(green, 1.3) { DashStyle = DashStyles.Dash },
                    new Point(x, top), new Point(x, bottom));
            }
            if (i == _hoverMark)
            {
                dc.DrawEllipse(green, null, new Point(x0, y0), 2.5, 2.5);
                dc.DrawEllipse(green, null, new Point(x1, y1), 3.7, 3.7);
            }
        }
    }
}
