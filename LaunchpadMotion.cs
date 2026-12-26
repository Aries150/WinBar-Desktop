using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace WinBar
{
    // Keep the acrylic HWND stationary. Animate one composed surface, without
    // measuring the grid or re-rasterizing every glyph at every intermediate size.
    internal sealed class LaunchpadMotion
    {
        private const double ClosedScale = 0.984, ClosedOffset = 7;
        private readonly FrameworkElement _panel;
        private readonly ScaleTransform _scale = new();
        private readonly TranslateTransform _offset = new();
        private int _generation;
        internal bool Running { get; private set; }

        internal LaunchpadMotion(FrameworkElement panel)
        {
            _panel = panel;
            panel.RenderTransformOrigin = new Point(0.5, 0.5);
            panel.RenderTransform = new TransformGroup { Children = { _scale, _offset } };
            SetTarget(false);
        }

        private void SetTarget(bool open)
        {
            _panel.Opacity = open ? 1 : 0;
            _scale.ScaleX = _scale.ScaleY = open ? 1 : ClosedScale;
            _offset.Y = open ? 0 : ClosedOffset;
        }

        internal void Play(bool open, bool animate, Action finished)
        {
            // Read effective values before replacing clocks. A second Ctrl+Space
            // reverses from precisely this frame, including an unfinished close.
            int generation = ++_generation;
            double opacity = _panel.Opacity, scale = _scale.ScaleX, y = _offset.Y;
            double distance = open ? 1 - opacity : opacity;
            _panel.IsHitTestVisible = open;
            if (!animate || distance < 0.005)
            {
                SetTarget(open);
                Stop();
                finished();
                return;
            }

            Running = true;
            // WPF can read the base value before the first clock tick. Hold the
            // starting pose until then, and commit the target only on completion.
            _panel.CacheMode ??= new BitmapCache { EnableClearType = false };
            var duration = TimeSpan.FromMilliseconds((open ? 185 : 125) * Math.Sqrt(distance));
            IEasingFunction ease = open
                ? new CubicEase { EasingMode = EasingMode.EaseOut }
                : new SineEase { EasingMode = EasingMode.EaseInOut };
            DoubleAnimation Track(double from, double to) => new(from, to, duration) { EasingFunction = ease };

            var fade = Track(opacity, open ? 1 : 0);
            fade.Completed += (_, _) =>
            {
                if (generation != _generation) return;
                SetTarget(open);
                Stop();
                finished();
            };
            var zoom = Track(scale, open ? 1 : ClosedScale);
            _scale.BeginAnimation(ScaleTransform.ScaleXProperty, zoom);
            _scale.BeginAnimation(ScaleTransform.ScaleYProperty, zoom);
            _offset.BeginAnimation(TranslateTransform.YProperty, Track(y, open ? 0 : ClosedOffset));
            _panel.BeginAnimation(UIElement.OpacityProperty, fade);
        }

        internal void Stop()
        {
            _generation++;
            Running = false;
            _panel.BeginAnimation(UIElement.OpacityProperty, null);
            _scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            _scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            _offset.BeginAnimation(TranslateTransform.YProperty, null);
            _panel.CacheMode = null;
        }
    }
}
