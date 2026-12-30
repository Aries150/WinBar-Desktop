using System;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace WinBar.Tests;

// Exercise the real bar against an in-memory speaker, including readback from
// the other slider. No real sound settings, key injection or desktop hooks.
internal static class VolumePopupChecks
{
    private sealed class Output
    {
        internal int Level = 50, Reads, Writes;
        internal bool Muted, Missing;
        internal TopBar.SpeakerControls Control => new(
            () => { Reads++; return Missing ? null : (Level, Muted); },
            level => { Writes++; Level = level; if (level > 0) Muted = false; },
            muted => { Writes++; Muted = muted; });
    }

    private static void Check(bool ok, string problem)
    {
        if (!ok) throw new InvalidOperationException("Volume popup: " + problem);
    }

    internal static void Run()
    {
        string original = Theme.Appearance;
        try
        {
            foreach (string mode in new[] { "dark", "light" })
            {
                Theme.Load(Application.Current, mode);
                var output = new Output();
                var strip = new Window();
                var bar = new TopBar(strip) { Speakers = output.Control };
                try
                {
                    Check(bar.VolPopup.PlacementTarget == bar.VolBtn && bar.VolPopup.StaysOpen &&
                        bar.VolPopup.Placement == PlacementMode.Custom, "speaker must own its toggle instead of letting WPF recapture the press");
                    Check(bar.VolPopup.Child == bar.VolCard && bar.VolCard.Child is Grid { Children.Count: 4 },
                        "volume card should not include control-center tiles");
                    foreach (var (level, mute, file) in new[] { (50, false, "half"), (100, false, "full"),
                        (0, false, "zero"), (62, true, "mute") })
                    {
                        bar.DisplayVolume((level, mute));
                        BarViewChecks.Layout(bar.VolCard);
                        Check(bar.VolAdjust.Value == level && bar.VolSlider.Value == level &&
                            bar.VolPercent.Text == (mute ? "静音" : level+"%") &&
                            bar.VolAdjust.Opacity == (mute ? .5 : 1), "incorrect readback");
                        Check(bar.VolMuteGlyph.Text == bar.VolGlyph.Text && bar.VolMute.ToolTip?.ToString() ==
                            (mute ? "取消静音" : "静音"), "speaker state");
                        Check(bar.VolCard.ActualWidth <= 280 && bar.VolCard.ActualHeight <= 60 &&
                            bar.VolAdjust.ActualWidth > 145 && bar.VolPercent.ActualWidth >= 39, "compact geometry");
                        Check(bar.VolAdjust.IsMoveToPointEnabled && bar.VolAdjust.IsSnapToTickEnabled &&
                            bar.VolAdjust.Template.FindName("PART_Track", bar.VolAdjust) is Track { Thumb.ActualWidth: > 10 },
                            "slider cannot be clicked or dragged");
                        Preview(bar, mode+"-volume-"+file);
                    }
                    bar.DisplayVolume(null);
                    BarViewChecks.Layout(bar.VolCard);
                    Check(!bar.VolMute.IsEnabled && bar.VolAdjust.Visibility == Visibility.Collapsed &&
                        bar.VolUnavailable.Visibility == Visibility.Visible, "stale value with no device");
                    Preview(bar, mode+"-volume-unavailable");
                    bar.DisplayVolume((50, false));
                    Check(output.Writes == 0 && bar.VolMute.IsEnabled && bar.VolAdjust.Visibility == Visibility.Visible,
                        "sync wrote to device or failed to recover");
                    bar.VolAdjust.Value = 75;
                    Check(output.Writes == 1 && output.Level == 75 && bar.VolSlider.Value == 75 &&
                        bar.VolText.Text == "75", "slider feedback loop");
                    bar.VolMute.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Check(output.Writes == 2 && output.Muted && bar.VolText.Text == "静音", "mute button");
                    bar.VolSlider.Value = 83;
                    Check(output.Writes == 3 && !output.Muted && bar.VolAdjust.Value == 83 &&
                        bar.VolPercent.Text == "83%", "control center feedback");
                    foreach (var (element, direction, value) in new (UIElement, int, int)[]
                        { (bar.VolCard, 120, 85), (bar.VolBtn, -120, 83), (bar.VolAdjust, -120, 81) })
                    {
                        var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, 50, direction) { RoutedEvent = Mouse.MouseWheelEvent };
                        element.RaiseEvent(wheel);
                        Check(wheel.Handled && output.Level == value && bar.VolPercent.Text == value+"%", "scroll");
                    }
                    Check(output.Writes == 6, "duplicate writes");
                }
                finally { bar.Close(); strip.Close(); }
            }
        }
        finally { Theme.Load(Application.Current, original); }
    }

    // Composite the WPF controls at the bar's real popup placement and 150% scaling.
    private static void Preview(TopBar bar, string name)
    {
        if (Environment.GetEnvironmentVariable("WINBAR_TEST_UI") is not { Length: > 0 } dir) return;
        bar.BatText.Text = "95%";
        bar.BatFill.Width = 18.6;
        bar.BatBolt.Visibility = Visibility.Collapsed;
        bar.BatSaverGlyph.Visibility = Visibility.Collapsed;
        bar.PinTile.IsPinned = true;
        bar.Pill.Background = new SolidColorBrush(Theme.Dark ? Color.FromRgb(38, 39, 43) : Color.FromRgb(247, 248, 250));
        bar.Pill.CornerRadius = new CornerRadius(10);
        var root = (FrameworkElement)bar.Content;
        BarViewChecks.Layout(root);
        var button = bar.VolBtn.TranslatePoint(new Point(), root);
        var pos = bar.VolPopup.CustomPopupPlacementCallback!(bar.VolCard.DesiredSize, bar.VolBtn.RenderSize, new Point())[0].Point;
        var offset = VisualTreeHelper.GetOffset(bar.VolCard);
        const double x = 83, y = 9;
        var surface = new Rect(0, 0, root.ActualWidth + x + 18, 123);
        var card = new Rect(new Point(x + button.X + pos.X + offset.X, y + button.Y + pos.Y + offset.Y), bar.VolCard.RenderSize);
        Check(Math.Abs(card.Left + card.Width / 2 - (x + button.X + bar.VolBtn.ActualWidth / 2)) < 1 &&
            card.Top >= y + root.ActualHeight + 4 && surface.Contains(card), "popup must be centered below the speaker");
        var canvas = new DrawingVisual();
        using (var g = canvas.RenderOpen())
        {
            g.DrawRectangle(new SolidColorBrush(Theme.Dark ? Color.FromRgb(218, 222, 229) : Color.FromRgb(204, 213, 227)), null, surface);
            g.DrawRectangle(new VisualBrush(root), null, new Rect(x, y, root.ActualWidth, root.ActualHeight));
            var brush = new VisualBrush(bar.VolCard) { ViewboxUnits = BrushMappingMode.Absolute };
            var box = new Rect(new Point(offset.X, offset.Y), card.Size);
            box.Inflate(11, 11);
            brush.Viewbox = box;
            card.Inflate(11, 11);
            g.DrawRectangle(brush, null, card);
        }
        var image = new RenderTargetBitmap((int)Math.Ceiling(surface.Width*1.5), (int)Math.Ceiling(surface.Height*1.5),
            144, 144, PixelFormats.Pbgra32);
        image.Render(canvas);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var file = File.Create(Path.Combine(dir, name + ".png"));
        encoder.Save(file);
    }

    // Run on demand on a hidden host. Raise WPF events inside the test process
    // without moving the mouse, foreground activation or system volume writes.
    internal static void Interaction()
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        var strip = new Window();
        var output = new Output();
        var bar = new TopBar(strip) { Speakers = output.Control, Topmost = false, ShowActivated = false,
            Opacity = 0, Left = -20000, Top = -20000 };
        bar.VolCard.Opacity = bar.CcPopup.Child.Opacity = 0;
        var top = typeof(App).GetField("_top", flags)!;
        var instance = typeof(VolumeHud).GetField("_instance", flags)!;
        var running = typeof(VolumeHud).GetField("_running", flags)!;
        var hud = (VolumeHud)Activator.CreateInstance(typeof(VolumeHud), nonPublic: true)!;
        ((UIElement)hud.Content).Opacity = 0;
        int opens = 0, closes = 0, ccOpens = 0;
        bar.VolPopup.Opened += (_, _) => opens++;
        bar.VolPopup.Closed += (_, _) => closes++;
        bar.CcPopup.Opened += (_, _) => ccOpens++;
        void Flush() => bar.Dispatcher.Invoke(DispatcherPriority.ContextIdle, new Action(() => { }));
        void PressAt(FrameworkElement target)
        {
            var point = target.PointToScreen(new Point(target.ActualWidth / 2, target.ActualHeight / 2));
            var source = (HwndSource)PresentationSource.FromVisual(target)!;
            bar.DismissVolumeOutside(source.Handle, new Native.POINT { X = (int)Math.Round(point.X), Y = (int)Math.Round(point.Y) });
        }
        void Press(int stamp)
        {
            PressAt(bar.VolBtn);
            var down = new MouseButtonEventArgs(Mouse.PrimaryDevice, stamp, MouseButton.Left)
                { RoutedEvent = Mouse.PreviewMouseDownEvent };
            bar.VolBtn.RaiseEvent(down);
            if (!down.Handled) bar.VolBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Flush();
        }
        try
        {
            top.SetValue(Application.Current, bar);
            bar.Show();
            Flush();
            Check(!bar.VolPopup.IsOpen && !bar.CcPopup.IsOpen, "open on load");
            Press(100);
            Check(bar.VolPopup.IsOpen && bar.VolPopup.Child.IsVisible && ccOpens == 0 && output.Reads == 1 &&
                output.Writes == 0 && bar.VolPercent.Text == "50%", "first click must read only master volume");
            Check(Mouse.Captured == null, "popup stole mouse capture from the anchor");
            PressAt(bar.VolCard);
            PressAt(bar.VolAdjust);
            PressAt(bar.VolMute);
            PressAt(bar.VolText);
            PressAt(bar.VolGlyph);
            Check(bar.VolPopup.IsOpen && closes == 0 && output.Writes == 0, "panel closed on an inside press");
            // In the original failure WPF delivered a second Click with NO
            // PreviewMouseDown at the button. Exercise that route explicitly.
            var hold = new DispatcherFrame();
            var release = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(440) };
            release.Tick += (_, _) => { release.Stop(); hold.Continue = false; };
            release.Start();
            Dispatcher.PushFrame(hold);
            Check(bar.VolPopup.IsOpen && closes == 0, "press closed the panel before release");
            bar.VolBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Flush();
            Check(!bar.VolPopup.IsOpen && opens == 1 && closes == 1, "release reopened popup");
            Press(201);
            Check(bar.VolPopup.IsOpen && opens == 2, "fresh click ignored");
            Press(202);
            Check(!bar.VolPopup.IsOpen && opens == closes, "second click failed");
            output.Missing = true;
            Press(300);
            Check(bar.VolUnavailable.IsVisible && !bar.VolMute.IsEnabled, "missing device on click");
            output.Missing = false;
            bar.CcBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Flush();
            Check(!bar.VolPopup.IsOpen && bar.CcPopup.IsOpen && bar.CcMain.IsVisible && ccOpens == 1,
                "control center no longer opens independently");
            Press(400);
            Check(bar.VolPopup.IsOpen && !bar.CcPopup.IsOpen && ccOpens == 1, "panel overlap");
            PressAt(bar.CcBtn);
            Flush();
            Check(!bar.VolPopup.IsOpen && opens == closes && output.Writes == 0, "another button failed to dismiss panel");
            bar.CcBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Flush();
            Check(bar.CcPopup.IsOpen && ccOpens == 2, "rapid return to the control center ignored");
            bar.CcPopup.IsOpen = false;
            Flush();

            // Only simulate callbacks. No hardware subscription, hooks or real hotkeys.
            instance.SetValue(null, hud);
            running.SetValue(null, true);
            Check(VolumeHud.Level(VolumeHud.Kind.Volume, 31, force: true) && hud.IsVisible, "passive volume missing");
            Press(500);
            Check(bar.VolPopup.IsOpen && !hud.IsVisible, "old volume HUD obscures slider");
            output.Level = 76;
            Check(VolumeHud.Level(VolumeHud.Kind.Volume, output.Level) && !hud.IsVisible &&
                bar.VolPercent.Text == "76%" && bar.VolSlider.Value == 76 && output.Writes == 0, "inline readback");
            bar.VolAdjust.Value = 70;
            Check(output.Level == 70 && output.Writes == 1 && !hud.IsVisible && bar.VolPopup.IsOpen, "duplicate HUD during adjustment");
            Check(VolumeHud.Level(VolumeHud.Kind.Brightness, 37, force: true) && hud.IsVisible, "brightness suppressed");
            Press(600);
            Press(601);
            Check(bar.VolPopup.IsOpen && hud.IsVisible, "opening volume hid brightness");
            typeof(TopBar).GetMethod("CloseAllPopups", flags)!.Invoke(bar, null);
            Flush();
            Check(!bar.VolPopup.IsOpen && opens == closes, "outside dismissal");
            Check(VolumeHud.Level(VolumeHud.Kind.Volume, 34, force: true) && hud.IsVisible, "passive HUD not restored");
            Console.WriteLine($"PASS  volume opens {opens}, closes {closes}, control center opens {ccOpens}, writes {output.Writes}");
        }
        finally
        {
            bar.VolPopup.IsOpen = bar.CcPopup.IsOpen = false;
            if (running.GetValue(null) is true) VolumeHud.Stop(); else hud.Close();
            top.SetValue(Application.Current, null);
            bar.Close();
            strip.Close();
        }
    }
}
