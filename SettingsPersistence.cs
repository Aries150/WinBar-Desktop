using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Collections.Generic;

namespace WinBar;

internal partial class Config
{
    private static readonly JsonSerializerOptions Format = new() { WriteIndented = true };
    private byte[]? _original;
    private bool _tracked;
    internal string? ReadOnlyReason { get; private set; }
    internal string? SaveError { get; private set; }
    internal bool BackupAvailable { get; private set; }

    private static byte[]? Read(string path)
    {
        for (int i = 0; ; i++)
            try { return File.ReadAllBytes(path); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
            catch (IOException) when (i < 2) { Thread.Sleep(40 << i); }
    }

    private static Config Parse(byte[] bytes)
    {
        ReadOnlySpan<byte> data = bytes;
        if (data.StartsWith("\uFEFF"u8)) data = data[3..];
        return JsonSerializer.Deserialize<Config>(data) ?? throw new JsonException();
    }

    public static Config Load()
    {
        string? error = null;
        foreach (var path in new[] { FilePath, FilePath + ".bak" })
        {
            try
            {
                byte[]? raw = Read(path);
                if (raw == null) continue;
                var loaded = Parse(raw);
                bool repaired = loaded.NormalizeSettings();
                if (path != FilePath)
                {
                    loaded.ReadOnlyReason = "主配置缺失或不可读，正在使用只读备份。";
                    loaded.BackupAvailable = true;
                    return loaded;
                }
                loaded._original = raw;
                loaded._tracked = true;
                loaded.Layout.Observe(loaded);
                if (repaired)
                {
                    try
                    {
                        File.Copy(FilePath, Path.Combine(Dir, $"config.before-repair.{Guid.NewGuid():N}.json"));
                        loaded.Save();
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        loaded.ReadOnlyReason = "修复前备份失败，已暂停保存。";
                        Log("Config repair: " + ex.GetType().Name);
                    }
                }
                return loaded;
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                error = "配置暂时不可读，已暂停保存。";
                Log($"Settings load ({Path.GetFileName(path)}): {ex.GetType().Name}");
            }
        }
        var cfg = new Config { _tracked = true, ReadOnlyReason = error };
        string pinDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");
        try { if (Directory.Exists(pinDir)) cfg.Pinned = Directory.GetFiles(pinDir, "*.lnk").OrderBy(File.GetCreationTime).ToList(); }
        catch (Exception ex) { Log("Pin import: " + ex.GetType().Name); }
        return cfg;
    }

    internal bool NormalizeSettings()
    {
        bool changed = LaunchGroupStore.Normalize(this);
        List<string> Clean(List<string>? list)
        {
            var result = (list ?? new()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            changed |= result.Count != list?.Count;
            return result;
        }
        ExcludedHistoryFolders = Clean(ExcludedHistoryFolders);
        DownloadFolders = Clean(DownloadFolders);
        MoreTrainingFolders = Clean(MoreTrainingFolders);
        Pinned = Clean(Pinned);
        KeepVisible = Clean(KeepVisible);
        SeenTaskbarPins = Clean(SeenTaskbarPins);
        GameProcesses = Clean(GameProcesses);
        NonGameProcesses = Clean(NonGameProcesses);
        changed |= ItemNames == null || WallpaperSpeeds == null || DisconnectAudioOnLogin == null || TodoPanel == null || NotifyPanel == null;
        DisconnectAudioOnLogin ??= new();
        TodoPanel ??= new() { Name = "待办" };
        NotifyPanel ??= new() { Name = "通知" };
        var aliases = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key,value) in ItemNames ?? new()) if (!string.IsNullOrWhiteSpace(value)) aliases[key] = value;
        ItemNames = aliases;
        FolderCommands = (FolderCommands ?? new()).Where(kv => !string.IsNullOrWhiteSpace(kv.Key) &&
            kv.Key.Length <= 30 && !string.IsNullOrWhiteSpace(kv.Value) && QuickActions.NavigationPath(kv.Value) != null)
            .Take(32).ToDictionary(kv => kv.Key, kv => kv.Value);
        var speeds = new Dictionary<string,double>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key,value) in WallpaperSpeeds ?? new()) if (value > 0 && value <= 16) speeds[key] = value;
        WallpaperSpeeds = speeds;
        if (string.IsNullOrWhiteSpace(LaunchInbox) || LaunchInbox == "全部应用") { LaunchInbox = "桌面"; changed = true; }
        var names = new HashSet<string> { "全部应用", "\u0001todo", "\u0001notify" };
        foreach (var group in LaunchGroups ?? new())
        {
            string name = string.IsNullOrWhiteSpace(group.Name) ? "分组" : group.Name;
            string unique = name;
            for (int i = 2; !names.Add(unique); i++) unique = $"{name} ({i})";
            if (unique != group.Name) { group.Name = unique; changed = true; }
        }
        foreach (var g in (LaunchGroups ?? new()).Append(TodoPanel).Append(NotifyPanel))
            if (g.Box is { } b && (b.Length != 4 || b.Any(n => !double.IsFinite(n) || Math.Abs(n) > 100000) || b[2] <= 0 || b[3] <= 0))
            { g.Box = null; changed = true; }
        return changed;
    }

    // An explicit recovery always preserves the displaced bytes. Never promote a stale
    // in-memory copy: startup may already have seeded groups or imported shortcuts.
    internal bool RestoreBackup()
    {
        if (!BackupAvailable) return false;
        try
        {
            var raw = Read(FilePath + ".bak") ?? throw new IOException();
            Parse(raw).NormalizeSettings();
            var current = Read(FilePath);
            if (current != null)
            {
                try { Parse(current); return false; }
                catch (JsonException) { }
            }
            Replace(raw, current, Path.Combine(Dir, $"config.corrupt.{Guid.NewGuid():N}.json"));
            return true;
        }
        catch (Exception ex) { Log("Config recovery: " + ex.GetType().Name); return false; }
    }

    private static void Replace(byte[] raw, byte[]? old, string backup)
    {
        string temp = Path.Combine(Dir, $"config.{Guid.NewGuid():N}.tmp");
        try
        {
            Directory.CreateDirectory(Dir);
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
            {
                stream.Write(raw);
                stream.Flush(flushToDisk: true);
            }
            if (old != null) File.Replace(temp, FilePath, backup);
            else File.Move(temp, FilePath);
        }
        finally { try { File.Delete(temp); } catch (Exception e) { Log("Config temp: " + e.GetType().Name); } }
    }

    public void Save()
    {
        if (ReadOnlyReason != null) return;
        try
        {
            var raw = JsonSerializer.SerializeToUtf8Bytes(this, Format);
            var old = Read(FilePath);
            if (_tracked && ((old == null) != (_original == null) || !old.AsSpan().SequenceEqual(_original)))
            {
                ReadOnlyReason = "配置已在外部修改。请重启后重新读取。";
                throw new IOException(ReadOnlyReason);
            }
            if (old == null || !raw.AsSpan().SequenceEqual(old))
                Replace(raw, old, FilePath + ".bak");
            _tracked = true;
            _original = raw;
            Layout.Observe(this);
            SaveError = null;
        }
        catch (Exception ex)
        {
            Log("Settings save: " + ex.Message);
            bool first = SaveError == null;
            SaveError = ex.Message;
            if (first && ReferenceEquals(this, App.Config) && !App.Exiting)
                System.Windows.MessageBox.Show("设置未保存，详见设置 → 诊断。\n" + ex.Message, "WinBar");
        }
    }
}
