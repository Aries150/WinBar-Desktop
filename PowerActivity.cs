using System;

namespace WinBar;

// The AC adapter can be present while firmware holds the charge at a limit.
// Treat a missing battery, unknown AC state and the 255 sentinel separately.
internal sealed class PowerActivity
{
    private (bool Plugged, bool Full)? _previous;
    private bool _pending = true;

    internal static bool HasBattery(Native.SYSTEM_POWER_STATUS p) =>
        p.BatteryFlag != 255 && (p.BatteryFlag & 128) == 0 && p.BatteryLifePercent <= 100;
    internal static bool Charging(Native.SYSTEM_POWER_STATUS p) =>
        HasBattery(p) && p.ACLineStatus == 1 && (p.BatteryFlag & 8) != 0 && p.BatteryLifePercent < 100;

    internal void Changed() => _pending = true;

    internal LiveActivity? Read(DateTimeOffset now)
    {
        if (!_pending) return null;
        _pending = false;
        return Native.GetSystemPowerStatus(out var status) ? Observe(status, now) : null;
    }

    internal LiveActivity? Observe(Native.SYSTEM_POWER_STATUS p, DateTimeOffset now)
    {
        if (!HasBattery(p) || p.ACLineStatus > 1) return null;
        bool plugged = p.ACLineStatus == 1;
        bool full = plugged && p.BatteryLifePercent == 100;
        var last = _previous;
        _previous = (plugged, full);
        if (last == null || last.Value.Plugged == plugged && (!full || last.Value.Full)) return null;
        string title = !plugged ? "使用电池" : full ? "电池已充满" : Charging(p) ? "正在充电" : "已接通电源";
        string detail = plugged ? (full ? "已接通电源" : Charging(p) ? "电源适配器已接入" : "当前未充电") : "已断开外接电源";
        return new(LiveSource.Power, plugged ? LivePhase.Connected : LivePhase.Disconnected, now,
            Title: title, Detail: detail, Indicator: p.BatteryLifePercent + "%") { BatteryCharging = Charging(p) };
    }
}
