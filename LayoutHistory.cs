using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace WinBar;

// Store layout only. Restores never call shell file operations, touch user data or overwrite unrelated settings.
internal sealed class LayoutHistory
{
    internal sealed record Snapshot(string Inbox, List<LaunchGroup> Groups, LaunchGroup Todo, LaunchGroup Notify);
    private readonly List<byte[]> _past = new();
    private readonly Stack<byte[]> _future = new();
    private byte[]? _current;
    private HashSet<string>? _paths;
    private bool _restoring;
    internal int Count => _past.Count;
    internal bool CanRedo => _future.Count > 0;
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private static byte[] Capture(Config cfg) => JsonSerializer.SerializeToUtf8Bytes(
        new Snapshot(cfg.LaunchInbox, cfg.LaunchGroups ?? new(), cfg.TodoPanel, cfg.NotifyPanel));

    internal void Observe(Config cfg)
    {
        if (cfg.LaunchGroups == null) return;
        var next = Capture(cfg);
        if (_current != null && _current.AsSpan().SequenceEqual(next)) return;
        var paths = cfg.LaunchGroups.SelectMany(g => g.Items).ToHashSet(Paths);
        if (!_restoring)
        {
            _future.Clear();
            // File operations invalidate the undo chain. Moving icons between panels does not.
            if (_current != null && _paths != null && _paths.SetEquals(paths))
            {
                _past.Add(_current);
                if (_past.Count > 20) _past.RemoveAt(0);
            }
            else _past.Clear();
        }
        _paths = paths;
        _current = next;
    }

    internal bool Undo(Config cfg, bool redo = false)
    {
        if (cfg.ReadOnlyReason != null || _current == null || (redo ? !CanRedo : Count == 0)) return false;
        var old = _current;
        var raw = redo ? _future.Peek() : _past[^1];
        _restoring = true;
        try
        {
            if (!TryApply(cfg, raw)) return false;
            if (redo) { _future.Pop(); _past.Add(old); }
            else { _past.RemoveAt(_past.Count - 1); _future.Push(old); }
            return true;
        }
        finally { _restoring = false; }
    }

    private static bool TryApply(Config cfg, byte[] raw)
    {
        // Preserve object identity: visible panels and in-progress drags still refer
        // to the old groups if a write fails. A later unrelated save must not commit it.
        var groups = cfg.LaunchGroups;
        var inbox = cfg.LaunchInbox;
        var todo = (cfg.TodoPanel.Box, cfg.TodoPanel.Collapsed, cfg.TodoPanel.HiddenOnDesktop);
        var notify = (cfg.NotifyPanel.Box, cfg.NotifyPanel.Collapsed, cfg.NotifyPanel.HiddenOnDesktop);
        bool saved = false;
        try
        {
            Apply(cfg, raw);
            cfg.Save();
            return saved = cfg.SaveError == null && cfg.ReadOnlyReason == null;
        }
        finally
        {
            if (!saved)
            {
                cfg.LaunchGroups = groups;
                cfg.LaunchInbox = inbox;
                (cfg.TodoPanel.Box, cfg.TodoPanel.Collapsed, cfg.TodoPanel.HiddenOnDesktop) = todo;
                (cfg.NotifyPanel.Box, cfg.NotifyPanel.Collapsed, cfg.NotifyPanel.HiddenOnDesktop) = notify;
            }
        }
    }

    private static void Apply(Config cfg, byte[] raw)
    {
        var layout = JsonSerializer.Deserialize<Snapshot>(raw) ?? throw new InvalidDataException();
        var source = new Config { LaunchInbox = layout.Inbox, LaunchGroups = layout.Groups ?? throw new InvalidDataException(),
            TodoPanel = layout.Todo ?? throw new InvalidDataException(), NotifyPanel = layout.Notify ?? throw new InvalidDataException() };
        source.NormalizeSettings();
        // Keep current references created since this snapshot; never resurrect a removed path.
        var current = (cfg.LaunchGroups ?? new()).SelectMany(g => g.Items).Distinct(Paths).ToList();
        var allowed = current.ToHashSet(Paths);
        foreach (var group in source.LaunchGroups!) group.Items.RemoveAll(p => !allowed.Contains(p));
        var restored = source.LaunchGroups.SelectMany(g => g.Items).ToHashSet(Paths);
        foreach (var path in current.Where(p => !restored.Contains(p))) LaunchGroupStore.Inbox(source).Items.Add(path);
        cfg.LaunchInbox = source.LaunchInbox;
        cfg.LaunchGroups = source.LaunchGroups;
        // Keep the existing widgets alive so an unfinished todo draft survives a layout edit.
        static void CopyPanel(LaunchGroup from, LaunchGroup to)
        {
            to.Box = from.Box;
            to.Collapsed = from.Collapsed;
            to.HiddenOnDesktop = from.HiddenOnDesktop;
        }
        CopyPanel(source.TodoPanel, cfg.TodoPanel);
        CopyPanel(source.NotifyPanel, cfg.NotifyPanel);
    }

    private static string Folder => Path.Combine(Config.Dir, "layouts");
    internal static string[] Snapshots() => Directory.Exists(Folder)
        ? Directory.GetFiles(Folder, "layout-*.json").OrderByDescending(f => f, StringComparer.Ordinal).ToArray() : [];
    internal static void SaveSnapshot(Config cfg)
    {
        if (cfg.LaunchGroups == null) throw new InvalidOperationException("分组尚未加载");
        Directory.CreateDirectory(Folder);
        var file = Path.Combine(Folder, $"layout-{DateTime.Now:yyyyMMdd-HHmmss-fff}.json");
        using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(Capture(cfg));
        stream.Flush(true);
    }

    internal static void RestoreSnapshot(Config cfg, string file)
    {
        if (cfg.ReadOnlyReason != null) throw new InvalidOperationException(cfg.ReadOnlyReason);
        if (!TryApply(cfg, File.ReadAllBytes(file))) throw new IOException(cfg.SaveError ?? cfg.ReadOnlyReason);
    }

    internal static void Organize(LaunchGroup group)
    {
        static int Kind(string path)
        {
            if (LaunchSearch.IsShellItem(path)) return 0;
            return Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".lnk" or ".url" or ".exe" => 1,
                ".doc" or ".docx" or ".ppt" or ".pptx" or ".pdf" or ".xls" or ".xlsx" or ".txt" or ".md" => 2,
                ".png" or ".jpg" or ".jpeg" or ".webp" or ".mp4" or ".mkv" => 3,
                ".zip" or ".rar" or ".7z" => 4, _ => 5
            };
        }
        group.Items = group.Items.OrderBy(Kind).ThenBy(Path.GetFileName, StringComparer.CurrentCultureIgnoreCase).ToList();
    }
}
