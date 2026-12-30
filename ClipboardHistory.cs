using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;

namespace WinBar
{
    internal static class ClipboardHistory
    {
        public const int MaxItems = 25;
        internal const int MaxChars = MaxItems * 20_000;
        private const int WM_CLIPBOARDUPDATE = 0x031D;
        internal sealed record Entry(string? Text, ClipboardImage? Image = null)
        {
            internal string Summary => Image?.Description ?? Preview(Text!, 40);
        }
        private static readonly List<Entry> _history = new();
        private static HwndSource? _sink;
        private static volatile int _captureId;
        private static BlockingCollection<(int Id, bool Images)>? _queue;
        public static bool LastCopyTooLarge { get; private set; }
        internal static bool ImageTooLarge { get; private set; }
        internal static IReadOnlyList<Entry> Timeline => _history;
        internal static IReadOnlyList<string> Items => _history.Where(i => i.Text != null).Select(i => i.Text!).ToArray();
        public static event Action? Changed;

        [DllImport("user32.dll")] private static extern bool AddClipboardFormatListener(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();

        private static bool Blocked => App.Config.PauseClipboard || App.Config.PresentationPrivacy || TodoReminder.Locked;
        internal static void CancelCapture() => _captureId++;

        public static void Start()
        {
            if (_sink != null) return;
            _sink = new HwndSource(new HwndSourceParameters("WinBarClipboard") { ParentWindow = new IntPtr(-3), WindowStyle = 0 });
            _sink.AddHook((IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled) =>
            {
                if (msg == WM_CLIPBOARDUPDATE && !Blocked)
                {
                    if (_queue == null)
                    {
                        // One sleeping STA, with at most one pending read, even during a copy burst.
                        var queue = _queue = new(1);
                        var ui = Application.Current.Dispatcher;
                        var worker = new Thread(() =>
                        {
                            using (queue)
                            foreach (var request in queue.GetConsumingEnumerable())
                            {
                                var result = Capture(request.Id, request.Images);
                                if (result == null || request.Id != _captureId || ui.HasShutdownStarted) continue;
                                ui.BeginInvoke(() =>
                                {
                                    if (request.Id == _captureId && _sink != null) RecordEntry(result);
                                });
                            }
                        }) { IsBackground = true, Name = "WinBar clipboard" };
                        worker.SetApartmentState(ApartmentState.STA);
                        worker.Start();
                    }
                    int id = ++_captureId;
                    _queue.TryTake(out _);
                    _queue.TryAdd((id, App.Config.ClipboardImages));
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
            _queue?.CompleteAdding();
            _queue = null;
            LastCopyTooLarge = ImageTooLarge = false;
            _history.Clear();
        }

        internal static bool Excluded(IDataObject data)
        {
            if (data.GetDataPresent("ExcludeClipboardContentFromMonitorProcessing", false)) return true;
            const string history = "CanIncludeInClipboardHistory";
            if (!data.GetDataPresent(history, false)) return false;
            // Do not assume an unreadable flag means permission.
            return data.GetData(history, false) switch
            {
                MemoryStream ms when ms.Length == 4 => BitConverter.ToInt32(ms.ToArray()) == 0,
                byte[] b when b.Length == 4 => BitConverter.ToInt32(b) == 0,
                int n => n == 0,
                _ => true
            };
        }

        private static Entry? Capture(int id, bool images)
        {
            for (int attempt = 0; attempt < 3 && id == _captureId && !Blocked; attempt++)
            {
                try
                {
                    uint sequence = GetClipboardSequenceNumber();
                    var data = Clipboard.GetDataObject();
                    if (data == null || Excluded(data) || data.GetDataPresent(DataFormats.FileDrop, false)) return null;
                    Entry? result = null;
                    if (data.GetDataPresent(DataFormats.UnicodeText))
                    {
                        if (data.GetData(DataFormats.UnicodeText) is string text && !string.IsNullOrWhiteSpace(text))
                            result = new Entry(text);
                    }
                    if (result == null && images && id == _captureId)
                    {
                        bool png = data.GetDataPresent("PNG", false);
                        if (!png && !data.GetDataPresent(DataFormats.Bitmap) && !data.GetDataPresent(DataFormats.Dib)) return null;
                        if (!ClipboardImage.WithinBudget(png)) result = new Entry(null);
                        else if (png && data.GetData("PNG", false) is MemoryStream stream)
                            result = new Entry(null, ClipboardImage.DecodePng(stream));
                        else if ((!png || ClipboardImage.WithinBudget(false)) && Clipboard.GetImage() is { } bitmap)
                            result = new Entry(null, new ClipboardImage(bitmap));
                    }
                    if (sequence == GetClipboardSequenceNumber()) return result;
                }
                catch (COMException) { }
                catch (Exception ex) { Config.Log("Clipboard read: " + ex.GetType().Name); return null; }
                Thread.Sleep(30);
            }
            return null;
        }

        internal static void Record(string? text)
        {
            if (!string.IsNullOrWhiteSpace(text)) RecordEntry(new Entry(text));
        }

        internal static void RecordEntry(Entry entry)
        {
            if (Blocked || entry.Text == null && !App.Config.ClipboardImages) return;
            LastCopyTooLarge = entry.Text?.Length > MaxChars;
            ImageTooLarge = entry.Text == null && entry.Image == null;
            if (LastCopyTooLarge || ImageTooLarge) { Changed?.Invoke(); return; }
            _history.RemoveAll(i => entry.Text != null ? i.Text == entry.Text :
                i.Image != null && (ReferenceEquals(i.Image, entry.Image) || i.Image.Same(entry.Image!)));
            _history.Insert(0, entry);
            int chars = 0, bytes = 0, texts = 0, images = 0;
            _history.RemoveAll(i => i.Image is { } image
                ? ++images > ClipboardImage.Limit || (bytes += image.Size) > ClipboardImage.Budget
                : ++texts > MaxItems || (chars += i.Text!.Length) > MaxChars);
            Changed?.Invoke();
        }

        internal static async Task<bool> Use(Entry entry)
        {
            if (App.Config.PresentationPrivacy || TodoReminder.Locked || !_history.Contains(entry)) return false;
            try
            {
                if (entry.Image is { } image)
                {
                    int id = _captureId;
                    uint sequence = GetClipboardSequenceNumber();
                    var (bitmap, png) = await Task.Run(() =>
                    {
                        var source = image.Restore();
                        return (source, ClipboardImage.Encode(source));
                    });
                    using (png)
                    {
                        if (id != _captureId || sequence != GetClipboardSequenceNumber() || !App.Config.ClipboardImages ||
                            App.Config.PresentationPrivacy || TodoReminder.Locked || !_history.Contains(entry)) return false;
                        Clipboard.SetDataObject(ClipboardImage.ForClipboard(bitmap, png), true);
                    }
                    RecordEntry(entry);
                }
                else Clipboard.SetDataObject(entry.Text!, true);
                return true;
            }
            catch (Exception ex) { Config.Log("Clipboard restore: " + ex.GetType().Name); return false; }
        }

        internal static void Remove(Entry entry)
        {
            if (_history.Remove(entry)) Changed?.Invoke();
        }

        internal static void ClearImages()
        {
            _captureId++;
            ImageTooLarge = false;
            _history.RemoveAll(i => i.Image != null);
            Changed?.Invoke();
        }

        public static void Clear()
        {
            _captureId++;
            LastCopyTooLarge = ImageTooLarge = false;
            _history.Clear();
            Changed?.Invoke();
        }

        /// <summary>One line for the list: whitespace runs collapsed, cut to <paramref name="max"/> characters.</summary>
        public static string Preview(string text, int max = 60)
        {
            // A 500k-character copy still needs only a short label on the UI thread.
            var label = new System.Text.StringBuilder(Math.Min(text.Length, max));
            bool space = false;
            foreach (var c in text)
            {
                if (char.IsWhiteSpace(c)) { space = label.Length > 0; continue; }
                if (space && label.Length < max) label.Append(' ');
                if (label.Length == max)
                {
                    if (max > 0 && char.IsHighSurrogate(label[^1])) label.Length--;
                    label.Append('…');
                    break;
                }
                label.Append(c);
                space = false;
            }
            return label.ToString();
        }
    }
}
