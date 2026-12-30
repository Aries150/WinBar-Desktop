using System;
using System.Diagnostics;

namespace WinBar;

// UI-thread counters. No additional sampling timer or disk writes.
internal sealed class RuntimeStats
{
    internal static readonly RuntimeStats Pointer = new(), Dock = new(), Island = new(), Search = new();
    private readonly long[] _seconds = new long[60], _ticks = new long[60], _max = new long[60];
    private readonly int[] _count = new int[60], _slow = new int[60];
    internal static bool Economy { get; set; }
    private static long _checkPower;
    private static bool _battery;
    internal static bool ReduceMotion => Economy || _battery;
    internal static int PointerPeriod(bool idle)
    {
        if (!idle) return EdgeAutoHide.TickMs;
        long now = Environment.TickCount64;
        if (now >= _checkPower)
        {
            _checkPower = now + 15000;
            _battery = Native.GetSystemPowerStatus(out var p) && PowerActivity.HasBattery(p) && p.ACLineStatus == 0;
        }
        return Economy || _battery || Hotkeys.PausedFor != null ? 80 : EdgeAutoHide.TickMs;
    }
    internal readonly struct Sample(RuntimeStats counter) : IDisposable
    {
        private readonly long _start = Stopwatch.GetTimestamp();
        public void Dispose() => counter.Add(Stopwatch.GetTimestamp() - _start);
    }
    internal Sample Start() => new(this);
    private void Add(long duration)
    {
        long now = Environment.TickCount64 / 1000;
        int i = (int)(now % 60);
        if (_seconds[i] != now)
        {
            _seconds[i] = now;
            _count[i] = _slow[i] = 0;
            _ticks[i] = _max[i] = 0;
        }
        _count[i]++;
        _ticks[i] += duration;
        _max[i] = Math.Max(_max[i], duration);
        if (duration >= Stopwatch.Frequency / 20) _slow[i]++;
    }
    internal string Summary(string name)
    {
        long now = Environment.TickCount64 / 1000, sum = 0, max = 0;
        int count = 0, slow = 0;
        for (int i = 0; i < 60; i++)
        {
            if (_seconds[i] <= now - 60) continue;
            sum += _ticks[i];
            max = Math.Max(max, _max[i]);
            count += _count[i];
            slow += _slow[i];
        }
        double ms = 1000.0 / Stopwatch.Frequency;
        return $"{name}　{count} 次 · 合计 {sum * ms:0.#} ms · 最长 {max * ms:0.#} ms · ≥50 ms {slow} 次";
    }
}
