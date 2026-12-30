using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Radios;
using Windows.Devices.WiFi;
using Windows.Networking.Connectivity;

namespace WinBar
{
    internal static class WiFi
    {
        internal sealed record Network(string Ssid, int Bars, bool Secured, bool Connected, WiFiAvailableNetwork? Raw = null);
        internal enum State { Ready, Off, Unavailable, Denied, ScanFailed }
        internal sealed record Snapshot(State Status, IReadOnlyList<Network> Networks);

        // Reading the switch on the bar must never request location access or scan nearby networks.
        private static readonly DeviceLookup<Radio> Radios = new(FindRadioAsync, r => r.StateChanged -= RadioChanged);
        private static readonly DeviceLookup<WiFiAdapter> Adapters = new(FindAdapterAsync, a => a.AvailableNetworksChanged -= NetworksChanged);
        internal static event Action? PowerChanged;
        internal static event Action? Changed;

        private static void NetworksChanged(WiFiAdapter sender, object args) => Changed?.Invoke();
        private static void RadioChanged(Radio sender, object args)
        {
            PowerChanged?.Invoke();
            Changed?.Invoke();
        }

        private static async Task<Radio?> FindRadioAsync()
        {
            try
            {
                var radio = (await Radio.GetRadiosAsync()).FirstOrDefault(r => r.Kind == RadioKind.WiFi);
                if (radio != null) radio.StateChanged += RadioChanged;
                return radio;
            }
            catch (Exception ex) { Config.Log("Wi-Fi radio: " + ex.GetType().Name); return null; }
        }

        private static async Task<WiFiAdapter?> FindAdapterAsync()
        {
            if (await WiFiAdapter.RequestAccessAsync() != WiFiAccessStatus.Allowed)
                throw new UnauthorizedAccessException();
            var adapter = (await WiFiAdapter.FindAllAdaptersAsync()).FirstOrDefault();
            if (adapter != null) adapter.AvailableNetworksChanged += NetworksChanged;
            return adapter;
        }

        internal static async Task<bool?> IsOnAsync()
        {
            if (await Radios.GetAsync() is not { } radio) return null;
            try { return radio.State == RadioState.On; }
            catch (Exception ex) { Radios.Invalidate(radio); Config.Log("Wi-Fi state: " + ex.GetType().Name); return null; }
        }

        internal static async Task<bool> SetAsync(bool on)
        {
            if (await Radios.GetAsync() is not { } radio) return false;
            try
            {
                if (await Radio.RequestAccessAsync() == RadioAccessStatus.Allowed &&
                    await radio.SetStateAsync(on ? RadioState.On : RadioState.Off) == RadioAccessStatus.Allowed)
                    return true;
            }
            catch (Exception ex) { Config.Log("Wi-Fi switch: " + ex.GetType().Name); }
            Radios.Invalidate(radio);
            return false;
        }

        // Do not collapse a secured access point and an open network with the same name.
        internal static List<Network> Order(IEnumerable<Network> networks) => networks
            .Where(n => !string.IsNullOrWhiteSpace(n.Ssid))
            .OrderByDescending(n => n.Connected).ThenByDescending(n => n.Bars)
            .ThenBy(n => n.Ssid, StringComparer.Ordinal).ThenByDescending(n => n.Secured)
            .DistinctBy(n => (n.Ssid, n.Secured)).ToList();

        private static bool Secured(NetworkSecuritySettings settings) =>
            settings.NetworkAuthenticationType is not (NetworkAuthenticationType.Open80211 or NetworkAuthenticationType.None)
            || settings.NetworkEncryptionType != NetworkEncryptionType.None;

        internal static async Task<Snapshot> ReadAsync(bool rescan)
        {
            bool? on = await IsOnAsync();
            if (on != true) return new(on == false ? State.Off : State.Unavailable, []);
            WiFiAdapter? adapter = null;
            try
            {
                adapter = await Adapters.GetAsync();
                if (adapter == null) return new(State.Unavailable, []);
                if (rescan)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                    await adapter.ScanAsync().AsTask(timeout.Token);
                }
                var connected = await ConnectedAsync(adapter);
                var rows = new List<Network>();
                foreach (var n in adapter.NetworkReport.AvailableNetworks)
                {
                    bool secured = Secured(n.SecuritySettings);
                    bool current = connected != null && n.Ssid == connected.Ssid && secured == connected.Secured;
                    rows.Add(new Network(n.Ssid, n.SignalBars, secured, current, n));
                }
                // A scan can omit the connected AP, particularly while roaming.
                if (connected != null && !rows.Any(n => n.Connected)) rows.Add(connected);
                return new(State.Ready, Order(rows));
            }
            catch (Exception ex)
            {
                if (adapter != null) Adapters.Invalidate(adapter);
                if (ex is UnauthorizedAccessException) return new(State.Denied, []);
                Config.Log("Wi-Fi scan: " + ex.GetType().Name);
                return new(State.ScanFailed, []);
            }
        }

        private static async Task<Network?> ConnectedAsync(WiFiAdapter adapter)
        {
            try
            {
                var profile = await adapter.NetworkAdapter.GetConnectedProfileAsync();
                if (profile == null || !profile.IsWlanConnectionProfile) return null;
                string name = profile.WlanConnectionProfileDetails.GetConnectedSsid();
                return new Network(string.IsNullOrEmpty(name) ? profile.ProfileName : name,
                    profile.GetSignalBars() ?? 0, Secured(profile.NetworkSecuritySettings), true);
            }
            catch { return null; }
        }

        // Let Windows use its saved profile. No passphrase is read, written or logged by WinBar.
        internal static async Task<WiFiConnectionStatus> ConnectAsync(Network network)
        {
            if (Adapters.Current is not { } adapter || network.Raw == null)
                return WiFiConnectionStatus.NetworkNotAvailable;
            try
            {
                var reconnect = network.Secured ? WiFiReconnectionKind.Automatic : WiFiReconnectionKind.Manual;
                var result = await adapter.ConnectAsync(network.Raw, reconnect);
                return result.ConnectionStatus;
            }
            catch (Exception ex)
            {
                Adapters.Invalidate(adapter);
                Config.Log("Wi-Fi connect: " + ex.GetType().Name);
                return ex is UnauthorizedAccessException ? WiFiConnectionStatus.AccessRevoked : WiFiConnectionStatus.UnspecifiedFailure;
            }
        }

        internal static bool Disconnect()
        {
            if (Adapters.Current is not { } adapter) return false;
            try { adapter.Disconnect(); return true; }
            catch (Exception ex) { Adapters.Invalidate(adapter); Config.Log("Wi-Fi disconnect: " + ex.GetType().Name); return false; }
        }
    }
}
