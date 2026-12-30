using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;
using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;

namespace WinBar
{
    /// <summary>
    /// A copy of what is in Windows' notification centre.
    /// <para>
    /// Only while the Windows listener grants access, the list comes from the notification platform's
    /// own database (wpndatabase.db), read only, as soon
    /// as the file changes: that takes a few milliseconds, where <see cref="UserNotificationListener"/>
    /// needs five seconds or more per read (and its change event needs package identity). The database is
    /// undocumented, so when it can't be read the listener takes over, polled as before.
    /// </para>
    /// <para>
    /// The listener still supplies what the database lacks, the apps' names and logos (read in the
    /// background, once per app), and removes notifications. Its ids are the database's.
    /// </para>
    /// </summary>
    internal static class NotificationFeed
    {
        internal sealed record Item(uint Id, string App, string? Aumid, string Title, string Body, DateTimeOffset Time, ImageSource? Icon,
            bool Reminder = false);

        internal enum State { Starting, Ready, Denied, Unavailable }

        public static IReadOnlyList<Item> Items { get; private set; } = Array.Empty<Item>();
        public static State Status { get; private set; } = State.Starting;
        /// <summary>Raised on the UI thread when <see cref="Items"/> or <see cref="Status"/> changes.</summary>
        private static event Action? Changed;

        internal sealed record Raw(uint Id, string Aumid, string Title, string Body, DateTimeOffset Time, bool Reminder = false);
        private sealed record AppLook(string Name, ImageSource? Icon);

        private static readonly string DbDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\Windows\Notifications");
        private static readonly string DbPath = Path.Combine(DbDir, "wpndatabase.db");

        private static readonly Dictionary<string, AppLook> _apps = new(StringComparer.OrdinalIgnoreCase);   // UI thread only
        private static List<Raw> _raw = new();
        private static UserNotificationListener? _listener;
        private static DispatcherTimer? _timer, _soon;
        private static FileSystemWatcher? _watch;
        private static bool _busy, _again, _apiBusy, _dbBroken, _asked, _authorized;
        private static volatile int _generation;
        private static DateTime _lastApi = DateTime.MinValue;

        internal static void RefreshView() => Changed?.Invoke();
        private static long _lastRead;
        public static void Subscribe(Action callback)
        {
            Changed -= callback;
            Changed += callback;
            if (_timer != null) return;
            // A safety net in case a change slips past the watcher; with the database it costs next to nothing.
            _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(3) };
            _timer.Tick += async (s, e) =>
            {
                // Recheck permission on every tick. Coalesce redundant DB reads only with a healthy watcher.
                if (_listener != null && !CheckAccess(_generation)) return;
                if (_watch?.EnableRaisingEvents == true && !_dbBroken && Status == State.Ready &&
                    Environment.TickCount64 - _lastRead < 15000) return;
                await Poll();
            };
            _timer.Start();
            _ = Poll();
        }

        public static void Unsubscribe(Action callback)
        {
            Changed -= callback;
            if (Changed != null) return;
            _timer?.Stop();
            _timer = null;
            _dbBroken = false;
            Reset(State.Starting);
        }

        private static void WatchDatabase()
        {
            if (_soon != null) return;
            // Changes come in bursts (the database, then its -wal file): read once they settle.
            var soon = _soon = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(120) };
            soon.Tick += async (s, e) => { soon.Stop(); if (soon == _soon) await Poll(); };
            try
            {
                var ui = Application.Current.Dispatcher;
                _watch = new FileSystemWatcher(DbDir, "wpndatabase.db*") { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size };
                _watch.Changed += (s, e) => ui.BeginInvoke(() => { if (soon == _soon) { soon.Stop(); soon.Start(); } });
                _watch.Error += (_, _) => ui.BeginInvoke(() =>
                {
                    if (_soon != soon) return;
                    StopWatching();
                    _ = Poll();
                });
                _watch.EnableRaisingEvents = true;
            }
            catch (Exception ex) { Config.Log("Notifications: can't watch the database: " + ex.Message); }
        }

        private static void StopWatching()
        {
            _soon?.Stop();
            _soon = null;
            _watch?.Dispose();
            _watch = null;
        }

        private static async Task Poll()
        {
            if (_timer == null) return;
            int generation = _generation;
            if (_busy)
            {
                if (_listener != null && CheckAccess(generation)) _again = true;
                return;
            }
            _busy = true;
            try
            {
                do
                {
                    _again = false;
                    if (_listener == null && !await GetListener(generation)) return;
                    if (!CheckAccess(generation)) return;

                    List<Raw>? raw = null;
                    if (!_dbBroken)
                    {
                        WatchDatabase();
                        var listener = _listener!;
                        try
                        {
                            raw = await Task.Run(() => ReadDatabase(generation, listener));
                            if (generation == _generation && raw != null) _lastRead = Environment.TickCount64;
                        }
                        catch (Exception ex)
                        {
                            if (generation != _generation) return;
                            _dbBroken = true;
                            StopWatching();
                            Config.Log("Notifications: database unreadable, using the listener: " + ex.Message);
                        }
                        if (!CheckAccess(generation)) return;
                    }
                    if (raw == null)
                    {
                        // Fallback: the listener alone, every few seconds at best.
                        if (_listener == null || DateTime.Now - _lastApi < TimeSpan.FromSeconds(2)) return;
                        await RefreshFromListener(publishList: true);
                        return;
                    }

                    ApplySnapshot(raw);
                    // An app not seen yet: ask the listener for its name and logo (once, in the background).
                    if (_listener != null && raw.Any(r => !_apps.ContainsKey(r.Aumid)) && DateTime.Now - _lastApi > TimeSpan.FromSeconds(10))
                        _ = RefreshFromListener(publishList: false);
                }
                while (_again && generation == _generation);
            }
            catch (Exception ex)
            {
                if (generation != _generation) return;
                Config.Log("Notifications: " + ex.Message);
                Reset(State.Unavailable);
            }
            finally { if (generation == _generation) _busy = false; }
        }

        private static async Task<bool> GetListener(int generation)
        {
            var listener = UserNotificationListener.Current;
            if (!_asked && listener.GetAccessStatus() == UserNotificationListenerAccessStatus.Unspecified)
            {
                _asked = true;
                var access = await listener.RequestAccessAsync();
                if (generation != _generation || !AcceptAccess(access)) return false;
            }
            _listener = listener;
            return true;
        }

        private static bool CheckAccess(int generation)
        {
            if (_generation != generation || _listener == null || _timer == null) return false;
            try { return AcceptAccess(_listener.GetAccessStatus()); }
            catch (Exception ex)
            {
                Config.Log("Notifications: listener: " + ex.Message);
                Reset(State.Unavailable);
                return false;
            }
        }

        internal static bool AcceptAccess(UserNotificationListenerAccessStatus access)
        {
            if (access == UserNotificationListenerAccessStatus.Allowed)
            {
                _authorized = true;
                return true;
            }
            Reset(State.Denied);
            return false;
        }

        // A toast can change title, body or timestamp without its id changing.
        internal static void ApplySnapshot(List<Raw> raw, bool looksChanged = false)
        {
            if (!_authorized) return;
            raw.Sort((a, b) => a.Id.CompareTo(b.Id));
            if (Status == State.Ready && !looksChanged && _raw.SequenceEqual(raw)) return;
            _raw = raw;
            Publish();
        }

        /// <summary>Items from <see cref="_raw"/>, with the apps' names and logos as far as known.</summary>
        private static void Publish()
        {
            Items = _raw
                .Select(r => _apps.TryGetValue(r.Aumid, out var look)
                    ? new Item(r.Id, look.Name, r.Aumid.Length > 0 ? r.Aumid : null, r.Title.Length > 0 ? r.Title : look.Name, r.Body, r.Time, look.Icon, r.Reminder)
                    : new Item(r.Id, GuessName(r.Aumid), r.Aumid.Length > 0 ? r.Aumid : null, r.Title.Length > 0 ? r.Title : GuessName(r.Aumid), r.Body, r.Time, null, r.Reminder))
                .OrderByDescending(i => i.Time)
                .ToList();
            Status = State.Ready;
            Changed?.Invoke();
        }

        private static void Reset(State s)
        {
            // Discard pending reads too, even if a replacement widget already has permission.
            _generation++;
            _authorized = _busy = _again = _apiBusy = false;
            StopWatching();
            _listener = null;
            _lastApi = DateTime.MinValue;
            _apps.Clear();
            Items = Array.Empty<Item>();
            _raw = new();
            if (Status == s) return;
            Status = s;
            Changed?.Invoke();
        }

        #region Database

        /// <summary>The toasts in the notification centre, from the platform's database (on a worker thread).</summary>
        private static List<Raw> ReadDatabase(int generation, UserNotificationListener listener)
        {
            var list = new List<Raw>();
            if (generation != _generation || listener.GetAccessStatus() != UserNotificationListenerAccessStatus.Allowed)
                return list;
            long now = DateTime.UtcNow.ToFileTimeUtc();
            using var con = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            con.Open();
            using var cmd = con.CreateCommand();
            cmd.CommandText = "SELECT n.Id, h.PrimaryId, n.Payload, n.ArrivalTime, n.ExpiryTime FROM Notification n JOIN NotificationHandler h ON h.RecordId = n.HandlerId WHERE n.Type = 'toast'";
            using var r = cmd.ExecuteReader();
            while (generation == _generation && r.Read())
            {
                long expiry = r.IsDBNull(4) ? 0 : r.GetInt64(4);
                if (expiry > 0 && expiry < now) continue;
                var (title, body, reminder) = ParsePayload(r.IsDBNull(2) ? Array.Empty<byte>() : (byte[])r.GetValue(2));
                list.Add(new Raw((uint)r.GetInt64(0), r.IsDBNull(1) ? "" : r.GetString(1), title, body,
                                 new DateTimeOffset(DateTime.FromFileTimeUtc(r.GetInt64(3))).ToLocalTime(), reminder));
            }
            return list;
        }

        /// <summary>The first text of the toast's first binding as the title, the rest as the body.</summary>
        internal static (string Title, string Body, bool Reminder) ParsePayload(byte[] payload)
        {
            try
            {
                var xml = new System.Xml.XmlDocument { XmlResolver = null };
                xml.LoadXml(System.Text.Encoding.UTF8.GetString(payload).TrimStart('﻿', '\0').TrimEnd('\0'));
                var binding = xml.SelectSingleNode("/toast/visual/binding");
                var texts = binding == null ? new List<string>()
                    : binding.SelectNodes("text")!.Cast<System.Xml.XmlNode>().Select(t => t.InnerText.Trim()).Where(t => t.Length > 0).ToList();
                string title = texts.Count > 0 ? texts[0] : "";
                string body = string.Join("  ", texts.Skip(1)).Replace("\r", " ").Replace("\n", " ");
                return (title, body, xml.DocumentElement?.GetAttribute("scenario") == "reminder");
            }
            catch { return ("", "", false); }
        }

        /// <summary>A readable name from the app id until Windows gives the real one.</summary>
        private static string GuessName(string aumid)
        {
            if (aumid.Length == 0) return "通知";
            int bang = aumid.LastIndexOf('!');
            if (bang > 0 && bang < aumid.Length - 1)
            {
                // Prefer the application ID, falling back to the package name for generic IDs.
                string app = aumid[(bang + 1)..];
                if (!app.Equals("App", StringComparison.OrdinalIgnoreCase)) return app;
                string pkg = aumid[..bang];
                int u = pkg.IndexOf('_');
                return (u > 0 ? pkg[..u] : pkg).Split('.').Last();
            }
            if (aumid.Contains('\\')) return Path.GetFileNameWithoutExtension(aumid);
            return aumid.Split('.').Last();
        }

        #endregion

        #region Listener

        /// <summary>
        /// One read through the listener (several seconds, on a worker thread): the names and logos of apps
        /// not seen yet, and the whole list too when the database can't be read.
        /// </summary>
        private static async Task RefreshFromListener(bool publishList)
        {
            if (_apiBusy || _listener is not { } listener) return;
            int generation = _generation;
            _apiBusy = true;
            try
            {
                var known = new HashSet<string>(_apps.Keys, StringComparer.OrdinalIgnoreCase);
                var (raws, looks) = await Task.Run(async () =>
                {
                    var raws = new List<Raw>();
                    var looks = new Dictionary<string, AppLook>(StringComparer.OrdinalIgnoreCase);
                    if (generation != _generation) return (raws, looks);
                    var list = await listener.GetNotificationsAsync(NotificationKinds.Toast);
                    foreach (var n in list)
                    {
                        if (generation != _generation) break;
                        string aumid = "";
                        try { aumid = n.AppInfo.AppUserModelId ?? ""; } catch { /* sender without app info */ }
                        if (!known.Contains(aumid) && !looks.ContainsKey(aumid)) looks[aumid] = await Look(n, aumid);
                        if (publishList)
                        {
                            try { raws.Add(Read(n, aumid)); }
                            catch (Exception ex) { Config.Log("Notifications: skipped one: " + ex.Message); }
                        }
                    }
                    return (raws, looks);
                });
                if (!CheckAccess(generation)) return;
                _lastApi = DateTime.Now;
                foreach (var (k, v) in looks) _apps[k] = v;
                if (publishList) ApplySnapshot(raws, looks.Count > 0);
                else if (looks.Count > 0) Publish();
            }
            catch (Exception ex)
            {
                if (!CheckAccess(generation)) return;
                Config.Log("Notifications: listener read: " + ex.Message);
                _lastApi = DateTime.Now;
                if (publishList) Reset(State.Unavailable);
            }
            finally { if (generation == _generation) _apiBusy = false; }
        }

        private static Raw Read(UserNotification n, string aumid)
        {
            var texts = new List<string>();
            try
            {
                var binding = n.Notification.Visual.GetBinding(KnownNotificationBindings.ToastGeneric);
                if (binding != null) texts.AddRange(binding.GetTextElements().Select(t => t.Text?.Trim() ?? "").Where(t => t.Length > 0));
            }
            catch { /* no visual */ }
            string title = texts.Count > 0 ? texts[0] : "";
            string body = string.Join("  ", texts.Skip(1)).Replace("\r", " ").Replace("\n", " ");
            return new Raw(n.Id, aumid, title, body, n.CreationTime);
        }

        private static async Task<AppLook> Look(UserNotification n, string aumid)
        {
            string name = "";
            try { name = n.AppInfo.DisplayInfo.DisplayName ?? ""; } catch { /* no app info */ }
            ImageSource? img = null;
            try
            {
                const int size = NotificationIcon.RequestPixels;
                var logo = n.AppInfo.DisplayInfo.GetLogo(new Windows.Foundation.Size(size, size));
                using var ras = await logo.OpenReadAsync();
                using var stream = ras.AsStream();
                img = NotificationIcon.Decode(stream);
            }
            catch { /* no logo */ }
            return new AppLook(name.Length > 0 ? name : GuessName(aumid), img);
        }

        #endregion

        /// <summary>Removes a notification from Windows' notification centre too.</summary>
        public static void Remove(Item item)
        {
            if (!CheckAccess(_generation) || !Items.Contains(item)) return;
            try { _listener!.RemoveNotification(item.Id); }
            catch (Exception ex) { Config.Log("Notifications: remove: " + ex.Message); Changed?.Invoke(); return; }
            _raw = _raw.Where(r => r.Id != item.Id).ToList();
            Items = Items.Where(i => i.Id != item.Id).ToList();
            Changed?.Invoke();
        }

        /// <summary>Empties Windows' notification centre.</summary>
        public static void ClearAll()
        {
            if (!CheckAccess(_generation)) return;
            try { _listener!.ClearNotifications(); }
            catch (Exception ex) { Config.Log("Notifications: clear: " + ex.Message); return; }
            _raw = new();
            Items = Array.Empty<Item>();
            Changed?.Invoke();
        }
    }
}
