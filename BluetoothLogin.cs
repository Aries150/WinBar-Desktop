using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows.Threading;
using Windows.Devices.Enumeration;

namespace WinBar
{
    // Only active during sign-in. Windows can have reconnected before WinBar started (Added)
    // or do so shortly afterwards (Updated). A manual action always takes precedence.
    internal static class BluetoothLogin
    {
        private static readonly HashSet<Guid> Pending = new();
        private static readonly HashSet<Guid> Connecting = new();
        private static readonly Dictionary<string, DeviceInformation> Devices = new();
        private static readonly DispatcherTimer Timeout = new() { Interval = TimeSpan.FromSeconds(30) };
        private static DeviceWatcher? _watcher;
        private static long _deadline;

        public static void Start(IEnumerable<Guid> selected)
        {
            Pending.UnionWith(selected);
            Pending.Remove(Guid.Empty);
            if (Pending.Count == 0) return;
            try
            {
                _deadline = Environment.TickCount64 + (long)Timeout.Interval.TotalMilliseconds;
                _watcher = Bluetooth.WatchPairedClassic();
                _watcher.Added += Added;
                _watcher.Updated += Updated;
                _watcher.Removed += Removed;
                _watcher.Start();
                Timeout.Tick += Expired;
                Timeout.Start();
            }
            catch (Exception ex) { Config.Log("Bluetooth login: " + ex.GetType().Name); Stop(); }
        }

        public static void Skip(Guid id)
        {
            if (Pending.Remove(id) && Pending.Count == 0) Stop();
        }

        private static void Added(DeviceWatcher sender, DeviceInformation info) =>
            Timeout.Dispatcher.BeginInvoke(() =>
            {
                if (sender != _watcher) return;
                Devices[info.Id] = info;
                Check(info);
            });

        private static void Updated(DeviceWatcher sender, DeviceInformationUpdate update) =>
            Timeout.Dispatcher.BeginInvoke(() =>
            {
                if (sender != _watcher || !Devices.TryGetValue(update.Id, out var info)) return;
                info.Update(update);
                Check(info);
            });

        private static void Removed(DeviceWatcher sender, DeviceInformationUpdate update) =>
            Timeout.Dispatcher.BeginInvoke(() => { if (sender == _watcher) Devices.Remove(update.Id); });

        private static void Check(DeviceInformation info)
        {
            if (Environment.TickCount64 >= _deadline) { Stop(); return; }
            if (Bluetooth.ClassicDevice(info) is { Connected: true, CanDisconnectOnLogin: true } device &&
                Pending.Contains(device.Container) && Connecting.Add(device.Container))
                _ = DisconnectOnce(device);
        }

        private static async Task DisconnectOnce(Bluetooth.Device device)
        {
            // A Bluetooth connection event can precede audio setup. Recheck after the profiles settle.
            await Task.Delay(750);
            Connecting.Remove(device.Container);
            if (App.Exiting || Environment.TickCount64 >= _deadline || !Pending.Contains(device.Container) ||
                !Devices.TryGetValue(device.ClassicId!, out var info) ||
                Bluetooth.ClassicDevice(info) is not { Connected: true, CanDisconnectOnLogin: true } current ||
                current.Container != device.Container) return;
            Skip(device.Container);
            if (!await Bluetooth.DisconnectAsync(device))
                Config.Log("Bluetooth login: audio disconnect not confirmed");
        }

        private static void Expired(object? sender, EventArgs e) => Stop();

        public static void Stop()
        {
            Timeout.Stop();
            Timeout.Tick -= Expired;
            Pending.Clear();
            Connecting.Clear();
            Devices.Clear();
            if (_watcher is not { } watcher) return;
            _watcher = null;
            watcher.Added -= Added;
            watcher.Updated -= Updated;
            watcher.Removed -= Removed;
            try { watcher.Stop(); }
            catch (Exception ex) { Config.Log("Bluetooth login stop: " + ex.GetType().Name); }
        }
    }
}
