using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Input;
using CalendarEvent = Google.Apis.Calendar.v3.Data.Event;
using Item = WinBar.TodoStore.Item;
using Upload = WinBar.TodoStore.Upload;

namespace WinBar.Tests;

internal static class AgendaChecks
{
    private static readonly DateOnly Day = new(2026, 12, 17);

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException("Agenda: " + message);
    }

    public static void Run()
    {
        Check(Config.Dir == (string?)AppContext.GetData("WinBar.DataDirectory"), "temporary data directory required");
        string file = Path.Combine(Config.Dir, "todos.json");
        Check(!File.Exists(file) && !File.Exists(file + ".bak"), "to-do test needs a fresh directory");
        Storage(file);
        Uploads(file);
        Outbox();
        GoogleTransportChecks.Run();
        Calendar();
    }

    private static void Storage(string file)
    {
        const string original = """[{"Text":"original","PendingIndex":0}]""";
        File.WriteAllText(file, original);
        using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Check(TodoStore.Items.Count == 0 && TodoStore.LoadError != null, "report transient read failure");
        }
        Check(!TodoStore.Add("overwrite", Day) && File.ReadAllText(file) == original, "block writes after failed read");
        File.WriteAllText(file, "{");
        TodoStore.RetryLoad();
        Check(!TodoStore.Add("overwrite", Day) && File.ReadAllText(file) == "{", "never replace corrupt data with empty list");
        File.WriteAllText(file + ".bak", original);
        TodoStore.RetryLoad();
        var item = TodoStore.Items.Single();
        Check(item.Text == "original" && item.State == Upload.Review, "recover backup without replaying legacy upload");
        Check(TodoStore.Rename(item, "recovered"), "write after recovery");
        Check(File.ReadAllText(Directory.GetFiles(Config.Dir, "todos.json.corrupt.*").Single()) == "{", "isolate damaged file");
        Check(File.ReadAllText(file + ".bak") == original, "retain readable backup");
        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Check(!TodoStore.Rename(item, "lost") && item.Text == "recovered", "roll back title");
            Check(!TodoStore.Reschedule(item, Day) && item.Day == null, "roll back date");
            Check(!TodoStore.SetDone(item, true) && !item.Done && item.DoneAt == null, "roll back completion");
            Check(!TodoStore.Remove(item) && TodoStore.Items.Contains(item), "roll back deletion");
            Check(!TodoStore.Add("lost", Day) && TodoStore.Items.Count == 1, "roll back creation");
        }
        Check(TodoStore.Remove(item) && TodoStore.Items.Count == 0, "recover after write failure");
        File.WriteAllText(file, original, new System.Text.UTF8Encoding(true));
        Check(!TodoStore.Add("lost", Day) && TodoStore.LoadError != null && File.ReadAllText(file) == original,
            "preserve an externally edited file and stop uploading from stale memory");
        TodoStore.RetryLoad();
        Check(TodoStore.Items.Single().Text == "original", "reload external edit with BOM");
        File.Delete(file);
        Check(!TodoStore.Add("lost", Day) && !File.Exists(file), "do not re-create a deleted file from stale items");
        File.Delete(file + ".bak");
        TodoStore.RetryLoad();
        File.WriteAllText(file, "[]");
        Check(!TodoStore.Add("lost", Day) && File.ReadAllText(file) == "[]", "preserve externally created file");
        TodoStore.RetryLoad();
        Check(TodoStore.Items.Count == 0 && TodoStore.LoadError == null, "retry after file appeared");
    }

    private static void Uploads(string file)
    {
        var remote = new List<Item> { new() { Text = "A", Day = Day, GoogleId = "other" } };
        int writes = 0;
        bool loseResponse = false;
        Task<Item> Insert(string title, DateOnly? day, CancellationToken ct)
        {
            ++writes;
            var added = new Item { Text = title, Day = day, GoogleId = "test-" + writes };
            if (loseResponse)
            {
                remote.Add(added);
                throw new IOException("Simulated lost response");
            }
            return Task.FromResult(added);
        }
        void Sync() => GoogleAgenda.SyncPending(remote, Insert, () => { }, CancellationToken.None).GetAwaiter().GetResult();

        Check(TodoStore.Add("A", Day, true) && TodoStore.Add("B", Day, true), "queue two tasks");
        Check(TodoStore.Rename(TodoStore.Items[1], "A"), "rename to same day and title");
        Check(TodoStore.Add("A", Day.AddDays(1), true) && TodoStore.Reschedule(TodoStore.Items[2], Day), "reschedule to same day");
        Sync();
        Check(TodoStore.Items.Count == 0 && writes == 3 && remote.Select(i => i.GoogleId).Distinct().Count() == 4,
            "each new task gets its own remote id");
        Check(TodoStore.Add("A", Day), "local migration");
        TodoStore.QueueLocal();
        Sync();
        Check(TodoStore.Items.Single().State == Upload.Review && writes == 3, "ambiguous matches require review");
        TodoStore.CancelUploads();
        remote.RemoveRange(1, 3);
        TodoStore.QueueLocal();
        Sync();
        Check(TodoStore.Items.Count == 0 && writes == 3, "one-to-one migration keeps existing remote");

        Check(TodoStore.Add("uncertain", Day, true), "queue uncertain write");
        loseResponse = true;
        try { Sync(); throw new InvalidOperationException("Lost response should fail sync"); }
        catch (IOException) { }
        var pending = TodoStore.Items.Single();
        Check(JsonSerializer.Deserialize<List<Item>>(File.ReadAllText(file))!.Single().State == Upload.Review,
            "persist ambiguous result before dispatch");
        loseResponse = false;
        Sync();
        Check(writes == 4 && pending.State == Upload.Review && TodoStore.Items.Contains(pending), "no duplicate or silent adoption");
        TodoStore.SetStates(new() { [pending] = Upload.New });
        pending.Editing = true;
        Sync();
        Check(writes == 4 && TodoStore.Items.Contains(pending), "skip active editor");
        pending.Editing = false;
        Sync();
        Check(writes == 5 && TodoStore.Items.Count == 0, "explicit retry as independent task");

        Check(TodoStore.Add("pair", Day) && TodoStore.Add("pair", Day), "two local copies");
        TodoStore.QueueLocal();
        var second = TodoStore.Items[1];
        second.Editing = true;
        Sync();
        Check(writes == 6 && second.State == Upload.New, "classify both copies before first migration insert");
        second.Editing = false;
        Sync();
        Check(writes == 7 && TodoStore.Items.Count == 0, "never claim the first migrated copy twice");
        Check(TodoStore.Add("A", Day) && TodoStore.Add("A", Day), "duplicate local migration");
        TodoStore.QueueLocal();
        Sync();
        Check(TodoStore.Items.Count == 2 && TodoStore.Items.All(i => i.State == Upload.Review) && writes == 7,
            "two local copies cannot claim one remote task");
        foreach (var item in TodoStore.Items.ToArray()) Check(TodoStore.Remove(item), "clear fixtures");
    }

    private static void BusyEditor(Item original)
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var widget = new TodoWidget(_ => { }, () => { });
        var input = (TextBox)typeof(TodoWidget).GetField("_input", flags)!.GetValue(widget)!;
        var commit = typeof(TodoWidget).GetMethod("Commit", flags)!;
        var titles = new[] { "first", "second", "third" };
        foreach (string text in titles)
        {
            input.Text = text;
            commit.Invoke(widget, null);
            Check(!input.IsReadOnly && input.Text.Length == 0, "input unlocked after local save");
        }
        Check(TodoStore.Items.Select(i => i.Text).SequenceEqual(titles) && TodoStore.Items.All(i => i.Pending),
            "capture three independent tasks during refresh");
        foreach (var item in TodoStore.Items.ToArray()) Check(TodoStore.Remove(item), "clear queued test input");

        // Reproduce a title losing focus during refresh on an unshown WPF control.
        var label = new TextBlock { Text = original.Text };
        var grid = new Grid { Children = { label } };
        typeof(TodoWidget).GetMethod("Edit", flags)!.Invoke(widget, new object[] { new Border(), grid, label, original });
        var edit = grid.Children.OfType<TextBox>().Single();
        edit.Text = "secret task";
        typeof(TodoWidget).GetMethod("OnSync", flags)!.Invoke(widget, null);
        edit.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, edit, null)
            { RoutedEvent = Keyboard.LostKeyboardFocusEvent });
        Check(!original.Editing && GoogleAgenda.PendingChanges == 1 && GoogleAgenda.Tasks.First().Text == edit.Text,
            "blur during refresh discarded an edit");
    }

    private static void Outbox()
    {
        Check(!GoogleAccount.Configured && !GoogleAccount.Connected, "no real Google client in fixture");
        var session = Guid.NewGuid();
        var login = new GoogleAccount(session);
        GoogleAccount.Write("client", new { ClientId = "fixture" });
        var old = new Google.Apis.Auth.OAuth2.Responses.TokenResponse { AccessToken = "old", RefreshToken = "renew" };
        GoogleAccount.Write("token", old);
        var legacy = GoogleAccount.Session;
        old.AccessToken = "new";
        new GoogleAccount(legacy).StoreAsync("winbar", old).GetAwaiter().GetResult();
        Check(legacy == GoogleAccount.Session && GoogleAccount.Read<Google.Apis.Auth.OAuth2.Responses.TokenResponse>("token")?.AccessToken == "new",
            "existing SDK token format remains readable across refresh");
        login.StoreAsync("winbar", new { AccessToken = "fixture" }).GetAwaiter().GetResult();
        var remote = new List<Item>
        {
            new() { GoogleId = "one", ETag = "v1", Day = Day, Text = "old" },
            new() { GoogleId = "two", Day = Day, Text = "delete this" }
        };
        void SaveCache() => GoogleAccount.Write("cache", new GoogleAgenda.Snapshot { Session = session, Tasks = remote });
        SaveCache();
        GoogleAgenda.LoadAccount();
        var operation = typeof(GoogleAgenda).GetField("_operation", BindingFlags.NonPublic | BindingFlags.Static)!;
        using var timeout = new CancellationTokenSource();
        var original = GoogleAgenda.Tasks.First();
        operation.SetValue(null, timeout); // Never issue a real network request.
        try
        {
            BusyEditor(original);
            Check(GoogleAgenda.Update(GoogleAgenda.Tasks.First(), day: Day.AddDays(1)), "queue date");
            Check(GoogleAgenda.Update(GoogleAgenda.Tasks.First(), done: true), "queue completion");
            Check(GoogleAgenda.Update(GoogleAgenda.Tasks.Last(), delete: true), "queue deletion");
            Check(GoogleAgenda.Tasks.Single().Done && GoogleAgenda.Tasks.Single().Day == Day.AddDays(1), "optimistic view");
        }
        finally { operation.SetValue(null, null); GoogleAgenda.Cancel(); }
        Check(GoogleAgenda.PendingChanges == 2, "coalesce by Google ID");
        try { GoogleAgenda.Disconnect(); throw new InvalidOperationException("pending edits must block disconnect"); }
        catch (IOException) { }
        string queuePath = Path.Combine(Config.Dir, "google", "changes.dat");
        var encrypted = File.ReadAllBytes(queuePath);
        Check(!System.Text.Encoding.UTF8.GetString(encrypted).Contains("secret task"), "encrypted queue");
        operation.SetValue(null, timeout);
        try
        {
            using (File.Open(queuePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                Check(!GoogleAgenda.Update(original, title: "not saved") && GoogleAgenda.Tasks.Single().Text == "secret task",
                    "failed queue write leaves the last durable view intact");
        }
        finally { operation.SetValue(null, null); GoogleAgenda.Cancel(); }
        File.WriteAllBytes(queuePath, new byte[] { 1, 2, 3 });
        GoogleAgenda.LoadAccount();
        Check(GoogleAgenda.QueueError != null && !GoogleAgenda.Update(original, done: true), "block changes on unreadable queue");
        File.WriteAllBytes(queuePath, encrypted);
        login.StoreAsync("winbar", new { AccessToken = "rotated" }).GetAwaiter().GetResult();
        GoogleAgenda.LoadAccount();
        Check(GoogleAgenda.PendingChanges == 2 && GoogleAgenda.Tasks.Single().Text == "secret task", "restart after token refresh");
        new GoogleAccount(Guid.NewGuid()).StoreAsync("winbar", new { AccessToken = "another" }).GetAwaiter().GetResult();
        GoogleAgenda.LoadAccount();
        Check(GoogleAgenda.QueueError != null && GoogleAgenda.Tasks.Count == 0 && !GoogleAgenda.Update(original, done: true),
            "never show or send another login's queue");
        login.StoreAsync("winbar", new { AccessToken = "restored" }).GetAwaiter().GetResult();
        var queue = TaskOutbox.Load(session);
        try
        {
            queue.Flush(remote, (_, _, _) => throw new IOException("offline"), SaveCache, CancellationToken.None).GetAwaiter().GetResult();
            throw new InvalidOperationException("offline request should fail");
        }
        catch (IOException) { }
        queue = TaskOutbox.Load(session);
        Check(queue.Changes.Count == 2, "offline actions survive restart");
        int writes = 0;
        void Flush() => queue.Flush(remote, (change, _, _) =>
        {
            writes++;
            return Task.FromResult(change.Desired);
        }, SaveCache, CancellationToken.None).GetAwaiter().GetResult();
        remote[0].Text = "changed elsewhere";
        remote[0].ETag = "v2";
        Flush();
        Check(writes == 1 && remote.Count == 1 && remote[0].Text == "changed elsewhere" && queue.Changes.Count == 1,
            "delete replayed, conflicting edit suspended");
        queue.Resolve(queue.Changes["one"], remote[0]);
        Flush();
        Check(writes == 2 && remote.Single().Done && remote[0].Text == "secret task" && queue.Changes.Count == 0, "explicit conflict resolution");
        queue.Queue(remote[0], title: "intermediate");
        queue.Flush(remote, (change, _, _) =>
        {
            queue.Queue(change.Desired!, title: "latest");
            return Task.FromResult(change.Desired);
        }, SaveCache, CancellationToken.None).GetAwaiter().GetResult();
        queue = TaskOutbox.Load(session);
        Check(queue.View(remote).Single().Text == "latest" && queue.Changes.Count == 1, "edit during in-flight save survives");
        Flush();
        Check(remote[0].Text == "latest" && queue.Changes.Count == 0, "send later edit after first response");
        queue.Queue(remote[0], delete: true);
        remote.Clear(); // DELETE succeeded but its response was lost.
        queue.Flush(remote, (_, _, _) => throw new InvalidOperationException(), SaveCache, CancellationToken.None, Array.Empty<string>())
            .GetAwaiter().GetResult();
        Check(queue.Changes.Count == 1, "never acknowledge a deletion before its ID has been checked");
        Flush();
        Check(writes == 3 && queue.Changes.Count == 0, "already deleted does not send twice");
        GoogleAgenda.LoadAccount();
        GoogleAgenda.Disconnect();
        Check(!GoogleAccount.Connected && GoogleAgenda.Tasks.Count == 0, "disconnect once the queue is clear");
    }

    private static void Calendar()
    {
        var snapshot = new GoogleAgenda.Snapshot { EventsFrom = Day };
        Check(!snapshot.Includes(Day.AddDays(-1)) && snapshot.Includes(Day) && snapshot.Includes(Day.AddDays(30)) &&
            !snapshot.Includes(Day.AddDays(31)), "calendar coverage");
        var start = new DateTimeOffset(Day.ToDateTime(new TimeOnly(23, 0), DateTimeKind.Local));
        var meeting = new CalendarEvent
        {
            Start = new() { DateTimeDateTimeOffset = start },
            End = new() { DateTimeDateTimeOffset = start.AddHours(2) }
        };
        var days = GoogleAgenda.Occurrences(meeting, Day).ToArray();
        Check(days.Length == 2 && days[1].Time == "至 01:00", "overnight meeting is not all-day");
        meeting.End.DateTimeDateTimeOffset = start.AddHours(1);
        Check(GoogleAgenda.Occurrences(meeting, Day).Count() == 1, "midnight end is exclusive");
        var allDay = new CalendarEvent { Start = new() { Date = "2026-12-17" }, End = new() { Date = "2026-12-19" } };
        Check(GoogleAgenda.Occurrences(allDay, Day).Select(e => e.Time).SequenceEqual(new string?[] { null, null }),
            "retain all-day semantics");
    }
}
