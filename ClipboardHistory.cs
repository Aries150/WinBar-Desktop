using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Interop;

namespace WinBar
{
    /// <summary>
    /// The last texts copied, newest first, for the control center. Kept in memory only (never written
    /// to disk), and copies that password managers mark as not for history are left out.
    /// </summary>
    internal static class ClipboardHistory
    {
        public const int MaxItems = 25;
        // Keep the original overall memory budget. Either restore an entire copy or skip it.
        internal const int MaxChars = MaxItems * 20_000;
        private const int WM_CLIPBOARDUPDATE = 0x031D;

        private static readonly List<string> _items = new();
        private static HwndSource? _sink;
        private static int _captureId;
        public static bool LastCopyTooLarge { get; private set; }

        public static IReadOnlyList<string> Items => _items;
        public static event Action? Changed;

        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool AddClipboardFormatListener(IntPtr hwnd);
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

        private static bool Blocked => App.Config.PauseClipboard || App.Config.PresentationPrivacy || TodoReminder.Locked;
        internal static void CancelCapture() => _captureId++;

        public static void Start()
        {
            if (_sink != null) return;
            _sink = new HwndSource(new HwndSourceParameters("WinBarClipboard") { ParentWindow = new IntPtr(-3) /*HWND_MESSAGE*/, WindowStyle = 0 });
            _sink.AddHook((IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled) =>
            {
                if (msg == WM_CLIPBOARDUPDATE && !Blocked)
                {
                    int id = ++_captureId;
                    Application.Current.Dispatcher.BeginInvoke(() => Capture(id));
                }
                return IntPtr.Zero;
            });
            if (!AddClipboardFormatListener(_sink.Handle)) Config.Log("Clipboard history: listener refused");
        }

        public static void Stop()
        {
            if (_sink == null) return;
            RemoveClipboardFormatListener(_sink.Handle);
            _sink.Dispose();
            _sink = null;
            _captureId++;
            LastCopyTooLarge = false;
            _items.Clear();
        }

        private static async void Capture(int id)
        {
            string? text = null;
            for (int attempt = 0; attempt < 3 && text == null; attempt++)
            {
                if (Blocked || _sink == null || id != _captureId) return;
                try
                {
                    var data = Clipboard.GetDataObject();
                    if (data == null) return;
                    // The marks password managers and Windows' own history honour.
                    if (data.GetDataPresent("ExcludeClipboardContentFromMonitorProcessing")) return;
                    if (data.GetDataPresent("CanIncludeInClipboardHistory")
                        && data.GetData("CanIncludeInClipboardHistory") is System.IO.MemoryStream ms && ms.Length >= 4
                        && BitConverter.ToInt32(ms.ToArray(), 0) == 0) return;
                    if (!data.GetDataPresent(DataFormats.UnicodeText)) return;
                    text = data.GetData(DataFormats.UnicodeText) as string;
                }
                catch (System.Runtime.InteropServices.COMException) { await System.Threading.Tasks.Task.Delay(30); }
                catch (Exception ex) { Config.Log("Clipboard history: " + ex.Message); return; }
            }
            if (id == _captureId) Record(text);
        }

        internal static void Record(string? text)
        {
            if (Blocked || string.IsNullOrWhiteSpace(text)) return;
            LastCopyTooLarge = text.Length > MaxChars;
            if (LastCopyTooLarge) { Changed?.Invoke(); return; }
            _items.Remove(text);
            _items.Insert(0, text);
            int remaining = MaxChars;
            for (int i = 0; i < _items.Count; i++)
            {
                remaining -= _items[i].Length;
                if (remaining >= 0 && i < MaxItems) continue;
                _items.RemoveRange(i, _items.Count - i);
                break;
            }
            Changed?.Invoke();
        }

        /// <summary>Puts an earlier text back on the clipboard (it moves to the top).</summary>
        public static void Use(string text)
        {
            try { Clipboard.SetDataObject(text, true); }
            catch (Exception ex) { Config.Log("Clipboard history: " + ex.Message); }
        }

        public static void Remove(string text)
        {
            if (_items.Remove(text)) Changed?.Invoke();
        }

        public static void Clear()
        {
            _captureId++;
            LastCopyTooLarge = false;
            _items.Clear();
            Changed?.Invoke();
        }

        /// <summary>One line for the list: whitespace runs collapsed, cut to <paramref name="max"/> characters.</summary>
        public static string Preview(string text, int max = 60)
        {
            var s = System.Text.RegularExpressions.Regex.Replace(text.Trim(), @"\s+", " ");
            return s.Length > max ? s[..max] + "…" : s;
        }
    }
}
