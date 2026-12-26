using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using ManagedShell.AppBar;
using ManagedShell.Interop;

namespace WinBar
{
    internal sealed record ExplorerState(uint TaskbarMode, long[] HiddenTaskbars, long DesktopList, bool DesktopWasVisible)
    {
        private static readonly string[] TaskbarClasses = { "Shell_TrayWnd", "Shell_SecondaryTrayWnd" };

        public static ExplorerState Capture()
        {
            var taskbar = new ExplorerHelper();
            var list = DesktopIcons.FindDesktopListView();
            return new((uint)taskbar.GetTaskbarState(),
                TaskbarWindows().Where(w => !Native.IsWindowVisible(w)).Select(w => w.ToInt64()).ToArray(),
                list.ToInt64(), Native.IsWindowVisible(list));
        }

        public string Encode() => FormattableString.Invariant(
            $"{TaskbarMode};{DesktopList};{(DesktopWasVisible ? 1 : 0)};{string.Join(",", HiddenTaskbars.Select(h => h.ToString(CultureInfo.InvariantCulture)))}");

        public static ExplorerState Decode(string value)
        {
            var parts = value.Split(';');
            return new(uint.Parse(parts[0], CultureInfo.InvariantCulture),
                parts[3].Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Select(h => long.Parse(h, CultureInfo.InvariantCulture)).ToArray(),
                long.Parse(parts[1], CultureInfo.InvariantCulture), parts[2] == "1");
        }

        public void Restore(bool afterCrash)
        {
            var taskbar = new ExplorerHelper();
            taskbar.SetTaskbarState((NativeMethods.ABState)TaskbarMode);
            taskbar.SetTaskbarVisibility(64 /* SWP_SHOWWINDOW */);

            foreach (var window in TaskbarWindows())
            {
                if (HiddenTaskbars.Contains(window.ToInt64()))
                    Native.ShowWindowAsync(window, 0 /* SW_HIDE */);
            }

            // Regular exit only shows a list that WinBar hid. The watchdog has the original snapshot
            // and can also recover the replacement list if Explorer restarted during the session.
            if (!afterCrash) DesktopIcons.SetVisible(true);
            else
            {
                var list = DesktopIcons.FindDesktopListView();
                if (list != IntPtr.Zero && (list.ToInt64() != DesktopList || DesktopWasVisible) &&
                    DesktopIcons.ExplorerShowsIcons())
                    Native.ShowWindowAsync(list, 8 /* SW_SHOWNA */);
            }
        }

        private static IEnumerable<IntPtr> TaskbarWindows()
        {
            foreach (string windowClass in TaskbarClasses)
            {
                for (var window = Native.FindWindowEx(IntPtr.Zero, IntPtr.Zero, windowClass, null);
                     window != IntPtr.Zero;
                     window = Native.FindWindowEx(IntPtr.Zero, window, windowClass, null))
                    yield return window;
            }
        }
    }
}
