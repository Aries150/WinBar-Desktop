using System;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using ManagedShell.WindowsTray;

namespace WinBar
{
    // ManagedShell already receives tray registrations, including when an app starts minimized.
    // Limit process monitoring to the configured application and the current session.
    internal sealed class SyncPrerequisite(ObservableCollection<NotifyIcon> tray, string processName, Action changed) : IDisposable
    {
        internal static string? ProcessStem(string? fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName) || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || !fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return null;
            var stem = Path.GetFileNameWithoutExtension(fileName);
            return string.IsNullOrWhiteSpace(stem) || stem is "." or ".." ? null : stem;
        }

        private static readonly TimeSpan Delay = TimeSpan.FromSeconds(10);
        private readonly DispatcherTimer _delay = new();
        private Process? _process;
        private DateTime _readyAt;
        public bool Running => _process != null;
        public bool Ready { get; private set; }

        public void Start()
        {
            _delay.Tick += CheckReady;
            tray.CollectionChanged += OnTrayChanged;
            // Subscribe first, then check once for a client that started before WinBar.
            try
            {
                using var self = Process.GetCurrentProcess();
                foreach (var process in Process.GetProcessesByName(processName))
                {
                    try
                    {
                        if (process.SessionId == self.SessionId) Track(process);
                    }
                    catch (Exception ex) { Config.Log("Sync prerequisite process: " + ex.GetType().Name); }
                    finally { if (process != _process) process.Dispose(); }
                }
            }
            catch (Exception ex) { Config.Log("Sync prerequisite startup: " + ex.GetType().Name); }
        }

        private void OnTrayChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.NewItems == null) return;
            foreach (NotifyIcon icon in e.NewItems)
            {
                if (!string.IsNullOrEmpty(icon.Path) &&
                    !string.Equals(Path.GetFileName(icon.Path), processName + ".exe", StringComparison.OrdinalIgnoreCase)) continue;
                Native.GetWindowThreadProcessId(icon.HWnd, out uint pid);
                if (pid == 0 || pid == _process?.Id) continue;
                Process? process = null;
                try
                {
                    process = Process.GetProcessById((int)pid);
                    using var self = Process.GetCurrentProcess();
                    if (process.SessionId == self.SessionId &&
                        string.Equals(process.ProcessName, processName, StringComparison.OrdinalIgnoreCase)) Track(process);
                }
                catch (Exception ex) { Config.Log("Sync prerequisite tray: " + ex.GetType().Name); }
                finally { if (process != _process) process?.Dispose(); }
            }
        }

        private void Track(Process process)
        {
            if (_process is { HasExited: false }) return;
            var started = process.StartTime.ToUniversalTime();
            process.Exited += OnExit;
            process.EnableRaisingEvents = true;
            if (process.HasExited) return;
            Reset();
            _process = process;
            _readyAt = started + Delay;
            Config.Log($"Sync prerequisite detected, Google sync in {Math.Max(0, (_readyAt - DateTime.UtcNow).TotalSeconds):F1}s");
            CheckReady(null, EventArgs.Empty);
            if (!Ready) changed();
        }

        private void CheckReady(object? sender, EventArgs e)
        {
            _delay.Stop();
            if (_process is not { HasExited: false }) return;
            // Dispatcher timers can wake a few milliseconds early.
            var remaining = _readyAt - DateTime.UtcNow;
            if (remaining > TimeSpan.Zero)
            {
                _delay.Interval = TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds));
                _delay.Start();
                return;
            }
            Ready = true;
            changed();
        }

        private void OnExit(object? sender, EventArgs e) => _delay.Dispatcher.BeginInvoke(() =>
        {
            if (sender != _process) return;
            Reset();
            changed();
        });

        private void Reset()
        {
            _delay.Stop();
            Ready = false;
            if (_process == null) return;
            _process.Exited -= OnExit;
            _process.Dispose();
            _process = null;
        }

        public void Dispose()
        {
            tray.CollectionChanged -= OnTrayChanged;
            _delay.Tick -= CheckReady;
            Reset();
        }
    }
}
