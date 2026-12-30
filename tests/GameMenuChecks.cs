using System;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace WinBar.Tests;

// Exercise the real menu and button event handlers on an invisible offscreen bar. No
// pointer movement, global hooks, real game, shell or user configuration.
internal static class GameMenuChecks
{
    internal static void Run()
    {
        var strip = new Window();
        var bar = new TopBar(strip)
        {
            Topmost = false, ShowActivated = false, Opacity = 0, Left = -20000, Top = -20000
        };
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var menu = (ContextMenu)typeof(TopBar).GetField("_hotkeyMenu", flags)!.GetValue(bar)!;
        menu.Opacity = 0;
        bool quiet = App.Config.QuietGames, auto = App.Config.PauseHotkeysInGames;
        bool manual = Hotkeys.ManualPaused;
        var game = Hotkeys.PausedFor;
        int opened = 0, closed = 0;
        menu.Opened += (_, _) => opened++;
        menu.Closed += (_, _) => closed++;
        static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("Game menu: " + message);
        }

        void Flush()
        {
            // Let the popup finish its asynchronous open/close cycle. Checking
            // IsOpen alone before the dispatcher runs misses a second animation.
            bar.Dispatcher.Invoke(DispatcherPriority.ContextIdle, new Action(() => { }));
            if (menu.IsOpen || opened == closed) return;
            var frame = new DispatcherFrame();
            var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            void Stop(object? sender, RoutedEventArgs e) => frame.Continue = false;
            timeout.Tick += (_, _) => frame.Continue = false;
            menu.Closed += Stop;
            timeout.Start();
            try { Dispatcher.PushFrame(frame); }
            finally { timeout.Stop(); menu.Closed -= Stop; }
            Check(!menu.IsOpen && opened == closed, $"popup did not finish closing ({opened}/{closed})");
        }

        static MouseButtonEventArgs Args(MouseButton button, int stamp, RoutedEvent route) =>
            new(Mouse.PrimaryDevice, stamp, button) { RoutedEvent = route };

        void Click(MouseButton button, int stamp, bool dismissed = false, int hold = 60)
        {
            // A captured context menu gets this before WPF can deliver the
            // original press to its placement target. Simulate both orderings.
            if (dismissed)
            {
                menu.RaiseEvent(Args(button, stamp, Mouse.PreviewMouseDownOutsideCapturedElementEvent));
                menu.IsOpen = false;
            }
            var down = Args(button, stamp, Mouse.PreviewMouseDownEvent);
            bar.HotkeyBtn.RaiseEvent(down);
            if (button == MouseButton.Right)
            {
                var up = Args(button, stamp + hold, UIElement.MouseRightButtonUpEvent);
                bar.HotkeyBtn.RaiseEvent(up);
                Check(up.Handled, "right-click bubbled to top bar menu");
            }
            else if (!down.Handled) bar.HotkeyBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Flush();
            if (menu.IsOpen) Check(Mouse.Captured == menu, "menu failed to capture input");
        }

        try
        {
            bar.Show();
            Flush();
            App.Config.QuietGames = false;
            Hotkeys.SetManualPaused(false);
            Hotkeys.SetPausedFor("WinBarTestGame.exe");
            typeof(TopBar).GetMethod("UpdateHotkeyState", flags)!.Invoke(bar, null);
            Check(bar.HotkeyGlyph.Text == "\uE7FC", "no game icon");
            Click(MouseButton.Left, 1000);
            Check(menu.IsOpen && menu.Items.Count >= 2 && !Hotkeys.ManualPaused, "left did not expand game settings");
            Click(MouseButton.Left, 1200, dismissed: true, hold: 1400);
            Check(!menu.IsOpen && !Hotkeys.ManualPaused, "long left press reopened settings");
            Click(MouseButton.Right, 2601);
            Check(menu.IsOpen, "immediate independent right-click ignored");
            Click(MouseButton.Right, 2750, dismissed: true, hold: 1400);
            Check(!menu.IsOpen, "long right press reopened settings");
            Click(MouseButton.Left, 4200);
            Click(MouseButton.Right, 4300);
            Check(!menu.IsOpen && !Hotkeys.ManualPaused, "cross-button dismissal");
            Click(MouseButton.Right, 4500);
            menu.RaiseEvent(Args(MouseButton.Right, 4700, Mouse.PreviewMouseDownOutsideCapturedElementEvent));
            menu.IsOpen = false;
            bar.HotkeyBtn.RaiseEvent(Args(MouseButton.Right, 4800, UIElement.MouseRightButtonUpEvent));
            Flush();
            Check(!menu.IsOpen, "release alone reopened menu");
            Click(MouseButton.Left, 4801);
            Check(menu.IsOpen, "fresh press after dismissal blocked");
            menu.IsOpen = false; // Escape, menu item or loss of focus.
            Flush();
            Click(MouseButton.Left, 4900);
            Check(menu.IsOpen, "fresh press after Escape blocked");
            Click(MouseButton.Left, 5100);
            Check(!menu.IsOpen && !Hotkeys.ManualPaused, "repeat click toggled manual pause");

            Hotkeys.SetPausedFor(null);
            Check(!Hotkeys.Paused, "game left hotkeys paused");
            Click(MouseButton.Left, 5400);
            Check(Hotkeys.ManualPaused && !menu.IsOpen, "ordinary hotkey click changed");
            Click(MouseButton.Left, 5600);
            Check(!Hotkeys.Paused, "ordinary hotkeys did not resume");
            Click(MouseButton.Right, 5800);
            Check(menu.IsOpen, "ordinary settings inaccessible");
            Click(MouseButton.Left, 6000, dismissed: true);
            Check(!menu.IsOpen && !Hotkeys.ManualPaused && App.Config.PauseHotkeysInGames == auto,
                "closing settings changed manual or automatic pause");
            Check(opened == 7 && closed == 7, $"unexpected popup cycles, opens {opened}, closes {closed}");
            Console.WriteLine($"PASS  game menu, opens {opened}, closes {closed}");
        }
        finally
        {
            menu.IsOpen = false;
            Hotkeys.SetPausedFor(game);
            Hotkeys.SetManualPaused(manual);
            App.Config.QuietGames = quiet;
            bar.Close();
            strip.Close();
        }
    }
}
