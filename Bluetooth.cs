using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;

namespace WinBar
{
    // Both radio panels access this on the dispatcher. Share an in-flight lookup, retry a
    // failed one on the next request, and re-enumerate periodically after device changes.
    internal sealed class DeviceLookup<T>(Func<Task<T?>> find, Action<T> detach) where T : class
    {
        private Task<T?>? _lookup;
        private long _expires;

        public Task<T?> GetAsync()
        {
            if (_lookup is { IsCompleted: false }) return _lookup;
            if (Current is { } device)
            {
                if (Environment.TickCount64 < _expires) return _lookup!;
                Invalidate(device);
            }
            _expires = Environment.TickCount64 + 60_000;
            return _lookup = find();
        }

        public T? Current => _lookup is { IsCompletedSuccessfully: true } ? _lookup.Result : null;

        public void Invalidate(T device)
        {
            if (!ReferenceEquals(Current, device)) return;
            _lookup = null;
            try { detach(device); }
            catch (Exception ex) { Config.Log("Device events: " + ex.Message); }
        }
    }

    /// <summary>The Bluetooth radio, the paired devices (connect, disconnect, battery) and pairing new ones.</summary>
    internal static class Bluetooth
    {
        /// <summary>A device; one that speaks both classic Bluetooth and LE is listed once.</summary>
        public sealed record Device(Guid Container, string Name, string Category, bool Connected, string? ClassicId, string? LeId, int? Battery)
        {
            public bool IsAudio => AudioCategory(Category);
            public bool UsesClassicAudio => IsAudio && ClassicId != null;
            public bool CanDisconnectOnLogin => UsesClassicAudio && Container != Guid.Empty;
        }

        private const string ContainerKey = "System.Devices.Aep.ContainerId", ConnectedKey = "System.Devices.Aep.IsConnected",
            CategoryKey = "System.Devices.Aep.Category",
            BatteryKey = "{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2";   // percent, on one of the device's driver nodes

        #region Radio

        private static readonly DeviceLookup<Radio> Radios = new(FindRadioAsync, r => r.StateChanged -= RadioChanged);
        public static event Action? Changed;

        private static void RadioChanged(Radio sender, object args) => Changed?.Invoke();

        private static async Task<Radio?> FindRadioAsync()
        {
            try
            {
                if (await Radio.RequestAccessAsync() != RadioAccessStatus.Allowed) return null;
                var radio = (await Radio.GetRadiosAsync()).FirstOrDefault(r => r.Kind == RadioKind.Bluetooth);
                if (radio != null) radio.StateChanged += RadioChanged;
                return radio;
            }
            catch (Exception ex) { Config.Log("Bluetooth: " + ex.Message); return null; }
        }

        /// <summary>null when the PC has no Bluetooth radio.</summary>
        public static async Task<bool?> IsOnAsync()
        {
            var r = await Radios.GetAsync();
            if (r == null) return null;
            try { return r.State == RadioState.On; }
            catch (Exception ex) { Radios.Invalidate(r); Config.Log("Bluetooth state: " + ex.Message); return null; }
        }

        public static async Task SetAsync(bool on)
        {
            var r = await Radios.GetAsync();
            if (r == null) return;
            try
            {
                if (await r.SetStateAsync(on ? RadioState.On : RadioState.Off) != RadioAccessStatus.Allowed)
                    Radios.Invalidate(r);
            }
            catch (Exception ex) { Radios.Invalidate(r); Config.Log("Bluetooth set: " + ex.Message); }
        }

        #endregion

        #region Paired devices

        /// <summary>The paired devices: connected ones first, then audio (which connects from here), then by name.</summary>
        public static Task<List<Device>> PairedAsync() => PairedAsync(false);

        // A failed enumeration must not look like every accessory disconnected.
        // The island only queries batteries for the devices it can display.
        internal static async Task<List<Device>> PairedAsync(bool inventoryOnly)
        {
            var found = new Dictionary<Guid, Device>();
            try
            {
                foreach (bool le in new[] { false, true })
                {
                    string selector = le ? BluetoothLEDevice.GetDeviceSelectorFromPairingState(true) : BluetoothDevice.GetDeviceSelectorFromPairingState(true);
                    foreach (var d in await DeviceInformation.FindAllAsync(selector, new[] { ContainerKey, ConnectedKey, CategoryKey }))
                    {
                        if (string.IsNullOrWhiteSpace(d.Name) || Prop(d, ContainerKey) is not Guid id) continue;
                        bool connected = Prop(d, ConnectedKey) is true;
                        var entry = new Device(id, d.Name.Trim(), CategoryOf(d), connected, le ? null : d.Id, le ? d.Id : null, null);
                        found[id] = found.TryGetValue(id, out var known) ? MergePaired(known, entry) : entry;
                    }
                }
                if (!inventoryOnly)
                    foreach (var d in found.Values.Where(d => d.Connected).ToList())
                        found[d.Container] = d with { Battery = await BatteryAsync(d.Container) };
            }
            catch (Exception ex) when (!inventoryOnly) { Config.Log("Bluetooth devices: " + ex.Message); }
            return found.Values.OrderByDescending(d => d.Connected).ThenByDescending(d => d.IsAudio)
                .ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(d => d.Container).ToList();
        }

        private static object? Prop(DeviceInformation d, string key) => d.Properties.TryGetValue(key, out var v) ? v : null;

        private static bool AudioCategory(string category) =>
            category.StartsWith("Audio", StringComparison.OrdinalIgnoreCase) || category.Contains("Headset", StringComparison.OrdinalIgnoreCase);

        public static string CategoryOf(DeviceInformation d) => Prop(d, CategoryKey) switch
        {
            string[] a when a.Length > 0 => a.FirstOrDefault(AudioCategory) ?? a[0],
            string s => s,
            _ => ""
        };

        // A headset's LE battery service can stay connected without any audio connection.
        internal static Device MergePaired(Device first, Device second)
        {
            var classic = first.ClassicId != null ? first : second;
            var merged = classic with
            {
                Category = first.IsAudio ? first.Category : second.IsAudio ? second.Category : classic.Category,
                LeId = second.LeId ?? first.LeId
            };
            return merged with { Connected = merged.UsesClassicAudio ? classic.Connected : first.Connected || second.Connected };
        }

        // Observe the audio connection, not a companion BLE connection (e.g. battery reporting).
        internal static DeviceWatcher WatchPairedClassic() => DeviceInformation.CreateWatcher(
            BluetoothDevice.GetDeviceSelectorFromPairingState(true), new[] { ContainerKey, ConnectedKey, CategoryKey },
            DeviceInformationKind.AssociationEndpoint);

        internal static DeviceWatcher WatchPairedLe() => DeviceInformation.CreateWatcher(
            BluetoothLEDevice.GetDeviceSelectorFromPairingState(true), new[] { ContainerKey, ConnectedKey, CategoryKey },
            DeviceInformationKind.AssociationEndpoint);

        internal static bool ConnectionChanged(DeviceInformationUpdate update) => update.Properties.ContainsKey(ConnectedKey);

        internal static Device? ClassicDevice(DeviceInformation d) => Prop(d, ContainerKey) is Guid id
            ? new Device(id, d.Name, CategoryOf(d), Prop(d, ConnectedKey) is true, d.Id, null, null) : null;

        internal static async Task<int?> BatteryAsync(Guid container)
        {
            var nodes = await DeviceInformation.FindAllAsync($"System.Devices.ContainerId:=\"{container:B}\"", new[] { BatteryKey }, DeviceInformationKind.Device);
            foreach (var n in nodes)
                if (Prop(n, BatteryKey) is byte percent && percent <= 100) return percent;
            return null;
        }

        private static async Task<bool?> IsConnectedAsync(Device d)
        {
            if (d.ClassicId != null)
                using (var c = await BluetoothDevice.FromIdAsync(d.ClassicId))
                {
                    if (d.UsesClassicAudio) return c == null ? null : c.ConnectionStatus == BluetoothConnectionStatus.Connected;
                    if (c?.ConnectionStatus == BluetoothConnectionStatus.Connected) return true;
                }
            if (d.LeId != null)
                using (var l = await BluetoothLEDevice.FromIdAsync(d.LeId))
                    if (l?.ConnectionStatus == BluetoothConnectionStatus.Connected) return true;
            return false;
        }

        /// <summary>
        /// Asks a paired device to connect. Audio devices are paged by their audio driver, LE ones by keeping a
        /// GATT session open. Others (classic phones, mice) can only start the connection themselves.
        /// </summary>
        public static async Task<bool> ConnectAsync(Device d)
        {
            GattSession? session = null;
            try
            {
                bool asked = await Task.Run(() => AudioRequest(d.Container, connect: true));
                if (!asked && !d.IsAudio && d.LeId != null)
                {
                    session = await GattSession.FromDeviceIdAsync(BluetoothDeviceId.FromId(d.LeId));
                    if (session is { CanMaintainConnection: true }) { session.MaintainConnection = true; asked = true; }
                }
                return asked && await WaitAsync(d, connected: true, seconds: 12);
            }
            catch (Exception ex) { Config.Log("Bluetooth connect: " + ex.Message); return false; }
            finally { session?.Dispose(); }
        }

        /// <summary>Disconnects an audio device; it stays paired. Windows has no such request for other kinds.</summary>
        public static async Task<bool> DisconnectAsync(Device d)
        {
            try { return await Task.Run(() => AudioRequest(d.Container, connect: false)) && await WaitAsync(d, connected: false, seconds: 10); }
            catch (Exception ex) { Config.Log("Bluetooth disconnect: " + ex.Message); return false; }
        }

        private static async Task<bool> WaitAsync(Device d, bool connected, int seconds)
        {
            for (int i = 0; i < seconds * 2; i++)
            {
                if (await IsConnectedAsync(d) == connected) return true;
                await Task.Delay(500);
            }
            return false;
        }

        #endregion

        #region New devices

        /// <summary>Looks for devices in pairing mode until disposed. The callback runs on a worker thread.</summary>
        public static IDisposable Discover(Action<DeviceInformation> found) => new Discovery(
            $"({BluetoothDevice.GetDeviceSelectorFromPairingState(false)}) OR ({BluetoothLEDevice.GetDeviceSelectorFromPairingState(false)})", found);

        private sealed class Discovery : IDisposable
        {
            private readonly DeviceWatcher _watcher;
            private readonly Dictionary<string, DeviceInformation> _seen = new();
            private readonly Action<DeviceInformation> _found;
            private volatile bool _done;

            public Discovery(string selector, Action<DeviceInformation> found)
            {
                _found = found;
                _watcher = DeviceInformation.CreateWatcher(selector, new[] { ContainerKey, CategoryKey }, DeviceInformationKind.AssociationEndpoint);
                _watcher.Added += (s, d) => { lock (_seen) _seen[d.Id] = d; Report(d); };
                // The name often arrives after the device itself.
                _watcher.Updated += (s, u) =>
                {
                    DeviceInformation? d;
                    lock (_seen) if (!_seen.TryGetValue(u.Id, out d)) return;
                    d.Update(u);
                    Report(d);
                };
                _watcher.Start();
            }

            private void Report(DeviceInformation d)
            {
                // Beacons and trackers without a name, or that can't be paired, are only noise.
                if (!_done && !string.IsNullOrWhiteSpace(d.Name) && d.Pairing.CanPair) _found(d);
            }

            public void Dispose()
            {
                if (_done) return;
                _done = true;
                try { _watcher.Stop(); } catch (Exception ex) { Config.Log("Bluetooth search: " + ex.Message); }
            }
        }

        /// <param name="confirmPin">Shows the code and answers whether it matches the one on the device.</param>
        /// <param name="showPin">Shows a code that has to be typed on the device (keyboards).</param>
        public static async Task<DevicePairingResultStatus> PairAsync(DeviceInformation d, Func<string, Task<bool>> confirmPin, Action<string> showPin)
        {
            var custom = d.Pairing.Custom;
            async void Requested(DeviceInformationCustomPairing s, DevicePairingRequestedEventArgs e)
            {
                var deferral = e.GetDeferral();
                try
                {
                    if (e.PairingKind == DevicePairingKinds.ConfirmPinMatch) { if (await confirmPin(e.Pin)) e.Accept(); }
                    else
                    {
                        if (e.PairingKind == DevicePairingKinds.DisplayPin) showPin(e.Pin);
                        e.Accept();
                    }
                }
                catch (Exception ex) { Config.Log("Bluetooth pairing: " + ex.Message); }
                finally { deferral.Complete(); }
            }
            custom.PairingRequested += Requested;
            try
            {
                var result = await custom.PairAsync(DevicePairingKinds.ConfirmOnly | DevicePairingKinds.DisplayPin | DevicePairingKinds.ConfirmPinMatch);
                return result.Status;
            }
            catch (Exception ex) { Config.Log("Bluetooth pairing: " + ex.Message); return DevicePairingResultStatus.Failed; }
            finally { custom.PairingRequested -= Requested; }
        }

        #endregion

        #region Audio driver request

        // The Bluetooth audio driver takes "connect" / "disconnect" as a one-shot property on the kernel-streaming
        // filter behind the device's sound endpoints: what the Connect button in Windows' Settings does.

        private static readonly Guid BtAudioSet = new("7FA06C40-B8F6-4C7E-8556-E8C33A12E54D");
        private const uint OneShotReconnect = 0, OneShotDisconnect = 1, PropertyTypeGet = 1;

        /// <returns>false when the device has no Bluetooth sound endpoint that takes the request.</returns>
        private static bool AudioRequest(Guid container, bool connect)
        {
            if (container == Guid.Empty) return false;
            // The same class as the volume code: the enumerator is one shared object, and .NET ties it to the first class it was made through.
            var enumerator = (IMMDeviceEnumerator)new AudioController.MMDeviceEnumeratorCom();
            if (enumerator.EnumAudioEndpoints(2 /*eAll*/, 0xF /*also unplugged*/, out var endpoints) != 0 || endpoints.GetCount(out uint count) != 0) return false;
            bool asked = false;
            var done = new HashSet<string>();
            for (uint i = 0; i < count; i++)
            {
                if (endpoints.Item(i, out var endpoint) != 0 || ContainerOf(endpoint) != container) continue;
                var topologyId = typeof(IDeviceTopology).GUID;
                if (endpoint.Activate(ref topologyId, 23, IntPtr.Zero, out var top) != 0) continue;
                if (((IDeviceTopology)top).GetConnector(0, out var connector) != 0 || connector.GetDeviceIdConnectedTo(out var filterId) != 0) continue;
                if (filterId == null || !done.Add(filterId) || enumerator.GetDevice(filterId, out var filter) != 0) continue;
                var controlId = typeof(IKsControl).GUID;
                if (filter.Activate(ref controlId, 23, IntPtr.Zero, out var control) != 0) continue;
                var property = new KSPROPERTY { Set = BtAudioSet, Id = connect ? OneShotReconnect : OneShotDisconnect, Flags = PropertyTypeGet };
                if (((IKsControl)control).KsProperty(ref property, Marshal.SizeOf<KSPROPERTY>(), IntPtr.Zero, 0, out _) >= 0) asked = true;
            }
            return asked;
        }

        private static Guid ContainerOf(IMMDevice device)
        {
            if (device.OpenPropertyStore(0, out var store) != 0) return Guid.Empty;
            var key = new PROPERTYKEY { Format = new Guid("8C7ED206-3F8A-4827-B3AB-AE9E1FAEFC6C"), Id = 2 };
            if (store.GetValue(ref key, out var value) != 0) return Guid.Empty;
            try { return value.Type == 72 /*VT_CLSID*/ && value.Value != IntPtr.Zero ? Marshal.PtrToStructure<Guid>(value.Value) : Guid.Empty; }
            finally { PropVariantClear(ref value); }
        }

        [StructLayout(LayoutKind.Sequential)] private struct KSPROPERTY { public Guid Set; public uint Id, Flags; }
        [StructLayout(LayoutKind.Sequential)] private struct PROPERTYKEY { public Guid Format; public uint Id; }
        [StructLayout(LayoutKind.Sequential)] private struct PROPVARIANT { public ushort Type, R1, R2, R3; public IntPtr Value, Value2; }
        [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PROPVARIANT value);

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int flow, int states, out IMMDeviceCollection devices);
            [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
            [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        }

        [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceCollection
        {
            [PreserveSig] int GetCount(out uint count);
            [PreserveSig] int Item(uint index, out IMMDevice device);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, int context, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object result);
            [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore store);
        }

        [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyStore
        {
            [PreserveSig] int GetCount(out uint count);
            [PreserveSig] int GetAt(uint index, out PROPERTYKEY key);
            [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT value);
        }

        [ComImport, Guid("2A07407E-6497-4A18-9787-32F79BD0D98F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDeviceTopology
        {
            [PreserveSig] int GetConnectorCount(out uint count);
            [PreserveSig] int GetConnector(uint index, out IConnector connector);
        }

        [ComImport, Guid("9C2C4058-23F5-41DE-877A-DF3AF236A09E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IConnector
        {
            [PreserveSig] int GetConnectorType(out int type);
            [PreserveSig] int GetDataFlow(out int flow);
            [PreserveSig] int ConnectTo(IConnector other);
            [PreserveSig] int Disconnect();
            [PreserveSig] int IsConnected([MarshalAs(UnmanagedType.Bool)] out bool connected);
            [PreserveSig] int GetConnectedTo(out IConnector other);
            [PreserveSig] int GetConnectorIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)] out string? id);
            [PreserveSig] int GetDeviceIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)] out string? id);
        }

        [ComImport, Guid("28F54685-06FD-11D2-B27A-00A0C9223196"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IKsControl
        {
            [PreserveSig] int KsProperty(ref KSPROPERTY property, int propertyLength, IntPtr data, int dataLength, out int returned);
        }

        #endregion
    }
}
