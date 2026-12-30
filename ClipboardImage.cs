using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WinBar;

// The history owns only tightly packed pixels and a detached small preview. In particular
// no WIC decoder, source stream, clipboard object or full-size WPF visual is kept alive.
internal sealed class ClipboardImage
{
    internal const int Limit = 6;
    internal const int Budget = 48 * 1024 * 1024;
    internal readonly int Width, Height;
    internal readonly BitmapSource Preview;
    private readonly byte[] _pixels;
    internal int Size => _pixels.Length + Preview.PixelWidth * Preview.PixelHeight * 4;
    internal string Description => $"图片  ·  {Width} × {Height}";

    internal static bool Fits(int w, int h) => w is > 0 and <= 32768 && h is > 0 and <= 32768 &&
        (long)w * h * 4 + 128 * 88 * 4 <= Budget;

    internal ClipboardImage(BitmapSource source)
    {
        Width = source.PixelWidth;
        Height = source.PixelHeight;
        if (!Fits(Width, Height)) throw new InvalidDataException();
        if (source.Format != PixelFormats.Bgra32) source = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        _pixels = new byte[Width * Height * 4];
        source.CopyPixels(_pixels, Width * 4, 0);
        double scale = Math.Min(1, Math.Min(128.0 / Width, 88.0 / Height));
        int w = Math.Max(1, (int)(Width * scale)), h = Math.Max(1, (int)(Height * scale));
        var mini = new byte[w * h * 4];
        for (int y = 0; y < h; ++y)
            for (int x = 0; x < w; ++x)
                Buffer.BlockCopy(_pixels, ((y * Height / h) * Width + x * Width / w) * 4, mini, (y * w + x) * 4, 4);
        Preview = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, mini, w * 4);
        Preview.Freeze();
    }

    internal bool Same(ClipboardImage other) => Width == other.Width && Height == other.Height &&
        _pixels.AsSpan().SequenceEqual(other._pixels);

    internal BitmapSource Restore()
    {
        var bitmap = BitmapSource.Create(Width, Height, 96, 96, PixelFormats.Bgra32, null, _pixels, Width * 4);
        bitmap.Freeze();
        return bitmap;
    }

    internal static DataObject ForClipboard(BitmapSource bitmap, MemoryStream png)
    {
        var data = new DataObject();
        data.SetImage(bitmap);
        png.Position = 0;
        data.SetData("PNG", png, false);
        foreach (string mark in new[] { "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard" })
            data.SetData(mark, new MemoryStream(new byte[4]), false);
        data.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream(new byte[] { 1, 0, 0, 0 }), false);
        return data;
    }

    internal static MemoryStream Encode(BitmapSource bitmap)
    {
        var png = new MemoryStream();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        encoder.Save(png);
        return png;
    }

    [DllImport("user32.dll")] private static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardData(uint format);
    [DllImport("kernel32.dll")] private static extern UIntPtr GlobalSize(IntPtr data);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr data);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr data);

    // Check the native buffer and dimensions before WPF expands a compressed screenshot.
    // Ask for CF_DIB if the owner only offers CF_BITMAP. Windows handles that conversion.
    internal static bool WithinBudget(bool png)
    {
        if (!OpenClipboard(IntPtr.Zero)) throw new COMException();
        try
        {
            var handle = GetClipboardData(png ? (uint)DataFormats.GetDataFormat("PNG").Id : 8u);
            if (handle == IntPtr.Zero) return false;
            ulong size = GlobalSize(handle).ToUInt64();
            if (size is < 24 or > Budget) return false;
            var ptr = GlobalLock(handle);
            if (ptr == IntPtr.Zero) return false;
            try
            {
                if (png)
                    return Fits(BinaryPrimitives.ReverseEndianness(Marshal.ReadInt32(ptr, 16)),
                                BinaryPrimitives.ReverseEndianness(Marshal.ReadInt32(ptr, 20)));
                int height = Marshal.ReadInt32(ptr, 8);
                return Marshal.ReadInt32(ptr) >= 40 && height != int.MinValue &&
                       Fits(Marshal.ReadInt32(ptr, 4), Math.Abs(height));
            }
            finally { GlobalUnlock(handle); }
        }
        finally { CloseClipboard(); }
    }

    internal static ClipboardImage DecodePng(Stream data)
    {
        data.Position = 0;
        var source = new PngBitmapDecoder(data, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.None);
        return new ClipboardImage(source.Frames[0]);
    }
}
