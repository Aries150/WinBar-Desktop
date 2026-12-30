using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows.Threading;
using ManagedShell.WindowsTasks;

namespace WinBar;

public partial class SideBar
{
    private readonly Dictionary<ApplicationWindow, LiveSource> _observed = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<ApplicationWindow, LiveActivity> _transfers = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<LiveSource, LiveActivity> _recent = new();
    private readonly HashSet<ApplicationWindow> _changedWindows = new(ReferenceEqualityComparer.Instance);
    private bool ObserveTransfers => !App.SafeMode && !Private && App.Config.LiveIsland &&
        (App.Config.IslandDownloads || App.Config.IslandFileOperations);

    private static bool Enabled(LiveSource source) =>
        source == LiveSource.Explorer ? App.Config.IslandFileOperations : App.Config.IslandDownloads;

    // Resolve the dialog class only while refreshing the shell's window list,
    // not for every progress tick. Never match an ordinary Explorer folder.
    private static LiveSource? TransferSource(ApplicationWindow window)
    {
        var source = LiveActivity.Identify(window.WinFileName, Native.ClassOf(window.Handle));
        return source is { } value && Enabled(value) ? value : null;
    }

    private static bool HasTransferTitle(LiveSource source) =>
        source is LiveSource.IDM or LiveSource.Baidu or LiveSource.Explorer;

    internal void RefreshTransferSettings()
    {
        TrackTransfers(_entries.SelectMany(e => e.Windows));
        foreach (var source in _recent.Keys.Where(s => !ObserveTransfers || !Enabled(s)).ToArray()) _recent.Remove(source);
    }

    private void TrackTransfers(IEnumerable<ApplicationWindow> windows)
    {
        var seen = new HashSet<ApplicationWindow>(ReferenceEqualityComparer.Instance);
        if (ObserveTransfers)
        {
            foreach (var w in windows)
            {
                if (TransferSource(w) is not { } source || source == LiveSource.Codex) continue;
                seen.Add(w);
                if (!_observed.TryAdd(w, source)) continue;
                w.PropertyChanged += TransferChanged;
                _changedWindows.Add(w);
            }
        }
        foreach (var w in _observed.Keys.Where(k => !seen.Contains(k)).ToArray())
        {
            w.PropertyChanged -= TransferChanged;
            _observed.Remove(w);
            _transfers.Remove(w);
            _changedWindows.Remove(w);
        }
    }

    private void TransferChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not ApplicationWindow window ||
            e.PropertyName is not ("ProgressState" or "ProgressValue" or "Title")) return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => TransferChanged(sender, e), DispatcherPriority.Background);
            return;
        }
        if (!ObserveTransfers || !_observed.TryGetValue(window, out var source)) return;
        bool readTitle = HasTransferTitle(source);
        if (e.PropertyName == "Title" && !readTitle) return;
        // A final 100% report is often cleared in the same message loop, before
        // our next tick. Retain that edge only, coalescing all ordinary updates.
        int flags = (int)window.ProgressState, value = window.ProgressValue;
        if ((e.PropertyName == "Title" ? window.Title?.Contains("100", StringComparison.Ordinal) == true :
                flags == 2 && value == 100) &&
            LiveActivity.FromWindow(source, flags, value, readTitle ? window.Title : null, DateTimeOffset.UtcNow)
                is { Phase: LivePhase.Complete } completion)
        {
            if (!_recent.TryGetValue(source, out var last) || last.Phase != LivePhase.Complete)
                _recent[source] = completion;
        }
        _changedWindows.Add(window);
    }

    internal IEnumerable<LiveActivity> TransferActivities(DateTimeOffset now)
    {
        if (!ObserveTransfers) return [];
        foreach (var window in _changedWindows.ToArray())
        {
            _changedWindows.Remove(window);
            if (!_observed.TryGetValue(window, out var source)) continue;
            string? title = HasTransferTitle(source) ? window.Title : null;
            var activity = LiveActivity.FromWindow(source, (int)window.ProgressState, window.ProgressValue, title, now);
            if (activity == null) { _transfers.Remove(window); continue; }
            _transfers.TryGetValue(window, out var previous);
            if (previous != null && previous.Phase == activity.Phase && previous.Percent == activity.Percent &&
                previous.Detail == activity.Detail) continue;
            _transfers[window] = activity;
            if (activity.Ended) _recent[source] = activity;
            else _recent.Remove(source);
        }
        foreach (var old in _recent.Where(p => now - p.Value.Updated >= TimeSpan.FromSeconds(10)).ToArray()) _recent.Remove(old.Key);
        return _transfers.Values.Where(x => !x.Ended).Concat(_recent.Values);
    }

    private ApplicationWindow? ActivityWindow(LiveSource source)
    {
        if (source == LiveSource.Explorer)
            return _observed.FirstOrDefault(pair => pair.Value == source && Native.IsWindowVisible(pair.Key.Handle) &&
                TransferSource(pair.Key) == source).Key;
        var windows = _entries.SelectMany(e => e.Windows).Where(w => Native.IsWindowVisible(w.Handle));
        return windows.FirstOrDefault(w => LiveActivity.Identify(w.WinFileName) == source ||
            (source == LiveSource.Codex && w.AppUserModelID?.StartsWith("OpenAI.Codex_", StringComparison.OrdinalIgnoreCase) == true));
    }

    internal bool CanSwitchTo(LiveSource source) => !Private && (ActivityWindow(source) != null ||
        source == LiveSource.Explorer && FileOperationActivity.Find() != IntPtr.Zero);

    internal void SwitchToActivity(LiveSource source)
    {
        if (Private) return;
        if (ActivityWindow(source) is { } w) BringToFront(w);
        else if (source == LiveSource.Explorer && FileOperationActivity.Find() is var handle && handle != IntPtr.Zero)
            Native.ForceForeground(handle);
    }
}
