using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace WinBar;

internal sealed partial class VideoWallpaper
{
    private long _position;
    private CancellationTokenSource? _frameWork;

    private void CancelFrame()
    {
        _frameWork?.Cancel();
        _frameWork = null;
    }
    private static readonly SemaphoreSlim FrameDecoder = new(1);
    internal bool StaticImage => _video != null && !IsVideo(_video);
    internal string State => _video == null ? "已关闭" : !IsVideo(_video) ? "静态图片"
        : _player == null ? HasStill ? "静态帧 · 播放器已释放" : "正在加载" : Paused ? "已暂停" : _suspended ? "节能暂停" : "播放中";

    private void ResumeVideo()
    {
        CancelFrame();
        if (_video == null || _surface == null || !IsVideo(_video)) return;
        if (_player != null) { _player.Play(); return; }
        var surface = _surface;
        _player = new Player(_video, surface.Handle, false, SpeedOf(_video), _position,
            () => surface.SetFrame(null));
    }

    private void PauseVideo(bool manual)
    {
        if (_player == null) return;
        _player.Pause();
        Freeze(manual ? 350 : 45000);
    }

    // Decode only the wallpaper source, never sample visible screen pixels or other windows.
    private async void Freeze(int delayMs = 0)
    {
        if (_video is not { } video || _surface == null) return;
        CancelFrame();
        using var pending = _frameWork = new CancellationTokenSource();
        var token = pending.Token;
        bool entered = false;
        long pos = _position;
        try
        {
            if (delayMs > 0) await Task.Delay(delayMs, token);
            if (token.IsCancellationRequested) return;
            pos = _player?.Position ?? _position;
            int w = GetSystemMetrics(0), h = GetSystemMetrics(1);
            await FrameDecoder.WaitAsync(token);
            entered = true;
            var frame = await Task.Run(() => DecodeFrame(video, pos, w, h, token), token);
            if (token.IsCancellationRequested || _surface == null) { frame.Dispose(); return; }
            _position = pos;
            _player?.Dispose();
            _player = null;
            _surface.SetFrame(frame);
            Config.Log("Wallpaper: still frame ready");
        }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested) return;
            Config.Log("Wallpaper still: " + ex.GetType().Name);
            // Some legacy formats are playable but cannot be edited. Keep the original pause.
            if (_player == null && IsVideo(video) && _surface != null)
                _player = new Player(video, _surface.Handle, true, SpeedOf(video), pos);
            else if (!IsVideo(video)) Stop();
        }
        finally
        {
            if (entered) FrameDecoder.Release();
            if (_frameWork == pending) _frameWork = null;
        }
    }

    internal static Bitmap DecodeFrame(string path, long ticks, int w, int h, CancellationToken token = default)
    {
        if (IsVideo(path)) return WallpaperReader.Read(path, ticks, w, h, token);
        using var image = Image.FromFile(path);
        return Cover(image, w, h);
    }

    internal static Bitmap Cover(Image image, int w, int h)
    {
        var result = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        try
        {
            using var g = Graphics.FromImage(result);
            if (w == image.Width && h == image.Height && (image.PixelFormat & PixelFormat.Alpha) == 0
                && (image.PixelFormat & PixelFormat.Indexed) == 0)
            {
                g.DrawImageUnscaled(image, 0, 0);
                return result;
            }
            g.Clear(Color.Black);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            double factor = Math.Max((double)w / image.Width, (double)h / image.Height);
            int width = (int)Math.Ceiling(image.Width * factor), height = (int)Math.Ceiling(image.Height * factor);
            g.DrawImage(image, (w - width) / 2, (h - height) / 2, width, height);
            return result;
        }
        catch { result.Dispose(); throw; }
    }
}
