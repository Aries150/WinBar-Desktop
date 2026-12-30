using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinBar
{
    internal static class TodoStore
    {
        // New is a distinct user action even when another task has the same title and date.
        // Only an explicit local migration may link an existing remote task.
        internal enum Upload { Local, New, Migrate, Review }

        public sealed class Item
        {
            public Guid? LocalId { get; set; }
            public string Text { get; set; } = "";
            public bool Done { get; set; }
            public DateTime? DoneAt { get; set; }
            public DateOnly? Day { get; set; }
            public string? GoogleId { get; set; }
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            public string? ETag { get; set; }
            [JsonIgnore] public Guid? CloudSession { get; set; }
            public Item Copy() => (Item)MemberwiseClone();
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
            public Upload State { get; set; }
            [JsonIgnore] public bool Pending => State != Upload.Local;
            [JsonIgnore] public bool Editing { get; set; }

            // Older queues did not record whether an insert was already sent.
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            public int? PendingIndex { get => null; set { if (value.HasValue) State = Upload.Review; } }
        }

        private static readonly string FilePath = Path.Combine(Config.Dir, "todos.json");
        private static List<Item>? _items;
        private static bool _preserveOriginal;
        // null means the main file was absent, including a recovery from .bak.
        private static byte[]? _original;
        public static string? LoadError { get; private set; }
        public static bool Recovered { get; private set; }
        public static event Action? Changed;

        private static byte[]? Read(string path)
        {
            try { return File.ReadAllBytes(path); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        private static List<Item>? Parse(byte[]? raw)
        {
            if (raw == null) return null;
            ReadOnlySpan<byte> bytes = raw;
            if (bytes.StartsWith("\uFEFF"u8)) bytes = bytes[3..];
            var items = JsonSerializer.Deserialize<List<Item>>(bytes);
            if (items == null || items.Any(i => i == null || i.Text == null || !Enum.IsDefined(i.State)))
                throw new JsonException("Invalid to-do list.");
            return items;
        }

        private static List<Item>? Load()
        {
            if (_items != null || LoadError != null) return _items;
            _preserveOriginal = false;
            Recovered = false;
            try
            {
                _original = Read(FilePath);
                try { _items = Parse(_original); }
                catch (JsonException ex)
                {
                    Config.Log("Todos: " + ex.Message);
                    _preserveOriginal = true;
                }
                if (_items == null)
                {
                    // A locked file may be newer than the backup. Only fall back when absent or invalid.
                    _items = Parse(Read(FilePath + ".bak"));
                    Recovered = _items != null;
                    if (_items == null && _preserveOriginal) throw new JsonException("No readable backup.");
                    _items ??= new();
                    // The backup may predate a confirmed upload or an account change.
                    foreach (var item in _items.Where(i => i.Pending)) item.State = Upload.Review;
                }
            }
            catch (Exception ex)
            {
                Config.Log("Todos load: " + ex.Message);
                LoadError = "本地待办读取失败，已暂停写入。请检查 todos.json 和备份文件后重试。";
            }
            return _items;
        }

        internal static void RetryLoad()
        {
            if (LoadError == null) return;
            _items = null;
            LoadError = null;
            Load();
            Changed?.Invoke();
        }

        public static IReadOnlyList<Item> Items => Load() is { } items ? items : Array.Empty<Item>();
        public static IEnumerable<Item> Open => Items.Where(i => !i.Done);
        public static IEnumerable<Item> Finished => Items.Where(i => i.Done).OrderByDescending(i => i.DoneAt);

        public static bool Add(string text, DateOnly day, bool upload = false)
        {
            text = text.Trim();
            if (text.Length == 0 || Load() is not { } items) return false;
            var item = new Item { LocalId = Guid.NewGuid(), Text = text, Day = day, State = upload ? Upload.New : Upload.Local };
            return Save(new List<Item>(items) { item });
        }

        internal static void QueueLocal() =>
            SetStates(Open.Where(i => !i.Pending).ToDictionary(i => i, _ => Upload.Migrate));

        internal static void CancelUploads()
        {
            // Do not disconnect or log into another account while an unreadable queue could survive.
            if (Load() == null) throw new IOException(LoadError);
            SetStates(Items.Where(i => i.Pending).ToDictionary(i => i, _ => Upload.Local));
        }

        internal static void SetStates(Dictionary<Item, Upload> changes, bool notify = true)
        {
            if (changes.Count == 0) return;
            var previous = changes.Keys.ToDictionary(i => i, i => i.State);
            foreach (var pair in changes) pair.Key.State = pair.Value;
            if (Save(_items!, notify)) return;
            foreach (var pair in previous) pair.Key.State = pair.Value;
            throw new IOException("无法保存待办上传状态。");
        }

        internal static bool Reschedule(Item item, DateOnly day) => Edit(item, item.Text, day);

        internal static bool Rename(Item item, string text) => Edit(item, text.Trim(), item.Day);

        private static bool Edit(Item item, string text, DateOnly? day)
        {
            if (!Items.Contains(item) || text.Length == 0) return false;
            var previous = (item.Text, item.Day, item.State);
            item.Text = text;
            item.Day = day;
            if (item.State == Upload.Migrate) item.State = Upload.New;
            if (Save(_items!)) return true;
            (item.Text, item.Day, item.State) = previous;
            return false;
        }

        public static bool SetDone(Item item, bool done)
        {
            if (!Items.Contains(item)) return false;
            var previous = (item.Done, item.DoneAt, item.State);
            item.Done = done;
            item.DoneAt = done ? DateTime.Now : null;
            if (item.State == Upload.Migrate) item.State = Upload.New;
            if (Save(done ? _items! : Items.Where(i => i != item).Append(item).ToList())) return true;
            (item.Done, item.DoneAt, item.State) = previous;
            return false;
        }

        public static bool Remove(Item item) => Items.Contains(item) && Save(Items.Where(i => i != item).ToList());

        public static void ClearFinished()
        {
            if (Finished.Any() && !Save(Open.ToList()))
                System.Windows.MessageBox.Show("无法清除已完成的待办，请检查数据目录。", "WinBar");
        }

        public static bool Move(Item item, Item? before)
        {
            if (item == before) return true;
            var next = Items.ToList();
            if (!next.Remove(item)) return false;
            int at = before != null ? next.IndexOf(before) : -1;
            if (at < 0) next.Add(item); else next.Insert(at, item);
            return Save(next);
        }

        internal static void EnsureLocalIds()
        {
            var missing = Open.Where(i => i.Day.HasValue && i.LocalId == null).ToList();
            if (missing.Count == 0) return;
            foreach (var item in missing) item.LocalId = Guid.NewGuid();
            if (Save(_items!, notify: false)) return;
            foreach (var item in missing) item.LocalId = null;
            throw new IOException("无法保存待办标识。");
        }

        // Publish a changed list only after the atomic file replacement succeeds.
        private static bool Save(List<Item> next, bool notify = true)
        {
            if (_items == null) return false;
            string tmp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(Config.Dir);
                byte[] raw = JsonSerializer.SerializeToUtf8Bytes(next, new JsonSerializerOptions { WriteIndented = true });
                using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write))
                {
                    stream.Write(raw);
                    stream.Flush(flushToDisk: true);
                }
                var current = Read(FilePath);
                if ((current == null) != (_original == null) || !current.AsSpan().SequenceEqual(_original))
                {
                    // Stop both UI saves and background uploads until the user reloads.
                    LoadError = "本地待办已在外部更改，已暂停写入。请重新读取后再操作。";
                    _items = null;
                    if (Changed != null)
                        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => Changed?.Invoke());
                    throw new IOException(LoadError);
                }
                if (current != null)
                {
                    string backup = _preserveOriginal ? FilePath + ".corrupt." + Guid.NewGuid().ToString("N") : FilePath + ".bak";
                    File.Replace(tmp, FilePath, backup);
                }
                else File.Move(tmp, FilePath);
                _original = raw;
                _preserveOriginal = false;
            }
            catch (Exception ex)
            {
                Config.Log("Todos save: " + ex.Message);
                try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                return false;
            }
            _items = next;
            if (notify) Changed?.Invoke();
            return true;
        }
    }
}
