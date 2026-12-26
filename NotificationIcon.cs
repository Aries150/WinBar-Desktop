using System;
using System.Buffers;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WinBar
{
    internal static class NotificationIcon
    {
        // Some Windows tile assets use only the middle third of the image for the logo.
        // Request enough pixels for high DPI and trim at native resolution before scaling.
        internal const int RequestPixels = 256;

        internal static BitmapSource? Decode(Stream stream)
        {
            var frame = BitmapFrame.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.None);
            int width = frame.PixelWidth, height = frame.PixelHeight;
            if (width <= 0 || height <= 0 || (long)width * height > 4_194_304) return null;
            BitmapSource source = frame.Format == PixelFormats.Pbgra32 ? frame
                : new FormatConvertedBitmap(frame, PixelFormats.Pbgra32, null, 0);
            int stride = width * 4;
            var pixels = ArrayPool<byte>.Shared.Rent(stride * height);
            try
            {
                source.CopyPixels(pixels, stride, 0);
                int left = width, top = height, right = -1, bottom = -1;
                for (int y = 0; y < height; y++)
                    for (int x = 0; x < width; x++)
                    {
                        if (pixels[y * stride + x * 4 + 3] == 0) continue;
                        left = Math.Min(left, x);
                        top = Math.Min(top, y);
                        right = Math.Max(right, x);
                        bottom = Math.Max(bottom, y);
                    }
                if (right < 0) return null; // use the sender's initial instead of a blank image

                // Cache only the visible rectangle, detached from the WinRT stream.
                int w = right - left + 1, h = bottom - top + 1;
                if (w != width || top != 0)
                    for (int y = 0; y < h; y++)
                        Buffer.BlockCopy(pixels, (top + y) * stride + left * 4, pixels, y * w * 4, w * 4);
                var result = BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, pixels, w * 4);
                result.Freeze();
                return result;
            }
            finally { ArrayPool<byte>.Shared.Return(pixels); }
        }
    }
}
