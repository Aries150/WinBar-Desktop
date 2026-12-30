using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Kind = WinBar.VolumeHud.Kind;

namespace WinBar.Tests;

internal static class HudChecks
{
    private const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    private static FieldInfo Field(string name) => typeof(VolumeHud).GetField(name, Flags)!;
    private static T Get<T>(VolumeHud? hud, string name) => (T)Field(name).GetValue(hud)!;
    private static VolumeHud NewPanel() => (VolumeHud)Activator.CreateInstance(typeof(VolumeHud), true)!;
    private static void Check(bool ok, string problem)
    {
        if (!ok) throw new InvalidOperationException("HUD: " + problem);
    }

    internal static void Run()
    {
        Check(WinKeyPeek.IsVolumeKey(0xAD) && WinKeyPeek.IsVolumeKey(0xAE) && WinKeyPeek.IsVolumeKey(0xAF)
            && !WinKeyPeek.IsVolumeKey(0x41) && !WinKeyPeek.IsVolumeKey(0xB0), "media key selection");
        Check(VolumeHud.DetectKind(true, true, (10, false), (11, false), 50, 60) == Kind.None,
            "ambiguous native host during a drag");
        Check(VolumeHud.DetectKind(false, false, (10, false), (10, true), 40, 40) == Kind.Volume, "mute classification");
        Check(VolumeHud.DetectKind(false, false, (10, true), (10, true), 40, 50) == Kind.Brightness, "screen level");
        Check(!VolumeHud.Level(Kind.Volume, 42, force: true), "disabled feature opened a window");

        var screen = new Size(2560, 1600);
        Check(VolumeHud.IndicatorBounds(new Rect(1153, 1437, 254, 91), screen, 1.5), "150% display indicator");
        Check(VolumeHud.IndicatorBounds(new Rect(810, 980, 300, 64), new Size(1920, 1080), 1), "100% display indicator");
        Check(!VolumeHud.IndicatorBounds(new Rect(1115, 0, 330, 100), screen, 1.5) &&
            !VolumeHud.IndicatorBounds(new Rect(0, 0, 2560, 1600), screen, 1.5) &&
            !VolumeHud.IndicatorBounds(new Rect(2000, 1410, 250, 91), screen, 1.5),
            "snap layout or unrelated window classified as an indicator");
        var original = Theme.Appearance;
        try
        {
            foreach (string mode in new[] { "dark", "light" })
            {
                Theme.Load(Application.Current, mode);
                Render();
            }
        }
        finally { Theme.Load(Application.Current, original); }
    }

    private static void Render()
    {
        var hud = NewPanel();
        var card = (FrameworkElement)hud.Content;
        var panel = new Border
        {
            Background = new SolidColorBrush(Theme.Dark ? Color.FromRgb(39, 42, 53) : Color.FromRgb(219, 224, 234))
        };
        hud.Content = null;
        panel.Child = card;
        panel.Width = hud.Width;
        var track = Get<Border>(hud, "_track");
        var fill = Get<Border>(hud, "_fill");
        foreach (var (kind, level, muted, name) in new[]
        {
            (Kind.Volume, 66, false, "sound"), (Kind.Volume, 66, true, "muted"),
            (Kind.Brightness, 50, false, "brightness"), (Kind.Brightness, 0, false, "minimum"),
            (Kind.Volume, 100, false, "maximum")
        })
        {
            hud.DrawLevel(kind, level, muted);
            panel.Measure(new Size(hud.Width, double.PositiveInfinity));
            panel.Arrange(new Rect(panel.DesiredSize));
            panel.UpdateLayout();
            var title = Get<TextBlock>(hud, "_title");
            Check(title.Foreground == Application.Current.FindResource("Fg") && title.Foreground == fill.Background,
                "title lost the theme foreground");
            Check(title.Text == (kind == Kind.Volume ? "音量" : "屏幕亮度"), "incorrect title");
            Check(Get<TextBlock>(hud, "_value").Text == (muted ? "静音" : level+"%"), "stale percentage");
            Check(Math.Abs(fill.ActualWidth - track.ActualWidth * level / 100) < 1.01 && track.ActualWidth > 165,
                $"wrong fill {fill.ActualWidth}/{track.ActualWidth}");
            if (Environment.GetEnvironmentVariable("WINBAR_TEST_UI") is not { Length: > 0 } target) continue;
            var frame = new RenderTargetBitmap((int)(hud.Width*2), (int)Math.Ceiling(panel.ActualHeight*2), 192, 192, PixelFormats.Pbgra32);
            frame.Render(panel);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(frame));
            using var file = File.Create(Path.Combine(target, "hud-"+name+(Theme.Dark ? "" : "-light")+".png"));
            png.Save(file);
        }
        hud.Close();
    }

    private static void Pump(int ms)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    // Optional integration check. No key injection, no SET calls and no Explorer
    // hooks. The invisible click-through card uses the real window lifecycle.
    internal static void Devices()
    {
        var ui = Dispatcher.CurrentDispatcher;
        var old = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(ui));
        var game = Hotkeys.PausedFor;
        var down = typeof(App).GetField("_lastPointerDown", Flags)!;
        var saved = down.GetValue(null);
        var hud = NewPanel();
        ((UIElement)hud.Content).Opacity = 0;
        Field("_instance").SetValue(null, hud);
        Field("_running").SetValue(null, true);
        try
        {
            typeof(VolumeHud).GetMethod("Connect", Flags)!.Invoke(null, null);
            var audio = Get<AudioController.LevelMonitor>(null, "_audio");
            for (int n=0; n<70 && Field("_lastBrightness").GetValue(null) == null; n++) Pump(100);
            bool subscribed = Field("_brightnessEvents").GetValue(null) != null;
            Console.WriteLine($"Audio={audio.Listening}, default tracking={audio.FollowsDefault}, brightness={subscribed}, "+
                $"readable={Field("_lastBrightness").GetValue(null) != null}, idle visible={hud.IsVisible}");
            Check(audio.Listening && audio.FollowsDefault && subscribed, "device subscriptions missing");
            Check(!hud.IsVisible, "baseline shown as user input");
            ((AudioController.IDeviceEvents)audio).OnDefaultDeviceChanged(0, 0, IntPtr.Zero);
            Pump(140);
            Check(audio.Listening && !hud.IsVisible, "default device refresh");
            Hotkeys.SetPausedFor("WinBarTestGame.exe");
            down.SetValue(null, Environment.TickCount64);
            Check(Hotkeys.Paused && App.RecentPointerPress, "game input was not simulated");
            Check(VolumeHud.Level(Kind.Volume, 62, false, true), "game volume not visible while clicking");
            Pump(180);
            var h = new WindowInteropHelper(hud).Handle;
            long ex = Native.GetWindowLongPtr(h, -20).ToInt64();
            Check(Native.GetForegroundWindow() != h && (ex & 0x08000028) == 0x08000028,
                "slot must not activate, accept a click or lose topmost");
            Check(hud.Opacity > .95 && hud.Left > SystemParameters.WorkArea.Right - 310 && hud.Top < 100, "position");
            Check(AudioController.Get() is not null, "no default volume");
            Field("_lastVolume").SetValue(null, null);
            Field("_candidate").SetValue(null, h); // our own window is not a shell flyout
            Field("_candidateAt").SetValue(null, Environment.TickCount64);
            down.SetValue(null, Environment.TickCount64);
            for (int n = 0; n < 80; n++) ((AudioController.IVolumeEvents)audio).OnNotify(IntPtr.Zero);
            Pump(150);
            Check(AudioController.Get() is { } actual &&
                Get<TextBlock>(hud, "_value").Text == (actual.muted ? "静音" : actual.volume+"%"), "device callback readback");
            Check(Get<IntPtr>(null, "_island") == IntPtr.Zero, "non-shell candidate was concealed");
            typeof(VolumeHud).GetMethod("OnObjectShow", Flags)!.Invoke(null,
                new object[] { IntPtr.Zero, 0x8003u, h, 0, 0, 0u, 0u });
            Check(Get<IntPtr>(null, "_candidate") == IntPtr.Zero, "dismissed window remained a candidate");
            Check(VolumeHud.Level(Kind.Brightness, 37, false, true) && Get<TextBlock>(hud, "_value").Text == "37%", "brightness");
            VolumeHud.Observe(Kind.Brightness, 14, sampledAt: 0);
            Check(Get<TextBlock>(hud, "_value").Text == "37%", "older polled brightness overwrote a device event");
            VolumeHud.Observe(Kind.Brightness, 39);
            Check(Get<TextBlock>(hud, "_value").Text == "39%", "silent brightness driver fallback");
            Check(VolumeHud.Level(Kind.Volume, 37, true, force: true) && Get<TextBlock>(hud, "_value").Text == "静音", "mute");
            Check(!VolumeHud.Level(Kind.Volume, 37, true) && !VolumeHud.Level(Kind.Brightness, 101),
                "duplicate or invalid signal");
            typeof(VolumeHud).GetMethod("VolumeKey", Flags)!.Invoke(null, null);
            Pump(200);
            Check(AudioController.Get() is { } current &&
                Get<TextBlock>(hud, "_value").Text == (current.muted ? "静音" : current.volume+"%"), "key readback");
            typeof(VolumeHud).GetMethod("VolumeKey", Flags)!.Invoke(null, null);
            Check(VolumeHud.Level(Kind.Brightness, 63, force: true), "newer brightness change");
            Pump(100);
            Check(Get<TextBlock>(hud, "_value").Text == "63%", "delayed volume key overwrote brightness");
            Field("_checking").SetValue(hud, true);
            Field("_hideAt").SetValue(hud, Environment.TickCount64-1);
            Pump(200);
            Check(Get<bool>(hud, "_hiding"), "slow display query blocked dismissal");
            Field("_checking").SetValue(hud, false);
            Check(VolumeHud.Level(Kind.Brightness, 59, false, true), "interrupt fade");
            Pump(320);
            Check(hud.IsVisible && hud.Opacity > .95 && Get<TextBlock>(hud, "_value").Text == "59%", "interrupted fade hid card");
            Pump(1900);
            Check(!hud.IsVisible && !Get<DispatcherTimer>(hud, "_tick").IsEnabled, "idle timer survived dismissal");
            ((AudioController.IVolumeEvents)audio).OnNotify(IntPtr.Zero);
            VolumeHud.Stop();
            Pump(100);
            Check(!audio.Listening && !audio.FollowsDefault && !VolumeHud.Level(Kind.Volume, 55), "stop did not detach");
            Check(Field("_instance").GetValue(null) == null && Field("_brightnessEvents").GetValue(null) == null,
                "detached events reopened the HUD");
            Console.WriteLine("PASS  click-through / hardware callback / native guard / muted / brightness / direct key / rebind / fade / cleanup");
        }
        finally
        {
            VolumeHud.Stop();
            Hotkeys.SetPausedFor(game);
            down.SetValue(null, saved);
            SynchronizationContext.SetSynchronizationContext(old);
        }
    }
}
