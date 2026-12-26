using System;
using System.Linq;

namespace WinBar.Tests;

internal static class DesktopMoveChecks
{
    private static void Check(bool success, string reason)
    {
        if (!success) throw new InvalidOperationException(reason);
    }

    public static void Run()
    {
        var first = new LaunchGroup { Name = "first", Items = new() { "A", "B", "C", "D", "E" } };
        var second = new LaunchGroup { Name = "second", Items = new() { "a", "F", "G" } };
        var target = new LaunchGroup { Name = "target", Items = new() { "H", "b", "I" } };
        var copy = new LaunchGroup { Name = "copy", Items = new() { "A", "B", "F" } };
        var config = new Config { LaunchGroups = new() { first, second, target, copy } };

        DesktopItem[] pair = { new(first, "B"), new(first, "D") };
        Check(!LaunchGroupStore.MoveItems(config, pair, first, "d") &&
            first.Items.SequenceEqual(new[] { "A", "B", "C", "D", "E" }), "Dropping onto the selection reordered it.");
        Check(LaunchGroupStore.MoveItems(config, pair, first, "e") &&
            first.Items.SequenceEqual(new[] { "A", "C", "B", "D", "E" }), "Wrong insertion point after removing icons.");
        Check(!LaunchGroupStore.MoveItems(config, pair, first, "E"), "An unchanged sequence counted as a move.");
        Check(LaunchGroupStore.MoveItems(config, pair, first, null) &&
            first.Items.SequenceEqual(new[] { "A", "C", "E", "B", "D" }), "Moving to blank space lost the batch order.");

        DesktopItem[] batch = { new(first, "A"), new(first, "B"), new(second, "a"), new(second, "F") };
        Check(LaunchGroupStore.MoveItems(config, batch, target, "B") &&
            target.Items.SequenceEqual(new[] { "H", "A", "B", "F", "I" }) &&
            first.Items.SequenceEqual(new[] { "C", "E", "D" }) && second.Items.Single() == "G" &&
            copy.Items.SequenceEqual(new[] { "A", "B", "F" }), "A cross-group move lost or duplicated references.");

        var detached = new LaunchGroup { Name = "first", Items = new() { "C" } };
        DesktopItem[] stale = { new(first, "C"), new(second, "F") };
        DesktopItem[] removed = { new(detached, "C") };
        DesktopItem[] valid = { new(first, "C") };
        Check(!LaunchGroupStore.MoveItems(config, stale, target, null) &&
            !LaunchGroupStore.MoveItems(config, removed, target, null) &&
            !LaunchGroupStore.MoveItems(config, valid, detached, null) &&
            !LaunchGroupStore.MoveItems(config, valid, target, "missing") &&
            first.Items.SequenceEqual(new[] { "C", "E", "D" }) && detached.Items.Single() == "C" &&
            target.Items.SequenceEqual(new[] { "H", "A", "B", "F", "I" }), "A stale drag changed the groups.");
    }
}
