using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace WinBar
{
    /// <summary>
    /// macOS-style appearance of menus and panels. Menus only fade in, quickly, as on the Mac;
    /// panels (control center, popovers) also grow a little out of the button they belong to,
    /// on a critically damped curve: fast at first, settling softly, never overshooting.
    /// </summary>
    internal static class Motion
    {
        private static readonly Duration GrowTime = TimeSpan.FromMilliseconds(280);
        private static readonly Duration FadeTime = TimeSpan.FromMilliseconds(150);
        private static readonly Duration MenuFadeTime = TimeSpan.FromMilliseconds(90);

        /// <summary>Roughly Apple's default spring (damping 1): quick start, long soft tail, no bounce.</summary>
        public static IEasingFunction MacEase => new ExponentialEase { Exponent = 6, EasingMode = EasingMode.EaseOut };

        /// <summary>Every context menu of WinBar, including those built in code.</summary>
        public static void RegisterMenus()
        {
            EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.OpenedEvent, new RoutedEventHandler((s, e) =>
            {
                if (s is not ContextMenu menu || e.OriginalSource != menu) return;
                // Mac menus do not grow; they just appear, with the briefest fade.
                menu.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, MenuFadeTime));
            }));
        }

        /// <summary>Animates a popup's panel each time it opens, growing from the side its button is on.</summary>
        public static void Attach(Popup popup)
        {
            popup.PopupAnimation = PopupAnimation.None;
            popup.Opened += (s, e) =>
            {
                if (popup.Child is not FrameworkElement panel) return;
                PopIn(panel, OriginTowards(panel, popup.PlacementTarget as FrameworkElement));
            };
        }

        /// <summary>
        /// Dock popups grow out of their Dock icon, like a Mac Dock stack: from a fraction of their size,
        /// anchored at the icon, up to full size.
        /// </summary>
        public static void AttachDock(Popup popup)
        {
            popup.PopupAnimation = PopupAnimation.None;
            popup.Opened += (s, e) =>
            {
                if (popup.Child is not FrameworkElement panel) return;
                PopIn(panel, OriginTowards(panel, popup.PlacementTarget as FrameworkElement), from: 0.25, ms: 340);
            };
        }

        private static Point OriginTowards(FrameworkElement panel, FrameworkElement? target)
        {
            if (target == null || !target.IsVisible) return new Point(0.5, 0);
            try
            {
                var t = target.PointToScreen(new Point(target.ActualWidth / 2, target.ActualHeight / 2));
                var a = panel.PointToScreen(new Point(0, 0));
                var b = panel.PointToScreen(new Point(panel.ActualWidth, panel.ActualHeight));
                double x = b.X > a.X ? Math.Clamp((t.X - a.X) / (b.X - a.X), 0, 1) : 0.5;
                double y = b.Y > a.Y ? Math.Clamp((t.Y - a.Y) / (b.Y - a.Y), 0, 1) : 0;
                return new Point(x, y);
            }
            catch (InvalidOperationException) { return new Point(0.5, 0); }
        }

        public static void PopIn(UIElement element, Point origin, double from = 0.96, int ms = 0)
        {
            var scale = new ScaleTransform(from, from);
            element.RenderTransformOrigin = origin;
            element.RenderTransform = scale;
            var grow = new DoubleAnimation(from, 1, ms > 0 ? TimeSpan.FromMilliseconds(ms) : GrowTime) { EasingFunction = MacEase };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
            element.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, FadeTime) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });
        }

        /// <summary>Swaps one page of a panel for another with a short slide and fade (control-center detail pages).</summary>
        public static void SlideIn(UIElement page, bool forward)
        {
            var move = new TranslateTransform(forward ? 24 : -24, 0);
            page.RenderTransform = move;
            move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(260)) { EasingFunction = MacEase });
            page.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));
        }
    }
}
