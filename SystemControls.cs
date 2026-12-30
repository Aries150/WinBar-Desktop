using System;
using System.Collections.Generic;
using System.Linq;
using System.Management;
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

        // Subscribe once for the built-in panel. Drivers can change brightness
        // without sending an ordinary keyboard event or opening an Explorer flyout.
        internal static IDisposable? Watch(Action<int> changed)
        {
            ManagementEventWatcher? watcher = null;
            try
            {
                watcher = new ManagementEventWatcher(@"root\WMI", "SELECT * FROM WmiMonitorBrightnessEvent");
                watcher.EventArrived += (_, e) =>
                {
                    try
                    {
                        using var data = e.NewEvent;
                        if (data["Active"] is not false && data["Brightness"] is byte level && level <= 100)
                        {
                            Volatile.Write(ref _retryWmi, 0);
                            changed(level);
                        }
                    }
                    catch (Exception ex) when (ex is ManagementException or InvalidOperationException or COMException) { }
                };
                watcher.Start();
                return watcher;
            }
            catch
            {
                watcher?.Dispose();
                return null;
            }
        }

        private static long _retryWmi;

        private static int? WmiGet()
        {
            if (Environment.TickCount64 < Volatile.Read(ref _retryWmi)) return null;
            try
            {
                using var s = new ManagementObjectSearcher(@"root\WMI", "SELECT CurrentBrightness FROM WmiMonitorBrightness");
                foreach (ManagementObject o in s.Get()) using (o) return Convert.ToInt32(o["CurrentBrightness"]);
            }
            catch { }
            Volatile.Write(ref _retryWmi, Environment.TickCount64 + 60_000);
            return null;
        }

        private static bool WmiSet(int v)
        {
            if (Environment.TickCount64 < Volatile.Read(ref _retryWmi)) return false;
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

    /// <summary>CPU and memory use while the top bar shows. Adapter reads run off the UI thread.</summary>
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

        public int Cpu { get; private set; }
        public int Memory { get; private set; }
        public double UsedGb { get; private set; }
        public double TotalGb { get; private set; }

        public void Sample()
        {
            if (GetSystemTimes(out var idle, out var kernel, out var user))
            {
                ulong i = idle.Value, t = kernel.Value + user.Value;   // kernel time includes idle time
                if (_total != 0 && t > _total && i >= _idle)
                    Cpu = (int)Math.Round(100.0 * Math.Clamp(1 - (double)(i - _idle) / (t - _total), 0, 1));
                _idle = i; _total = t;
            }
            var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref m))
            {
                Memory = (int)m.dwMemoryLoad;
                TotalGb = m.ullTotalPhys / 1073741824.0;
                UsedGb = (m.ullTotalPhys - m.ullAvailPhys) / 1073741824.0;
            }

        }

        public static string Speed(double bytesPerSec) =>
            bytesPerSec >= 1073741824 ? $"{bytesPerSec / 1073741824:0.#}G/s" :
            bytesPerSec >= 104857600 ? $"{bytesPerSec / 1048576:0}M/s" :
            bytesPerSec >= 1048576 ? $"{bytesPerSec / 1048576:0.#}M/s" : $"{bytesPerSec / 1024:0}K/s";
    }
}
