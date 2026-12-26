using System;
using System.Collections.Generic;
using System.Linq;
using System.Management;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace WinBar
{
    /// <summary>
    /// Screen brightness: the built-in panel through WMI, otherwise the primary external monitor through
    /// DDC/CI. Both are slow (tens of milliseconds), so everything runs on a background thread, and a slider
    /// dragged quickly only sends the latest value.
    /// </summary>
    internal static class Brightness
    {
        private static int _pending = -1;
        private static int _worker;

        /// <summary>Current brightness 0–100, or null when no display lets it be set.</summary>
        public static Task<int?> GetAsync() => Task.Run(() => WmiGet() ?? DdcGet());

        public static void Set(int value)
        {
            Interlocked.Exchange(ref _pending, Math.Clamp(value, 0, 100));
            if (Interlocked.CompareExchange(ref _worker, 1, 0) != 0) return;
            Task.Run(() =>
            {
                try
                {
                    int v;
                    while ((v = Interlocked.Exchange(ref _pending, -1)) >= 0)
                        if (!WmiSet(v)) DdcSet(v);
                }
                finally { Interlocked.Exchange(ref _worker, 0); }
                if (Volatile.Read(ref _pending) >= 0) Set(Volatile.Read(ref _pending));
            });
        }

        private static bool _noWmi;

        private static int? WmiGet()
        {
            if (_noWmi) return null;
            try
            {
                using var s = new ManagementObjectSearcher(@"root\WMI", "SELECT CurrentBrightness FROM WmiMonitorBrightness");
                foreach (ManagementObject o in s.Get()) using (o) return Convert.ToInt32(o["CurrentBrightness"]);
            }
            catch { }
            _noWmi = true;
            return null;
        }

        private static bool WmiSet(int v)
        {
            if (_noWmi) return false;
            try
            {
                using var s = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM WmiMonitorBrightnessMethods");
                foreach (ManagementObject o in s.Get())
                    using (o) { o.InvokeMethod("WmiSetBrightness", new object[] { (uint)1, (byte)v }); return true; }
            }
            catch (Exception ex) { Config.Log("Brightness: " + ex.Message); }
            return false;
        }

        #region DDC/CI

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PHYSICAL_MONITOR { public IntPtr hPhysicalMonitor; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szPhysicalMonitorDescription; }
        [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }

        [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(POINT pt, uint flags);
        [DllImport("dxva2.dll")] private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, out uint count);
        [DllImport("dxva2.dll")] private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, uint count, [Out] PHYSICAL_MONITOR[] monitors);
        [DllImport("dxva2.dll")] private static extern bool DestroyPhysicalMonitors(uint count, PHYSICAL_MONITOR[] monitors);
        [DllImport("dxva2.dll")] private static extern bool GetMonitorBrightness(IntPtr h, out uint min, out uint cur, out uint max);
        [DllImport("dxva2.dll")] private static extern bool SetMonitorBrightness(IntPtr h, uint value);

        private static T? WithMonitor<T>(Func<IntPtr, T?> f)
        {
            var hmon = MonitorFromPoint(new POINT(), 1 /*MONITOR_DEFAULTTOPRIMARY*/);
            if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hmon, out uint n) || n == 0) return default;
            var mons = new PHYSICAL_MONITOR[n];
            if (!GetPhysicalMonitorsFromHMONITOR(hmon, n, mons)) return default;
            try { return f(mons[0].hPhysicalMonitor); }
            finally { DestroyPhysicalMonitors(n, mons); }
        }

        private static int? DdcGet()
        {
            try
            {
                return WithMonitor<int?>(h => GetMonitorBrightness(h, out uint min, out uint cur, out uint max) && max > min
                    ? (int)Math.Round(100.0 * (cur - min) / (max - min)) : null);
            }
            catch { return null; }
        }

        private static void DdcSet(int v)
        {
            try
            {
                WithMonitor<object>(h =>
                {
                    if (GetMonitorBrightness(h, out uint min, out _, out uint max) && max > min)
                        SetMonitorBrightness(h, (uint)(min + (max - min) * v / 100.0));
                    return null;
                });
            }
            catch { }
        }

        #endregion
    }

    /// <summary>CPU and memory use and network speed, sampled once a second while the top bar shows.</summary>
    internal sealed class SystemStats
    {
        [StructLayout(LayoutKind.Sequential)] private struct FILETIME { public uint Low, High; public ulong Value => ((ulong)High << 32) | Low; }
        [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out FILETIME idle, out FILETIME kernel, out FILETIME user);

        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength, dwMemoryLoad;
            public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
        }
        [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);

        private ulong _idle, _total;
        private long _rx, _tx;
        private DateTime _at;
        private NetworkInterface[] _nics = Array.Empty<NetworkInterface>();
        private DateTime _nicsAt = DateTime.MinValue;

        public int Cpu { get; private set; }
        public int Memory { get; private set; }
        public double UsedGb { get; private set; }
        public double TotalGb { get; private set; }
        public double Down { get; private set; }   // bytes per second
        public double Up { get; private set; }

        public SystemStats() => NetworkChange.NetworkAddressChanged += (s, e) => _nicsAt = DateTime.MinValue;

        public void Sample()
        {
            if (GetSystemTimes(out var idle, out var kernel, out var user))
            {
                ulong i = idle.Value, t = kernel.Value + user.Value;   // kernel time includes idle time
                if (_total != 0 && t > _total) Cpu = (int)Math.Round(100.0 * (1 - (double)(i - _idle) / (t - _total)));
                _idle = i; _total = t;
            }
            var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref m))
            {
                Memory = (int)m.dwMemoryLoad;
                TotalGb = m.ullTotalPhys / 1073741824.0;
                UsedGb = (m.ullTotalPhys - m.ullAvailPhys) / 1073741824.0;
            }

            // The physical adapters only: proxy TUN and VM adapters carry the same traffic a second time.
            if ((DateTime.Now - _nicsAt).TotalSeconds > 30)
            {
                _nicsAt = DateTime.Now;
                try
                {
                    _nics = NetworkInterface.GetAllNetworkInterfaces()
                        .Where(n => n.OperationalStatus == OperationalStatus.Up
                                 && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                                 && !TopBar.IsVirtualAdapter(n.Description))
                        .ToArray();
                }
                catch { _nics = Array.Empty<NetworkInterface>(); }
                _at = default;   // the set changed: start the byte counts over
            }
            long rx = 0, tx = 0;
            foreach (var n in _nics)
                try { var s = n.GetIPStatistics(); rx += s.BytesReceived; tx += s.BytesSent; } catch { }
            var now = DateTime.Now;
            if (_at != default)
            {
                double secs = Math.Max(0.2, (now - _at).TotalSeconds);
                Down = Math.Max(0, (rx - _rx) / secs);
                Up = Math.Max(0, (tx - _tx) / secs);
            }
            _rx = rx; _tx = tx; _at = now;
        }

        public static string Speed(double bytesPerSec) =>
            bytesPerSec >= 1024 * 1024 ? $"{bytesPerSec / 1048576:0.0}M/s" : $"{bytesPerSec / 1024:0}K/s";
    }
}
