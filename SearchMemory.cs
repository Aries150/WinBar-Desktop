using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace WinBar
{
    /// <summary>
    /// What was opened from the app library, how often, how lately, and with which search words, so the
    /// library can put those items first next time. Kept in data\search-memory.json: a path, a count, a
    /// time and the words for each item, a few hundred bytes each.
    /// </summary>
    internal static class SearchMemory
    {
        public sealed class Entry
        {
            public string Name { get; set; } = "";
            public int Count { get; set; }
            /// <summary>Last opened, Unix seconds.</summary>
            public long Last { get; set; }
            /// <summary>Search words (lower case) → times this item was opened after typing them.</summary>
            public Dictionary<string, int> Queries { get; set; } = new();
        }

        private const int MaxEntries = 2000, MaxQueriesPerEntry = 20;
        private const double HalfLifeDays = 30;            // an item unused for a month counts half
        private static readonly TimeSpan ForgetMissingAfter = TimeSpan.FromDays(30);

        private static readonly string FilePath = Path.Combine(Config.Dir, "search-memory.json");
        private static readonly object Gate = new();
        private static readonly object Writer = new();
        private static Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
        private static bool _saving, _dirty;

        /// <summary>Reads the file, then tidies it in the background (missing files, the size cap).</summary>
        public static void Load()
        {
            try
            {
                if (File.Exists(FilePath)
                    && JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(FilePath)) is { } loaded)
                {
                    // Legacy entries stored the entire query, including the drive and kind.
                    // Merge those keys with the plain-text key when opening the old file.
                    foreach (var e in loaded.Values)
                    {
                        var queries = new Dictionary<string, int>();
                        foreach (var (word, count) in e.Queries)
                        {
                            string key = Normalize(LaunchSearch.ParseQuery(word).Text);
                            if (key.Length != 0) queries[key] = queries.GetValueOrDefault(key) + count;
                        }
                        e.Queries = queries;
                    }
                    lock (Gate) _entries = new Dictionary<string, Entry>(loaded, StringComparer.OrdinalIgnoreCase);
                }
            }
            catch (Exception ex) { Config.Log("Search memory: " + ex.Message); }
            Task.Run(Cleanup);
        }

        public static string Normalize(string query) => query.Trim().ToLowerInvariant();

        /// <summary>Called when an item is opened from the app library; <paramref name="query"/> is what was typed, if anything.</summary>
        internal static bool Excluded(string path)
        {
            if (App.Config.PresentationPrivacy || App.Config.PauseSearchMemory) return true;
            foreach (var folder in App.Config.ExcludedHistoryFolders)
                if (Under(path, folder)) return true;
            return false;
        }

        internal static bool Under(string path, string folder)
        {
            var root = folder.TrimEnd('\\','/');
            return path.Equals(root, StringComparison.OrdinalIgnoreCase) || path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool Forget(Func<string, bool> match)
        {
            lock (Gate)
            {
                foreach (var path in _entries.Keys.Where(match).ToArray()) _entries.Remove(path);
                _dirty = true;
            }
            return WritePending();
        }

        internal static bool Known(string path)
        {
            lock (Gate) return _entries.ContainsKey(path);
        }

        public static void Record(string path, string name, string query)
        {
            if (Excluded(path)) return;
            lock (Gate)
            {
                if (!_entries.TryGetValue(path, out var e)) _entries[path] = e = new Entry();
                e.Name = name;
                e.Count++;
                e.Last = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                string q = Normalize(query);
                if (q.Length > 0)
                {
                    e.Queries[q] = e.Queries.GetValueOrDefault(q) + 1;
                    if (e.Queries.Count > MaxQueriesPerEntry)
                        e.Queries.Remove(e.Queries.MinBy(kv => kv.Value).Key);
                }
            }
            SaveSoon();
            // WinBar runs for days at a time: tidy up once a day, not only at start.
            if (DateTime.UtcNow - _lastCleanup > TimeSpan.FromDays(1)) Task.Run(Cleanup);
        }

        private static DateTime _lastCleanup;

        /// <summary>Writes pending changes now (the session is ending and the process may be ended at any time).</summary>
        public static void Flush() => WritePending();

        // A delayed write must not overtake an exit flush and put an older snapshot back.
        private static bool WritePending()
        {
            lock (Writer)
            {
                try
                {
                    string json;
                    lock (Gate)
                    {
                        if (!_dirty) return true;
                        json = JsonSerializer.Serialize(_entries);
                        _dirty = false;
                    }
                    Directory.CreateDirectory(Config.Dir);
                    string tmp = FilePath + ".tmp";
                    File.WriteAllText(tmp, json);
                    File.Move(tmp, FilePath, overwrite: true);
                    return true;
                }
                catch (Exception ex)
                {
                    lock (Gate) _dirty = true;
                    Config.Log("Search memory save: " + ex.Message);
                    return false;
                }
            }
        }

        private static double Decay(long last) =>
            Math.Pow(0.5, Math.Max(0, (DateTimeOffset.UtcNow.ToUnixTimeSeconds() - last) / 86400.0) / HalfLifeDays);

        /// <summary>How much this item is used at all (0 when never opened from the library).</summary>
        public static double Frecency(string path)
        {
            if (Excluded(path)) return 0;
            lock (Gate)
                return _entries.TryGetValue(path, out var e) ? e.Count * Decay(e.Last) : 0;
        }

        /// <summary>
        /// How strongly this item belongs to what is being typed: opened after typing exactly these words
        /// counts most, after typing something that starts with them ("pp" → "ppt") a third as much.
        /// </summary>
        private static double QueryScore(Entry e, string q)
        {
            double s = 0;
            foreach (var (word, n) in e.Queries)
                if (word == q) s += 3 * n;
                else if (word.StartsWith(q, StringComparison.Ordinal)) s += n;
            return s * Decay(e.Last);
        }

        /// <summary>Filter before taking the first page, without holding the index lock during file checks.</summary>
        public static List<(string Path, string Name)> ForQuery(string query, int max, Func<string, bool>? include = null)
        {
            string q = Normalize(query);
            if (q.Length == 0 || App.Config.PresentationPrivacy || App.Config.PauseSearchMemory) return new();
            List<(string Path, string Name)> ranked;
            lock (Gate)
                ranked = _entries
                    .Select(kv => (kv.Key, kv.Value.Name, Score: QueryScore(kv.Value, q)))
                    .Where(x => x.Score > 0)
                    .OrderByDescending(x => x.Score)
                    .Select(x => (x.Key, x.Name))
                    .ToList();
            return ranked.Where(x => !Excluded(x.Path) && (include == null || include(x.Path))).Take(max).ToList();
        }

        private static bool IsShellPath(string path) =>
            path.StartsWith("::") || path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase) || !Path.IsPathRooted(path);

        /// <summary>
        /// Drops items that are gone and unused for a month (a month, so files on an unplugged drive
        /// survive), then the least used ones beyond the cap.
        /// </summary>
        private static void Cleanup()
        {
            try
            {
                _lastCleanup = DateTime.UtcNow;
                List<KeyValuePair<string, Entry>> all;
                lock (Gate) all = _entries.ToList();
                long cutoff = DateTimeOffset.UtcNow.Add(-ForgetMissingAfter).ToUnixTimeSeconds();
                var drop = all.Where(kv => kv.Value.Last < cutoff && !IsShellPath(kv.Key)
                                           && !File.Exists(kv.Key) && !Directory.Exists(kv.Key))
                              .Select(kv => kv.Key).ToList();
                if (all.Count - drop.Count > MaxEntries)
                    drop.AddRange(all.Where(kv => !drop.Contains(kv.Key))
                                     .OrderBy(kv => kv.Value.Count * Decay(kv.Value.Last))
                                     .Take(all.Count - drop.Count - MaxEntries).Select(kv => kv.Key));
                if (drop.Count == 0) return;
                lock (Gate) foreach (var p in drop) _entries.Remove(p);
                Config.Log($"Search memory: forgot {drop.Count} old items");
                SaveSoon();
            }
            catch (Exception ex) { Config.Log("Search memory cleanup: " + ex.Message); }
        }

        /// <summary>Writes the file on a worker thread; bursts of changes end up in one write.</summary>
        private static void SaveSoon()
        {
            lock (Gate)
            {
                _dirty = true;
                if (_saving) return;
                _saving = true;
            }
            Task.Run(async () =>
            {
                await Task.Delay(500);
                while (true)
                {
                    bool ok = WritePending();
                    lock (Gate)
                    {
                        if (!ok || !_dirty) { _saving = false; return; }
                    }
                }
            });
        }
    }
}
