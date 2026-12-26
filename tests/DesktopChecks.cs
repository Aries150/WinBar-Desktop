using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace WinBar.Tests;

internal static class DesktopChecks
{
    private static void Check(bool success, string reason)
    {
        if (!success) throw new InvalidOperationException(reason);
    }

    private static void FirstRunGroups()
    {
        var cfg = new Config { LaunchInbox = "收件组" };
        Check(LaunchGroupStore.MergeDesktop(cfg, new[] { "Demo", "demo", "Notes" }), "First run must create an inbox.");
        var groups = cfg.LaunchGroups!;
        Check(groups.Count == 1 && groups[0].Name == "收件组" &&
            groups[0].Items.SequenceEqual(new[] { "Demo", "Notes" }), "Only the supplied desktop entries belong in the inbox.");
        groups.Add(new LaunchGroup { Name = "工具", Items = new() { "Clock" } });
        Check(!LaunchGroupStore.MergeDesktop(cfg, new[] { "DEMO", "clock" }), "Repeated scans must not alter existing groups.");
        Check(LaunchGroupStore.MergeDesktop(cfg, new[] { "Clock", "Calendar" }) &&
            groups[0].Items.SequenceEqual(new[] { "Demo", "Notes", "Calendar" }), "Only new items should reach the inbox.");
        var empty = new Config();
        Check(LaunchGroupStore.MergeDesktop(empty, Array.Empty<string>()) &&
            empty.LaunchGroups is { Count: 1 } && empty.LaunchGroups[0].Items.Count == 0, "An empty desktop starts empty.");
        Check(SyncPrerequisite.ProcessStem(null) == null &&
            SyncPrerequisite.ProcessStem(@"C:\Example\Utility.exe") == null &&
            SyncPrerequisite.ProcessStem("Utility.cmd") == null &&
            SyncPrerequisite.ProcessStem("Tool.Name.EXE") == "Tool.Name", "Only a local executable name can gate automatic sync.");
    }

    public static void Run()
    {
        Check(Config.Dir == AppContext.GetData("WinBar.DataDirectory") as string, "Desktop test data must be isolated.");
        Directory.CreateDirectory(Config.Dir);
        Groups();
        DesktopMoveChecks.Run();
        FirstRunGroups();
        IncrementalDesktop();
        DesktopDrops();
        RecycleResults();
        FilteredHistory();
        LauncherTransitions();
        var root = Directory.CreateDirectory(Path.Combine(Config.Dir, "start-menu"));
        string program = Path.Combine(root.CreateSubdirectory("tools").FullName, "sample.lnk");
        File.WriteAllText(program, "");
        var roots = new[] { Path.Combine(root.FullName, "removed"), root.FullName };
        Check(Launchpad.ScanShortcuts(roots).SequenceEqual(new[] { program }), "One unavailable root interrupted the app scan.");
        var added = Path.Combine(root.FullName, "another.LNK");
        File.WriteAllText(added, "");
        Check(Launchpad.ScanShortcuts(roots).Contains(added), "Rescan missed newly installed app.");
    }

    // Animate an unshown control on its own STA. Pumping the main dispatcher
    // would start the shell and interact with the real desktop.
    private static void LauncherTransitions()
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                // A hidden presentation source gives WPF a compositor clock without
                // showing a window, activating it, or sending any real keyboard input.
                using var surface = new HwndSource(new HwndSourceParameters("WinBar.Tests.Motion", 32, 32)
                    { WindowStyle = unchecked((int)0x80000000) /* WS_POPUP, no WS_VISIBLE */ });
                var panel = new Border();
                surface.RootVisual = panel;
                var motion = new LaunchpadMotion(panel);
                var transforms = (TransformGroup)panel.RenderTransform;
                var zoom = (ScaleTransform)transforms.Children[0];
                var offset = (TranslateTransform)transforms.Children[1];
                int opened = 0, hidden = 0;
                motion.Play(true, false, () => opened++);
                Check(panel.Opacity == 1 && !motion.Running && panel.IsHitTestVisible && opened == 1,
                    "Reduced motion did not reveal immediately.");
                motion.Play(false, false, () => hidden++);
                Check(panel.Opacity == 0 && !motion.Running && !panel.IsHitTestVisible && hidden == 1,
                    "Reduced motion left the launcher active.");

                // Stand in for a frame part way through opening. Reverse twice
                // before either clock has completed and let only the last one run.
                panel.Opacity = 0.55;
                zoom.ScaleX = zoom.ScaleY = 0.993;
                offset.Y = 3.15;
                var frame = new DispatcherFrame();
                var limit = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
                limit.Tick += (_, _) => frame.Continue = false;
                limit.Start();
                motion.Play(false, true, () => hidden++);
                Check(motion.Running && !panel.IsHitTestVisible && Math.Abs(panel.Opacity - 0.55) < 0.001,
                    "A partial close jumped to the start of the animation.");
                motion.Play(true, true, () => { opened++; frame.Continue = false; });
                Check(Math.Abs(panel.Opacity - 0.55) < 0.001 && Math.Abs(zoom.ScaleX - 0.993) < 0.001 &&
                    Math.Abs(offset.Y - 3.15) < 0.001, "Reopening restarted instead of continuing from this frame.");
                Dispatcher.PushFrame(frame);
                limit.Stop();
                Check(opened == 2 && hidden == 1 && !motion.Running && panel.IsHitTestVisible &&
                    panel.Opacity == 1 && zoom.ScaleX == 1 && zoom.ScaleY == 1 && offset.Y == 0 &&
                    panel.CacheMode == null && !zoom.HasAnimatedProperties,
                    $"Unexpected frame: open {opened} hide {hidden} running {motion.Running} input {panel.IsHitTestVisible} " +
                    $"opacity {panel.Opacity} scale {zoom.ScaleX}/{zoom.ScaleY} offset {offset.Y} cache {panel.CacheMode} clocks {zoom.HasAnimatedProperties}");

                frame = new DispatcherFrame();
                limit.Start();
                motion.Play(false, true, () => { hidden++; frame.Continue = false; });
                Check(panel.Opacity == 1 && zoom.ScaleX == 1, "The first exit frame snapped to the end.");
                Dispatcher.PushFrame(frame);
                limit.Stop();
                Check(hidden == 2 && !motion.Running && panel.Opacity == 0 && !panel.IsHitTestVisible &&
                    !offset.HasAnimatedProperties && !zoom.HasAnimatedProperties && panel.CacheMode == null,
                    "A full hide left a visible or interactive panel.");
            }
            catch (Exception ex) { error = ex; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Check(thread.Join(TimeSpan.FromSeconds(6)), "Launcher animation stalled.");
        if (error != null) throw new InvalidOperationException("Launcher animation regression.", error);
    }

    private static void Groups()
    {
        var cfg = new Config { LaunchGroups = new()
        {
            new() { Name = "桌面", Items = new() { "A", "B", "a" } },
            new() { Name = "work", Items = new() { "b", "C", "c" } },
            new() { Name = "keep", Items = new() { "C" } },
        }};
        cfg.Save();
        string file = Path.Combine(Config.Dir, "config.json");
        string old = File.ReadAllText(file);
        cfg = Config.Load();
        var groups = cfg.LaunchGroups!;
        Check(groups[0].Items.SequenceEqual(new[] { "A", "B" }) && groups[1].Items.SequenceEqual(new[] { "b", "C" }),
            "Normalize lost order or removed cross-group references.");
        Check(File.ReadAllText(file + ".bak") == old && File.ReadAllText(file) != old, "Missing backup of pre-repair config.");
        cfg.Save();
        Check(File.ReadAllText(Directory.GetFiles(Config.Dir, "config.before-repair.*.json").Single()) == old,
            "A later save overwrote the pre-repair config.");
        Check(!LaunchGroupStore.Normalize(cfg), "Repeated normalization must be idempotent.");
        Check(!LaunchGroupStore.Delete(cfg, groups[0]), "Inbox deleted.");
        Check(LaunchGroupStore.Delete(cfg, groups[1]) && groups.Count == 2 &&
            groups[0].Items.SequenceEqual(new[] { "A", "B", "C" }) && groups[1].Items.Single() == "C", "Bad inbox merge.");

        // Simulate the watcher seeing the completed copy alongside a screenshot before Explorer returns.
        groups[0].Items.AddRange(new[] { "report (2).pdf", "screenshot.png" });
        var panel = groups[1];
        Check(LaunchGroupStore.AssignPasted(cfg, panel, new[] { "report (2).pdf", "REPORT (2).PDF" }), "Missing pasted item.");
        Check(panel.Items.SequenceEqual(new[] { "C", "report (2).pdf" }) && groups[0].Items.Last() == "screenshot.png" &&
            !groups[0].Items.Contains("report (2).pdf"), "Unrelated desktop file misrouted.");
        Check(!LaunchGroupStore.AssignPasted(cfg, panel, Array.Empty<string>()), "Canceled paste changed groups.");
        LaunchGroupStore.Delete(cfg, panel);
        Check(!LaunchGroupStore.AssignPasted(cfg, panel, new[] { "late.txt" }), "Paste resurrected removed group.");
        var target = Path.Combine(Config.Dir, "paste-sample.txt");
        Check(!DesktopFences.VisiblePasteItem(target), "Vanished paste destination remained in a group.");
        File.WriteAllText(target, "example");
        Check(DesktopFences.VisiblePasteItem(target), "Visible paste target suppressed.");
        File.SetAttributes(target, FileAttributes.Hidden);
        Check(!DesktopFences.VisiblePasteItem(target), "Hidden paste target exposed.");
    }

    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private static object? Field(object value, string name) => value.GetType().GetField(name, Instance)!.GetValue(value);

    private static void IncrementalDesktop()
    {
        // No real desktop enumeration, image handlers, windows shown or notification service startup.
        const string first = "::test-item-a", second = "::test-item-b";
        IconHelper.Remember(first + "|48", new DrawingImage());
        IconHelper.Remember(second + "|48", new DrawingImage());
        var group = new LaunchGroup { Name = "desktop-test", Items = new() { first } };
        var groups = new[] { group };
        var home = new DesktopHome();
        var area = new Rect(0, 0, 1600, 900);
        var todo = App.Config.TodoPanel;
        var notify = App.Config.NotifyPanel;
        App.Config.TodoPanel = new() { Name = "test-todo" };
        App.Config.NotifyPanel = new() { Name = "test-notify" };
        try
        {
            home.Bind(groups, area);
            var panels = (IDictionary)Field(home, "_panels")!;
            var widget = (TodoWidget)Field(panels["\u0001todo"]!, "Todo")!;
            var notifications = panels["\u0001notify"];
            var input = (TextBox)Field(widget, "_input")!;
            input.Text = "draft";
            var tomorrow = DateOnly.FromDateTime(DateTime.Today).AddDays(1);
            typeof(TodoWidget).GetMethod("SelectDay", Instance)!.Invoke(widget, new object[] { tomorrow });
            var tiles = (WrapPanel)Field(panels[group.Name]!, "Tiles")!;
            var tile = (Border)tiles.Children[0];
            home.ClickIcon(tile, false);
            Check(home.SelectedItems().Single().Path == first, "Invalid selection fixture.");
            group.Items.Add(second);
            home.Bind(groups, area);
            Check(ReferenceEquals(Field(panels["\u0001todo"]!, "Todo"), widget) &&
                ReferenceEquals(panels["\u0001notify"], notifications), "Desktop refresh replaced a widget.");
            Check(input.Text == "draft" && (DateOnly?)Field(widget, "_selected") == tomorrow, "Draft or date lost.");
            Check(tiles.Children.Count == 2 && tiles.Children[0] == tile, "Unchanged icon was rebuilt.");
            Check(home.SelectedItems().Length == 0 && tile.Background == Brushes.Transparent,
                "Invisible desktop selection survived refresh.");
            var other = (Border)tiles.Children[1];
            Check(!home.PressIcon(other, false) && !home.PressIcon(tile, true) &&
                home.SelectedItems().Select(i => i.Path).SequenceEqual(new[] { first, second }) &&
                tile.Background == other.Background && tile.Background != Brushes.Transparent,
                "Ctrl+click did not select both icons in display order.");
            Check(home.PressIcon(other, false) && home.SelectedItems().Length == 2,
                "Starting a drag on a selected icon collapsed the selection.");
            home.ClickIcon(other, false);
            Check(home.SelectedItems().Single().Path == second, "Plain click did not return to one selection.");
            home.ClickIcon(tile, true);
            Check(home.PressIcon(other, true), "Ctrl+click on a selection must wait for mouse-up.");
            home.ClickIcon(other, true);
            Check(home.SelectedItems().Single().Path == first && other.Background == Brushes.Transparent,
                "Ctrl+click did not toggle off just one icon.");
            home.OnOutsideClick();
            Check(home.SelectedItems().Length == 0, "Outside click retained selection.");
            var fixture = panels[group.Name]!;
            typeof(DesktopHome).GetMethod("SelectAll", Instance)!.Invoke(home, [fixture]);
            Check(home.SelectedItems().Length == 2, "group select all");
            home.ClickIcon(tile, false);
            Check((bool)typeof(DesktopHome).GetMethod("RangeSelect", Instance)!.Invoke(home, [fixture, other, false])!
                && home.SelectedItems().Length == 2, "shift range");
            App.Config.PresentationPrivacy = true;
            home.Bind(groups, area);
            Check(((Border)Field(notifications!, "Root")!).Visibility == Visibility.Hidden &&
                ((Border)Field(panels["\u0001todo"]!, "Root")!).Visibility == Visibility.Hidden, "privacy mask");
            App.Config.PresentationPrivacy = false;
            home.Bind(groups, area);
            Check(input.Text == "draft" && ((Border)Field(notifications!, "Root")!).Visibility == Visibility.Visible, "privacy draft");
            group.Items.Reverse();
            home.Bind(groups, area);
            Check(tiles.Children[1] == tile, "Tile reorder failed.");
            group.Items.Clear();
            home.Bind(groups, area);
            Check(tiles.Children.Count == 0, "Deleted icons remained visible.");
            group.HiddenOnDesktop = true;
            home.Bind(groups, area);
            Check(!panels.Contains(group.Name) && panels.Count == 2, "Group hiding damaged the widget layout.");
        }
        finally
        {
            home.Close();
            App.Config.TodoPanel = todo;
            App.Config.NotifyPanel = notify;
            IconHelper.Forget(first + "|48");
            IconHelper.Forget(second + "|48");
        }
    }

    private static void DesktopDrops()
    {
        // Route WPF drag events through the actual bin tile. These files are references outside the
        // desktop, so dropping them may remove icons but must never invoke a real disk operation.
        string a = Path.Combine(Config.Dir, "one.lnk"), b = Path.Combine(Config.Dir, "two.url");
        File.WriteAllText(a, "test");
        File.WriteAllText(b, "test");
        Check(!DesktopFences.OnDesktop(a) && !DesktopFences.OnDesktop(b), "Unexpected desktop fixture.");
        var first = new LaunchGroup { Name = "first", Items = new() { a, Launchpad.RecycleBin } };
        var second = new LaunchGroup { Name = "second", Items = new() { b, a } };
        var previous = App.Config.LaunchGroups;
        var groups = App.Config.LaunchGroups = new() { first, second };
        var keys = new[] { a, b, Launchpad.RecycleBin }.Select(p => p + "|48").ToArray();
        foreach (var key in keys) IconHelper.Remember(key, new DrawingImage());
        var home = new DesktopHome();
        try
        {
            home.Bind(groups, new Rect(0, 0, 1600, 900));
            var panels = (IDictionary)Field(home, "_panels")!;
            Border Tile(string group, int at) => (Border)((WrapPanel)Field(panels[group]!, "Tiles")!).Children[at];
            var bin = Tile("first", 1);
            var icon = ((StackPanel)bin.Child).Children[0];
            Check(bin.AllowDrop && icon.AllowDrop, "The bin or its icon cannot receive an OLE drop.");
            home.ClickIcon(Tile("first", 0), false);
            home.ClickIcon(Tile("second", 0), true);
            var selection = home.SelectedItems();
            Check(selection.Length == 2 && selection[1].Group == second, "Cross-panel selection lost.");
            home.ClickIcon(Tile("second", 1), true);
            var data = DesktopHome.IconDragData(home.SelectedItems());
            Check(data.GetFileDropList().Cast<string>().SequenceEqual(new[] { a, b }) &&
                (string?)data.GetData(DesktopFences.DragFormat) == a + "\n" + b,
                "Drag did not carry distinct files to Explorer and the Dock.");

            var drag = typeof(DesktopHome).GetField("_dragged", Instance)!;
            DragDropEffects Raise(RoutedEvent routedEvent)
            {
                var args = (DragEventArgs)typeof(DragEventArgs).GetConstructors(Instance).Single().Invoke(
                    new object[] { data, DragDropKeyStates.ShiftKey, DragDropEffects.Move, icon, new Point() });
                args.RoutedEvent = routedEvent;
                icon.RaiseEvent(args);
                Check(args.Handled, "Drop was not handled by the bin.");
                return args.Effects;
            }
            Check(Raise(DragDrop.DropEvent) == DragDropEffects.None && first.Items.Count == 2,
                "External drag data could initiate a deletion.");
            drag.SetValue(home, new DesktopItem[] { new(first, Launchpad.RecycleBin) });
            Check(Raise(DragDrop.DropEvent) == DragDropEffects.None && first.Items[1] == Launchpad.RecycleBin,
                "The bin accepted a drop onto itself.");
            drag.SetValue(home, selection);
            Check(Raise(DragDrop.DragOverEvent) == DragDropEffects.Move &&
                Raise(DragDrop.DropEvent) == DragDropEffects.Move &&
                first.Items.Single() == Launchpad.RecycleBin && second.Items.Single() == a &&
                File.Exists(a) && File.Exists(b), "The bin reordered icons or removed an unrelated file or reference.");
        }
        finally
        {
            home.Close();
            App.Config.LaunchGroups = previous;
            foreach (var key in keys) IconHelper.Forget(key);
        }
    }

    private static void RecycleResults()
    {
        // Synthetic names only. Never pass actual desktop paths to Shell operations in the test suite.
        string a = Path.Combine(Launchpad.UserDesktop, "test-a.lnk");
        string b = Path.Combine(Launchpad.PublicDesktop, "test-b.url");
        string outside = Path.Combine(Config.Dir, "external.exe");
        var source = new LaunchGroup { Items = new() { a, b, outside } };
        var other = new LaunchGroup { Items = new() { a, outside } };
        var groups = new List<LaunchGroup> { source, other };
        DesktopItem[] items = { new(source, a), new(source, b), new(source, outside) };
        Check(DesktopFences.OnDesktop(a) && DesktopFences.OnDesktop(b) && !DesktopFences.OnDesktop(outside) &&
            !DesktopFences.OnDesktop(Path.Combine(Launchpad.UserDesktop, "subdir", "app.exe")) &&
            !DesktopFences.CanRemove([new(source, Launchpad.RecycleBin), new(source, a)]),
            "Unsafe set of recycle targets.");
        Check(!DesktopFences.ApplyRemoval(groups, items, []) && source.Items.Count == 3, "Cancel discarded icons.");
        Check(DesktopFences.ApplyRemoval(groups, items, [a.ToUpperInvariant()]) &&
            source.Items.SequenceEqual(new[] { b, outside }) && other.Items.Single() == outside,
            "Partial completion removed failed files or left a duplicate.");
        Check(DesktopFences.ApplyRemoval(groups, items[1..], [b]) && source.Items.Count == 0 &&
            other.Items.Single() == outside, "Mixed delete removed an unrelated group reference.");
    }

    private static void FilteredHistory()
    {
        var root = Directory.CreateDirectory(Path.Combine(Config.Dir, "history"));
        string document = Path.Combine(root.FullName, "report.pdf");
        File.WriteAllText(document, "");
        string drive = document[..2];
        var query = LaunchSearch.ParseQuery("  " + drive + " Report --doc ");
        SearchMemory.Record(document, "report.pdf", drive + " report --doc");
        SearchMemory.Flush();
        SearchMemory.Load();
        Check(LaunchSearch.SearchHistory(query).Single().Path == document, "Old queries with filters failed to migrate.");
        Check(LaunchSearch.Abbreviates("Visual Studio Code", "vsc") >= 0, "Application abbreviation ranking changed.");
        var known = new LaunchSearch.Item("Same", "::abc");
        Check(LaunchSearch.Match("same", new[] { known }, new[] { known with { Path = "::ABC" } }).Count == 1,
            "The same app and disk result were rendered twice.");
        SearchMemory.Record(document, "report.pdf", query.Text);
        // More high-ranking but ineligible hits than the limit. Even folders named *.pdf must be excluded.
        for (int i = 0; i < 10; i++)
        {
            var folder = root.CreateSubdirectory($"report{i}.pdf");
            SearchMemory.Record(folder.FullName, folder.Name, query.Text);
            SearchMemory.Record(folder.FullName, folder.Name, query.Text);
        }
        SearchMemory.Flush();
        Check(LaunchSearch.SearchHistory(query).Single().Path == document, "Filtered history lost the document.");
        var other = drive.Equals("Z:", StringComparison.OrdinalIgnoreCase) ? "Y:" : "Z:";
        Check(LaunchSearch.SearchHistory(LaunchSearch.ParseQuery(other + " report --doc")).Count == 0, "Drive filter ignored.");
        var dirs = LaunchSearch.SearchHistory(LaunchSearch.ParseQuery("report --folder"));
        Check(dirs.Count == 8 && dirs.All(x => Directory.Exists(x.Path)), "Folder filter or result limit ignored.");
    }
}
