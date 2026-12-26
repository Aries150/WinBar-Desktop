using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Windows.Devices.Radios;
using Windows.Devices.WiFi;

namespace WinBar
{
    /// <summary>
    /// The Wi-Fi adapter for the control center: on/off, the networks in range, and joining one that
    /// Windows already knows (or that has no password). A network that needs a new password goes to
    /// Windows' own network list, where the password can be typed.
    /// </summary>
    internal static class WiFi
    {
        public sealed record Network(string Ssid, int Bars, bool Secured, bool Connected, WiFiAvailableNetwork Raw);

        private sealed record Hardware(WiFiAdapter Adapter, Radio Radio);
        private static readonly DeviceLookup<Hardware> Devices = new(FindAsync, Detach);
        public static event Action? Changed;

        private static void NetworksChanged(WiFiAdapter sender, object args) => Changed?.Invoke();
        private static void RadioChanged(Radio sender, object args) => Changed?.Invoke();

        private static void Detach(Hardware devices)
        {
            try { devices.Adapter.AvailableNetworksChanged -= NetworksChanged; }
            finally { devices.Radio.StateChanged -= RadioChanged; }
        }

        private static async Task<Hardware?> FindAsync()
        {
            try
            {
                var access = await WiFiAdapter.RequestAccessAsync();
                if (access != WiFiAccessStatus.Allowed) return null;
                var adapter = (await WiFiAdapter.FindAllAdaptersAsync()).FirstOrDefault();
                var radio = (await Radio.GetRadiosAsync()).FirstOrDefault(r => r.Kind == RadioKind.WiFi);
                if (adapter == null || radio == null) return null;
                adapter.AvailableNetworksChanged += NetworksChanged;
                try { radio.StateChanged += RadioChanged; }
                catch { adapter.AvailableNetworksChanged -= NetworksChanged; throw; }
                return new Hardware(adapter, radio);
            }
            catch (Exception ex) { Config.Log("Wi-Fi: " + ex.Message); return null; }
        }

        /// <summary>The PC has a Wi-Fi adapter WinBar may use.</summary>
        public static async Task<bool> IsAvailableAsync() => await Devices.GetAsync() != null;

        /// <summary>null when there is no Wi-Fi radio.</summary>
        public static async Task<bool?> IsOnAsync()
        {
            if (await Devices.GetAsync() is not { } devices) return null;
            try { return devices.Radio.State == RadioState.On; }
            catch (Exception ex) { Devices.Invalidate(devices); Config.Log("Wi-Fi state: " + ex.Message); return null; }
        }

        public static async Task SetAsync(bool on)
        {
            if (await Devices.GetAsync() is not { } devices) return;
            try
            {
                if (await Radio.RequestAccessAsync() != RadioAccessStatus.Allowed ||
                    await devices.Radio.SetStateAsync(on ? RadioState.On : RadioState.Off) != RadioAccessStatus.Allowed)
                    Devices.Invalidate(devices);
            }
            catch (Exception ex) { Devices.Invalidate(devices); Config.Log("Wi-Fi set: " + ex.Message); }
        }

        /// <summary>
        /// The networks in range, the connected one first, then by signal; one entry per name.
        /// <paramref name="rescan"/> asks the adapter to look again (a few seconds).
        /// </summary>
        public static async Task<List<Network>> NetworksAsync(bool rescan)
        {
            var result = new List<Network>();
            if (await Devices.GetAsync() is not { } devices) return result;
            try
            {
                if (rescan) await devices.Adapter.ScanAsync();
                string? connected = await ConnectedSsidAsync(devices.Adapter);
                foreach (var g in devices.Adapter.NetworkReport.AvailableNetworks
                             .Where(n => !string.IsNullOrWhiteSpace(n.Ssid))
                             .GroupBy(n => n.Ssid))
                {
                    var best = g.MaxBy(n => n.SignalBars)!;
                    var auth = best.SecuritySettings.NetworkAuthenticationType;
                    bool secured = auth is not (Windows.Networking.Connectivity.NetworkAuthenticationType.Open80211
                                                or Windows.Networking.Connectivity.NetworkAuthenticationType.None);
                    result.Add(new Network(g.Key, best.SignalBars, secured, g.Key == connected, best));
                }
            }
            catch (Exception ex) { Devices.Invalidate(devices); Config.Log("Wi-Fi scan: " + ex.Message); }
            return result.OrderByDescending(n => n.Connected).ThenByDescending(n => n.Bars).ThenBy(n => n.Ssid).ToList();
        }

        private static async Task<string?> ConnectedSsidAsync(WiFiAdapter adapter)
        {
            try
            {
                var profile = await adapter.NetworkAdapter.GetConnectedProfileAsync();
                if (profile == null || !profile.IsWlanConnectionProfile) return null;
                return profile.WlanConnectionProfileDetails.GetConnectedSsid() is { Length: > 0 } ssid ? ssid : profile.ProfileName;
            }
            catch { return null; }
        }

        /// <summary>Joins with a saved profile (or none needed); false when Windows needs more, such as a password.</summary>
        public static async Task<bool> ConnectAsync(Network n)
        {
            if (await Devices.GetAsync() is not { } devices) return false;
            try
            {
                var r = await devices.Adapter.ConnectAsync(n.Raw, WiFiReconnectionKind.Automatic);
                if (r.ConnectionStatus != WiFiConnectionStatus.Success) Config.Log($"Wi-Fi connect: {r.ConnectionStatus}");
                return r.ConnectionStatus == WiFiConnectionStatus.Success;
            }
            catch (Exception ex) { Devices.Invalidate(devices); Config.Log("Wi-Fi connect: " + ex.Message); return false; }
        }

        public static void Disconnect()
        {
            if (Devices.Current is not { } devices) return;
            try { devices.Adapter.Disconnect(); }
            catch (Exception ex) { Devices.Invalidate(devices); Config.Log("Wi-Fi disconnect: " + ex.Message); }
        }
    }
}
