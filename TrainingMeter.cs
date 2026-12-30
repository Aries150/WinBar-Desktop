using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace WinBar;

// One rounded background for the capsule and its detail rows. Only the fill
// scales. The icon, text and pointer target keep their original dimensions.
internal sealed class TrainingMeter : Grid
{
    internal static readonly Brush TextTint = ActivityMark.Paint(0xF0F7FF);
    internal static readonly Brush PercentTint = ActivityMark.Paint(0xADF4FF);
    internal static readonly Brush DetailTint = ActivityMark.Paint(0xBFD4F5);
    internal static readonly Brush Badge = new SolidColorBrush(Color.FromArgb(36, 242, 245, 255));

    private Grid? _fill;
    private Border? _edge;
    private readonly ScaleTransform _extent = new(0, 1);
    private readonly TranslateTransform _shine = new(1, 0);
    private readonly bool _detail;
    private readonly double _radius;
    private (LiveSource, string?)? _key;
    private long _last;
    private bool _sweeping;
    internal TrainingProgress? Target { get; private set; }
    internal double Fraction => _extent.ScaleX;
    internal bool Complete { get; private set; }
    private TrainingGlow Art => _detail ? TrainingGlow.Detail : TrainingGlow.Capsule;

    internal TrainingMeter(bool detail = false)
    {
        _detail = detail;
        _radius = detail ? 16 : 13.25;
        Visibility = Visibility.Collapsed;
        IsHitTestVisible = false;
        IsVisibleChanged += (_, _) => { if (!IsVisible) Stop(); };
    }

    private void BuildLayers()
    {
        var pass = new DrawingBrush(Art.Sweep) { RelativeTransform = _shine, Opacity = TrainingGlow.Light };
        _edge = new Border
        {
            Width = 32, Margin = new Thickness(0, 0, -16, 0), HorizontalAlignment = HorizontalAlignment.Right,
            Background = Art.Edge, Opacity = TrainingGlow.Light
        };
        _fill = new Grid
        {
            RenderTransform = _extent, Background = Art.Running,
            Children = { new Border { Background = pass }, _edge }
        };
        Children.Add(_fill);
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo info)
    {
        base.OnRenderSizeChanged(info);
        Clip = new RectangleGeometry(new Rect(info.NewSize), _radius, _radius);
    }

    private void Stop()
    {
        _shine.BeginAnimation(TranslateTransform.XProperty, null);
        _extent.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        _sweeping = false;
    }

    internal void Set(LiveActivity? row, bool animate = true)
    {
        bool finished = row is { Source: LiveSource.Training, Phase: LivePhase.Complete };
        if (row == null || !finished && row is not { Source: LiveSource.Training, Phase: LivePhase.Running, Progress: not null })
        {
            if (_key == null) return;
            Stop();
            _key = null;
            Target = null;
            Complete = false;
            _extent.ScaleX = 0;
            Visibility = Visibility.Collapsed;
            return;
        }
        if (_fill == null) BuildLayers();
        var next = finished ? null : row.Progress;
        bool same = _key == row.Key;
        long now = Environment.TickCount64;
        Visibility = Visibility.Visible;
        bool motion = animate && IsVisible && SystemParameters.ClientAreaAnimation;
        if (!same || !motion || finished && !Complete) Stop();
        if (!same || Target != next || Complete != finished)
        {
            bool continuing = same && Target?.Stage == next?.Stage && Target?.Epoch == next?.Epoch &&
                Target?.Total == next?.Total && next?.Done >= Target?.Done;
            double from = continuing || finished && same ? Fraction : 0;
            double to = next?.Fraction ?? 1;
            _extent.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            _extent.ScaleX = to;
            _fill!.Background = finished ? Art.Finished : Art.Running;
            _edge!.Visibility = to >= 1 ? Visibility.Hidden : Visibility.Visible;
            if (same && motion && from < to && (continuing || finished || to < .5))
            {
                long ms = Math.Clamp(now - _last, 170, 650);
                var move = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(ms)) { FillBehavior = FillBehavior.Stop };
                if (ms > 350) move.EasingFunction = new SineEase { EasingMode = EasingMode.EaseOut };
                Timeline.SetDesiredFrameRate(move, RuntimeStats.ReduceMotion ? 15 : 30);
                _extent.BeginAnimation(ScaleTransform.ScaleXProperty, move);
            }
            _last = now;
            _key = row.Key;
            Target = next;
            Complete = finished;
        }

        // Keep the same 2.7s pass across reports, independent of how often
        // the job writes. No layout callbacks, log polling or per-frame redraw code.
        bool sweep = motion && !finished && !RuntimeStats.ReduceMotion && next?.Fraction is >= .08 and < 1;
        if (_sweeping == sweep) return;
        _sweeping = sweep;
        if (!sweep)
        {
            _shine.BeginAnimation(TranslateTransform.XProperty, null);
            return;
        }
        var pass = new DoubleAnimation(-.8, .8, TimeSpan.FromMilliseconds(2700))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        Timeline.SetDesiredFrameRate(pass, 20);
        _shine.BeginAnimation(TranslateTransform.XProperty, pass);
    }
}
