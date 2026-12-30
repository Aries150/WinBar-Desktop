using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace WinBar;

// Watch file-system notifications for temporary downloads, never the contents.
// A delete, timeout or disappearing progress bar is not a success signal.
internal sealed class DownloadActivity : IDisposable
{
    [Flags]
    internal enum Folder { General = 0, Chrome = 1, Edge = 2, Baidu = 4, IDM = 8 }
    private readonly record struct Change(LiveSource? Source, DateTimeOffset At, string? Final = null);
    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly Dictionary<string, Change> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, LiveActivity> _writing = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<LiveSource, LiveActivity> _finished = new();
    private readonly object _gate = new();
    private readonly string[] _extra;
    private int _refresh;
    private DateTimeOffset _next;
    private bool _disposed;
    internal int Watched => _watchers.Count;
    internal bool NeedsRead(DateTimeOffset now)
    {
        lock (_gate) return _pending.Count != 0 || _refresh != 0 || now >= _next || _writing.Count != 0 || _finished.Count != 0;
    }

    internal DownloadActivity(string[] extra) => _extra = extra;

    private static bool Expected(Exception e) => e is IOException or UnauthorizedAccessException or
        ArgumentException or NotSupportedException or JsonException or System.Security.SecurityException or System.ComponentModel.Win32Exception;

    internal static bool LocalFolder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") ||
            Path.GetPathRoot(path)?.Length >= Path.TrimEndingDirectorySeparator(path).Length) return false;
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(path)!);
            return (drive.DriveType is DriveType.Fixed or DriveType.Removable) && Directory.Exists(path) &&
                (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;
        }
        catch (Exception e) when (Expected(e)) { return false; }
    }

    // Only extract download.default_directory from the Default profile. No
    // history, cookies, credentials, URL lists or extension databases are opened.
    internal static string? BrowserFolder(string preferences)
    {
        try
        {
            using var input = new FileStream(preferences, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (input.Length is <= 0 or > 4194304) return null;
            var bytes = new byte[(int)input.Length];
            try
            {
                input.ReadExactly(bytes);
                var r = new Utf8JsonReader(bytes);
                if (!r.Read() || r.TokenType != JsonTokenType.StartObject) return null;
                while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
                {
                    bool download = r.ValueTextEquals("download"u8);
                    if (!r.Read()) return null;
                    if (!download) { r.Skip(); continue; }
                    if (r.TokenType != JsonTokenType.StartObject) return null;
                    while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
                    {
                        bool directory = r.ValueTextEquals("default_directory"u8);
                        if (!r.Read()) return null;
                        if (directory && r.TokenType == JsonTokenType.String) return r.GetString();
                        r.Skip();
                    }
                    break;
                }
            }
            finally { Array.Clear(bytes); }
        }
        catch (Exception ex) when (Expected(ex)) { }
        return null;
    }

    internal static Dictionary<string, Folder> Discover(IEnumerable<string> extra)
    {
        var folders = new Dictionary<string, Folder>(StringComparer.OrdinalIgnoreCase);
        void Add(string? path, Folder type)
        {
            if (!LocalFolder(path)) return;
            var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path!));
            folders[normalized] = folders.GetValueOrDefault(normalized) | type;
        }
        string known = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders");
            if (key?.GetValue("{374DE290-123F-4565-9164-39C4925E467B}") is string saved && LocalFolder(saved)) known = saved;
        }
        catch (Exception ex) when (Expected(ex)) { }
        Add(known, Folder.General);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (var (product, source) in new[] { (@"Google\Chrome", Folder.Chrome), (@"Microsoft\Edge", Folder.Edge) })
        {
            string? path = BrowserFolder(Path.Combine(local, product, @"User Data\Default\Preferences"));
            Add(LocalFolder(path) ? path : known, source);
        }
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\DownloadManager");
            if (key != null)
            {
                foreach (string name in new[] { "TempPath", "AppDataIDMFolder" })
                {
                    object? value = key.GetValue(name);
                    string? root = value is byte[] raw ? Encoding.Unicode.GetString(raw).TrimEnd('\0') : value as string;
                    if (!string.IsNullOrEmpty(root)) Add(Path.Combine(root, "DwnlData"), Folder.IDM);
                }
            }
        }
        catch (Exception ex) when (Expected(ex)) { }
        try
        {
            foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed))
                Add(Path.Combine(drive.Name, "BaiduNetdiskDownload"), Folder.Baidu);
        }
        catch (Exception ex) when (Expected(ex)) { }
        Add(Path.Combine(known, "BaiduNetdiskDownload"), Folder.Baidu);
        foreach (string path in extra.Take(8)) Add(path, Folder.General);
        return folders;
    }

    // The Unite client writes "<name>.baiduyun.p.downloading", including
    // outside its default folder. A plain .downloading is ambiguous elsewhere.
    private static readonly string[] BaiduSuffixes =
        [".baiduyun.p.downloading", ".baidunetdisk.p.downloading", ".baiduyun.downloading", ".baidunetdisk.downloading"];

    private static string? BaiduSuffix(string path, Folder folder)
    {
        const string generic = ".downloading";
        if (!path.EndsWith(generic, StringComparison.OrdinalIgnoreCase)) return null;
        foreach (string suffix in BaiduSuffixes)
            if (path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return suffix;
        return folder.HasFlag(Folder.Baidu) ? generic : null;
    }

    internal static LiveSource? Identify(string path, Folder folder)
    {
        bool Ends(string ext) => path.EndsWith(ext, StringComparison.OrdinalIgnoreCase);
        // DwnlData belongs to IDM even if a browser handed it a Chromium
        // temporary name. Segments must count as one IDM activity.
        if (folder.HasFlag(Folder.IDM))
            return Ends(".log") || Ends(".ini") || Ends(".cfg") || Ends(".txt") ? null : LiveSource.IDM;
        if (Ends(".crdownload"))
            return (folder & (Folder.Chrome | Folder.Edge)) switch
            {
                Folder.Chrome => LiveSource.Chrome,
                Folder.Edge => LiveSource.Edge,
                _ => LiveSource.Browser
            };
        if (BaiduSuffix(path, folder) != null) return LiveSource.Baidu;
        return null;
    }

    private void Queue(string path, Change change)
    {
        lock (_gate)
        {
            if (!_disposed && (_pending.Count < 512 || _pending.ContainsKey(path))) _pending[path] = change;
        }
    }

    internal void Notice(Folder folder, string path, WatcherChangeTypes change, DateTimeOffset now, string? oldPath = null)
    {
        var source = Identify(path, folder);
        if (oldPath != null && Identify(oldPath, folder) is { } old)
        {
            bool final = old != LiveSource.IDM && source == null &&
                !path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) && !path.EndsWith(".part", StringComparison.OrdinalIgnoreCase);
            // A cancelled download can be moved aside instead of being deleted.
            // Only confirm Baidu's transition back to the requested file name.
            if (final && old == LiveSource.Baidu && BaiduSuffix(oldPath, folder) is { } suffix)
                final = oldPath.AsSpan(0, oldPath.Length - suffix.Length).Equals(path, StringComparison.OrdinalIgnoreCase);
            Queue(oldPath, final ? new(old, now, path) : new(null, now));
        }
        if (source != null) Queue(path, new(change == WatcherChangeTypes.Deleted ? null : source, now));
    }

    private void Refresh(DateTimeOffset now)
    {
        _next = now.AddMinutes(10);
        WatchFolders(Discover(_extra));
    }

    // Reattach a configured download folder when its disk returns, without
    // watching the whole drive or waiting for the periodic directory refresh.
    internal void DrivesChanged(LiveActivity[] changes)
    {
        foreach (var change in changes)
        {
            if (change.DriveLetter is not { } drive) continue;
            string root = $@"{drive}:\";
            bool OnDrive(string path) => path.StartsWith(root, StringComparison.OrdinalIgnoreCase);
            if (_extra.Any(OnDrive) || _watchers.Any(w => OnDrive(w.Path))) Interlocked.Exchange(ref _refresh, 1);
            if (change.Phase != LivePhase.Disconnected) continue;
            foreach (var path in _writing.Keys.Where(OnDrive).ToArray()) _writing.Remove(path);
            lock (_gate)
                foreach (var path in _pending.Keys.Where(OnDrive).ToArray()) _pending.Remove(path);
        }
    }

    internal void WatchFolders(Dictionary<string, Folder> folders)
    {
        ClearWatchers();
        foreach (var (path, folder) in folders)
        {
            FileSystemWatcher? watcher = null;
            try
            {
                watcher = new FileSystemWatcher(path)
                {
                    // General download folders may be very large. Only dedicated
                    // Baidu/IDM roots include subfolders. No recursive startup scans.
                    IncludeSubdirectories = (folder & (Folder.IDM | Folder.Baidu)) != 0,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
                };
                void OnChange(object sender, FileSystemEventArgs e) => Notice(folder, e.FullPath, e.ChangeType, DateTimeOffset.UtcNow);
                watcher.Changed += OnChange;
                watcher.Created += OnChange;
                watcher.Deleted += OnChange;
                watcher.Renamed += (_, e) => Notice(folder, e.FullPath, e.ChangeType, DateTimeOffset.UtcNow, e.OldFullPath);
                watcher.Error += (_, _) => Interlocked.Exchange(ref _refresh, 1);
                watcher.EnableRaisingEvents = true;
                _watchers.Add(watcher);
            }
            catch (Exception ex) when (Expected(ex)) { watcher?.Dispose(); }
        }
    }

    internal LiveActivity[] Read(DateTimeOffset now, bool attach = true)
    {
        if (attach && (Interlocked.Exchange(ref _refresh, 0) != 0 || now >= _next)) Refresh(now);
        KeyValuePair<string, Change>[] changes;
        lock (_gate) { changes = _pending.ToArray(); _pending.Clear(); }
        foreach (var (path, change) in changes)
        {
            if (change.Source is not { } source) { _writing.Remove(path); continue; }
            if (change.Final is { } final)
            {
                _writing.Remove(path);
                if (File.Exists(final))
                    _finished[source] = new(source, LivePhase.Complete, change.At, Detail: "已生成下载文件");
                continue;
            }
            if (_writing.Count >= 256 && !_writing.ContainsKey(path)) continue;
            if (source == LiveSource.IDM && Directory.Exists(path)) continue;
            _writing[path] = new(source, LivePhase.Running, change.At, Detail: "检测到下载临时文件变化", FileSignal: true);
        }
        foreach (var old in _writing.Where(p => now - p.Value.Updated >= TimeSpan.FromSeconds(15)).ToArray()) _writing.Remove(old.Key);
        foreach (var old in _finished.Where(p => now - p.Value.Updated >= TimeSpan.FromSeconds(10)).ToArray()) _finished.Remove(old.Key);
        return _writing.Values.GroupBy(t => t.Source)
            .Select(g => g.MaxBy(t => t.Updated)! with { Count = g.Key == LiveSource.IDM ? 1 : g.Count() })
            .Concat(_finished.Values).ToArray();
    }

    private void ClearWatchers()
    {
        foreach (var w in _watchers) w.Dispose();
        _watchers.Clear();
    }

    public void Dispose()
    {
        lock (_gate) { _disposed = true; _pending.Clear(); }
        ClearWatchers();
    }
}
