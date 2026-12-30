using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Net.NetworkInformation;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Windows.Devices.WiFi;

namespace WinBar.Tests;

internal static class NetworkChecks
{
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException("Network: " + message);
    }

    internal static void Run()
    {
        var history = new NetworkHistory();
        Check(NetworkHistory.IsLink(NetworkInterfaceType.Ethernet, "Realtek PCIe GbE", 1) &&
            NetworkHistory.IsLink(NetworkInterfaceType.Wireless80211, "Wireless LAN", 2) &&
            !NetworkHistory.IsLink(NetworkInterfaceType.Ethernet, "Realtek PCIe GbE-QoS Packet Scheduler-0000", 0) &&
            !NetworkHistory.IsLink(NetworkInterfaceType.Ethernet, "Other", 0) &&
            !NetworkHistory.IsLink(NetworkInterfaceType.Ethernet, "Hyper-V Virtual Ethernet Adapter", 1) &&
            !NetworkHistory.IsLink(NetworkInterfaceType.Ethernet, "Meta Tunnel", 1), "exclude duplicated filters and TUN counters");
        history.Append(100, [new("A", "有线", 10, 100, 1000)]);
        history.Append(1100, [new("A", "有线", 1034, 150, 1000), new("B", "无线", 10000, 10000, 500)]);
        Check(history.Latest is { Down: 1024, Up: 50 }, "new adapter inflated transfer");
        history.Append(2100, [new("A", "有线", 0, 10, 1000), new("B", "无线", 10011, 10120, 500)]);
        Check(history.Latest is { Down: 11, Up: 120 }, "counter reset dropped second adapter");
        history.Append(10200, [new("B", "无线", 99999, 99999, 500)]);
        Check(history.Latest is { Down: 0, Up: 0 } && history.Points.Count == 1, "stale hidden sample");
        for (int i = 0; i < 90; ++i)
            history.Append(11200 + i * 1000, [new("B", "无线", 100000 + i * 77, 200000 + i * 11, 500)]);
        Check(history.Points.Count == 31 && history.Latest!.Down == 77, "chart time span");
        var counts = new Dictionary<int, int>();
        var four = new byte[4 + 24];
        four[0] = 1;
        four[4] = 5;
        four[16] = 192;
        BinaryPrimitives.WriteInt32LittleEndian(four.AsSpan(24), 345);
        TcpOwners.Count(four, false, counts);
        four[16] = 127;
        TcpOwners.Count(four, false, counts);
        TcpOwners.Count(four.AsSpan(0, 27), false, counts);
        var six = new byte[4 + 56];
        six[0] = 1;
        six[28] = 0x20;
        six[52] = 5;
        BinaryPrimitives.WriteInt32LittleEndian(six.AsSpan(56), 345);
        TcpOwners.Count(six, true, counts);
        six[52] = 3;
        TcpOwners.Count(six, true, counts);
        Check(counts.Count == 1 && counts[345] == 2, "connection count / loopback / truncated rows");
        var panel = new NetworkPanel();
        panel.Render(history);
        panel.Owners([new("示例", 7)], false);
        panel.Measure(new Size(320, 600));
        Check(panel.DesiredSize.Height < 550, "network panel layout");
        Wireless();
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); ++i)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T found) yield return found;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }

    private static void Wireless()
    {
        var networks = WiFi.Order([new("工作室", 2, true, true), new("访客", 3, false, false),
            new("访客", 5, true, false), new("访客", 1, true, false), new("", 4, true, false)]);
        Check(networks.Count == 3 && networks[0].Connected && networks[1].Secured && networks[1].Bars == 5
            && !networks[2].Secured, "connected AP, duplicate and open/secure same SSID");
        var input = new WiFi.Snapshot(WiFi.State.Ready, networks);
        var fresh = new WiFi.Snapshot(WiFi.State.Ready, networks.Select(n => n with { }).ToArray());
        int scans = 0, reads = 0, links = 0;
        WiFi.Network? selected = null;
        WiFiConnectionStatus status = WiFiConnectionStatus.Success;
        string? uri = null;
        var panel = new WiFiPanel(scan =>
        {
            if (scan) ++scans;
            ++reads;
            return Task.FromResult(scan ? fresh : input);
        }, n => { selected = n; return Task.FromResult(status); });
        panel.LinkChanged += () => ++links;
        panel.OpenSystem += x => uri = x;
        var host = new Window { Content = panel, Width = 330, Height = 500, ShowInTaskbar = false,
            ShowActivated = false, WindowStyle = WindowStyle.None, Left = -30000, Top = -30000 };
        try
        {
            Check(scans == 0 && reads == 0, "scanned when hidden");
            host.Show();
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Check(reads == 2 && scans == 1, "initial cache + single fresh scan");
            var button = Descendants<Button>(panel).Single(x => AutomationProperties.GetName(x).StartsWith("连接 访客 · 加密"));
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(ReferenceEquals(selected, fresh.Networks[1]) && links == 1 && uri == null, "use fresh AP and emit link change");
            status = WiFiConnectionStatus.UnspecifiedFailure;
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(uri == "ms-availablenetworks:", "passphrase handoff to Windows");
            panel.Render(new(WiFi.State.Denied, []));
            host.UpdateLayout();
            Check(!Descendants<Button>(panel).Any(x => AutomationProperties.GetName(x).StartsWith("连接 访客")) &&
                Descendants<TextBlock>(panel).Any(t => t.Text.Contains("允许位置访问")), "access denied");
            host.Hide();
            int before = reads;
            panel.NetworkChanged();
            Check(reads == before, "hidden view kept scanning");
        }
        finally { host.Close(); }
    }
}
