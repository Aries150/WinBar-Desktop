using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace WinBar;

internal static partial class LaunchSearch
{
    // Path cache ownership stays with the dispatcher. A watcher, rename, or manual refresh
    // invalidates the token before a late worker result can overwrite a newer answer.
    private static readonly Dictionary<string, long> Outstanding = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim ParallelChecks = new(3);
    private static long _request;
    private static bool _refreshQueued, _refreshDesktop;

    private static (bool File, bool Folder, long At) Probe(string path)
    {
        bool file = File.Exists(path);
        return (file, !file && Directory.Exists(path), Environment.TickCount64);
    }

    private static async void Recheck(string path, (bool File, bool Folder, long At) old, bool searchOnly = false)
    {
        if (Outstanding.ContainsKey(path)) return;
        long id = ++_request;
        Outstanding[path] = id;
        var ui = Dispatcher.CurrentDispatcher;
        try
        {
            await ParallelChecks.WaitAsync().ConfigureAwait(false);
            (bool File, bool Folder, long At) fresh;
            try { fresh = await Task.Run(() => Probe(path)).ConfigureAwait(false); }
            finally { ParallelChecks.Release(); }
            if (ui.HasShutdownStarted) return;
            await ui.InvokeAsync(() =>
            {
                if (!Outstanding.TryGetValue(path, out var current) || current != id) return;
                Outstanding.Remove(path);
                ExistsCache[path] = fresh;
                if (!searchOnly && fresh.File == old.File && fresh.Folder == old.Folder) return;
                _refreshDesktop |= !searchOnly;
                if (_refreshQueued) return;
                _refreshQueued = true;
                ui.BeginInvoke(DispatcherPriority.Background, () =>
                {
                    _refreshQueued = false;
                    if (App.Exiting) return;
                    Launchpad.PathsChanged();
                    if (_refreshDesktop) DesktopFences.Refresh();
                    _refreshDesktop = false;
                });
            });
        }
        catch (OperationCanceledException) when (ui.HasShutdownStarted) { }
    }

    internal static void Expire(string path)
    {
        if (ExistsCache.TryGetValue(path, out var hit)) ExistsCache[path] = (hit.File, hit.Folder, Environment.TickCount64 - ExistsTtlMs);
    }
}
