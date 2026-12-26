using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Calendar.v3;
using Google.Apis.Services;
using Google.Apis.Tasks.v1;
using ManagedShell.WindowsTray;
using CloudTask = Google.Apis.Tasks.v1.Data.Task;
using CalendarEvent = Google.Apis.Calendar.v3.Data.Event;

namespace WinBar
{
    // All mutations run on the dispatcher. Network requests yield to it, including while signing in.
    internal static class GoogleAgenda
    {
        private const string ListId = "@default";
        private static readonly DispatcherTimer Timer = new() { Interval = TimeSpan.FromMinutes(5) };
        private static ObservableCollection<NotifyIcon>? _tray;
        private static SyncPrerequisite? _prerequisite;
        private enum SyncKind { Change, Login, Manual, Automatic, UploadLocal }
        private static SyncKind _kind;
        private static bool _cancelled, _refreshPending, _uploadPending;
        private static CancellationTokenSource? _operation;
        private static TaskOutbox? _outbox;
        private static UserCredential? _credential;
        private static TasksService? _tasks;
        private static CalendarService? _calendar;

        internal sealed class Snapshot
        {
            public Guid? Session { get; set; }
            public List<TodoStore.Item> Tasks { get; set; } = new();
            public List<Meeting> Events { get; set; } = new();
            public DateOnly? EventsFrom { get; set; }
            public DateTime? LastSync { get; set; }
            public bool Includes(DateOnly day) => EventsFrom is { } start && day >= start && day <= start.AddDays(30);
        }
        internal sealed record Meeting(DateOnly Day, string Title, string? Time, string? Link);
        private static Snapshot _data = new();
        public static IReadOnlyList<TodoStore.Item> Tasks
        {
            get
            {
                if (_outbox == null) return _data.Tasks;
                var visible = _outbox.View(_data.Tasks);
                foreach (var task in visible) task.CloudSession = _outbox.Session;
                return visible;
            }
        }
        internal static DateTime? LastSync => _data.LastSync;
        internal static bool ShowSyncDetail => Busy || QueueError != null || Error != null || _prerequisite is { Ready: false };
        public static int PendingChanges => _outbox?.Changes.Count ?? 0;
        public static string? QueueError { get; private set; }
        internal static IEnumerable<TaskOutbox.Change> Changes => _outbox?.Changes.Values.AsEnumerable() ?? Enumerable.Empty<TaskOutbox.Change>();
        internal static TodoStore.Item? Remote(string id) => _data.Tasks.FirstOrDefault(i => i.GoogleId == id);
        internal static bool Pending(string id) => _outbox?.Changes.ContainsKey(id) == true;
        public static IReadOnlyList<Meeting> Events => _data.Events;
        public static bool CalendarLoaded(DateOnly day) => _data.Includes(day);
        public static bool Busy => _operation != null;
        public static string? Error { get; private set; }
        public static string Status => Busy ? "正在连接 Google…" : QueueError ?? Error ??
            (!GoogleAccount.Connected ? "未连接" :
             _prerequisite is { Ready: false } ? (_prerequisite.Running ? "指定程序启动中，稍后自动同步" : "等待指定的托盘程序启动") :
             _data.LastSync is { } last ? $"已连接 · 上次同步 {last:M月d日 HH:mm}" : "已连接");
        public static event Action? Changed;

        public static void Start(ObservableCollection<NotifyIcon> tray)
        {
            _tray = tray;
            Timer.Tick += OnTimer;
            if (!GoogleAccount.Connected) return;
            LoadAccount();
            ConfigureAutoSync();
        }

        internal static void LoadAccount()
        {
            _data = new();
            _outbox = null;
            try
            {
                var session = GoogleAccount.Session;
                _outbox = TaskOutbox.Load(session);
                QueueError = null;
                var cache = GoogleAccount.Read<Snapshot>("cache");
                if (cache != null && (cache.Session == null || cache.Session == session)) _data = cache;
            }
            catch (Exception ex)
            {
                Config.Log("Calendar data: " + ex.GetType().Name);
                if (_outbox == null)
                {
                    // A damaged credential alone should not prevent disconnecting and signing in again.
                    QueueError = "待办修改队列无法读取或与登录不符，已暂停同步。请检查原账号和数据目录。";
                    try { if (!GoogleAccount.HasChanges) QueueError = null; }
                    catch (Exception readError) { Config.Log("Todo queue: " + readError.GetType().Name); }
                }
            }
            _data.Session = _outbox?.Session;
        }

        public static void ConfigureAutoSync()
        {
            StopAutoSync();
            if (_tray == null || !GoogleAccount.Connected) return;
            if (SyncPrerequisite.ProcessStem(App.Config.SyncTriggerApp) is { } trigger)
            {
                _prerequisite = new SyncPrerequisite(_tray, trigger, OnPrerequisiteChanged);
                _prerequisite.Start();
                if (!_prerequisite.Running) OnPrerequisiteChanged();
            }
            else
            {
                Timer.Start();
                RefreshAutomatically();
            }
        }

        private static void OnPrerequisiteChanged()
        {
            if (_prerequisite is { Ready: true })
            {
                Timer.Start();
                // A manual request started before the selected app was ready may still be in flight.
                if (Busy) _refreshPending = _kind != SyncKind.Login;
                else RefreshAutomatically();
                return;
            }
            PauseAutoSync();
            if (!Busy) Error = null;
            Changed?.Invoke();
        }

        private static void OnTimer(object? sender, EventArgs e) => RefreshAutomatically();

        public static void RefreshAutomatically()
        {
            if (Timer.IsEnabled && !Busy) _ = Execute(ReadAgenda, SyncKind.Automatic);
        }

        private static void PauseAutoSync()
        {
            Timer.Stop();
            _refreshPending = false;
            if (Busy && _kind == SyncKind.Automatic) Cancel();
            GoogleSyncNotice.Reset();
        }

        private static void StopAutoSync()
        {
            _prerequisite?.Dispose();
            _prerequisite = null;
            PauseAutoSync();
        }

        public static void Cancel()
        {
            _cancelled = true;
            _uploadPending = false;
            _operation?.Cancel();
        }

        public static void Stop()
        {
            Timer.Tick -= OnTimer;
            _tray = null;
            StopAutoSync();
            ReleaseAccount();
        }

        private static void ReleaseAccount()
        {
            Cancel();
            _tasks?.Dispose(); _tasks = null;
            _calendar?.Dispose(); _calendar = null;
            _credential?.Flow.Dispose(); _credential = null;
        }

        public static void Disconnect()
        {
            if (Busy) return;
            if (PendingChanges != 0 || QueueError != null) throw new IOException("请先核对待同步的修改。");
            TodoStore.CancelUploads();
            GoogleAccount.Forget();
            StopAutoSync();
            ReleaseAccount();
            _data = new();
            _outbox = null;
            Error = null;
            Changed?.Invoke();
        }

        public static Task<bool> Connect() => Execute(ReadAgenda, SyncKind.Login);
        public static Task<bool> Refresh() => Execute(ReadAgenda, SyncKind.Manual);
        public static Task<bool> UploadLocal() => Execute(async ct =>
        {
            TodoStore.QueueLocal();
            await ReadAgenda(ct);
        }, SyncKind.UploadLocal);

        private static async Task<bool> Execute(Func<CancellationToken, Task> action, SyncKind kind = SyncKind.Change)
        {
            bool login = kind == SyncKind.Login;
            if (Busy || (!login && !GoogleAccount.Connected)) return false;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(login ? 180 : 30));
            _operation = timeout;
            _cancelled = false;
            _kind = kind;
            Error = null;
            try
            {
                Changed?.Invoke();
                // A fresh login may select a different account. Never carry its predecessor's queue across.
                if (login) TodoStore.CancelUploads();
                if (_credential == null)
                {
                    _credential = await GoogleAccount.AuthorizeAsync(login, timeout.Token);
                    var init = new BaseClientService.Initializer { HttpClientInitializer = _credential, ApplicationName = "WinBar" };
                    _tasks = new TasksService(init);
                    _calendar = new CalendarService(init);
                }
                if (_outbox == null) LoadAccount();
                if (_outbox == null || _outbox.Session != GoogleAccount.Session)
                    throw new IOException("当前登录与待办队列不符。");
                await action(timeout.Token);
                if (kind == SyncKind.Automatic) Config.Log("Google agenda synced");
                return true;
            }
            catch (Exception ex)
            {
                if (_cancelled) return false;
                Error = ex switch
                {
                    OperationCanceledException => "连接超时，请检查网络后重试。",
                    System.IO.IOException => "同步中断，请检查网络和本地数据目录后重试。",
                    Google.Apis.Auth.OAuth2.Responses.TokenResponseException => "授权已失效，请断开并重新登录。",
                    Google.GoogleApiException { HttpStatusCode: System.Net.HttpStatusCode.Forbidden } =>
                        "请检查两项 API 是否启用，以及账号的授权范围。",
                    Google.GoogleApiException { HttpStatusCode: System.Net.HttpStatusCode.PreconditionFailed } =>
                        "待办在其他设备上有更改，请重新同步后核对。",
                    Google.GoogleApiException { HttpStatusCode: System.Net.HttpStatusCode.NotFound } =>
                        "未找到任务或列表，请刷新。",
                    _ => "无法连接 Google，请检查网络后重试。"
                };
                Config.Log($"Google sync: {ex.GetType().Name} (0x{ex.HResult:X8})");
                return false;
            }
            finally
            {
                if (GoogleAccount.Connected && _outbox != null)
                    try { GoogleAccount.Write("cache", _data); }
                    catch (Exception ex) { Config.Log("Calendar cache: " + ex.GetType().Name); }
                if (login && GoogleAccount.Connected) ConfigureAutoSync();
                _operation = null;
                bool retry = _refreshPending && !_cancelled && (kind == SyncKind.Change || Error != null);
                bool upload = _uploadPending && !_cancelled;
                _uploadPending = false;
                _refreshPending = false;
                if (!retry && _prerequisite is { Ready: true } && kind is SyncKind.Manual or SyncKind.Automatic or SyncKind.UploadLocal)
                {
                    if (Error == null) GoogleSyncNotice.Reset();
                    else GoogleSyncNotice.Show(Error);
                }
                Changed?.Invoke();
                if (retry) RefreshAutomatically();
                else if (upload) _ = SendPending();
            }
        }

        private static async Task<List<TodoStore.Item>> ReadTasks(CancellationToken ct)
        {
            var tasks = new List<TodoStore.Item>();
            var list = _tasks!.Tasks.List(ListId);
            list.MaxResults = 100;
            list.ShowCompleted = true;
            list.ShowHidden = false;
            do
            {
                var page = await list.ExecuteAsync(ct);
                if (page.Items != null)
                    tasks.AddRange(page.Items.Where(t => !string.IsNullOrEmpty(t.Id) && t.Deleted != true).Select(FromGoogle));
                list.PageToken = page.NextPageToken;
            } while (!string.IsNullOrEmpty(list.PageToken));
            return tasks;
        }

        private static string Due(DateOnly day) =>
            day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "T00:00:00Z";

        private static async Task SyncTasks(CancellationToken ct)
        {
            var tasks = await ReadTasks(ct);
            // Hidden completed tasks are absent from the list. Verify missing IDs individually
            // before treating a deletion as acknowledged or flagging a missing edit target.
            var verified = Changes.Select(c => c.Id).ToArray();
            foreach (var id in verified)
            {
                if (tasks.Any(t => t.GoogleId == id)) continue;
                try
                {
                    var extra = await _tasks!.Tasks.Get(ListId, id).ExecuteAsync(ct);
                    if (extra.Id != id) throw new InvalidDataException("Google 返回了不匹配的任务。");
                    if (extra.Deleted != true) tasks.Add(FromGoogle(extra));
                }
                catch (Google.GoogleApiException ex) when (ex.HttpStatusCode is
                    System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Gone) { }
            }
            _data.Tasks = tasks;
            await _outbox!.Flush(tasks, ApplyChange, () => GoogleAccount.Write("cache", _data), ct, verified);
            await SyncPending(tasks, async (text, day, token) =>
            {
                var task = new CloudTask { Title = text, Due = day.HasValue ? Due(day.Value) : null };
                return FromGoogle(await _tasks!.Tasks.Insert(task, ListId).ExecuteAsync(token));
            }, () => GoogleAccount.Write("cache", _data), ct);
        }

        private static async Task<TodoStore.Item?> ApplyChange(TaskOutbox.Change change, TodoStore.Item remote, CancellationToken ct)
        {
            if (change.Desired == null)
            {
                var delete = _tasks!.Tasks.Delete(ListId, change.Id);
                if (remote.ETag != null)
                    delete.ModifyRequest = request => request.Headers.TryAddWithoutValidation("If-Match", remote.ETag);
                await delete.ExecuteAsync(ct);
                return null;
            }
            var next = change.Desired;
            var patch = new CloudTask
            {
                Title = next.Text == remote.Text ? null : next.Text,
                Status = next.Done == remote.Done ? null : next.Done ? "completed" : "needsAction",
                Due = next.Day != remote.Day && next.Day.HasValue ? Due(next.Day.Value) : null,
                ETag = remote.ETag
            };
            var update = _tasks!.Tasks.Patch(patch, ListId, change.Id);
            update.ETagAction = Google.Apis.ETagAction.IfMatch;
            return FromGoogle(await update.ExecuteAsync(ct));
        }

        internal static async Task SyncPending(List<TodoStore.Item> tasks,
            Func<string, DateOnly?, CancellationToken, Task<TodoStore.Item>> insert, Action saveCache, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var queued = TodoStore.Open.Where(i => i.Pending).ToArray();
            var states = new Dictionary<TodoStore.Item, TodoStore.Upload>();
            var links = new Dictionary<TodoStore.Item, TodoStore.Item>();
            // Resolve migration against the original remote snapshot before any inserts change it.
            foreach (var group in queued.GroupBy(i => (i.Text, i.Day)))
            {
                // Classify edited copies too. An earlier upload must not become their migration match.
                var migrating = group.Where(i => i.State == TodoStore.Upload.Migrate).ToArray();
                if (migrating.Length == 0) continue;
                var matches = tasks.Where(t => !t.Done && (t.Text, t.Day) == group.Key).Take(2).ToArray();
                if (matches.Length == 1 && group.Count() == 1 && !Pending(matches[0].GoogleId!)) links.Add(migrating[0], matches[0]);
                else foreach (var item in migrating)
                    states[item] = matches.Length == 0 ? TodoStore.Upload.New : TodoStore.Upload.Review;
            }
            TodoStore.SetStates(states, notify: false);
            foreach (var item in queued)
            {
                ct.ThrowIfCancellationRequested();
                if (item.Done || item.Editing || !TodoStore.Items.Contains(item)) continue;
                string text = item.Text;
                DateOnly? day = item.Day;
                if (!links.TryGetValue(item, out var remote))
                {
                    if (item.State != TodoStore.Upload.New) continue;
                    // A timeout or crash after dispatch cannot tell us whether Google accepted the insert.
                    // Persist uncertainty first so a retry cannot silently create or adopt a different task.
                    TodoStore.SetStates(new() { [item] = TodoStore.Upload.Review }, notify: false);
                    remote = await insert(text, day, ct);
                    if (string.IsNullOrEmpty(remote.GoogleId) || remote.Done || remote.Text != text || remote.Day != day ||
                        tasks.Any(i => i.GoogleId == remote.GoogleId))
                        throw new InvalidOperationException("Google Tasks 未确认待办内容。");
                    tasks.Add(remote);
                }
                if (item.Done || item.Text != text || item.Day != day) continue;
                saveCache();
                TodoReminder.Transfer(item, remote);
                if (!TodoStore.Remove(item)) throw new IOException("无法更新本地待办。");
            }
        }

        private static async Task ReadAgenda(CancellationToken ct)
        {
            await SyncTasks(ct);

            var start = DateTime.Today;
            var events = new List<Meeting>();
            var request = _calendar!.Events.List("primary");
            request.SingleEvents = true;
            request.OrderBy = EventsResource.ListRequest.OrderByEnum.StartTime;
            request.TimeMinDateTimeOffset = new DateTimeOffset(start);
            request.TimeMaxDateTimeOffset = new DateTimeOffset(start.AddDays(31));
            do
            {
                var page = await request.ExecuteAsync(ct);
                if (page.Items != null)
                    events.AddRange(page.Items.SelectMany(e => Occurrences(e, DateOnly.FromDateTime(start))));
                request.PageToken = page.NextPageToken;
            } while (!string.IsNullOrEmpty(request.PageToken));
            _data.Events = events;
            _data.EventsFrom = DateOnly.FromDateTime(start);
            _data.LastSync = DateTime.Now;
        }

        // Google task dates are calendar days even though the wire format looks like a UTC instant.
        internal static TodoStore.Item FromGoogle(CloudTask t) => new()
        {
            GoogleId = t.Id, ETag = t.ETag, Text = t.Title ?? "", Done = t.Status == "completed",
            Day = t.Due is { Length: >= 10 } && DateOnly.TryParseExact(t.Due[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var day) ? day : null,
            DoneAt = DateTimeOffset.TryParse(t.Completed, out var completed) ? completed.LocalDateTime : null
        };

        internal static IEnumerable<Meeting> Occurrences(CalendarEvent e, DateOnly today)
        {
            if (e.Status == "cancelled" || e.Start == null || e.End == null) yield break;
            DateOnly first, last;
            string? time = null, until = null;
            if (e.Start.DateTimeDateTimeOffset is { } instant && e.End.DateTimeDateTimeOffset is { } end)
            {
                first = DateOnly.FromDateTime(instant.LocalDateTime);
                last = DateOnly.FromDateTime((end > instant ? end.AddTicks(-1) : instant).LocalDateTime);
                time = instant.LocalDateTime.ToString("HH:mm");
                if (end.LocalDateTime.TimeOfDay > TimeSpan.Zero) until = "至 " + end.LocalDateTime.ToString("HH:mm");
            }
            else if (DateOnly.TryParse(e.Start.Date, CultureInfo.InvariantCulture, out first) &&
                     DateOnly.TryParse(e.End.Date, CultureInfo.InvariantCulture, out var exclusive))
                last = exclusive.AddDays(-1);
            else yield break;
            for (var day = first < today ? today : first; day <= last && day <= today.AddDays(30); day = day.AddDays(1))
                yield return new(day, e.Summary ?? "日程",
                    day == first || time == null ? time : day == last && until != null ? until : "跨天", e.HtmlLink);
        }

        // New tasks are already persisted locally. The first full refresh will drain the queue.
        public static Task<bool> SendPending()
        {
            if (_prerequisite is { Ready: false } || PendingChanges == 0 && !TodoStore.Open.Any(i => !i.Editing &&
                i.State is TodoStore.Upload.New or TodoStore.Upload.Migrate)) return Task.FromResult(false);
            if (Busy) { _uploadPending = true; return Task.FromResult(false); }
            return Execute(SyncTasks);
        }

        public static bool Update(TodoStore.Item item, string? title = null, bool? done = null, DateOnly? day = null, bool delete = false) =>
            item.CloudSession != null && item.CloudSession == _outbox?.Session &&
                SaveChange(queue => queue.Queue(item, title, done, day, delete));

        internal static bool Resolve(TaskOutbox.Change change, TodoStore.Item? rebase) =>
            !Busy && SaveChange(queue => queue.Resolve(change, rebase));

        private static bool SaveChange(Action<TaskOutbox> save)
        {
            if (_outbox == null || !GoogleAccount.Connected) return false;
            try { save(_outbox); }
            catch (Exception ex) { Config.Log("Todo queue: " + ex.GetType().Name); return false; }
            Changed?.Invoke();
            _ = SendPending();
            return true;
        }
    }
}
