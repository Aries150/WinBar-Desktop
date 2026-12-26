using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace WinBar
{
    /// <summary>
    /// Plays a looping, muted video behind the desktop icons. Media Foundation (MFPlay) renders into a
    /// plain Win32 child window of Progman, stacked between SHELLDLL_DefView (icons) and the WorkerW that
    /// draws the static wallpaper (the Windows 11 24H2 layout; older builds use the spawned top-level
    /// WorkerW). Progman has no redirection surface, so the window has to be layered to be composed;
    /// WPF windows refuse that style, hence the raw window.
    /// </summary>
    internal sealed partial class VideoWallpaper : IDisposable
    {
        public static readonly string Folder = Path.Combine(Config.Dir, "wallpapers");
        private static readonly string[] VideoExt = { ".mp4", ".mkv", ".mov", ".wmv", ".webm", ".avi" };

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string? cls, string? title);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? cls, string? title);
        [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeout(IntPtr h, uint msg, IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr result);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(IntPtr h, uint key, byte alpha, uint flags);
        private delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc p, IntPtr l);

        private Surface? _surface;
        private Player? _player;

        public bool IsRunning => _surface != null && _surface.Handle != IntPtr.Zero;
        internal bool NeedsReattach => _surface != null && !IsRunning;
        internal bool HasStill => _surface?.HasFrame == true && _player == null;
        internal long CurrentPosition => _player?.Position ?? _position;
        public bool Paused { get; private set; }

        /// <summary>The configured video, or the newest video in <see cref="Folder"/>.</summary>
        public static bool IsVideo(string path) => VideoExt.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
        public static bool IsWallpaper(string path) => IsVideo(path) || Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".bmp";
        public const string Filter = "壁纸|*.mp4;*.mkv;*.mov;*.wmv;*.webm;*.avi;*.jpg;*.jpeg;*.png;*.bmp";

        /// <summary>The playback speed chosen for <paramref name="video"/> (1 = as recorded).</summary>
        public static double SpeedOf(string video)
        {
            string name = Path.GetFileName(video);
            foreach (var kv in App.Config.WallpaperSpeeds)
                if (kv.Key.Equals(name, StringComparison.OrdinalIgnoreCase) && kv.Value > 0) return kv.Value;
            return 1;
        }

        /// <summary>Remembers the speed for <paramref name="video"/> and applies it now if that video is playing.</summary>
        public void SetSpeed(string video, double speed)
        {
            string name = Path.GetFileName(video);
            foreach (var key in App.Config.WallpaperSpeeds.Keys.Where(k => k.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList())
                App.Config.WallpaperSpeeds.Remove(key);
            if (Math.Abs(speed - 1) > 0.001) App.Config.WallpaperSpeeds[name] = speed;
            App.Config.Save();
            if (_player != null && _video != null && _video.Equals(video, StringComparison.OrdinalIgnoreCase)) _player.SetSpeed(speed);
        }

        private string? _video;

        public static string? FindVideo()
        {
            var cfg = App.Config.WallpaperVideo;
            if (cfg != null && File.Exists(cfg)) return cfg;
            if (!Directory.Exists(Folder)) return null;
            return new DirectoryInfo(Folder).EnumerateFiles()
                .Where(f => VideoExt.Contains(f.Extension, StringComparer.OrdinalIgnoreCase))
                .OrderByDescending(f => f.LastWriteTime).FirstOrDefault()?.FullName;
        }

        public bool Start(string video)
        {
            Stop();
            var progman = FindWindow("Progman", null);
            if (progman == IntPtr.Zero) return false;
            // Ask Explorer to create the wallpaper WorkerW (needed on every build).
            SendMessageTimeout(progman, 0x052C, (IntPtr)0xD, (IntPtr)1, 0, 1000, out _);

            IntPtr parent, insertAfter;
            var defView = FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
            bool modern = defView != IntPtr.Zero && FindWindowEx(progman, IntPtr.Zero, "WorkerW", null) != IntPtr.Zero;
            if (modern) { parent = progman; insertAfter = defView; }
            else
            {
                parent = LegacyWorkerW();
                insertAfter = IntPtr.Zero;
                if (parent == IntPtr.Zero) return false;
            }

            Attach(video, parent, insertAfter, modern);
            return true;
        }

        internal void Attach(string video, IntPtr parent, IntPtr insertAfter, bool modern)
        {
            int w = GetSystemMetrics(0), h = GetSystemMetrics(1);
            _surface = new Surface(parent, w, h, layered: modern);
            if (modern) SetLayeredWindowAttributes(_surface.Handle, 0, 255, 0x2 /*LWA_ALPHA*/);
            SetWindowPos(_surface.Handle, insertAfter, 0, 0, w, h, 0x0010u | (insertAfter == IntPtr.Zero ? 0x0004u : 0u));

            Paused = App.Config.WallpaperPaused;
            _video = video;
            if (Paused || _suspended || !IsVideo(video)) Freeze();
            else ResumeVideo();
        }

        private bool _suspended;

        /// <summary>
        /// Holds playback while nobody can see it (desktop covered, running on battery) without touching
        /// the user's own pause from double-clicking the desktop.
        /// </summary>
        public void SetSuspended(bool suspended)
        {
            if (suspended == _suspended) return;
            _suspended = suspended;
            if (!IsRunning || Paused || !IsVideo(_video!)) return;
            if (suspended) PauseVideo(false); else ResumeVideo();
        }

        private static IntPtr LegacyWorkerW()
        {
            IntPtr result = IntPtr.Zero;
            EnumWindows((top, l) =>
            {
                if (FindWindowEx(top, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
                    result = FindWindowEx(IntPtr.Zero, top, "WorkerW", null);
                return true;
            }, IntPtr.Zero);
            return result;
        }

        public void TogglePause()
        {
            if (_video == null || !IsVideo(_video)) return;
            Paused = !Paused;
            if (Paused) PauseVideo(true); else if (!_suspended) ResumeVideo();
            App.Config.WallpaperPaused = Paused;
            App.Config.Save();
        }

        public void Stop()
        {
            CancelFrame();
            _position = 0;
            _player?.Dispose();
            _player = null;
            _surface?.SetFrame(null);
            _video = null;
            _surface?.DestroyHandle();
            _surface = null;
        }

        public void Dispose()
        {
            _watcher?.Dispose();
            _watcher = null;
            Stop();
        }

        /// <summary>Black child window the video is rendered into.</summary>
        private sealed class Surface : NativeWindow
        {
            [DllImport("gdi32.dll")] private static extern IntPtr GetStockObject(int i);
            [DllImport("user32.dll")] private static extern int FillRect(IntPtr hdc, ref RECT r, IntPtr brush);
            [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr h, out RECT r);
            [StructLayout(LayoutKind.Sequential)] private struct RECT { public int L, T, R, B; }

            public Surface(IntPtr parent, int w, int h, bool layered)
            {
                CreateHandle(new CreateParams
                {
                    Caption = "WinBarWallpaper",
                    Parent = parent,
                    Style = 0x40000000 | 0x10000000 | 0x04000000 | 0x02000000, // WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS | WS_CLIPCHILDREN
                    ExStyle = layered ? 0x00080000 : 0,                         // WS_EX_LAYERED
                    Width = w, Height = h,
                });
            }

            private System.Drawing.Bitmap? _frame;
            internal bool HasFrame => _frame != null;
            [DllImport("user32.dll")] private static extern bool InvalidateRect(IntPtr h, IntPtr rect, bool erase);
            [DllImport("user32.dll")] private static extern IntPtr BeginPaint(IntPtr h, out PAINT paint);
            [DllImport("user32.dll")] private static extern bool EndPaint(IntPtr h, ref PAINT paint);
            [StructLayout(LayoutKind.Sequential, Size = 80)] private struct PAINT { public IntPtr Hdc; }

            internal void SetFrame(System.Drawing.Bitmap? frame)
            {
                _frame?.Dispose();
                _frame = frame;
                if (frame != null) InvalidateRect(Handle, IntPtr.Zero, true);
            }

            protected override void WndProc(ref Message m)
            {
                if (_frame != null && m.Msg == 15)
                {
                    var dc = BeginPaint(Handle, out var paint);
                    try
                    {
                        if (dc != IntPtr.Zero)
                        {
                            using var g = System.Drawing.Graphics.FromHdc(dc);
                            g.DrawImageUnscaled(_frame, 0, 0);
                        }
                    }
                    finally { EndPaint(Handle, ref paint); }
                    m.Result = IntPtr.Zero;
                    return;
                }
                if (_frame != null && m.Msg == 20) { m.Result = (IntPtr)1; return; }
                if (m.Msg == 0x0014 /*WM_ERASEBKGND*/)
                {
                    GetClientRect(Handle, out var r);
                    FillRect(m.WParam, ref r, GetStockObject(4 /*BLACK_BRUSH*/));
                    m.Result = (IntPtr)1;
                    return;
                }
                base.WndProc(ref m);
            }
        }

        #region MFPlay

        [StructLayout(LayoutKind.Sequential)] internal struct SIZE { public int cx, cy; }
        [StructLayout(LayoutKind.Sequential)] internal struct NormalizedRect { public float Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Explicit, Size = 24)] internal struct PROPVARIANT { [FieldOffset(0)] public ushort vt; [FieldOffset(8)] public long hVal; }

        [ComImport, Guid("A714590A-58AF-430a-85BF-44F5EC838D85"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IMFPMediaPlayer
        {
            [PreserveSig] int Play();
            [PreserveSig] int Pause();
            [PreserveSig] int Stop();
            [PreserveSig] int FrameStep();
            [PreserveSig] int SetPosition(ref Guid positionType, ref PROPVARIANT position);
            [PreserveSig] int GetPosition(ref Guid positionType, out PROPVARIANT position);
            [PreserveSig] int GetDuration(ref Guid positionType, out PROPVARIANT duration);
            [PreserveSig] int SetRate(float rate);
            [PreserveSig] int GetRate(out float rate);
            [PreserveSig] int GetSupportedRates(bool forward, out float slowest, out float fastest);
            [PreserveSig] int GetState(out int state);
            [PreserveSig] int CreateMediaItemFromURL([MarshalAs(UnmanagedType.LPWStr)] string url, bool sync, IntPtr userData, out IntPtr item);
            [PreserveSig] int CreateMediaItemFromObject(IntPtr obj, bool sync, IntPtr userData, out IntPtr item);
            [PreserveSig] int SetMediaItem(IntPtr item);
            [PreserveSig] int ClearMediaItem();
            [PreserveSig] int GetMediaItem(out IntPtr item);
            [PreserveSig] int GetVolume(out float volume);
            [PreserveSig] int SetVolume(float volume);
            [PreserveSig] int GetBalance(out float balance);
            [PreserveSig] int SetBalance(float balance);
            [PreserveSig] int GetMute(out bool mute);
            [PreserveSig] int SetMute(bool mute);
            [PreserveSig] int GetNativeVideoSize(out SIZE video, out SIZE arVideo);
            [PreserveSig] int GetIdealVideoSize(out SIZE min, out SIZE max);
            [PreserveSig] int SetVideoSourceRect(ref NormalizedRect rect);
            [PreserveSig] int GetVideoSourceRect(out NormalizedRect rect);
            [PreserveSig] int SetAspectRatioMode(int mode);
            [PreserveSig] int GetAspectRatioMode(out int mode);
            [PreserveSig] int GetVideoWindow(out IntPtr hwnd);
            [PreserveSig] int UpdateVideo();
            [PreserveSig] int SetBorderColor(uint color);
            [PreserveSig] int GetBorderColor(out uint color);
            [PreserveSig] int InsertEffect(IntPtr effect, bool optional);
            [PreserveSig] int RemoveEffect(IntPtr effect);
            [PreserveSig] int RemoveAllEffects();
            [PreserveSig] int Shutdown();
        }

        [ComImport, Guid("766C8FFB-5FDB-4fea-A28D-B912996F51BD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IMFPMediaPlayerCallback
        {
            void OnMediaPlayerEvent(IntPtr eventHeader);
        }

        [DllImport("mfplay.dll")]
        private static extern int MFPCreateMediaPlayer([MarshalAs(UnmanagedType.LPWStr)] string url, bool startPlayback, int options,
            IMFPMediaPlayerCallback callback, IntPtr hwnd, out IMFPMediaPlayer player);

        private const int EVENT_PLAY = 0, EVENT_MEDIAITEM_SET = 6, EVENT_ERROR = 10, EVENT_PLAYBACK_ENDED = 11;

        /// <summary>Muted, looping MFPlay player that crops the video to fill its window.</summary>
        [ComVisible(true)]
        internal sealed class Player : IMFPMediaPlayerCallback, IDisposable
        {
            private IMFPMediaPlayer? _mp;
            private readonly IntPtr _hwnd;
            private bool _paused;
            private float _speed = 1;

            private long _seek;
            private Action? _onPlay;
            public long Position
            {
                get
                {
                    var type = Guid.Empty;
                    return _mp != null && _mp.GetPosition(ref type, out var p) >= 0 ? Math.Max(0, p.hVal) : 0;
                }
            }

            public Player(string url, IntPtr hwnd, bool startPaused, double speed, long seek = 0, Action? onPlay = null)
            {
                _hwnd = hwnd;
                _onPlay = onPlay;
                _seek = seek;
                _paused = startPaused;
                _speed = (float)speed;
                // Start playing either way so the first frame shows; a paused wallpaper pauses on the first PLAY event.
                int hr = MFPCreateMediaPlayer(url, true, 0, this, hwnd, out var mp);
                if (hr < 0) { Config.Log($"Wallpaper: MFPCreateMediaPlayer 0x{hr:X8}"); return; }
                _mp = mp;
                _mp.SetMute(true);
            }

            public void OnMediaPlayerEvent(IntPtr header)
            {
                if (_mp == null) return;
                int type = Marshal.ReadInt32(header);
                switch (type)
                {
                    case EVENT_MEDIAITEM_SET:
                        _mp.SetMute(true);
                        FitToWindow();
                        ApplySpeed();
                        break;
                    case EVENT_PLAY:
                        // Hold the previous still through player creation, including failed starts.
                        _onPlay?.Invoke();
                        _onPlay = null;
                        if (_seek > 0)
                        {
                            var typeId = Guid.Empty;
                            var at = new PROPVARIANT { vt = 20, hVal = _seek };
                            _seek = 0;
                            _mp.SetPosition(ref typeId, ref at);
                        }
                        FitToWindow();
                        ApplySpeed();
                        StartLoopTimer();
                        if (_paused) _mp.Pause();
                        break;
                    case EVENT_PLAYBACK_ENDED:
                        // Fallback only: the loop timer normally rewinds before the end is reached.
                        Rewind();
                        if (!_paused) _mp.Play();
                        break;
                    case EVENT_ERROR:
                        Config.Log($"Wallpaper: playback error 0x{Marshal.ReadInt32(header, 4):X8}");
                        break;
                }
            }

            /// <summary>Crop the source like "UniformToFill" so the video covers the whole screen.</summary>
            private void FitToWindow()
            {
                if (_mp == null || _mp.GetNativeVideoSize(out var v, out _) < 0 || v.cx == 0 || v.cy == 0) return;
                double screen = (double)GetSystemMetrics(0) / GetSystemMetrics(1), video = (double)v.cx / v.cy;
                var r = new NormalizedRect { Left = 0, Top = 0, Right = 1, Bottom = 1 };
                if (video > screen) { float keep = (float)(screen / video); r.Left = (1 - keep) / 2; r.Right = r.Left + keep; }
                else if (video < screen) { float keep = (float)(video / screen); r.Top = (1 - keep) / 2; r.Bottom = r.Top + keep; }
                _mp.SetAspectRatioMode(0 /*MFVideoARMode_None: stretch the cropped source*/);
                _mp.SetVideoSourceRect(ref r);
                _mp.UpdateVideo();
            }

            public void SetSpeed(double speed)
            {
                _speed = (float)speed;
                ApplySpeed();
            }

            private void ApplySpeed()
            {
                if (_mp == null || _mp.GetRate(out var now) < 0 || Math.Abs(now - _speed) < 0.001) return;
                float rate = _speed;
                if (_mp.GetSupportedRates(true, out var slowest, out var fastest) >= 0) rate = Math.Clamp(rate, Math.Max(slowest, 0.01f), Math.Max(fastest, 0.01f));
                int hr = _mp.SetRate(rate);
                if (hr < 0) Config.Log($"Wallpaper: SetRate({rate}) 0x{hr:X8}");
            }

            private void Rewind()
            {
                var type = Guid.Empty;   // MFP_POSITIONTYPE_100NS
                var zero = new PROPVARIANT { vt = 20 /*VT_I8*/, hVal = 0 };
                _mp?.SetPosition(ref type, ref zero);
            }

            /// <summary>
            /// Letting the clip reach its end stops the session and blanks the video window for a moment,
            /// so jump back to the start just before the last frame instead.
            /// </summary>
            private const long LoopLead = 150 * 10_000;   // 150 ms in 100-ns units
            private long _duration;
            private System.Windows.Threading.DispatcherTimer? _loopTimer;

            private void StartLoopTimer()
            {
                if (_loopTimer != null) return;
                _loopTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
                _loopTimer.Tick += (s, e) =>
                {
                    if (_mp == null || _paused) { _loopTimer.Stop(); return; }
                    var type = Guid.Empty;
                    if (_duration <= 0 && _mp.GetDuration(ref type, out var d) >= 0) _duration = d.hVal;
                    if (_duration <= LoopLead || _mp.GetPosition(ref type, out var pos) < 0) return;
                    if (pos.hVal >= _duration - LoopLead) Rewind();
                    // Look again shortly before the end, not every 30 ms all through the clip.
                    // Media time runs at the playback speed: at 0.25x a second of clip takes four.
                    long leftMs = (long)((_duration - LoopLead - pos.hVal) / 10_000 / Math.Max(_speed, 0.05f));
                    var next = TimeSpan.FromMilliseconds(Math.Clamp(leftMs - 60, 30, 2000));
                    if (Math.Abs((_loopTimer.Interval - next).TotalMilliseconds) > 20) _loopTimer.Interval = next;
                };
                _loopTimer.Start();
            }

            public void Play() { _paused = false; _mp?.Play(); _loopTimer?.Start(); }
            public void Pause() { _paused = true; _mp?.Pause(); }

            public void Dispose()
            {
                _loopTimer?.Stop();
                _onPlay = null;
                if (_mp == null) return;
                _mp.Shutdown();
                Marshal.ReleaseComObject(_mp);
                _mp = null;
            }
        }

        #endregion
    }
}
