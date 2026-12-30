using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Threading;

namespace WinBar;

// The UI owns lifetime and publication. All file operations, including discovery
// and setting up watchers, are serialized on a worker. Retiring a feed immediately
// prevents a late result from showing up after lock or a settings change.
internal sealed class ActivityFeed : IDisposable
{
    private CodexActivity? _codex;
    private DownloadActivity? _downloads;
    private DriveActivity? _drives;
    private FileOperationActivity? _operations;
    private PowerActivity? _power;
    private AccessoryActivity? _accessories;
    private TrainingInbox? _inbox;
    private TrainingInbox.Signal[] _signals = [];
    private readonly Dictionary<string, TrainingActivity> _training = new(StringComparer.OrdinalIgnoreCase);
    private string[] _folders = [];
    private bool _showDrives;
    private DateTimeOffset? _driveCheck;
    private readonly List<LiveActivity> _hardware = [];
    private LiveActivity[] _sessions = [], _files = [], _runs = [];
    private bool _busy, _retired;
    private DateTimeOffset _since;
    private readonly Func<DriveActivity.Disk[]>? _inventory;
    private Config? _pending;
    internal int ReaderStarts { get; private set; }
    internal long TrainingDrops => _training.Values.Sum(t => t.Dropped);
    internal long SessionBytes => _codex?.BytesRead ?? 0;

    internal ActivityFeed(Config config, DateTimeOffset now, Func<DriveActivity.Disk[]>? inventory = null)
    {
        _inventory = inventory;
        Configure(config, now);
    }

    // Never dispose or replace an observer underneath its worker. Multiple changes
    // during a read collapse to the last settings before the next publication.
    internal void Configure(Config config, DateTimeOffset now)
    {
        if (_retired) return;
        if (_busy) { _pending = config; return; }
        if (config.IslandCodex && _codex == null)
        { _since = now; _codex = new CodexActivity(now); ReaderStarts++; }
        if (!config.IslandCodex) { _codex?.Dispose(); _codex = null; _sessions = []; }
        if (!config.IslandDownloads || !_folders.SequenceEqual(config.DownloadFolders, StringComparer.OrdinalIgnoreCase))
        {
            _downloads?.Dispose();
            _downloads = null;
            _files = [];
            _folders = config.DownloadFolders.ToArray();
        }
        if (config.IslandDownloads && _downloads == null)
        { _downloads = new DownloadActivity(_folders); ReaderStarts++; }
        _operations = config.IslandFileOperations ? _operations ?? new FileOperationActivity() : null;
        _power = config.IslandPower ? _power ?? new PowerActivity() : null;
        if (config.IslandAccessories) _accessories ??= new AccessoryActivity();
        else { _accessories?.Dispose(); _accessories = null; }
        if (config.IslandTraining) _inbox ??= new TrainingInbox();
        else { _inbox?.Dispose(); _inbox = null; _signals = []; }
        var roots = config.IslandTraining ? config.TrainingRoots().ToArray() : [];
        foreach (var old in _training.Keys.Where(k => !roots.Contains(k, StringComparer.OrdinalIgnoreCase)).ToArray())
        {
            _training[old].Dispose();
            _training.Remove(old);
            _runs = _runs.Where(x => x.Location?.Root != old).ToArray();
        }
        foreach (string root in roots)
        {
            if (_training.TryGetValue(root, out var reader)) { reader.SetResume(config.ResumeTraining); continue; }
            _training[root] = new TrainingActivity(root, config.ResumeTraining);
            ReaderStarts++;
        }
        _showDrives = config.IslandDrives;
        if (_showDrives || (_downloads != null && _folders.Length != 0))
        {
            if (_drives == null) { _drives = new DriveActivity(_inventory); _driveCheck = now; }
        }
        else { _drives = null; _driveCheck = null; }
        _hardware.RemoveAll(x => x.Source switch
        {
            LiveSource.Drive => !_showDrives, LiveSource.Power => _power == null, _ => _accessories == null
        });
    }

    internal void DrivesChanged(DateTimeOffset now)
    {
        _accessories?.Changed();
        // Windows can report a single insertion several times while mounting.
        if (_drives != null && !_retired) _driveCheck ??= now.AddMilliseconds(250);
    }

    internal void PowerChanged() => _power?.Changed();

    private void ShowHardware(LiveActivity change)
    {
        _hardware.RemoveAll(x => x.Key == change.Key);
        _hardware.Add(change);
    }

    internal bool ApplySteps(LiveActivity[] items)
    {
        bool updated = TrainingInbox.ApplySteps(items, _signals);
        // A short poll may update the visible progress of an existing job.
        // Leave ordering, arrivals, completion and alerts to the full poll.
        for (int i = 0; i < items.Length; ++i)
        {
            var old = items[i];
            if (old is not { Source: LiveSource.Training, Phase: LivePhase.Running, ReportId: null, Location.Log: not null }) continue;
            foreach (var row in _runs)
            {
                if (row.Key != old.Key || row.Updated <= old.Updated || row.Progress == null ||
                    row.Phase != LivePhase.Running || row.Location?.Log != old.Location.Log) continue;
                items[i] = row;
                updated = true;
                break;
            }
        }
        return updated;
    }

    internal async Task RefreshAsync(DateTimeOffset now, bool stepsOnly = false)
    {
        if (_busy || _retired) return;
        bool codex = !stepsOnly && _codex?.NeedsRead(now) == true, files = !stepsOnly && _downloads?.NeedsRead(now) == true;
        bool drives = !stepsOnly && _driveCheck <= now;
        bool training = _training.Values.Any(t => stepsOnly ? t.TailDue(now) : t.NeedsRead(now));
        bool inbox = _inbox != null && (stepsOnly ? _signals.Length > 0 : _inbox.NeedsRead(now));
        if (!codex && !files && !drives && !training && !inbox) return;
        if (drives) _driveCheck = null;
        _busy = true;
        try
        {
            var results = await Task.Run(() =>
            {
                LiveActivity[] changes = drives ? _drives!.Read(now) : [];
                if (changes.Length > 0) _downloads?.DrivesChanged(changes);
                return (Sessions: codex ? _codex!.Read(now) : _sessions,
                    Signals: !inbox ? _signals : stepsOnly ? _inbox!.ReadSteps(_signals, now) : _inbox!.Read(now),
                    Runs: training ? _training.Values.SelectMany(t => t.Read(now)).ToArray() : _runs,
                    Files: _downloads != null && (files || changes.Length > 0) ? _downloads.Read(now) : _files, Changes: changes);
            });
            if (!_retired)
            {
                _signals = results.Signals;
                (_sessions, _files, _runs) = (results.Sessions, results.Files, results.Runs);
                if (_showDrives)
                    foreach (var change in results.Changes) ShowHardware(change);
            }
        }
        finally
        {
            _busy = false;
            if (_retired) Release();
            else if (_pending is { } config) { _pending = null; Configure(config, DateTimeOffset.UtcNow); }
        }
    }

    internal LiveActivity? DriveResult(LiveActivity item, bool launched, DateTimeOffset now)
    {
        if (_retired || ActivityTarget.DrivePath(item) == null || !_hardware.Contains(item)) return null;
        var result = item with
        {
            Updated = now, Phase = launched ? LivePhase.Connected : LivePhase.Error,
            Indicator = launched ? "已发送" : "打开失败",
            Detail = launched ? "已发送至 OneCommander" : "请检查磁盘连接和 OneCommander"
        };
        ShowHardware(result);
        return result;
    }

    internal LiveActivity[] Collect(DateTimeOffset now, IEnumerable<LiveActivity> windows, bool allowHardware = true,
        bool holdDrives = false)
    {
        var live = windows.ToList();
        if (_operations != null)
        {
            var fromShell = live.FirstOrDefault(x => x.Source == LiveSource.Explorer);
            if (fromShell != null) _operations.Update(fromShell, IntPtr.Zero, now);
            else if (_operations.Read(now) is { } operation) live.Add(operation);
        }
        if (_power?.Read(now) is { } power) ShowHardware(power);
        if (_accessories != null)
            foreach (var change in _accessories.Poll(now))
                if (change.Updated == now || _hardware.Any(x => x.Key == change.Key)) ShowHardware(change);
        if (!allowHardware) _hardware.Clear();
        if (_hardware.Count > 0)
        {
            _hardware.RemoveAll(x => now - x.Updated >= TimeSpan.FromSeconds(6) &&
                !(holdDrives && x.Indicator == null && ActivityTarget.DrivePath(x) != null));
            live.AddRange(_hardware);
        }
        foreach (var file in _files)
        {
            // When the shell identifies an active browser, avoid a second generic
            // row for the same .crdownload file in a shared folder.
            if (file.Source == LiveSource.Browser && !file.Ended &&
                live.Any(w => w.Source is LiveSource.Chrome or LiveSource.Edge && !w.Ended)) continue;
            if (!file.Ended && live.Any(x => x.Source == file.Source && x.Ended && x.Updated >= file.Updated)) continue;
            live.Add(file);
        }
        foreach (var run in _runs)
            if (TrainingActivity.Current(run, now) is { } current) live.Add(current);
        TrainingInbox.Merge(live, _signals);
        foreach (var session in _sessions)
        {
            var age = now - session.Updated;
            if (age >= TimeSpan.FromHours(6)) continue;
            live.Add(session.Phase == LivePhase.Running && age >= TimeSpan.FromMinutes(10) ? session with { Phase = LivePhase.Stale } : session);
        }
        if (_codex != null && _sessions.Length != 0 && NotificationFeed.Status == NotificationFeed.State.Ready)
            IslandAlerts.AddReminders(live, NotificationFeed.Items, now, _since);
        return LiveActivity.Combine(live, now);
    }

    private void Release() { _codex?.Dispose(); _downloads?.Dispose(); _inbox?.Dispose(); foreach (var t in _training.Values) t.Dispose(); }
    public void Dispose()
    {
        _retired = true;
        _accessories?.Dispose();
        if (!_busy) Release();
    }
}

public partial class TopBar
{
    private readonly DispatcherTimer _islandClock = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
    private readonly ActivityCapsule _floatingIsland = new()
    {
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed
    };
    private LiveActivity[] _activities = [];
    internal ActivityJournal Journal { get; } = new();
    private readonly IslandAlerts _alerts = new(DateTimeOffset.UtcNow);
    private ActivityFeed? _feed;
    internal string FeedStats => _feed == null ? "未运行" :
        $"累计启动 {_feed.ReaderStarts} 次读取器 · 会话读取 {_feed.SessionBytes / 1048576.0:F1} MiB · 训练队列溢出 {_feed.TrainingDrops} 次";
    private long _pulseUntil;
    private (LiveSource Source, string? Thread) _pulseKey;
    private DateTimeOffset? _lastPowerSweep;
    private bool _waitingForFeed;
    private long _nextFullPoll;
    private string? _lastProbe;

    private void InitIsland(Window strip)
    {
        // The actual top strip is already shown by App.OnStartup. Its normal
        // device notifications need no extra hidden window or polling service.
        var source = PresentationSource.FromVisual(strip) as HwndSource;
        source?.AddHook(IslandDeviceChange);
        strip.Content = _floatingIsland;
        _islandClock.Tick += (_, _) => PollIsland(_islandClock.Interval < TimeSpan.FromSeconds(1) &&
            Environment.TickCount64 < _nextFullPoll);
        _autoHide.StateChanged += UpdateIslandVisibility;
        Hotkeys.StateChanged += UpdateIslandVisibility;
        IsVisibleChanged += (_, _) => UpdateIslandVisibility();
        IslandButton.RevealChanged += ResizeIsland;
        IslandPopup.CustomPopupPlacementCallback = (popup, target, _) =>
            [new CustomPopupPlacement(new Point((target.Width - popup.Width) / 2, target.Height + 10), PopupPrimaryAxis.Horizontal)];
        _floatingIsland.Click += (_, _) =>
        {
            if (_activities.Length == 0 || DetailsPrivate || _autoHide.Suppressed) return;
            _autoHide.Reveal(animate: false);
            UpdateLayout();
            OpenIsland();
        };
        foreach (var capsule in new[] { IslandButton, _floatingIsland })
        {
            capsule.PreviewMouseWheel += (_, e) =>
            {
                if (_activities.Length < 2 || DetailsPrivate) return;
                Journal.Cycle(_activities, e.Delta < 0 ? 1 : -1, DateTimeOffset.UtcNow);
                e.Handled = true;
                UpdateIslandVisibility();
            };
            capsule.PreviewMouseRightButtonUp += (_, e) =>
            {
                if (DetailsPrivate) return;
                e.Handled = true;
                CloseAllPopups();
                SettingsWindow.ShowTasks("全部");
            };
        }
        IslandButton.Click += (_, _) => OpenIsland();
        IslandDetails.ActivateSource += ActivateIslandSource;
        Closed += (_, _) =>
        {
            if (source is { IsDisposed: false }) source.RemoveHook(IslandDeviceChange);
            _islandClock.Stop();
            Journal.Clear();
            Hotkeys.StateChanged -= UpdateIslandVisibility;
            _feed?.Dispose();
            _feed = null;
            strip.Content = null;
        };
    }

    // While the capsule is opening, gradually make room for the difference
    // between the two tool groups. Hand back to WPF's shared columns once
    // fully open so battery/IME changes still leave the island centered.
    private void ResizeIsland(double progress)
    {
        string? group = progress == 1 ? "Wing" : null;
        if (LeftWing.SharedSizeGroup != group) LeftWing.SharedSizeGroup = RightWing.SharedSizeGroup = group;
        double difference = group == null ? RightTools.DesiredSize.Width - LeftTools.DesiredSize.Width : 0;
        IslandButton.Margin = new Thickness((7 + Math.Max(0, difference)) * progress, 0,
            (7 + Math.Max(0, -difference)) * progress, 0);
    }

    private IntPtr IslandDeviceChange(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // WM_DEVICECHANGE / DBT_DEVICEARRIVAL or DBT_DEVICEREMOVECOMPLETE.
        // No need to dereference a broadcast pointer or handle eject requests.
        if (msg == 0x0219 && (wParam == 0x8000 || wParam == 0x8004))
            _feed?.DrivesChanged(DateTimeOffset.UtcNow);
        // PBT_APMPOWERSTATUSCHANGE or a resume from sleep.
        if (msg == 0x0218 && (wParam == 0x000A || wParam == 0x0012)) _feed?.PowerChanged();
        return IntPtr.Zero;
    }

    internal void ConfigureIsland()
    {
        var cfg = App.Config;
        bool enabled = !App.Exiting && !App.SafeMode && !DetailsPrivate && cfg.LiveIsland &&
            (cfg.IslandDownloads || cfg.IslandCodex || cfg.IslandDrives || cfg.IslandFileOperations ||
             cfg.IslandPower || cfg.IslandAccessories || cfg.IslandTraining);
        SideBar.Instance?.RefreshTransferSettings();
        if (enabled && _feed != null)
        {
            _feed.Configure(cfg, DateTimeOffset.UtcNow);
            _activities = _activities.Where(x => ActivityJournal.Enabled(x, cfg)).ToArray();
            Journal.Filter(cfg);
            UpdateIslandVisibility();
            PollIsland();
            return;
        }
        Journal.Clear();
        _islandClock.Stop();
        _feed?.Dispose();
        _feed = null;
        _activities = [];
        _alerts.Reset(DateTimeOffset.UtcNow);
        _pulseUntil = 0;
        IslandPopup.IsOpen = false;
        IslandButton.SetShown(false, false);
        _floatingIsland.SetShown(false, false);
        IslandDetails.Render([], DateTimeOffset.UtcNow, _ => false);
        UpdateIslandVisibility();
        if (!enabled) return;
        _feed = new ActivityFeed(cfg, DateTimeOffset.UtcNow);
        _islandClock.Start();
        PollIsland();
    }

    private async void PollIsland(bool stepsOnly = false)
    {
        if (_waitingForFeed || _feed is not { } feed || DetailsPrivate || App.Exiting) return;
        _waitingForFeed = true;
        try
        {
            using var sample = RuntimeStats.Island.Start();
            if (!stepsOnly) _nextFullPoll = Environment.TickCount64 + 1000;
            await feed.RefreshAsync(DateTimeOffset.UtcNow, stepsOnly);
            if (_feed != feed || DetailsPrivate || App.Exiting) return;
            if (stepsOnly)
            {
                if (feed.ApplySteps(_activities)) UpdateIslandVisibility();
                return;
            }
            var now = DateTimeOffset.UtcNow;
            var items = feed.Collect(now, SideBar.Instance?.TransferActivities(now) ?? [],
                !TodoReminder.Quiet && !_autoHide.Suppressed && Hotkeys.PausedFor == null,
                IslandPopup.IsOpen || IslandButton.IsMouseOver || _floatingIsland.IsMouseOver);
            if (items.Length == 0 && _activities.Length == 0) return;
            Journal.Update(items);
            if (!TodoReminder.Quiet && !_autoHide.Suppressed && Hotkeys.PausedFor == null &&
                IslandAlerts.Started(items, _activities, now) is { } began && !Journal.Muted(began))
            {
                _pulseKey = began.Key;
                _pulseUntil = Environment.TickCount64 + 3500;
            }
            _activities = items;
            UpdateIslandVisibility();
        }
        catch (Exception ex) { Config.Log("Live activities: " + ex.GetType().Name); }
        finally { _waitingForFeed = false; }
    }

    private async void ActivateIslandSource(LiveActivity item)
    {
        if (DetailsPrivate || App.Exiting || !_activities.Contains(item)) return;
        if (item.Source != LiveSource.Drive) { CloseAllPopups(); ActivityTarget.Open(item); return; }
        if (_feed == null || ActivityTarget.DrivePath(item) == null) return;
        var feed = _feed;
        bool sent = await Task.Run(() => ActivityTarget.OpenDrive(item));
        if (_feed != feed || DetailsPrivate || App.Exiting) return;
        if (feed.DriveResult(item, sent, DateTimeOffset.UtcNow) is not { } result) return;
        _activities = _activities.Select(x => x.Key == item.Key ? result : x).ToArray();
        if (sent) IslandPopup.IsOpen = false;
        UpdateIslandVisibility();
    }

    private void OpenIsland()
    {
        if (_activities is [var only] && ActivityTarget.DrivePath(only) != null)
        {
            ActivateIslandSource(only);
            return;
        }
        bool open = !WasOpen(IslandPopup);
        CloseAllPopups();
        if (!open || _activities.Length == 0 || DetailsPrivate) return;
        IslandDetails.Render(_activities, DateTimeOffset.UtcNow, ActivityTarget.CanOpen);
        IslandPopup.IsOpen = true;
    }

    private void SetProgressRate(int milliseconds)
    {
        var interval = TimeSpan.FromMilliseconds(milliseconds);
        if (_islandClock.Interval != interval) _islandClock.Interval = interval;
    }

    internal void UpdateIslandVisibility()
    {
        bool allowed = !DetailsPrivate && !_autoHide.Suppressed && Hotkeys.PausedFor == null && !App.Exiting;
        bool active = _activities.Length > 0 && allowed;
        if (!active || !IsVisible) IslandPopup.IsOpen = false;
        if (TodoReminder.Quiet || !active) _pulseUntil = 0;
        var now = DateTimeOffset.UtcNow;
        var attention = _alerts.Next(_activities, now, active && !TodoReminder.Quiet, Journal.Muted);
        bool starting = Environment.TickCount64 < _pulseUntil;
        if (starting) attention ??= IslandAlerts.StartingActivity(_activities, _pulseKey);
        bool floating = active && !_autoHide.Revealed && !IsVisible && !TodoReminder.Quiet &&
            (attention != null || App.Config.KeepIslandVisible || starting);
        // Only a normal activity change can animate out. Privacy, full screen,
        // switching surfaces and disabling the feature clear contents immediately.
        _floatingIsland.SetShown(floating, allowed && !TodoReminder.Quiet && !IsVisible && !_autoHide.Revealed);
        IslandButton.SetShown(active, allowed && IsVisible);
        if (!active)
        {
            SetProgressRate(1000);
            IslandDetails.Render([], now, _ => false);
            return;
        }
        bool animate = true;
        if ((floating || IsVisible) && attention is { Source: LiveSource.Power, Phase: LivePhase.Connected })
        {
            animate = _lastPowerSweep != attention.Updated;
            _lastPowerSweep = attention.Updated;
        }
        var preferred = Journal.Preferred(_activities, now);
        if (floating) _floatingIsland.Render(_activities, now, attention, animate, preferred);
        if (IsVisible) IslandButton.Render(_activities, now, attention, animate, preferred);
        var main = attention ?? preferred ?? _activities[0];
        int interval = 1000;
        void Consider(LiveActivity item)
        {
            if (item.Phase != LivePhase.Running || now - item.Updated > TimeSpan.FromSeconds(4)) return;
            if (item.ExpectsSteps) interval = 250;
            else if (item.Progress.HasValue && item.Location?.Log != null) interval = Math.Min(interval, 500);
        }
        if (floating || IsVisible)
        {
            Consider(main);
            if (IslandPopup.IsOpen)
                foreach (var item in _activities) Consider(item);
        }
        SetProgressRate(interval);
        // Explicit synthetic integration test only. Do not log titles, paths,
        // metric values, program arguments or other activities.
        if (_activities.FirstOrDefault(x => x.TrainingProbe) is { } probe)
        {
            string stamp = $"{probe.Phase} {probe.Indicator} first={_activities[0] == probe} visible={floating || IsVisible} " +
                $"shown={main == probe} loss={probe.Detail?.Contains("损失") == true}";
            if (probe.Progress is { } steps)
            {
                var button = floating ? _floatingIsland : IslandButton;
                stamp += $" step={steps.Done}/{steps.Total} pct={steps.Percent} meter={button.MeterVisible && button.MeterTarget == steps && probe == main}";
            }
            if (_lastProbe != stamp) { Config.Log("Training probe " + stamp); _lastProbe = stamp; }
        }
        else _lastProbe = null;
        if (IslandPopup.IsOpen) IslandDetails.Render(_activities, now, ActivityTarget.CanOpen);
    }
}
