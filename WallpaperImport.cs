using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading.Tasks;

namespace WinBar;

internal sealed partial class VideoWallpaper
{
    private FileSystemWatcher? _watcher;
    private static int _selection;
    private static readonly ConcurrentDictionary<string,long> Imports = new(StringComparer.OrdinalIgnoreCase);
    internal static void CancelPendingSelection() => _selection++;

    internal static async Task Import(string[] files)
    {
        int request = ++_selection;
        string? last = null;
        foreach (string file in files)
        {
            if (!IsWallpaper(file)) continue;
            last = await Task.Run(() => ImportOne(file, Folder));
        }
        if (last != null && request == _selection && !App.Exiting) WallpaperRotation.Use(last);
    }

    internal static string ImportOne(string file, string folder)
    {
        Directory.CreateDirectory(folder);
        string target = Path.Combine(folder, Path.GetFileName(file));
        if (string.Equals(file, target, StringComparison.OrdinalIgnoreCase)) return file;
        string tmp = Path.Combine(folder, $".winbar-{Guid.NewGuid():N}.tmp");
        try
        {
            File.Copy(file, tmp, false);
            foreach (var pair in Imports) if (pair.Value < Environment.TickCount64) Imports.TryRemove(pair.Key, out _);
            for (int i = 2; ; i++)
            {
                if (!File.Exists(target) && !Directory.Exists(target))
                {
                    Imports[target] = Environment.TickCount64 + 10000;
                    try { File.Move(tmp, target); return target; }
                    catch (IOException) when (File.Exists(target)) { }
                }
                target = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(file)} ({i}){Path.GetExtension(file)}");
            }
        }
        finally { File.Delete(tmp); }
    }

    public void WatchFolder()
    {
        Directory.CreateDirectory(Folder);
        _watcher?.Dispose();
        _watcher = new FileSystemWatcher(Folder);
        void Added(object s, FileSystemEventArgs e)
        {
            if (!IsWallpaper(e.FullPath) || Imports.TryGetValue(e.FullPath, out long until) && until >= Environment.TickCount64) return;
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => SelectWhenReady(e.FullPath));
        }
        _watcher.Renamed += Added;
        _watcher.Created += Added;
        _watcher.EnableRaisingEvents = true;
    }

    private async void SelectWhenReady(string path)
    {
        if (!App.Config.WallpaperEnabled || App.Exiting) return;
        int request = ++_selection;
        await Task.Delay(500);
        for (int i = 0; i < 60 && request == _selection && !App.Exiting && App.Config.WallpaperEnabled; i++)
        {
            try
            {
                bool ready = await Task.Run(() =>
                {
                    using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
                    return file.Length != 0;
                });
                if (ready)
                {
                    if (request == _selection && !App.Exiting && App.Config.WallpaperEnabled) WallpaperRotation.Use(path);
                    return;
                }
            }
            catch (FileNotFoundException) { return; }
            catch (UnauthorizedAccessException) { return; }
            catch (IOException) { }
            await Task.Delay(1000);
        }
    }
}
