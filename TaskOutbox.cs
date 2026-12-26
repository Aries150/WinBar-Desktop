using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Item = WinBar.TodoStore.Item;

namespace WinBar
{
    // One durable desired version per Google ID. A null desired version is a deletion.
    internal sealed class TaskOutbox
    {
        internal sealed record Change(Item Original, Item? Desired)
        {
            public string Id => Original.GoogleId!;
            public bool Conflict(Item? current) => !Same(Desired, current) &&
                (!Same(Original, current) || Original.ETag != null && Original.ETag != current?.ETag);
        }

        public Guid Session { get; init; }
        public Dictionary<string, Change> Changes { get; init; } = new();

        internal static TaskOutbox Load(Guid session)
        {
            var saved = GoogleAccount.Read<TaskOutbox>("changes");
            if (saved == null || saved.Changes is { Count: 0 }) return new() { Session = session };
            if (saved.Session != session || saved.Changes == null ||
                saved.Changes.Any(kv => kv.Value?.Original?.GoogleId != kv.Key ||
                    kv.Value.Desired != null && kv.Value.Desired.GoogleId != kv.Key))
                throw new InvalidDataException("待办修改队列与当前登录不符或已损坏。");
            return saved;
        }

        private static bool Same(Item? a, Item? b) => a == null || b == null ? a == b :
            a.GoogleId == b.GoogleId && a.Text == b.Text && a.Done == b.Done && a.Day == b.Day;

        private void Save(string id, Change? change)
        {
            if (GoogleAccount.Session != Session) throw new InvalidDataException("登录已更改。");
            var next = new Dictionary<string, Change>(Changes);
            if (change == null) next.Remove(id);
            else next[id] = change;
            GoogleAccount.Write("changes", new TaskOutbox { Session = Session, Changes = next });
            if (change == null) Changes.Remove(id);
            else Changes[id] = change;
        }

        internal void Queue(Item item, string? title = null, bool? done = null, DateOnly? day = null, bool delete = false)
        {
            var id = item.GoogleId ?? throw new InvalidDataException();
            Changes.TryGetValue(id, out var old);
            if (old is { Desired: null }) throw new InvalidOperationException("已排队删除。");
            var desired = (old?.Desired ?? item).Copy();
            desired.Editing = false;
            if (title != null) desired.Text = title;
            if (day.HasValue) desired.Day = day;
            if (done.HasValue)
            {
                desired.Done = done.Value;
                desired.DoneAt = done.Value ? DateTime.Now : null;
            }
            Save(id, new(old?.Original ?? item, delete ? null : desired));
        }

        internal void Resolve(Change change, Item? rebase)
        {
            if (!Changes.TryGetValue(change.Id, out var current) || !ReferenceEquals(change, current))
                throw new InvalidOperationException("改动已更新，请重新核对。");
            if (rebase == null) { Save(change.Id, null); return; }
            Item? desired = null;
            if (change.Desired is { } local)
            {
                desired = rebase.Copy();
                if (local.Text != change.Original.Text) desired.Text = local.Text;
                if (local.Day != change.Original.Day) desired.Day = local.Day;
                if (local.Done != change.Original.Done) (desired.Done, desired.DoneAt) = (local.Done, local.DoneAt);
            }
            Save(change.Id, new(rebase, desired));
        }

        internal IReadOnlyList<Item> View(List<Item> tasks)
        {
            if (Changes.Count == 0) return tasks;
            var visible = new List<Item>(tasks.Count);
            var missing = new HashSet<string>(Changes.Keys);
            foreach (var task in tasks)
            {
                if (task.GoogleId is not { } id || !Changes.TryGetValue(id, out var change)) visible.Add(task);
                else if (missing.Remove(id) && change.Desired != null) visible.Add(change.Desired);
            }
            foreach (var id in missing)
                if (Changes[id].Desired is { } desired) visible.Add(desired);
            return visible;
        }

        internal async Task Flush(List<Item> tasks, Func<Change, Item, CancellationToken, Task<Item?>> send,
            Action saveCache, CancellationToken ct, string[]? verifiedIds = null)
        {
            if (Changes.Count == 0) return;
            if (GoogleAccount.Session != Session) throw new InvalidDataException("登录已更改。");
            foreach (var id in verifiedIds ?? Changes.Keys.ToArray())
            {
                ct.ThrowIfCancellationRequested();
                if (!Changes.TryGetValue(id, out var change)) continue;
                var remote = tasks.FirstOrDefault(t => t.GoogleId == id);
                // Re-reading before retry also handles a lost response after a successful PATCH or DELETE.
                if (change.Conflict(remote)) continue;
                if (!Same(change.Desired, remote))
                {
                    var confirmed = await send(change, remote!, ct);
                    if (!Same(confirmed, change.Desired)) throw new IOException("Google 未确认待办更改。");
                    tasks.RemoveAll(t => t.GoogleId == id);
                    if (confirmed != null) tasks.Add(confirmed);
                    remote = confirmed;
                }
                // Never clear a newer user edit made while this request was in flight.
                saveCache();
                var latest = Changes[id];
                if (ReferenceEquals(latest, change) || Same(latest.Desired, remote)) Save(id, null);
                else if (remote != null) Save(id, new(remote, latest.Desired));
            }
        }
    }
}
