using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace WinBar.Tests;

internal static class TopBarChecks
{
    private static void Check(bool success, string reason)
    {
        if (!success) throw new InvalidOperationException(reason);
    }

    internal static void Run()
    {
        // The pill stays the same width when switching out of a lower-resolution full-screen app.
        foreach (var scale in new[] { 1.0, 1.25, 1.5, 1.75, 2.0 })
        foreach (var screen in new[] { 1920, 2560, 2561, 3840 })
        foreach (var pixels in new[] { 1120, 1121 })
        {
            double left = TopBarPlacement.LeftFor(screen, pixels / scale, scale) * scale;
            Check(Math.Abs(2 * left + pixels - screen) <= 1.00001, "Top bar off center at fractional DPI.");
        }

        // No real display change, shell hooks, cursor movement or visible test UI.
        static Window Probe(double width) => new()
        {
            Left = 0, Top = -4000, Width = width, Height = 36, WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize, ShowActivated = false, ShowInTaskbar = false,
            AllowsTransparency = true, Opacity = 0, IsHitTestVisible = false
        };
        static void Drain() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);

        var strip = Probe(1280);
        var bar = Probe(747);
        int screenWidth = 1920;
        var placement = new TopBarPlacement(bar, strip, () => screenWidth);
        var edge = new EdgeAutoHide(bar, strip, EdgeAutoHide.Edge.Top, () => -4000,
            placement.IsTrigger, () => false, dwellMs: 200);
        void Centered(string scenario)
        {
            Drain();
            Check(bar.IsVisible, "Top bar failed to show: " + scenario);
            double x = bar.PointToScreen(new Point(bar.ActualWidth / 2, 0)).X;
            Check(Math.Abs(x - screenWidth / 2.0) <= 1, "Top bar retained stale position: " + scenario);
            Check(Math.Abs(bar.Top + 4000) < 1, "Horizontal positioning changed the slide axis.");
        }

        try
        {
            strip.Show();
            edge.Start(pinned: true);
            Centered("initial show");
            double originalWidth = bar.ActualWidth;
            edge.Suppressed = true;
            screenWidth = 2560;
            Drain();
            Check(!bar.IsVisible, "A display change woke a suppressed bar.");
            edge.Suppressed = false;
            Centered("restore from full screen at a different resolution");
            Check(bar.ActualWidth == originalWidth, "The test must not rely on resizing the bar.");

            screenWidth = 1920;
            strip.Width = 1000;
            Centered("pinned while display width changes");

            bar.Left += 200;
            Centered("Windows restored stale coordinates after the display event");

            edge.Pinned = false;
            edge.Suppressed = true;
            screenWidth = 3200;
            edge.Suppressed = false;
            double center = screenWidth / (2 * VisualTreeHelper.GetDpi(strip).DpiScaleX);
            Check(placement.IsTrigger(new Point(center, 0)) &&
                  !placement.IsTrigger(new Point(center - originalWidth / 2 - 50, 0)) &&
                  !placement.IsTrigger(new Point(center, 4)), "Top edge trigger does not follow the display.");
            Check(!bar.IsVisible, "Exiting full screen pinned the auto-hidden bar.");
            edge.Reveal(animate: false);
            Centered("auto-hide reveal without a resize event");
            bar.Width = 710;
            Centered("content width change");
        }
        finally
        {
            bar.Close();
            strip.Close();
        }
    }
}
