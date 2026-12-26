using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Google.Apis.Http;
using Google.Apis.Services;
using Google.Apis.Tasks.v1;

namespace WinBar.Tests;

internal static class GoogleTransportChecks
{
    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException("Google transport: " + reason);
    }

    // Terminal handler, without an inner HTTP transport or a real OAuth credential.
    private sealed class FakeFactory : Google.Apis.Http.HttpClientFactory
    {
        internal readonly FakeTasks Handler = new();
        protected override HttpMessageHandler CreateHandler(CreateHttpClientArgs args) => Handler;
    }

    private sealed class FakeTasks : HttpMessageHandler
    {
        internal readonly Dictionary<string, JsonObject> Items = new();
        internal int Lists, Lookups, Inserts, Updates, Deletes;
        internal bool Race;

        private static HttpResponseMessage Response(object value, HttpStatusCode code = HttpStatusCode.OK) =>
            new(code) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };

        private static async Task<JsonObject> Body(HttpRequestMessage request, CancellationToken ct)
        {
            byte[] bytes = await request.Content!.ReadAsByteArrayAsync(ct);
            if (bytes is [0x1f, 0x8b, ..])
            {
                using var gzip = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
                return JsonNode.Parse(gzip)!.AsObject();
            }
            return JsonNode.Parse(bytes)!.AsObject();
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string id = request.RequestUri!.Segments.Last();
            if (request.Method == HttpMethod.Get && id == "tasks")
            {
                ++Lists;
                // Simulate a hidden task that requires a targeted GET before deletion.
                return Response(new { items = Items.Where(pair => pair.Key != "t2").Select(pair => pair.Value) });
            }
            if (request.Method == HttpMethod.Post)
            {
                var item = await Body(request, ct);
                id = "t" + ++Inserts;
                item["id"] = id;
                item["etag"] = $"\"{id}-v1\"";
                item["status"] = "needsAction";
                Items.Add(id, item);
                return Response(item);
            }
            var target = Items[id];
            if (request.Method == HttpMethod.Get)
            {
                ++Lookups;
                return Response(target);
            }
            string? tag = target["etag"]?.GetValue<string>();
            Check(request.Headers.TryGetValues("If-Match", out var tags) && tags.Single() == tag,
                $"{request.Method} must send If-Match {tag}");
            if (request.Method == HttpMethod.Delete)
            {
                ++Deletes;
                Items.Remove(id);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            Check(request.Method == HttpMethod.Patch, "unexpected " + request.Method);
            ++Updates;
            if (Race)
            {
                Race = false;
                target["title"] = "other device";
                target["etag"] = "\"competing-write\"";
                return Response(new { error = new { code = 412, message = "etag changed" } }, HttpStatusCode.PreconditionFailed);
            }
            var patch = await Body(request, ct);
            foreach (string name in new[] { "title", "due", "status" })
                if (patch[name] is { } value) target[name] = value.DeepClone();
            target["etag"] = $"\"{id}-v2\"";
            return Response(target);
        }
    }

    internal static void Run()
    {
        Check(Config.Dir == (string?)AppContext.GetData("WinBar.DataDirectory") && !GoogleAccount.Connected, "isolated fixture");
        var factory = new FakeFactory();
        using var service = new TasksService(new BaseClientService.Initializer
        {
            HttpClientFactory = factory, ApplicationName = "WinBar.Tests", BaseUri = "https://tasks.invalid/"
        });
        var fake = factory.Handler;
        var session = Guid.NewGuid();
        GoogleAccount.Write("client", new { ClientId = "fixture" });
        new GoogleAccount(session).StoreAsync("winbar", new { AccessToken = "fixture" }).GetAwaiter().GetResult();
        GoogleAgenda.LoadAccount();
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        var field = typeof(GoogleAgenda).GetField("_tasks", flags)!;
        var sync = typeof(GoogleAgenda).GetMethod("SyncTasks", flags)!;
        Check(field.GetValue(null) == null, "unexpected existing service");
        field.SetValue(null, service);
        var context = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        void Sync() => ((Task)sync.Invoke(null, new object[] { CancellationToken.None })!).GetAwaiter().GetResult();
        try
        {
            var day = new DateOnly(2026, 12, 17);
            Check(TodoStore.Add("A", day, true) && TodoStore.Add("B", day, true) &&
                TodoStore.Rename(TodoStore.Items.Last(), "A") && TodoStore.Add("A", day.AddDays(1), true) &&
                TodoStore.Reschedule(TodoStore.Items.Last(), day), "prepare independent local actions");
            Sync();
            Check(fake.Inserts == 3 && fake.Items.Count == 3 && GoogleAgenda.Tasks.Count == 3 &&
                GoogleAgenda.Tasks.All(i => i.Text == "A" && i.Day == day) && !TodoStore.Items.Any(i => i.Pending),
                "three same-day same-title records, three POSTs");
            var pending = TaskOutbox.Load(session);
            pending.Queue(GoogleAgenda.Tasks.Single(t => t.GoogleId == "t1"), title: "new title", day: day.AddDays(1), done: true);
            pending.Queue(GoogleAgenda.Tasks.Single(t => t.GoogleId == "t2"), delete: true);
            GoogleAgenda.LoadAccount();
            Sync();
            var updated = GoogleAgenda.Tasks.Single(t => t.GoogleId == "t1");
            Check(fake.Lists == 2 && fake.Lookups == 1 && fake.Updates == 1 && fake.Deletes == 1 &&
                updated.Text == "new title" && updated.Day == day.AddDays(1) && updated.Done &&
                !fake.Items.ContainsKey("t2") && GoogleAgenda.PendingChanges == 0, "GET, PATCH and DELETE round trip");

            TaskOutbox.Load(session).Queue(updated, title: "my draft");
            GoogleAgenda.LoadAccount();
            fake.Race = true;
            try { Sync(); throw new InvalidOperationException("Expected precondition failure"); }
            catch (Google.GoogleApiException ex) when (ex.HttpStatusCode == HttpStatusCode.PreconditionFailed) { }
            Sync();
            var conflict = GoogleAgenda.Changes.Single();
            Check(fake.Updates == 2 && conflict.Conflict(GoogleAgenda.Remote(conflict.Id)) &&
                conflict.Desired?.Text == "my draft" && fake.Items["t1"]["title"]!.GetValue<string>() == "other device",
                "412 must preserve both versions and not blindly retry");
            var saved = TaskOutbox.Load(session);
            saved.Resolve(saved.Changes.Single().Value, null);
            GoogleAgenda.LoadAccount();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(context);
            field.SetValue(null, null);
        }
        GoogleAgenda.Disconnect();
    }
}
