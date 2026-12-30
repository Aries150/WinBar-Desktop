using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;

namespace WinBar
{
    /// <summary>
    /// A tap of the Windows key (pressed and released with nothing else in between) while a game or a
    /// full-screen app is in front shows the dock and the top bar instead of the Start menu, so the game
    /// keeps the focus and a volume can be changed without leaving it. Outside games the key works as
    /// always, and combinations (Win+Shift+S, Win+D…) are never touched.
    /// <para>
    /// The Start menu is kept shut the way AutoHotkey does it: just before the key's release reaches
    /// Windows, an unassigned key (VK 0xE8) is pressed and released, so Windows sees "Win + another key"
    /// and opens nothing. A low-level hook doesn't see keys meant for programs running as administrator,
    /// so in an elevated game the key keeps opening the Start menu.
    /// </para>
    /// </summary>
    internal static class WinKeyPeek
    {
        private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public UIntPtr extra; }

        [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr module, uint thread);
        [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);

        private static readonly HookProc Proc = Callback;   // kept alive for as long as the hook is set
        private static IntPtr _hook;
        private static bool _winDown, _other;

        /// <summary>Asked on the hook thread at the Win key's release: is a game (or a full-screen app) in front? Must only read fields.</summary>
        public static Func<bool>? InGame;
        public static event Action? Tapped;
        internal static event Action? VolumePressed;
        internal static bool IsVolumeKey(uint vk) => vk is 0xAD or 0xAE or 0xAF;

        // One bit for the optional cat, never a key code or a queue. The dispatcher
        // consumes it on the existing edge tick. The hook never waits for a frame.
        private static int _typing = -1; // disabled / ready / pending
        internal static void WatchTyping(bool enabled) => Interlocked.Exchange(ref _typing, enabled ? 0 : -1);
        internal static void SignalTyping() => Interlocked.CompareExchange(ref _typing, 1, 0);
        internal static bool TakeTypingTap() => Interlocked.CompareExchange(ref _typing, 0, 1) == 1;

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }
        [DllImport("user32.dll")] private static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);
        [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint thread, uint msg, IntPtr w, IntPtr l);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        private static uint _threadId;

        /// <summary>
        /// The hook lives on a thread of its own: every key press in the system waits for it, so it must
        /// never queue behind WinBar's UI work (a game would feel that as input lag).
        /// </summary>
        public static void Start()
        {
            if (_threadId != 0) return;
            var t = new System.Threading.Thread(() =>
            {
                _threadId = GetCurrentThreadId();
                using (var me = Process.GetCurrentProcess())
                    _hook = SetWindowsHookEx(13 /*WH_KEYBOARD_LL*/, Proc, GetModuleHandle(me.MainModule?.ModuleName), 0);
                if (_hook == IntPtr.Zero) { Config.Log("Win key hook failed: " + Marshal.GetLastWin32Error()); return; }
                while (GetMessage(out _, IntPtr.Zero, 0, 0) > 0) { }
                UnhookWindowsHookEx(_hook);
                _hook = IntPtr.Zero;
            }) { IsBackground = true, Name = "WinKeyHook" };
            t.Start();
        }

        public static void Stop()
        {
            if (_threadId != 0) PostThreadMessage(_threadId, 0x12 /*WM_QUIT*/, IntPtr.Zero, IntPtr.Zero);
            _threadId = 0;
        }

        // Runs on the hook thread for every key press in the system: kept to a few comparisons.
        private static IntPtr Callback(int code, IntPtr wParam, IntPtr lParam)
        {
            if (code >= 0)
            {
                var k = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                bool injected = (k.flags & 0x10) != 0;
                int msg = wParam.ToInt32();
                bool down = msg is 0x100 or 0x104, up = msg is 0x101 or 0x105;
                bool win = k.vkCode is 0x5B or 0x5C;
                // A key at 0 or 100 may not cause a Core Audio notification.
                // Leave the key to Windows and never wait for the UI here.
                if (down && IsVolumeKey(k.vkCode) && VolumePressed is { } volume)
                    Application.Current?.Dispatcher.BeginInvoke(volume);
                if (!injected)
                {
                    if (down && Volatile.Read(ref _typing) == 0) SignalTyping();
                    if (win && down) { if (!_winDown) { _winDown = true; _other = false; } }
                    else if (down) { if (_winDown) _other = true; }
                    else if (win && up && _winDown)
                    {
                        _winDown = false;
                        if (!_other && InGame?.Invoke() == true)
                        {
                            Native.keybd_event(0xE8, 0, 0, UIntPtr.Zero);
                            Native.keybd_event(0xE8, 0, 2, UIntPtr.Zero);
                            Application.Current?.Dispatcher.BeginInvoke(() => Tapped?.Invoke());
                        }
                    }
                }
            }
            return CallNextHookEx(_hook, code, wParam, lParam);
        }
    }
}
