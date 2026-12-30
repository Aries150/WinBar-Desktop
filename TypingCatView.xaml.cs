using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace WinBar;

// The only input to the animation is a tap. Each paw has its own return stroke so a
// second tap can land before the first paw has lifted. Times are monotonic milliseconds.
internal sealed class CatMotion
{
    private long _left = -1000, _right = -1000, _blink = -1000;
    private bool _nextLeft = true;

    internal void Tap(long now)
    {
        if (_nextLeft) _left = now;
        else _right = now;
        _nextLeft = !_nextLeft;
    }

    internal void Blink(long now) => _blink = now;

    internal readonly record struct Pose(double Left, double Right, double Blink, double Tail);

    private static double Stroke(long ms) => ms switch
    {
        < 0 => 0,
        < 40 => 1 - Math.Pow(1 - ms / 40.0, 2),
        < 65 => 1,
        < 180 => 0.5 + 0.5 * Math.Cos(Math.PI * (ms - 65) / 115),
        _ => 0
    };

    internal Pose At(long now)
    {
        long blink = now - _blink;
        double eyes = blink is >= 0 and < 150 ? Math.Sin(Math.PI * blink / 150) : 0;
        double tail = blink is >= 0 and < 500 ? Math.Pow(Math.Sin(Math.PI * blink / 500), 2) : 0;
        return new Pose(Stroke(now - _left), Stroke(now - _right), eyes, tail);
    }

    internal bool Moving(long now) => now - Math.Max(_left, _right) < 180 || now - _blink < 500;
}

internal partial class TypingCatView : Viewbox
{
    private readonly Rectangle _leftKey, _rightKey;
    private static readonly Brush Key = Frozen(0xFF, 0xFE, 0xFB);
    private static readonly Brush Pressed = Frozen(0x6B, 0xCE, 0xFA);
    private static readonly Brush Rim = Frozen(0x68, 0x63, 0x80);
    private static readonly Brush Accent = Frozen(0xA8, 0xA0, 0xE2);

    public TypingCatView()
    {
        InitializeComponent();
        for (int i = 0; i < 10; i++)
            Keycap(23 + 15 * i, 13, 99, i is 0 or 9 ? Accent : Key);
        for (int i = 0; i < 9; i++)
        {
            if (i is 2 or 6) continue;
            if (i == 3) { Keycap(72, 49, 112, Key); i += 2; }
            else Keycap(20 + i * 17.25, 15, 112, i is 0 or 8 ? Accent : Key);
        }
        _leftKey = Keycap(54.5, 15, 112, Key);
        _rightKey = Keycap(123.5, 15, 112, Key);
    }

    private static SolidColorBrush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private Rectangle Keycap(double x, double width, double y, Brush color)
    {
        Rectangle Plate(double top, Brush fill)
        {
            var plate = new Rectangle { Width = width, Height = 9, RadiusX = 2.5, RadiusY = 2.5,
                StrokeThickness = 1.5, Stroke = Rim, Fill = fill };
            Canvas.SetLeft(plate, x);
            Canvas.SetTop(plate, top);
            Keys.Children.Add(plate);
            return plate;
        }
        Plate(y + 2.5, Rim);
        return Plate(y, color);
    }

    internal void Draw(CatMotion.Pose p)
    {
        static void Paw(double depth, int side, TranslateTransform move, RotateTransform wrist,
            Rectangle key, Path tap)
        {
            wrist.Angle = side * (12 - 16 * depth);
            move.Y = 17 * depth;
            move.X = -side * 2 * depth;
            double contact = Math.Max(0, (depth - 0.65) / 0.35);
            Canvas.SetTop(key, 112 + 2.5 * contact);
            key.Fill = contact > 0 ? Pressed : Key;
            tap.Opacity = contact;
        }
        Paw(p.Left, -1, LeftPaw, LeftWrist, _leftKey, LeftTap);
        Paw(p.Right, 1, RightPaw, RightWrist, _rightKey, RightTap);
        Tilt.Angle = 3.6 * (p.Right - p.Left);
        Nod.Y = -3 + 2.5 * Math.Max(p.Left, p.Right) + p.Blink;
        Eyes.ScaleY = 1 - 0.9 * p.Blink;
        ClosedEyes.Opacity = Math.Clamp((p.Blink - 0.55) * 4, 0, 1);
        OpenEyes.Opacity = 1 - ClosedEyes.Opacity;
        Tail.Angle = -10 * p.Tail + 3 * (p.Left - p.Right);
    }
}
