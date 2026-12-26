using System;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace WinBar
{
    /// <summary>Keep the pill and its reveal region centered independently of the vertical slide.</summary>
    internal sealed class TopBarPlacement
    {
        private readonly Window _bar;
        private readonly Window _strip;
        private readonly Func<int> _screenPixels;
        private double _width = 640;
        private double _targetLeft = double.NaN;
        private int _pending;

        internal TopBarPlacement(Window bar, Window strip, Func<int> screenPixels)
        {
            _bar = bar;
            _strip = strip;
            _screenPixels = screenPixels;

            bar.SizeChanged += (_, _) =>
            {
                if (bar.ActualWidth > 0) _width = bar.ActualWidth;
                Center();
            };
            // A resolution change during a full-screen app need not resize the hidden pill.
            bar.IsVisibleChanged += (_, _) => Center();
            bar.DpiChanged += (_, _) => QueueCenter();
            // The shell can restore an old X after the display event. Ignore vertical animation frames.
            bar.LocationChanged += (_, _) =>
            {
                if (bar.IsVisible && Math.Abs(bar.Left - _targetLeft) > 1) QueueCenter();
            };
            strip.SizeChanged += StripResized;
            SystemEvents.DisplaySettingsChanged += DisplayChanged;
            bar.Closed += (_, _) =>
            {
                strip.SizeChanged -= StripResized;
                SystemEvents.DisplaySettingsChanged -= DisplayChanged;
            };
        }

        // EdgeAutoHide converts the pointer using the always-visible strip's DPI.
        internal bool IsTrigger(Point p) => p.Y <= 1 &&
            Math.Abs(p.X - _screenPixels() / (2 * VisualTreeHelper.GetDpi(_strip).DpiScaleX)) <= _width / 2 + 40;

        private void StripResized(object sender, SizeChangedEventArgs e) => QueueCenter();
        private void DisplayChanged(object? sender, EventArgs e) => QueueCenter();

        // A single mode switch can produce several notifications, including one off the UI thread.
        private void QueueCenter()
        {
            if (Interlocked.Exchange(ref _pending, 1) != 0) return;
            _bar.Dispatcher.InvokeAsync(() =>
            {
                Interlocked.Exchange(ref _pending, 0);
                Center();
            }, DispatcherPriority.Loaded);
        }

        internal static double LeftFor(int screenPixels, double widthDip, double scale) =>
            Math.Round((screenPixels - Math.Round(widthDip * scale)) / 2) / scale;

        private void Center()
        {
            if (!_bar.IsVisible || _bar.ActualWidth <= 0) return;
            int screen = _screenPixels();
            if (screen <= 0) return;
            double scale = VisualTreeHelper.GetDpi(_bar).DpiScaleX;
            _targetLeft = LeftFor(screen, _bar.ActualWidth, scale);
            if (double.IsNaN(_bar.Left) || Math.Abs(_bar.Left - _targetLeft) * scale >= 0.5)
                _bar.Left = _targetLeft;
        }
    }
}
