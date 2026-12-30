using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace WinBar;

// Compare ready drive letters once at startup and only after Windows reports
// a device change. Never enumerate files, read volume labels or keep a disk open.
internal sealed class DriveActivity(Func<DriveActivity.Disk[]>? inventory = null)
{
    private HashSet<char>? _previous;
    internal readonly record struct Disk(char Letter, long Free = -1, long Total = -1);

    internal LiveActivity[] Read(DateTimeOffset now)
    {
        try
        {
            if (inventory != null) return Compare(inventory(), now);
            var disks = new List<Disk>();
            foreach (var drive in DriveInfo.GetDrives())
            {
                char letter = drive.Name[0];
                bool known = _previous?.Contains(letter) == true;
                try
                {
                    if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable) || !drive.IsReady) continue;
                    disks.Add(known || _previous == null ? new(letter) :
                        new(letter, drive.AvailableFreeSpace, drive.TotalSize));
                }
                catch (Exception ex) when (Expected(ex))
                {
                    if (known) disks.Add(new(letter));
                }
            }
            return Compare(disks, now);
        }
        catch (Exception ex) when (Expected(ex)) { return []; }
    }

    private static bool Expected(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or System.Security.SecurityException;

    internal LiveActivity[] Compare(IEnumerable<Disk> disks, DateTimeOffset now)
    {
        var valid = disks.Where(d => d.Letter is >= 'A' and <= 'Z').DistinctBy(d => d.Letter).ToArray();
        var previous = _previous;
        _previous = valid.Select(d => d.Letter).ToHashSet();
        if (previous == null) return [];
        var changes = new List<LiveActivity>();
        foreach (var old in previous.Except(_previous))
            changes.Add(new(LiveSource.Drive, LivePhase.Disconnected, now,
                Detail: "已与这台电脑断开连接", DriveLetter: old));
        foreach (var disk in valid)
            if (!previous.Contains(disk.Letter))
                changes.Add(new(LiveSource.Drive, LivePhase.Connected, now,
                    Detail: disk.Total > 0 && disk.Free >= 0 && disk.Free <= disk.Total
                        ? $"可用 {Size(disk.Free)} · 共 {Size(disk.Total)}" : "点击查看磁盘",
                    DriveLetter: disk.Letter));
        return changes.ToArray();
    }

    private static string Size(long bytes) => bytes switch
    {
        >= 1L << 40 => $"{bytes / (double)(1L << 40):0.#} TB",
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.#} GB",
        _ => $"{bytes / (double)(1L << 20):0.#} MB"
    };
}
