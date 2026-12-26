using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Interop;

namespace WinBar
{
    /// <summary>
    /// Whole-disk file search through Everything's IPC (EVERYTHING_IPC_QUERY2 over WM_COPYDATA), so no
    /// SDK DLL is needed. Everything is started in the background when it isn't running.
    /// </summary>
    internal static class EverythingSearch
    {
        // EVERYTHING_IPC_ITEM2 flags describe the indexed item, including drives and roots.
        internal readonly record struct Hit(string Path, uint Flags)
        {
            internal bool? Folder => (Flags & 7) != 0 ? true : Flags == 0 ? false : null;
        }

        internal static void Cancel()
        {
            _generation++;
            foreach (var older in Pending.Values) older.Completion.TrySetResult(null);
            Pending.Clear();
        }

        private const int WM_COPYDATA = 0x004A;
        private const int COPYDATA_QUERY2W = 18;
        private const uint REQUEST_FILE_NAME = 0x1, REQUEST_PATH = 0x2;
        private const uint SORT_RUN_COUNT_DESCENDING = 20; // most-opened first; Everything falls back to name order

        [StructLayout(LayoutKind.Sequential)] private struct COPYDATASTRUCT { public IntPtr dwData; public int cbData; public IntPtr lpData; }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string cls, string? title);
        [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SendMessageTimeout(IntPtr h, int msg, IntPtr w, ref COPYDATASTRUCT l, uint flags, uint timeoutMs, out IntPtr result);
        [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SendMessageTimeout(IntPtr h, int msg, IntPtr w, IntPtr l, uint flags, uint timeoutMs, out IntPtr result);
        private const int EVERYTHING_WM_IPC = 0x0400, EVERYTHING_IPC_IS_DB_LOADED = 401;
        private const uint SMTO_ABORTIFHUNG = 0x0002;

        private static HwndSource? _sink;
        private static uint _nextId = 0x5742;   // reply message ids; each query gets its own
        private static readonly Dictionary<uint, (int Max, TaskCompletionSource<List<Hit>?> Completion)> Pending = new();

        private static IntPtr EverythingWindow() => FindWindow("EVERYTHING_TASKBAR_NOTIFICATION", null);

        /// <summary>Everything is running and answers queries.</summary>
        public static bool IsRunning => EverythingWindow() != IntPtr.Zero;

        /// <summary>Opens Everything's own search window, starting it if needed, with the query filled in.</summary>
        public static bool OpenWindow(string query)
        {
            if (ExePath() is not { } exe) return false;
            try
            {
                var psi = new ProcessStartInfo(exe);
                if (query.Length > 0) { psi.ArgumentList.Add("-s"); psi.ArgumentList.Add(query); }
                Process.Start(psi);
                return true;
            }
            catch (Exception ex) { Config.Log("Everything: " + ex.Message); return false; }
        }

        public static string? ExePath()
        {
            foreach (var folder in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
            {
                var root = Environment.GetFolderPath(folder);
                if (string.IsNullOrEmpty(root)) continue;
                var app = Path.Combine(root, "Everything", "Everything.exe");
                if (File.Exists(app)) return app;
            }
            return null;
        }

        /// <summary>
        /// Everything has finished loading its index. False while it is still loading (after a start or a
        /// rebuild), when it doesn't answer, or when it isn't running.
        /// </summary>
        public static async Task<bool> IsIndexReadyAsync()
        {
            var target = EverythingWindow();
            if (target == IntPtr.Zero) return false;
            return await Task.Run(() => SendMessageTimeout(target, EVERYTHING_WM_IPC, (IntPtr)EVERYTHING_IPC_IS_DB_LOADED, IntPtr.Zero,
                SMTO_ABORTIFHUNG, 500, out var loaded) != IntPtr.Zero && loaded != IntPtr.Zero);
        }

        /// <summary>
        /// Returns up to <paramref name="max"/> full paths; null when Everything is missing, doesn't answer,
        /// or a newer query took this one's place.
        /// </summary>
        /// <remarks>
        /// Everything answers only the latest query it was sent (by anyone): an earlier one that is still
        /// open is dropped without a reply. So a newer query ends the older ones here at once instead of
        /// leaving them to time out, and the latest one is sent again once if its reply doesn't come (another
        /// program, or Everything's own window, may have searched in between).
        /// </remarks>
        public static async Task<List<Hit>?> QueryAsync(string text, int max)
        {
            uint generation = ++_generation;
            for (int attempt = 0; ; attempt++)
            {
                var (result, retry) = await QueryOnceAsync(text, max, generation, attempt);
                if (!retry || attempt >= 1 || generation != _generation) return result;
            }
        }

        private static uint _generation;

        private static async Task<(List<Hit>? Result, bool Retry)> QueryOnceAsync(string text, int max, uint generation, int attempt)
        {
            var target = EverythingWindow();
            if (target == IntPtr.Zero)
            {
                if (ExePath() is not { } exe) return (null, false);
                try { Process.Start(new ProcessStartInfo(exe, "-startup") { UseShellExecute = true }); }
                catch (Exception ex) { Config.Log("Everything: " + ex.Message); return (null, false); }
                for (int i = 0; i < 40 && generation == _generation && target == IntPtr.Zero; i++)
                {
                    await Task.Delay(100);
                    target = EverythingWindow();
                }
                if (target == IntPtr.Zero) return (null, false);
            }
            if (generation != _generation) return (null, false);

            _sink ??= CreateSink();
            uint id = _nextId++;
            var tcs = new TaskCompletionSource<List<Hit>?>(TaskCreationOptions.RunContinuationsAsynchronously);
            // Everything will never answer the queries still open; let their callers move on.
            foreach (var older in Pending.Values) older.Completion.TrySetResult(null);
            Pending.Clear();
            Pending[id] = (max, tcs);

            // EVERYTHING_IPC_QUERY2: seven DWORDs followed by the null-terminated search text.
            var search = Encoding.Unicode.GetBytes(text + "\0");
            var buf = new byte[28 + search.Length];
            void Put(int index, uint value) => BitConverter.GetBytes(value).CopyTo(buf, index * 4);
            Put(0, (uint)_sink.Handle.ToInt64());   // reply_hwnd
            Put(1, id);                               // reply_copydata_message
            Put(2, 0);                                // search_flags
            Put(3, 0);                                // offset
            Put(4, (uint)max);                        // max_results
            Put(5, REQUEST_FILE_NAME | REQUEST_PATH); // request_flags
            Put(6, SORT_RUN_COUNT_DESCENDING);        // sort_type
            search.CopyTo(buf, 28);

            // Sent from a worker thread with a time limit: when Everything itself locks up (it has, while
            // busy with its index), a plain SendMessage here froze the launcher and the whole bar with it.
            // The reply still comes in on the sink window, on this (free) UI thread.
            IntPtr sink = _sink.Handle;
            try
            {
                var (accepted, error) = await Task.Run(() =>
                {
                    var mem = Marshal.AllocHGlobal(buf.Length);
                    try
                    {
                        Marshal.Copy(buf, 0, mem, buf.Length);
                        var cds = new COPYDATASTRUCT { dwData = (IntPtr)COPYDATA_QUERY2W, cbData = buf.Length, lpData = mem };
                        bool ok = SendMessageTimeout(target, WM_COPYDATA, sink, ref cds, SMTO_ABORTIFHUNG, 2000, out var answer) != IntPtr.Zero
                                  && answer != IntPtr.Zero;
                        return (ok, ok ? 0 : Marshal.GetLastWin32Error());
                    }
                    finally { Marshal.FreeHGlobal(mem); }
                });
                if (!accepted)
                {
                    if (generation == _generation)
                        Config.Log(error == 1460 /*ERROR_TIMEOUT*/ ? "Everything: not answering (timed out)" : $"Everything: query refused (error {error})");
                    return (null, false);
                }

                var done = await Task.WhenAny(tcs.Task, Task.Delay(attempt == 0 ? 2500 : 6000));
                if (done == tcs.Task) return (tcs.Task.Result, false);
                if (generation != _generation) return (null, false);   // superseded: not a failure
                Config.Log(attempt == 0 ? "Everything: no reply; asking again" : "Everything: no reply");
                return (null, true);
            }
            finally { Pending.Remove(id); }
        }

        /// <summary>
        /// Creates the reply window up front: creating it during the first search, while the launcher
        /// is open, took activation away from the launcher and made it hide.
        /// </summary>
        public static void Prepare() => _sink ??= CreateSink();

        private static HwndSource CreateSink()
        {
            var sink = new HwndSource(new HwndSourceParameters("WinBarEverything") { ParentWindow = new IntPtr(-3) /*HWND_MESSAGE*/, WindowStyle = 0 });
            sink.AddHook((IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled) =>
            {
                if (msg != WM_COPYDATA || l == IntPtr.Zero) return IntPtr.Zero;
                var cds = Marshal.PtrToStructure<COPYDATASTRUCT>(l);
                uint id = (uint)cds.dwData.ToInt64();
                if (!Pending.TryGetValue(id, out var request)) return IntPtr.Zero;
                handled = true;

                // Copy only the bytes Win32 supplied. Keep malformed replies from blocking or closing the launcher.
                List<Hit>? results = null;
                const int MaxReplyBytes = 16 * 1024 * 1024;
                if (cds.lpData != IntPtr.Zero && cds.cbData is >= 20 and <= MaxReplyBytes)
                {
                    var data = new byte[cds.cbData];
                    Marshal.Copy(cds.lpData, data, 0, data.Length);
                    results = ParseList2(data, request.Max);
                }
                if (results == null) Config.Log("Everything: invalid reply");
                request.Completion.TrySetResult(results);
                return results != null ? (IntPtr)1 : IntPtr.Zero;
            });
            return sink;
        }

        /// <summary>
        /// EVERYTHING_IPC_LIST2: totitems, numitems, offset, request_flags, sort_type, then numitems x
        /// { flags, data_offset }. Each item's data holds the requested fields in order, every text
        /// field as a DWORD length followed by that many WCHARs plus a terminator.
        /// </summary>
        internal static List<Hit>? ParseList2(ReadOnlySpan<byte> data, int max)
        {
            const int headerSize = 20, itemSize = 8;
            if (data.Length < headerSize) return null;
            int count = BinaryPrimitives.ReadInt32LittleEndian(data[4..]);
            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(data[12..]);
            if (count < 0 || count > max || count > (data.Length - headerSize) / itemSize) return null;
            if (count > 0 && flags != (REQUEST_FILE_NAME | REQUEST_PATH)) return null;

            int dataStart = headerSize + count * itemSize;
            var result = new List<Hit>(count);
            for (int i = 0; i < count; i++)
            {
                int offset = BinaryPrimitives.ReadInt32LittleEndian(data[(headerSize + i * itemSize + 4)..]);
                if (offset < dataStart || offset > data.Length) return null;
                var fields = data[offset..];
                if (!TryReadText(ref fields, out var name) || !TryReadText(ref fields, out var path)) return null;
                uint itemFlags = BinaryPrimitives.ReadUInt32LittleEndian(data[(headerSize + i * itemSize)..]);
                result.Add(new Hit(Path.Combine(path, name), itemFlags));
            }
            return result;
        }

        private static bool TryReadText(ref ReadOnlySpan<byte> data, out string text)
        {
            text = "";
            const int lengthBytes = sizeof(int), charBytes = sizeof(char);
            if (data.Length < lengthBytes + charBytes) return false;
            int length = BinaryPrimitives.ReadInt32LittleEndian(data);
            if (length < 0 || length > (data.Length - lengthBytes - charBytes) / charBytes) return false;
            int end = lengthBytes + length * charBytes;
            if (BinaryPrimitives.ReadUInt16LittleEndian(data[end..]) != 0) return false;
            text = Encoding.Unicode.GetString(data[lengthBytes..end]);
            data = data[(end + charBytes)..];
            return true;
        }
    }
}
