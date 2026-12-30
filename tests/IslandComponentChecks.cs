using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace WinBar.Tests;

internal static class IslandComponentChecks
{
    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException("Island: " + reason);
    }

    internal static void Run()
    {
        var now = DateTimeOffset.UtcNow;
        using var observer = new AccessoryActivity(listen: false);
        var bose = AccessoryActivity.Classify("Bose QC Headphones")!.Value;
        var ps = AccessoryActivity.Classify("DualSense Wireless Controller")!.Value;
        var xbox = AccessoryActivity.Classify("Xbox Wireless Controller")!.Value;
        Check(bose.Source == LiveSource.Headphones && ps.Source == LiveSource.DualSense && xbox.Source == LiveSource.Xbox,
            "model mapping");
        Check(AccessoryActivity.Classify("Nintendo Switch Pro Controller") == null &&
              AccessoryActivity.Classify("Virtual Xbox Controller") == null && AccessoryActivity.Classify("Keyboard") == null &&
              AccessoryActivity.Classify("DS5") == ps, "unrelated hardware or DS5");
        Check(AccessoryActivity.Capacity(1, 3) == null && AccessoryActivity.Capacity(850, 1000) == 85 &&
              AccessoryActivity.Capacity(102, 100) == null && AccessoryActivity.Capacity(0, 0) == null, "unreliable battery scale");
        Check(observer.Compare([], now).Length == 0, "initial device inventory announced");
        var devices = observer.Compare([bose with { Battery = 85 }, ps, xbox, xbox with { Battery = 12 }], now);
        Check(devices.Length == 3 && devices[0].Status == "85%" && devices[1].Status == "已连接" &&
              devices[2].Status == "12%" && devices[2].Detail!.Contains("电量较低"), "connected state, battery fallback or deduplication");
        Check(observer.Compare([bose, ps, xbox], now).Length == 0, "duplicate device notification");
        var filled = observer.Compare([bose, ps with { Battery = 66 }, xbox], now.AddSeconds(1));
        Check(filled is [{ Source: LiveSource.DualSense, Status: "66%" }] && filled[0].AlertTime == devices[1].AlertTime,
            "delayed battery should update the existing connection");
        var removed = observer.Compare([ps, xbox], now.AddSeconds(2));
        Check(removed is [{ Phase: LivePhase.Disconnected, Source: LiveSource.Headphones, Indicator: null }],
            "disconnect retained a stale battery");
        TransferChecks.Display(devices, now, "island-accessories");
        TransferChecks.Display(removed, now.AddSeconds(2), "island-disconnect");

        var power = new PowerActivity();
        Native.SYSTEM_POWER_STATUS State(byte ac, byte flag, byte level) =>
            new() { ACLineStatus = ac, BatteryFlag = flag, BatteryLifePercent = level };
        Check(power.Observe(State(1, 1, 95), now) == null && !PowerActivity.Charging(State(1, 1, 95)) &&
              !PowerActivity.HasBattery(State(1, 255, 95)) && !PowerActivity.HasBattery(State(0, 128, 0)) &&
              power.Observe(State(255, 0, 73), now) == null && power.Observe(State(0, 1, 255), now) == null,
            "unknown status, no battery or firmware limit");
        var battery = power.Observe(State(0, 1, 74), now)!;
        Check(battery.Phase == LivePhase.Disconnected && battery.Status == "74%", "unplug");
        var charging = power.Observe(State(1, 9, 74), now)!;
        Check(charging.Caption == "正在充电" && charging.Status == "74%" &&
            power.Observe(State(1, 9, 75), now) == null &&
            power.Observe(State(1, 1, 100), now)?.Caption == "电池已充满" &&
            power.Observe(State(1, 1, 100), now) == null, "charging transitions replayed or missed");
        power.Observe(State(0, 1, 95), now);
        var held = power.Observe(State(1, 1, 95), now)!;
        Check(held is { Caption: "已接通电源", BatteryCharging: false }, "plugged was mistaken for charging");
        TransferChecks.Display([held], now, "island-adapter");
        var alerts = new IslandAlerts(now.AddSeconds(-1));
        Check(alerts.Next([charging], now, true) == charging, "charging event ignored");
        var question = new LiveActivity(LiveSource.Codex, LivePhase.Waiting, now, ThreadId: "sample");
        Check(alerts.Next([charging, question], now, true) == question, "charging hid input");
        Check(alerts.Next([charging], now, true) == null, "charging replayed over input");
        TransferChecks.Display([charging], now, "island-power");
        TransferChecks.Display([battery], now, "island-unplugged");
        var sample = new ActivityCapsule();
        sample.Render([charging], now, charging);
        var face = (Border)sample.Content;
        var sweep = face.Background;
        Check(!SystemParameters.ClientAreaAnimation || sweep is LinearGradientBrush, "missing power animation");
        sample.Render([charging], now.AddSeconds(1), charging);
        Check(face.Background == sweep, "power animation restarted on tick");
        sample.Clear();
        Check(face.Background == Brushes.Black, "charging color leaked to next activity");
        var frames = new StackPanel { Width = 268 };
        foreach (double x in new[] { -.5, -.23, 0, .23, .5 })
        {
            var frame = new ActivityCapsule { Margin = new Thickness(6, 4, 6, 4) };
            frame.Render([charging], now, charging, animate: false);
            var bg = (Border)frame.Content;
            var beam = new TranslateTransform(x, 0);
            bg.Background = ActivityCapsule.ChargeBrush(beam, false);
            bg.BorderBrush = ActivityCapsule.ChargeBrush(beam, true);
            frames.Children.Add(frame);
        }
        BarViewChecks.Layout(frames);
        BarViewChecks.Save(frames, "island-charge-frames");
    }

    // Opt-in preview of the actual WPF animation. Dispatch frames offscreen,
    // without showing the top bar or changing the computer's power state.
    internal static void PowerFrames(string folder)
    {
        var now = DateTimeOffset.UtcNow;
        var power = new PowerActivity();
        power.Observe(new() { ACLineStatus = 0, BatteryFlag = 1, BatteryLifePercent = 74 }, now);
        var item = power.Observe(new() { ACLineStatus = 1, BatteryFlag = 9, BatteryLifePercent = 74 }, now)!;
        var capsule = new ActivityCapsule { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var panel = new Border { Width = 284, Height = 54, Child = capsule, Background = ActivityMark.Paint(0x26272B) };
        capsule.Render([item], now, animate: false);
        BarViewChecks.Layout(panel);
        BarViewChecks.Save(panel, "still", folder);
        capsule.Render([item], now, item);
        var frames = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(12) };
        var watch = Stopwatch.StartNew();
        int last = -1;
        timer.Tick += (_, _) =>
        {
            int index = Math.Min(59, (int)(watch.Elapsed.TotalSeconds * 30));
            if (index <= last) return;
            while (last < index) BarViewChecks.Save(panel, $"frame-{++last:D3}", folder);
            if (last == 59) { timer.Stop(); frames.Continue = false; }
        };
        timer.Start();
        Dispatcher.PushFrame(frames);
        Console.WriteLine($"Charge preview: {last + 1} frames, motion enabled={SystemParameters.ClientAreaAnimation}");
    }

    // No pairing, radio access request, sensor stream or controller input.
    // Only report recognizable model families, not adapter or hardware IDs.
    internal static void HardwareProbe()
    {
        Check(Native.GetSystemPowerStatus(out var p), "power status unavailable");
        Console.WriteLine($"Battery present={PowerActivity.HasBattery(p)} AC={p.ACLineStatus} charging={PowerActivity.Charging(p)}");
        using var observer = new AccessoryActivity();
        var paired = Task.Run(() => Bluetooth.PairedAsync(true)).WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
        foreach (var item in paired)
        {
            if (AccessoryActivity.Classify(item.Name, item.IsAudio) is not { } model) continue;
            Console.WriteLine($"Paired {model.Name} classic={item.ClassicId != null} LE={item.LeId != null} connected={item.Connected}");
        }
        var time = Stopwatch.StartNew();
        int changes = 0;
        do
        {
            changes += observer.Poll(DateTimeOffset.UtcNow).Length;
            Thread.Sleep(100);
        } while (time.Elapsed.TotalSeconds < 12 && (time.Elapsed.TotalSeconds < 3 || observer.ReadyWatchers < 2 || !observer.Idle));
        Console.WriteLine($"Watchers ready={observer.ReadyWatchers} models={observer.ActiveModels} changes={changes} idle={observer.Idle}");
        var snapshot = Task.Run(AccessoryActivity.SnapshotAsync).WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
        Check(snapshot != null && observer.ActiveModels != null, "device inventory did not initialize");
        foreach (var current in snapshot!.DistinctBy(x => x.Name))
            Console.WriteLine($"Available {current.Name} reportsBattery={current.Battery.HasValue}");
    }
}
