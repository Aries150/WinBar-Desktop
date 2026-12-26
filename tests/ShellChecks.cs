using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace WinBar.Tests;

internal static class ShellChecks
{
    private static void Check(bool success, string reason)
    {
        if (!success) throw new InvalidOperationException(reason);
    }

    public static void Run()
    {
        Check(Config.ResolveDirectory(Config.InstallDir + "\\", true) == Path.Combine(Config.InstallDir, "data"),
            "Installed users must keep their settings and pending tasks.");
        Check(Config.ResolveDirectory(Config.Dir, true) == Path.Combine(Config.Dir, "data"),
            "A build in another directory shared the installed data.");

        Check(Config.InstallDir == Path.Combine(Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData), "Programs", "WinBar"), "Use the per-user installation directory.");
        Check(VideoWallpaper.Folder == Path.Combine(Config.Dir, "wallpapers"), "Wallpaper storage must follow the data directory.");

        foreach (var (w, h) in new[] { (1920, 1080), (2560, 1440), (1080, 1920) })
        {
            bool Inside(int x, int y) => EdgeAutoHide.OnPrimary(new Native.POINT { X = x, Y = y }, w, h);
            Check(Inside(0, 0) && Inside(w - 1, h - 1), "Primary monitor edges lost.");
            Check(!Inside(-1, 0) && !Inside(0, -1) && !Inside(w, 0) && !Inside(0, h) &&
                !Inside(w + 200, h / 2) && !Inside(w - 1, h + 800), "Secondary screen triggered a primary edge.");
        }

        TopBarChecks.Run();

        bool Handles(int hit, int foreground) => WindowTabs.WheelTargetsGroup(hit, foreground, 100, 101);
        Check(Handles(100, 100) && Handles(101, 100), "Active group ignored the wheel.");
        Check(!Handles(200, 200) && !Handles(100, 200) && !Handles(200, 100) && !Handles(0, 100),
            "An obscured group stole the wheel.");

        foreach (var snapshot in new[] { new ExplorerState(2, new long[] { 400, 9000000000 }, 430, true),
                                         new ExplorerState(0, Array.Empty<long>(), 0, false) })
        {
            var decoded = ExplorerState.Decode(snapshot.Encode());
            Check(decoded.DesktopList == snapshot.DesktopList && decoded.TaskbarMode == snapshot.TaskbarMode &&
                decoded.DesktopWasVisible == snapshot.DesktopWasVisible && decoded.HiddenTaskbars.SequenceEqual(snapshot.HiddenTaskbars),
                "Explorer recovery snapshot changed in transit.");
        }
        var id = Guid.NewGuid();
        using var main = new ShellWatchdog(id, create: true);
        using var guard = new ShellWatchdog(id, create: false);
        Check(!main.WaitReady(TimeSpan.Zero), "Watchdog must acknowledge startup before takeover.");
        guard.Ready();
        Check(main.WaitReady(TimeSpan.Zero), "Missing startup acknowledgement.");
        for (int i = 0; i < 6; i++) Check(!guard.Unresponsive(), "Premature watchdog recovery.");
        main.Pulse();
        Check(!guard.Unresponsive(), "Pulse failed to reset watchdog.");
        for (int i = 0; i < 6; i++) Check(!guard.Unresponsive(), "A single late pulse triggered recovery.");
        Check(guard.Unresponsive() && !guard.Clean, "Frozen UI was not detected.");
        main.MarkClean();
        Check(guard.Clean && !guard.Unresponsive(), "Orderly exit triggered recovery.");

        var today = new DateOnly(2026, 12, 17);
        var task = new TodoStore.Item { Day = today, LocalId = Guid.NewGuid(), Text = "A" };
        var tasks = new[] { task, new TodoStore.Item { Day = today, LocalId = Guid.NewGuid(), Text = "A" },
            new TodoStore.Item { Day = today, Text = "done", Done = true } };
        var sent = new HashSet<string>();
        Check(TodoReminder.Pending(today.ToDateTime(new TimeOnly(11, 59)), tasks, sent).Count == 0,
            "Noon reminders triggered early.");
        var noon = today.ToDateTime(new TimeOnly(12, 0));
        var due = TodoReminder.Pending(noon, tasks, sent);
        Check(due.Count == 2, "Two independent same-day reminders merged.");
        sent.UnionWith(due.Keys);
        task.Text = "renamed";
        Check(TodoReminder.Pending(noon.AddHours(1), tasks, sent).Count == 0, "A rename repeated an existing reminder.");
    }
}
