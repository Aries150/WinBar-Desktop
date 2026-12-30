using System;
using System.Collections.Generic;
using System.Threading;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace WinBar
{
    /// <summary>Loads high-resolution shell icons with proper alpha.</summary>
    internal static class IconHelper
    {
        [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItemImageFactory
        {
            [PreserveSig] int GetImage(SIZE size, int flags, out IntPtr phbm);
        }

        [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int cx, cy; }
        [StructLayout(LayoutKind.Sequential)] private struct BITMAP { public int bmType, bmWidth, bmHeight, bmWidthBytes; public ushort bmPlanes, bmBitsPixel; public IntPtr bmBits; }
        [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFOHEADER { public int biSize, biWidth, biHeight; public short biPlanes, biBitCount; public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant; }
        [StructLayout(LayoutKind.Sequential)] private struct DIBSECTION { public BITMAP dsBm; public BITMAPINFOHEADER dsBmih; public uint f0, f1, f2; public IntPtr dshSection; public uint dsOffset; }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHCreateItemFromParsingName(string path, IntPtr pbc, [MarshalAs(UnmanagedType.LPStruct)] Guid riid, [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory ppv);
        [DllImport("gdi32.dll")] private static extern int GetObject(IntPtr h, int size, ref DIBSECTION ds);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr h);

        private const int MaxCached = 600;
        private const long MaxBytes = 32L * 1024 * 1024;
        private static readonly Dictionary<string, (ImageSource Image, long Bytes, LinkedListNode<string> Node)> Cache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly LinkedList<string> Recency = new();
        private static long _bytes;
        internal static long CacheChecks, CacheHits;
        internal static long CachedBytes { get { lock (Cache) return _bytes; } }
        private static bool Lookup(string key, out ImageSource? result)
        {
            lock (Cache)
            {
                CacheChecks++;
                if (!Cache.TryGetValue(key, out var existing)) { result = null; return false; }
                CacheHits++;
                Recency.Remove(existing.Node);
                Recency.AddFirst(existing.Node);
                result = existing.Image;
                return true;
            }
        }
        internal static void Forget(string key)
        {
            lock (Cache)
            {
                if (!Cache.Remove(key, out var old)) return;
                Recency.Remove(old.Node);
                _bytes -= old.Bytes;
            }
        }

        internal static void Remember(string key, ImageSource img)
        {
            long cost = img is BitmapSource bmp ? (long)bmp.PixelWidth * bmp.PixelHeight * 4 : 65536;
            if (cost > MaxBytes) return;
            lock (Cache)
            {
                if (Cache.ContainsKey(key)) return;
                while (Cache.Count >= MaxCached || _bytes + cost > MaxBytes)
                {
                    var oldest = Recency.Last!.Value;
                    _bytes -= Cache[oldest].Bytes;
                    Recency.RemoveLast();
                    Cache.Remove(oldest);
                }
                Cache[key] = (img, cost, Recency.AddFirst(key));
                _bytes += cost;
            }
        }
        // New page first, FIFO within a page. Several views can wait for one shell extraction.
        private sealed record Request(string Path, int Size, int Attempt, string Key, int Batch);
        private static readonly PriorityQueue<Request, (long Batch, long Order)> Pending = new();
        private static readonly Dictionary<string, List<Action<ImageSource?>>> Waiting = new(StringComparer.OrdinalIgnoreCase);
        private static long _order;
        /// <summary>
        /// Delays before asking the shell again after a failed load. Right after sign-in the icon handlers of
        /// Office, Foxit and the like are often not ready yet; a failure then is not the file's real answer.
        /// </summary>
        private static readonly int[] RetryDelaysMs = { 1500, 5000, 15000 };
        /// <summary>Prefix on a path asking for its thumbnail (picture, video frame, PDF page) instead of its icon.</summary>
        private const string ThumbPrefix = "thumb|";

        /// <summary>Like <see cref="GetAsync"/>, but images and other previewable files come back as a thumbnail, as in Explorer.</summary>
        public static void GetThumbAsync(string path, int size, Action<ImageSource?> done) => GetAsync(ThumbPrefix + path, size, done);
        private static bool _workers;
        private static int _batch;

        /// <summary>
        /// Icons asked for from now on load before those still waiting: after a new search or page, the
        /// tiles on screen don't queue behind the leftovers of the previous one.
        /// </summary>
        public static void NewBatch() => Interlocked.Increment(ref _batch);

        public static bool TryGetCached(string path, int size, out ImageSource? img)
        {
            return Lookup(path + "|" + size, out img);
        }

        /// <summary>Loads the icon on a background STA thread and calls <paramref name="done"/> on the UI thread.</summary>
        public static void GetAsync(string path, int size, Action<ImageSource?> done) => GetAsync(path, size, done, 0);

        internal static void Prefetch(string path, int size) => GetAsync(path, size, null, 0);

        private static void GetAsync(string path, int size, Action<ImageSource?>? done, int attempt)
        {
            if (TryGetCached(path, size, out var hit)) { done?.Invoke(hit); return; }
            var dispatcher = Application.Current.Dispatcher;
            lock (Pending)
            {
                string key = path + "|" + size;
                if (Waiting.TryGetValue(key, out var callbacks)) { if (done != null) callbacks.Add(done); return; }
                Waiting.Add(key, done == null ? new() : new() { done });
                int batch = Volatile.Read(ref _batch);
                Pending.Enqueue(new(path, size, attempt, key, batch), (-(long)batch, ++_order));
                Monitor.Pulse(Pending);
                if (_workers) return;
                _workers = true;
            }
            for (int n = 0; n < 2; n++)
            {
                var worker = new Thread(() =>
                {
                    while (true)
                    {
                        Request job;
                        lock (Pending)
                        {
                            while (Pending.Count == 0) Monitor.Wait(Pending);
                            job = Pending.Dequeue();
                            if (job.Batch != Volatile.Read(ref _batch) && Waiting[job.Key].Count == 0)
                            {
                                Waiting.Remove(job.Key);
                                continue;  // obsolete speculative work, no visible control attached
                            }
                        }
                        var img = Get(job.Path, job.Size);
                        List<Action<ImageSource?>> listeners;
                        lock (Pending)
                        {
                            listeners = Waiting[job.Key];
                            Waiting.Remove(job.Key);
                        }
                        if (listeners.Count == 0) continue;
                        if (dispatcher.HasShutdownStarted) return;
                        dispatcher.BeginInvoke(() =>
                        {
                            if (img != null || job.Attempt >= RetryDelaysMs.Length)
                            {
                                foreach (var notify in listeners) notify(img);
                                return;
                            }
                            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(RetryDelaysMs[job.Attempt]) };
                            timer.Tick += (_, _) =>
                            {
                                timer.Stop();
                                foreach (var notify in listeners) GetAsync(job.Path, job.Size, notify, job.Attempt + 1);
                            };
                            timer.Start();
                        });
                    }
                }) { IsBackground = true, Name = "IconLoader" };
                worker.SetApartmentState(ApartmentState.STA);
                worker.Start();
            }
        }

        public static ImageSource? Get(string path, int size = 64)
        {
            if (string.IsNullOrEmpty(path)) return null;
            string key = path + "|" + size;
            if (Lookup(key, out var cached)) return cached;
            ImageSource? img = null;
            bool thumb = path.StartsWith(ThumbPrefix, StringComparison.Ordinal);
            string target = thumb ? path[ThumbPrefix.Length..] : path;
            try
            {
                if (SHCreateItemFromParsingName(target, IntPtr.Zero, typeof(IShellItemImageFactory).GUID, out var factory) == 0)
                {
                    try
                    {
                        // SIIGBF_BIGGERSIZEOK, plus SIIGBF_ICONONLY unless a thumbnail is wanted.
                        if (factory.GetImage(new SIZE { cx = size, cy = size }, (thumb ? 0 : 0x4) | 0x1, out IntPtr hbm) == 0 && hbm != IntPtr.Zero)
                        {
                            try { img = FromHBitmap(hbm); }
                            finally { DeleteObject(hbm); }
                        }
                    }
                    finally { Marshal.ReleaseComObject(factory); }
                }
            }
            catch { }
            // A failure is often temporary (shell extension still loading); don't remember it.
            if (img == null) return null;
            Remember(key, img);
            return img;
        }

        private static ImageSource? FromHBitmap(IntPtr hbm)
        {
            var ds = new DIBSECTION();
            if (GetObject(hbm, Marshal.SizeOf<DIBSECTION>(), ref ds) == 0) return null;
            var bm = ds.dsBm;
            if (bm.bmBits == IntPtr.Zero || bm.bmBitsPixel != 32)
            {
                var src = Imaging.CreateBitmapSourceFromHBitmap(hbm, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                src.Freeze();
                return src;
            }
            int w = bm.bmWidth, h = bm.bmHeight, stride = bm.bmWidthBytes;
            var bytes = new byte[stride * h];
            bool bottomUp = ds.dsBmih.biHeight > 0;
            for (int y = 0; y < h; y++)
            {
                int srcRow = bottomUp ? h - 1 - y : y;
                Marshal.Copy(bm.bmBits + srcRow * stride, bytes, y * stride, stride);
            }
            // The shell hands back straight (not premultiplied) alpha for most icons. Read as premultiplied,
            // the half-transparent edge pixels come out far too bright: a white seam around the icon.
            // A colour channel above its alpha can only happen with straight alpha.
            bool straight = false;
            for (int i = 0; i + 3 < bytes.Length && !straight; i += 4)
            {
                byte a = bytes[i + 3];
                if (bytes[i] > a || bytes[i + 1] > a || bytes[i + 2] > a) straight = true;
            }
            var bmp = BitmapSource.Create(w, h, 96, 96, straight ? PixelFormats.Bgra32 : PixelFormats.Pbgra32, null, bytes, stride);
            bmp.Freeze();
            return bmp;
        }
    }
}
