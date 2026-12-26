using System;
using System.Runtime.InteropServices;

namespace WinBar
{
    /// <summary>Temporarily hides the Explorer view. Never move or rearrange the user's icons.</summary>
    internal static class DesktopIcons
    {
        private delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc p, IntPtr l);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? cls, string? title);
        internal static IntPtr FindDesktopListView()
        {
            IntPtr result = IntPtr.Zero;
            EnumWindows((h, l) =>
            {
                var view = FindWindowEx(h, IntPtr.Zero, "SHELLDLL_DefView", null);
                if (view == IntPtr.Zero) return true;
                result = FindWindowEx(view, IntPtr.Zero, "SysListView32", null);
                return result == IntPtr.Zero;
            }, IntPtr.Zero);
            return result;
        }

        private static IntPtr _hiddenByWinBar;

        internal static bool ExplorerShowsIcons()
        {
            const string keyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(keyPath);
            return key?.GetValue("HideIcons") is not int hidden || hidden == 0;
        }

        /// <summary>Temporarily hides Explorer's icon list without changing its saved preference.</summary>
        public static void SetVisible(bool visible)
        {
            var list = FindDesktopListView();
            if (list == IntPtr.Zero) return;
            if (_hiddenByWinBar != list) _hiddenByWinBar = IntPtr.Zero;
            if (visible)
            {
                if (_hiddenByWinBar == list && ExplorerShowsIcons())
                    Native.ShowWindowAsync(list, 8 /* SW_SHOWNA */);
                _hiddenByWinBar = IntPtr.Zero;
            }
            else if (Native.IsWindowVisible(list) && Native.ShowWindowAsync(list, 0 /* SW_HIDE */))
                _hiddenByWinBar = list;
        }

        public static void Enforce()
        {
            if (!App.SafeMode && (DesktopFences.Ready || (!App.Config.DesktopFences && App.Config.HideDesktopIcons))) SetVisible(false);
        }
    }
}
