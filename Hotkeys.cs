using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;

namespace WinBar
{
    /// <summary>
    /// System-wide hotkeys. RegisterHotKey is tried first; when another program (typically the IME,
    /// which owns Ctrl+Space) already holds the combination, a low-level keyboard hook takes it over.
    /// The hook runs on its own thread so a busy UI thread can never delay keystrokes.
    /// While paused (by hand, or because a game is in front) every hotkey is released, so the keys
    /// reach the foreground program untouched.
    /// </summary>
    internal static class Hotkeys
    {
        [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);
        [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        private const int WM_HOTKEY = 0x0312;
        private const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_SHIFT = 0x4, MOD_WIN = 0x8, MOD_NOREPEAT = 0x4000;

        private static HwndSource? _sink;
        private static readonly List<(uint Mods, uint Vk, Action Action)> All = new();
        private static readonly Dictionary<int, Action> Actions = new();   // ids currently held through RegisterHotKey

        /// <summary>Paused from the top bar.</summary>
        public static bool ManualPaused { get; private set; }
        /// <summary>The game in front that paused the hotkeys, or null.</summary>
        public static string? PausedFor { get; private set; }
        public static bool Paused => ManualPaused || PausedFor != null;
        private static volatile bool _hookActive;
        internal static string Status => Paused ? "已暂停" : _hookCombos.Length > 0
            ? (_hookActive ? "注册冲突，正在使用键盘钩子" : "注册冲突，键盘钩子未就绪")
            : Actions.Count > 0 ? "已注册" : "未注册";
        public static event Action? StateChanged;

        public static void Register(uint modifiers, uint vk, Action action)
        {
            if (_sink == null)
            {
                _sink = new HwndSource(new HwndSourceParameters("WinBarHotkeys") { ParentWindow = new IntPtr(-3) /*HWND_MESSAGE*/ });
                _sink.AddHook((IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled) =>
                {
                    if (msg == WM_HOTKEY && !Paused && Actions.TryGetValue(w.ToInt32(), out var a)) { a(); handled = true; }
                    return IntPtr.Zero;
                });
            }
            All.Add((modifiers, vk, action));
            if (!Paused) Bind(All.Count - 1);
        }

        private static void Bind(int index)
        {
            var (mods, vk, action) = All[index];
            int id = index + 1;
            if (_sink != null && RegisterHotKey(_sink.Handle, id, mods | MOD_NOREPEAT, vk)) { Actions[id] = action; return; }

            Config.Log($"Hotkey {mods:X}+{vk:X} is held by another program; using a keyboard hook");
            _hookCombos = _hookCombos.Append((mods, vk, action)).ToArray();
            StartHook();
        }

        private static void UnbindAll()
        {
            if (_sink != null) foreach (var id in Actions.Keys) UnregisterHotKey(_sink.Handle, id);
            Actions.Clear();
            _hookCombos = Array.Empty<(uint, uint, Action)>();   // the hook stays installed but lets everything through
        }

        public static void SetManualPaused(bool paused)
        {
            if (ManualPaused == paused) return;
            bool was = Paused;
            ManualPaused = paused;
            Apply(was);
        }

        public static void SetPausedFor(string? game)
        {
            if (PausedFor == game) return;
            bool was = Paused;
            PausedFor = game;
            if (game != null && App.Config.QuietGames) TodoReminder.Silence();
            Apply(was);
        }

        private static void Apply(bool wasPaused)
        {
            if (Paused != wasPaused)
            {
                Config.Log(Paused ? $"Hotkeys paused ({(ManualPaused ? "by hand" : PausedFor)})" : "Hotkeys resumed");
                if (Paused) UnbindAll();
                else for (int i = 0; i < All.Count; i++) Bind(i);
            }
            StateChanged?.Invoke();
        }

        #region Low-level keyboard hook

        private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] private static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr module, uint thread);
        [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] private static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);
        [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint thread, uint msg, IntPtr w, IntPtr l);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
        [StructLayout(LayoutKind.Sequential)] private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }

        // Replaced as a whole (never modified in place) because the hook thread reads it.
        private static volatile (uint Mods, uint Vk, Action Action)[] _hookCombos = Array.Empty<(uint, uint, Action)>();
        private static HookProc? _proc;          // kept alive for the native hook
        private static Thread? _hookThread;
        private static uint _hookThreadId;
        private static uint _swallowUp;           // key whose key-up must be eaten too

        private static bool Down(int vk) => (Native.GetAsyncKeyState(vk) & 0x8000) != 0;

        private static uint CurrentMods() =>
            (Down(0x11) ? MOD_CONTROL : 0) | (Down(0x12) ? MOD_ALT : 0) | (Down(0x10) ? MOD_SHIFT : 0) | (Down(0x5B) || Down(0x5C) ? MOD_WIN : 0);

        private static void StartHook()
        {
            if (_hookThread != null) return;
            var dispatcher = Application.Current.Dispatcher;
            _proc = (code, wParam, lParam) =>
            {
                if (code >= 0)
                {
                    uint vk = (uint)Marshal.ReadInt32(lParam);
                    int msg = wParam.ToInt32();
                    if (msg == 0x0100 || msg == 0x0104) // WM_KEYDOWN / WM_SYSKEYDOWN
                    {
                        var combos = _hookCombos;
                        if (combos.Length > 0)
                        {
                            uint mods = CurrentMods();
                            foreach (var c in combos)
                            {
                                if (c.Vk != vk || c.Mods != mods) continue;
                                if (_swallowUp != vk) dispatcher.BeginInvoke(c.Action);   // ignore auto-repeat
                                _swallowUp = vk;
                                return (IntPtr)1;
                            }
                        }
                    }
                    else if ((msg == 0x0101 || msg == 0x0105) && vk == _swallowUp)
                    {
                        _swallowUp = 0;
                        return (IntPtr)1;
                    }
                }
                return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
            };
            _hookThread = new Thread(() =>
            {
                _hookThreadId = GetCurrentThreadId();
                var hook = SetWindowsHookEx(13 /*WH_KEYBOARD_LL*/, _proc, GetModuleHandle(null), 0);
                _hookActive = hook != IntPtr.Zero;
                while (GetMessage(out var m, IntPtr.Zero, 0, 0) > 0) { }
                _hookActive = false;
                UnhookWindowsHookEx(hook);
            }) { IsBackground = true, Name = "KeyboardHook" };
            _hookThread.Start();
        }

        #endregion

        public static void Dispose()
        {
            GameDetector.Stop();
            if (_hookThread != null) PostThreadMessage(_hookThreadId, 0x0012 /*WM_QUIT*/, IntPtr.Zero, IntPtr.Zero);
            if (_sink == null) return;
            UnbindAll();
            _sink.Dispose();
            _sink = null;
        }
    }
}
