using System;
using System.Windows;
using System.Windows.Media;

namespace WinBar;

// Each surface shares a frozen background. Only the soft light pass and
// the fill width move, leaving the text and icons fixed.
internal sealed class TrainingGlow
{
    internal const double Light = .80;
    internal static readonly TrainingGlow Capsule = new(170, 27);
    internal static readonly TrainingGlow Detail = new(206, 57);
    internal Brush Running { get; }
    internal Brush Finished { get; }
    internal Brush Edge { get; }
    internal Drawing Sweep { get; }

    private static Color Argb(uint n) => Color.FromArgb((byte)(n >> 24), (byte)(n >> 16), (byte)(n >> 8), (byte)n);
    private static Brush Ramp(double x0, double y0, double x1, double y1, params (double Offset, uint Colour)[] stops)
    {
        var brush = new LinearGradientBrush { MappingMode = BrushMappingMode.Absolute,
            StartPoint = new Point(x0, y0), EndPoint = new Point(x1, y1) };
        foreach (var (offset, colour) in stops) brush.GradientStops.Add(new GradientStop(Argb(colour), offset));
        return brush;
    }

    private static void Glow(DrawingContext dc, double x, double y, double width, double height, uint rgb, double opacity = 1)
    {
        var c = Argb(rgb);
        var b = new RadialGradientBrush(c, Color.FromArgb(0, c.R, c.G, c.B)) { Opacity = opacity };
        dc.DrawEllipse(b, null, new Point(x, y), width, height);
    }

    private static Drawing Layer(Rect rect, Action<DrawingContext> render)
    {
        var group = new DrawingGroup { ClipGeometry = new RectangleGeometry(rect) };
        using (var dc = group.Open())
        {
            dc.DrawRectangle(Brushes.Transparent, null, rect);
            render(dc);
        }
        group.Freeze();
        return group;
    }

    private static Brush Fixed(Drawing drawing)
    {
        var brush = new DrawingBrush(drawing) { Stretch = Stretch.Fill };
        brush.Freeze();
        return brush;
    }

    private TrainingGlow(double w, double h)
    {
        var bounds = new Rect(0, 0, w, h);
        var glass = Ramp(0, 0, 0, h, (0, 0x376CDFFF), (.18, 0x11041338), (.46, 0x65000A2A),
            (.68, 0x47020C2C), (.91, 0x00576AFA), (1, 0x594EE0FF));
        Brush Field(bool done) => Fixed(Layer(bounds, dc =>
        {
            dc.DrawRectangle(new SolidColorBrush(Argb(0xFF070A10)), null, bounds);
            dc.DrawRectangle(done ? Ramp(0, 0, w, 0, (0, 0x8A133F51), (.6, 0xA7137E78), (1, 0xB414906F)) :
                Ramp(0, 0, w, 0, (0, 0xA43E2186), (.26, 0xA33743C4), (.62, 0xB01C68CD), (1, 0xCD078BB4)), null, bounds);
            Glow(dc, w * .18, 0, w * .52 + 8, h * .72, 0x993E78FF, .52);
            Glow(dc, w * .46, h * 1.15, w * .56 + 8, h * .89, 0x9E3B6CFF, .70);
            Glow(dc, w * .96, h * .8, 48, h * 1.3, 0x9320DEF9, .70);
            if (done) dc.DrawRectangle(new SolidColorBrush(Argb(0x4F05A678)), null, bounds);
            dc.DrawRectangle(glass, null, bounds);
        }));
        Running = Field(false);
        Finished = Field(true);

        Sweep = Layer(bounds, dc =>
        {
            double x = w / 2 - 20;
            dc.DrawRectangle(Ramp(x, 0, x + 43, 17, (0, 0x0010AFFF), (.27, 0x2355DDFE), (.44, 0x592DE2FF),
                (.49, 0x6887F9FF), (.55, 0x4452D2FF), (.73, 0x1A64E6FF), (1, 0x005CA4FF)), null, bounds);
            Glow(dc, x + 17, 1.3, 36, 3.8, 0xB1A2FFFF);
            Glow(dc, x + 3, h - 1, 47, 4.8, 0xA97EDCFF);
        });

        Edge = Fixed(Layer(new Rect(0, 0, 32, h), dc =>
        {
            Glow(dc, 16, h / 2, 6, h * .84, 0x7643DAFF, .75);
            var front = new StreamGeometry();
            using (var p = front.Open())
            {
                p.BeginFigure(new Point(18, 0), false, false);
                p.BezierTo(new Point(13.4, h * .34), new Point(18.6, h * .66), new Point(14, h), true, true);
            }
            dc.DrawGeometry(null, new Pen(Ramp(0, 0, 0, h, (0, 0xF1B4F9FF), (.22, 0xCD61F6FF),
                (.48, 0x7857E8FF), (.81, 0xC348F0FF), (1, 0xF8CDFFFF)), 1.08), front);
            Glow(dc, 17, 2, 12, 4, 0xD460E7FF, .76);
            Glow(dc, 15, h - 2, 11, 4.6, 0xD479F9FF, .79);
        }));
    }
}
