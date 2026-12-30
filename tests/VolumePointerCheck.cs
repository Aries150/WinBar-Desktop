using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace WinBar.Tests;

// Optional real-pointer smoke check. Never writes to system volume. Exercise
// the original TopBar and its popup on a test window with a taskbar entry.
internal static class VolumePointerCheck
{
    internal static void Run()
    {
        var strip = new Window();
        int writes = 0, opened = 0, closed = 0, down = 0, clicked = 0;
        var bar = new TopBar(strip)
        {
            Speakers = new(() => (50, false), _ => writes++, _ => writes++),
            Title = "WinBar Volume Toggle Check", Topmost = false, ShowActivated = false, ShowInTaskbar = true,
            Left = 65, Top = 128, WindowStyle = WindowStyle.SingleBorderWindow, Background = Brushes.DimGray
        };
        bar.Pill.Background = new SolidColorBrush(Color.FromRgb(38, 39, 43));
        bar.Pill.ContextMenu = null;
        bar.DisplayVolume((50, false));
        bar.BatText.Text = "95%";
        bar.BatFill.Width = 18;
        foreach (UIElement c in bar.LeftTools.Children)
            if (c != bar.VolBtn) c.IsHitTestVisible = false;
        bar.RightTools.IsHitTestVisible = false;
        Motion.Attach(bar.VolPopup);
        var frame = new DispatcherFrame();
        var expire = new DispatcherTimer { Interval = TimeSpan.FromSeconds(75) };
        expire.Tick += (_, _) => frame.Continue = false;
        var finish = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        finish.Tick += (_, _) => frame.Continue = false;
        void Trace(string evt) => Console.WriteLine($"{Environment.TickCount64} {evt} open={bar.VolPopup.IsOpen} visible={bar.VolCard.IsVisible} opens={opened} closes={closed} downs={down} clicks={clicked} writes={writes}");
        bar.VolBtn.AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler((_, e) =>
        {
            down++;
            // The isolated host has no shell polling timer. Route a real hit
            // through the same check as App.PollButtons before button release.
            var pos = bar.VolBtn.PointToScreen(e.GetPosition(bar.VolBtn));
            var cursor = new Native.POINT { X = (int)Math.Round(pos.X), Y = (int)Math.Round(pos.Y) };
            bar.DismissVolumeOutside(Native.WindowFromPoint(cursor), cursor);
            Trace($"speaker down t={e.Timestamp} handled={e.Handled}");
        }), true);
        bar.VolBtn.AddHandler(Button.ClickEvent, new RoutedEventHandler((_, _) =>
        {
            clicked++;
            Trace("button click");
            if (clicked >= 2) finish.Start();
        }), true);
        bar.VolPopup.AddHandler(Mouse.PreviewMouseDownOutsideCapturedElementEvent,
            new MouseButtonEventHandler((_, e) => Trace($"popup outside down t={e.Timestamp}")), true);
        bar.VolPopup.Opened += (_, _) => { opened++; Trace("popup opened"); };
        bar.VolPopup.Closed += (_, _) => { closed++; Trace("popup closed"); };
        bar.Closed += (_, _) => frame.Continue = false;
        try
        {
            bar.Show();
            Trace("ready");
            expire.Start();
            Dispatcher.PushFrame(frame);
            Trace("result");
            if (down != 2 || clicked != 2 || opened != 1 || closed != 1 || bar.VolPopup.IsOpen || bar.VolCard.IsVisible || writes != 0)
                throw new InvalidOperationException("Expected two real presses to produce exactly one open and one close.");
            Console.WriteLine("PASS  real pointer first opens, second closes without reopening");
        }
        finally
        {
            expire.Stop();
            finish.Stop();
            bar.VolPopup.IsOpen = false;
            bar.Close();
            strip.Close();
        }
    }
}
