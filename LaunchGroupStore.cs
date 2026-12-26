using System;
using System.Collections.Generic;
using System.Linq;

namespace WinBar
{
    /// <summary>Each group has ordered, unique paths. Copies in different groups are intentional.</summary>
    internal static class LaunchGroupStore
    {
        internal static bool Normalize(Config config)
        {
            if (config.LaunchGroups is not { } groups) return false; // first run still needs seeding
            bool changed = groups.RemoveAll(g => g == null) > 0;
            foreach (var group in groups)
            {
                if (group.Items == null) { group.Items = new(); changed = true; continue; }
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                changed |= group.Items.RemoveAll(p => string.IsNullOrWhiteSpace(p) || !seen.Add(p)) > 0;
            }
            return changed;
        }

        internal static bool MergeDesktop(Config config, IEnumerable<string> desktop)
        {
            bool initial = config.LaunchGroups == null;
            var known = new HashSet<string>(
                config.LaunchGroups?.SelectMany(g => g.Items) ?? Enumerable.Empty<string>(),
                StringComparer.OrdinalIgnoreCase);
            var fresh = desktop.Where(known.Add).ToList();
            if (!initial && fresh.Count == 0) return false;
            var inbox = Inbox(config);
            inbox.Items.AddRange(fresh);
            if (config.SortInbox) LayoutHistory.Organize(inbox);
            return true;
        }

        internal static LaunchGroup Inbox(Config config)
        {
            var groups = config.LaunchGroups ??= new();
            var inbox = groups.FirstOrDefault(g => g.Name == config.LaunchInbox);
            if (inbox == null) groups.Add(inbox = new LaunchGroup { Name = config.LaunchInbox });
            return inbox;
        }

        internal static bool Delete(Config config, LaunchGroup group)
        {
            if (group.Name == config.LaunchInbox || config.LaunchGroups?.Remove(group) != true) return false;
            var inbox = Inbox(config);
            var known = new HashSet<string>(inbox.Items, StringComparer.OrdinalIgnoreCase);
            foreach (var path in group.Items)
                if (known.Add(path)) inbox.Items.Add(path);
            return true;
        }

        /// <summary>Move only the selected references, retaining the order of the dragged icons.</summary>
        internal static bool MoveItems(Config config, IReadOnlyList<DesktopItem> items, LaunchGroup target, string? before)
        {
            if (items.Count == 0 || config.LaunchGroups is not { } groups || !groups.Contains(target)) return false;
            var comparer = StringComparer.OrdinalIgnoreCase;
            int at = before == null ? target.Items.Count : target.Items.FindIndex(p => comparer.Equals(p, before));
            if (at < 0) return false;

            // A refresh during a drag may have removed a source or its group. Validate the entire batch first.
            var sources = items.GroupBy(i => i.Group)
                .Select(g => (Group: g.Key, Paths: g.Select(i => i.Path).ToHashSet(comparer))).ToList();
            foreach (var (group, paths) in sources)
            {
                if (!groups.Contains(group) || !paths.IsSubsetOf(group.Items)) return false;
                if (group == target && before != null && paths.Contains(before)) return false;
            }

            // Count the surviving entries before the original drop position, even when the target
            // already contains a copy of an icon being moved from another group.
            var moving = new HashSet<string>(comparer);
            var ordered = items.Select(i => i.Path).Where(moving.Add).ToList();
            var next = target.Items.Where(p => !moving.Contains(p)).ToList();
            next.InsertRange(target.Items.Take(at).Count(p => !moving.Contains(p)), ordered);
            bool changed = !target.Items.SequenceEqual(next, comparer);
            if (changed) target.Items = next;
            foreach (var (group, paths) in sources)
                if (group != target) changed |= group.Items.RemoveAll(paths.Contains) > 0;
            return changed;
        }

        // A filesystem notification may have already put the new file in the inbox. Only move
        // files actually reported by this Shell operation, never other arrivals or manual copies.
        internal static bool AssignPasted(Config config, LaunchGroup target, IEnumerable<string> completed)
        {
            if (config.LaunchGroups?.Contains(target) != true || target.Name == config.LaunchInbox) return false;
            var inbox = config.LaunchGroups.FirstOrDefault(g => g.Name == config.LaunchInbox);
            var known = new HashSet<string>(target.Items, StringComparer.OrdinalIgnoreCase);
            bool changed = false;
            foreach (var path in completed)
            {
                if (inbox != null)
                    changed |= inbox.Items.RemoveAll(p => p.Equals(path, StringComparison.OrdinalIgnoreCase)) > 0;
                if (known.Add(path)) { target.Items.Add(path); changed = true; }
            }
            return changed;
        }
    }
}
