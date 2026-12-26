using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace WinBar
{
    // Per-run signals. A process exit code alone cannot tell whether Explorer was restored.
    internal sealed class ShellWatchdog : IDisposable
    {
        private readonly EventWaitHandle _ready, _pulse, _clean;
        private Process? _watcher;
        private int _misses;
        private const string RestoreName = "WinBar.RestoreDesktop";
        private const int MissLimit = 7; // at least 30 seconds with no UI dispatch
        private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(5);

        internal ShellWatchdog(Guid id, bool create)
        {
            EventWaitHandle Signal(string kind, EventResetMode mode)
            {
                string name = $"WinBar.Watch.{id:N}.{kind}";
                return create ? new EventWaitHandle(false, mode, name) : EventWaitHandle.OpenExisting(name);
            }
            _ready = Signal("ready", EventResetMode.ManualReset);
            _pulse = Signal("pulse", EventResetMode.AutoReset);
            _clean = Signal("clean", EventResetMode.ManualReset);
        }

        internal static ProcessStartInfo Self()
        {
            var start = new ProcessStartInfo(Environment.ProcessPath ?? throw new InvalidOperationException())
                { UseShellExecute = false };
            if (System.IO.Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(typeof(App).Assembly.Location);
            return start;
        }

        internal static ShellWatchdog Start(ExplorerState state, Action onLost)
        {
            var id = Guid.NewGuid();
            var guard = new ShellWatchdog(id, create: true);
            try
            {
                var start = Self();
                start.ArgumentList.Add("--watch");
                start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
                start.ArgumentList.Add(state.Encode());
                start.ArgumentList.Add(id.ToString("N"));
                var watcher = guard._watcher = Process.Start(start) ?? throw new InvalidOperationException();
                watcher.Exited += (_, _) => onLost();
                watcher.EnableRaisingEvents = true;
                if (!guard.WaitReady(TimeSpan.FromSeconds(10)) || watcher.HasExited)
                    throw new InvalidOperationException("The desktop watchdog did not start.");
                return guard;
            }
            catch
            {
                guard.MarkClean();
                guard.Dispose();
                throw;
            }
        }

        internal bool WaitReady(TimeSpan timeout) => _ready.WaitOne(timeout);
        internal void Ready() => _ready.Set();
        internal void Pulse() => _pulse.Set();
        internal void MarkClean() => _clean.Set();
        internal bool Clean => _clean.WaitOne(0);

        internal bool Unresponsive()
        {
            // Count consecutive checks, not elapsed wall time. Sleep/resume cannot
            // turn one delayed check into a spurious desktop recovery.
            _misses = _pulse.WaitOne(0) ? 0 : _misses + 1;
            return _misses >= MissLimit && !Clean;
        }

        internal enum Reason { Exited, Frozen, Requested }

        // Independent of the main dispatcher. A request can still reach the guard
        // while Settings and the rest of the WinBar UI are unresponsive.
        internal static bool RequestRestore()
        {
            if (!EventWaitHandle.TryOpenExisting(RestoreName, out var signal)) return false;
            using (signal) return signal.Set();
        }

        internal async Task<Reason> WaitForExitOrHang(Process process)
        {
            using var restore = new EventWaitHandle(false, EventResetMode.AutoReset, RestoreName);
            Task exit = process.WaitForExitAsync();
            Ready();
            while (await Task.WhenAny(exit, Task.Delay(CheckInterval)) != exit)
            {
                if (restore.WaitOne(0)) return Reason.Requested;
                if (Unresponsive() && !process.HasExited) return Reason.Frozen;
            }
            await exit;
            return restore.WaitOne(0) ? Reason.Requested : Reason.Exited;
        }

        public void Dispose()
        {
            _watcher?.Dispose();
            _ready.Dispose();
            _pulse.Dispose();
            _clean.Dispose();
        }
    }
}
