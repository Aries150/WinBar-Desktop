using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Enumeration;
using Windows.Gaming.Input;

namespace WinBar;

// Only enumerates paired Bluetooth endpoints and game controllers. Never
// requests radio access, creates a connection or reads any controller input.
internal sealed class AccessoryActivity : IDisposable
{
    internal readonly record struct Item(LiveSource Source, string Name, int? Battery = null);
    private readonly List<DeviceWatcher> _watchers = [];
    private readonly Dictionary<string, DateTimeOffset> _waitingForBattery = new();
    private Dictionary<string, Item>? _previous;
    private Task<Item[]?>? _reading;
    private long _due;
    private bool _disposed;
    private bool _gameEvents;
    internal int ReadyWatchers => _watchers.Count(w => w.Status == DeviceWatcherStatus.EnumerationCompleted);
    internal int? ActiveModels => _previous?.Count;
    internal bool Idle => _reading == null && Interlocked.Read(ref _due) == 0;

    internal AccessoryActivity(bool listen = true)
    {
        if (!listen) return;
        Watch(Bluetooth.WatchPairedClassic);
        Watch(Bluetooth.WatchPairedLe);
        try
        {
            RawGameController.RawGameControllerAdded += ControllerChanged;
            _gameEvents = true;
            RawGameController.RawGameControllerRemoved += ControllerChanged;
        }
        catch (Exception e) { Config.Log("Controller events: " + e.GetType().Name); }
        Interlocked.Exchange(ref _due, Environment.TickCount64);
    }

    private void Watch(Func<DeviceWatcher> create)
    {
        try
        {
            var watcher = create();
            _watchers.Add(watcher);
            watcher.Added += Added;
            watcher.Updated += Updated;
            watcher.Removed += Removed;
            watcher.Start();
        }
        catch (Exception e) { Config.Log("Accessory events: " + e.GetType().Name); }
    }

    private void Added(DeviceWatcher watcher, DeviceInformation info) => Changed();
    private void Removed(DeviceWatcher watcher, DeviceInformationUpdate update) => Changed();
    private void Updated(DeviceWatcher watcher, DeviceInformationUpdate update)
    {
        if (Bluetooth.ConnectionChanged(update)) Changed();
    }
    private void ControllerChanged(object? sender, RawGameController pad) => Changed();
    internal void Changed() => Interlocked.Exchange(ref _due, Environment.TickCount64 + 650);

    // A dual-mode controller can appear in both Windows APIs. Canonical model
    // names keep the two notifications together and avoid exposing a custom name.
    internal static Item? Classify(string name, bool audio = false)
    {
        bool Has(string value) => name.Contains(value, StringComparison.OrdinalIgnoreCase);
        if (Has("Switch") || Has("Nintendo") || Has("virtual") || Has("synthetic") || Has("driver")) return null;
        if (Has("DualSense") || name.Equals("DS5", StringComparison.OrdinalIgnoreCase))
            return new(LiveSource.DualSense, Has("Edge") ? "DualSense Edge" : "DualSense");
        if (Has("Xbox") && (Has("controller") || Has("gamepad") || Has("手柄") || Has("控制器")))
            return new(LiveSource.Xbox, "Xbox 手柄");
        if (Has("Bose") && (Has("QC") || Has("QuietComfort") || Has("Headphone") || Has("Earbud") || audio))
            return new(LiveSource.Headphones, Has("Ultra") ? "Bose QC Ultra" :
                Has("QC") || Has("QuietComfort") ? "Bose QC" : "Bose 耳机");
        if (audio && !Has("Speaker") && !Has("音箱")) return new(LiveSource.Headphones, "蓝牙耳机");
        return null;
    }

    internal static int? Capacity(int? remaining, int? full) =>
        full >= 100 && remaining >= 0 && remaining <= full
            ? (int)Math.Round(remaining.Value * 100d / full.Value) : null;

    internal static async Task<Item[]?> SnapshotAsync()
    {
        var results = new List<Item>();
        try
        {
            var paired = await Bluetooth.PairedAsync(inventoryOnly: true);
            foreach (var d in paired)
            {
                if (!d.Connected || Classify(d.Name, d.IsAudio) is not { } item) continue;
                if (item.Source == LiveSource.Headphones && d.ClassicId == null && !d.IsAudio) continue;
                int? level = null;
                try { level = await Bluetooth.BatteryAsync(d.Container); } catch (Exception) { }
                results.Add(item with { Battery = level });
            }
        }
        catch (Exception) { return null; }
        try
        {
            foreach (var controller in RawGameController.RawGameControllers)
            {
                if (Classify(controller.DisplayName) is not { Source: LiveSource.Xbox or LiveSource.DualSense } item)
                    continue;
                int? level = null;
                try
                {
                    var report = controller.TryGetBatteryReport();
                    if (report != null)
                        level = Capacity(report.RemainingCapacityInMilliwattHours, report.FullChargeCapacityInMilliwattHours);
                }
                catch (Exception) { }
                results.Add(item with { Battery = level });
            }
        }
        catch (Exception) { /* Bluetooth-only systems can still report a controller. */ }
        return results.ToArray();
    }

    internal LiveActivity[] Compare(IEnumerable<Item> reports, DateTimeOffset now)
    {
        var current = reports.GroupBy(i => i.Name).ToDictionary(g => g.Key,
            g => g.OrderByDescending(i => i.Battery is >= 0 and <= 100).First());
        var previous = _previous;
        _previous = current;
        if (previous == null) return [];
        var changes = new List<LiveActivity>();
        foreach (var pair in previous)
            if (!current.ContainsKey(pair.Key))
            {
                _waitingForBattery.Remove(pair.Key);
                changes.Add(new(pair.Value.Source, LivePhase.Disconnected, now, Title: pair.Value.Name,
                    Detail: "已与这台电脑断开连接", InstanceId: pair.Key));
            }
        foreach (var pair in current)
        {
            var item = pair.Value;
            string? indicator = item.Battery is >= 0 and <= 100 ? item.Battery + "%" : null;
            DateTimeOffset connected = now;
            if (previous.ContainsKey(pair.Key))
            {
                if (!_waitingForBattery.TryGetValue(pair.Key, out connected) || indicator == null) continue;
                _waitingForBattery.Remove(pair.Key);
                if (now - connected >= TimeSpan.FromSeconds(6)) continue;
            }
            else if (indicator == null)
            {
                // A driver may publish capacity a little later than the link.
                // Retry once. Reuse the first timestamp to update the same cue.
                _waitingForBattery[pair.Key] = now;
                Interlocked.CompareExchange(ref _due, Environment.TickCount64 + 900, 0);
            }
            string detail = item.Source == LiveSource.Headphones ? "蓝牙耳机已连接" : "游戏手柄已连接";
            if (indicator != null && item.Battery <= 15) detail += " · 电量较低";
            changes.Add(new(item.Source, LivePhase.Connected, connected, Title: item.Name, Detail: detail,
                InstanceId: pair.Key, Indicator: indicator));
        }
        return changes.ToArray();
    }

    // Never block an island refresh on the Bluetooth stack. A scan is queued
    // only at initialization or on a device event, after the connection settles.
    internal LiveActivity[] Poll(DateTimeOffset now)
    {
        if (_disposed) return [];
        if (_reading is { IsCompleted: true } task)
        {
            _reading = null;
            if (task.IsCompletedSuccessfully && task.Result != null) return Compare(task.Result, now);
            _ = task.Exception;
        }
        long due = Interlocked.Read(ref _due);
        if (_reading == null && due != 0 && Environment.TickCount64 >= due &&
            Interlocked.CompareExchange(ref _due, 0, due) == due)
            _reading = Task.Run(SnapshotAsync);
        return [];
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (var watcher in _watchers)
        {
            try
            {
                watcher.Added -= Added;
                watcher.Updated -= Updated;
                watcher.Removed -= Removed;
                if (watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
                    watcher.Stop();
            }
            catch (Exception) { }
        }
        _watchers.Clear();
        if (_gameEvents)
        {
            try
            {
                RawGameController.RawGameControllerAdded -= ControllerChanged;
                RawGameController.RawGameControllerRemoved -= ControllerChanged;
            }
            catch (Exception) { }
            _gameEvents = false;
        }
    }
}
