using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace WinBar;

internal sealed class NetworkHistory
{
    internal readonly record struct Counter(string Id, string Name, long Received, long Sent, long LinkSpeed);
    internal sealed record Rate(string Name, double Down, double Up, long LinkSpeed);
    internal sealed record Sample(long Time, Rate[] Adapters)
    {
        internal double Down { get; } = Adapters.Sum(a => a.Down);
        internal double Up { get; } = Adapters.Sum(a => a.Up);
    }

    private Counter[] _previous = [];
    private long _last;
    private readonly Queue<Sample> _points = new();
    internal IReadOnlyCollection<Sample> Points => _points;
    internal Sample? Latest { get; private set; }

    // One delta per adapter. Reset a counter independently on unplug, reconnect,
    // overflow or long gaps while the desktop widget is hidden.
    internal void Append(long now, Counter[] counters)
    {
        long ms = now - _last;
        if (ms is >= 0 and < 200 && Latest != null) return;
        bool continuous = ms is >= 200 and < 4000;
        if (!continuous) _points.Clear();
        var rates = new List<Rate>();
        foreach (var c in counters)
        {
            var old = _previous.FirstOrDefault(x => x.Id == c.Id);
            bool valid = continuous && old.Id != null;
            rates.Add(new(c.Name,
                valid && c.Received >= old.Received ? (c.Received - old.Received) * 1000.0 / ms : 0,
                valid && c.Sent >= old.Sent ? (c.Sent - old.Sent) * 1000.0 / ms : 0, c.LinkSpeed));
        }
        _previous = counters;
        _last = now;
        Latest = new Sample(now, rates.ToArray());
        _points.Enqueue(Latest);
        while (_points.Count > 64 || now - _points.Peek().Time > 30_000) _points.Dequeue();
    }

    private static readonly string[] NonLinks = ["virtual", "hyper-v", "tunnel", "tap-", "wintun", "wireguard",
        "vmware", "virtualbox", "clash", "loopback", "wan miniport", "packet scheduler", "lightweight filter"];

    // Some Windows runtimes expose WFP and QoS filters as "Up / Ethernet".
    // They mirror their parent's counters but have no unicast addresses of their own.
    internal static bool IsLink(NetworkInterfaceType type, string description, int addresses) =>
        addresses > 0 && type is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) &&
        !NonLinks.Any(tag => description.Contains(tag, StringComparison.OrdinalIgnoreCase));

    // Wi-Fi status and the desktop meter share one enumeration. This lock is
    // only taken on worker threads. The UI can invalidate without waiting.
    private static readonly object AdapterGate = new();
    private static NetworkInterface[] _adapters = [];
    private static long _refreshAt;
    internal static void InvalidateAdapters() => System.Threading.Interlocked.Exchange(ref _refreshAt, 0);
    internal static NetworkInterface[] RecentAdapters()
    {
        lock (AdapterGate)
        {
            long now = Environment.TickCount64;
            if (now >= System.Threading.Interlocked.Read(ref _refreshAt))
            {
                System.Threading.Interlocked.Exchange(ref _refreshAt, now + 15_000);
                _adapters = Adapters();
            }
            return _adapters;
        }
    }

    internal static NetworkInterface[] Adapters()
    {
        var active = new List<NetworkInterface>();
        try
        {
            foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
            {
                try
                {
                    if (n.OperationalStatus == OperationalStatus.Up &&
                        IsLink(n.NetworkInterfaceType, n.Description, n.GetIPProperties().UnicastAddresses.Count))
                        active.Add(n);
                }
                catch (NetworkInformationException) { } // removed while enumerating
            }
        }
        catch (NetworkInformationException) { }
        return active.ToArray();
    }

    internal static Counter[] Read(NetworkInterface[] interfaces)
    {
        var counts = new List<Counter>();
        foreach (var nic in interfaces)
        {
            try
            {
                var stats = nic.GetIPStatistics();
                counts.Add(new(nic.Id, nic.Name, stats.BytesReceived, stats.BytesSent, nic.Speed));
            }
            catch (Exception ex) when (ex is NetworkInformationException or InvalidOperationException or NotSupportedException) { }
        }
        return counts.ToArray();
    }

    internal static string Format(double rate) => rate >= 1048576 ? $"{rate / 1048576:0.0} MB/s" :
        rate >= 1024 ? $"{rate / 1024:0.#} KB/s" : $"{rate:0} B/s";
}

// TCP connection counts are distinct from byte rates. Read only while the details
// sheet is open. The address table is never exposed to the UI, logged or saved.
internal static class TcpOwners
{
    internal sealed record Owner(string Name, int Connections);
    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable([Out] byte[]? table, ref int length, bool sort, int family, int type, int reserved);

    internal static Owner[] Read()
    {
        var owners = new Dictionary<int, int>();
        foreach (int family in new[] { 2, 23 }) // AF_INET, AF_INET6
        {
            int length = 0;
            if (GetExtendedTcpTable(null, ref length, false, family, 4, 0) != 122) continue;
            for (int retry = 0; retry < 2 && length is >= 4 and <= 8_388_608; ++retry)
            {
                var table = new byte[length];
                var code = GetExtendedTcpTable(table, ref length, false, family, 4, 0);
                if (code == 122) continue;
                if (code == 0) Count(table, family == 23, owners);
                break;
            }
        }
        var names = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (pid, n) in owners.OrderByDescending(x => x.Value).Take(96))
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                string name = process.ProcessName;
                names[name] = names.GetValueOrDefault(name) + n;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        return names.Select(x => new Owner(x.Key, x.Value)).OrderByDescending(x => x.Connections).ThenBy(x => x.Name).Take(5).ToArray();
    }

    internal static void Count(ReadOnlySpan<byte> table, bool ipv6, Dictionary<int, int> owners)
    {
        if (table.Length < 4) return;
        int rows = BinaryPrimitives.ReadInt32LittleEndian(table), stride = ipv6 ? 56 : 24;
        if (rows < 0 || rows > (table.Length - 4) / stride) return;
        for (int i = 0; i < rows; ++i)
        {
            var row = table.Slice(4 + i * stride, stride);
            int state = BinaryPrimitives.ReadInt32LittleEndian(row[(ipv6 ? 48 : 0)..]);
            int pid = BinaryPrimitives.ReadInt32LittleEndian(row[(stride - 4)..]);
            if (state != 5 || pid <= 0) continue; // MIB_TCP_STATE_ESTAB
            if (!ipv6 ? row[12] == 127 : (row[24..39].IndexOfAnyExcept((byte)0) < 0 && row[39] == 1) ||
                (row[24..34].IndexOfAnyExcept((byte)0) < 0 && row[34] == 255 && row[35] == 255 && row[36] == 127)) continue;
            owners[pid] = owners.GetValueOrDefault(pid) + 1;
        }
    }
}
