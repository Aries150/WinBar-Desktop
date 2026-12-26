using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace WinBar;

// One frame only. Source Reader runs on an MTA worker and owns no desktop window or audio renderer.
internal static class WallpaperReader
{
    private const int Video = -4; // MF_SOURCE_READER_FIRST_VIDEO_STREAM
    private static readonly Guid Processing = new("fb394f3d-ccf1-42ee-bbb3-f9b845d5681d");
    private static readonly Guid Major = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid Subtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid FrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d");
    private static readonly Guid Stride = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    private static readonly Guid VideoType = new("73646976-0000-0010-8000-00aa00389b71");
    private static readonly Guid Rgb32 = new("00000016-0000-0010-8000-00aa00389b71");

    [DllImport("mfplat.dll", PreserveSig=false)] private static extern void MFStartup(int version, int flags);
    [DllImport("mfplat.dll")] private static extern int MFShutdown();
    [DllImport("mfplat.dll", PreserveSig=false)] private static extern void MFCreateAttributes(out IAttributes attributes, int count);
    [DllImport("mfplat.dll", PreserveSig=false)] private static extern void MFCreateMediaType(out IMediaType type);
    [DllImport("mfreadwrite.dll", CharSet=CharSet.Unicode, ExactSpelling=true, PreserveSig=false)]
    private static extern void MFCreateSourceReaderFromURL(string url, IAttributes attributes, out IReader reader);

    // Vtable order from mfobjects.h and mfreadwrite.h. Only called slots have typed parameters.
    [ComImport, Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAttributes
    {
        void Item(); void ItemType(); void CompareItem(); void CompareAll(); void UInt32(); void UInt64();
        void Double(); void GuidValue(); void StringLength(); void StringValue(); void AllocatedString();
        void BlobSize(); void Blob(); void AllocatedBlob(); void Unknown(); void SetItem(); void Delete(); void Clear();
        void SetUInt32(in Guid key, int value);
        void SetUInt64(); void SetDouble(); void SetGuid(); void SetString(); void SetBlob();
        void SetUnknown(in Guid key, [MarshalAs(UnmanagedType.IUnknown)] object value);
    }
    [ComImport, Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMediaType
    {
        void Item(); void ItemType(); void CompareItem(); void CompareAll();
        [PreserveSig] int GetUInt32(in Guid key, out int value);
        void GetUInt64(in Guid key, out ulong value);
        void Double(); void GuidValue(); void StringLength(); void StringValue(); void AllocatedString();
        void BlobSize(); void Blob(); void AllocatedBlob(); void Unknown(); void SetItem(); void Delete(); void Clear();
        void SetUInt32(); void SetUInt64(); void SetDouble();
        void SetGuid(in Guid key, in Guid value);
    }
    [ComImport, Guid("70ae66f2-c809-4e4f-8915-bdcb406b7993"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IReader
    {
        void Selected(); void Select(int stream, int selected); void NativeType();
        void Current(int stream, out IMediaType type);
        void SetType(int stream, IntPtr reserved, IMediaType type);
        void Seek(in Guid format, in VideoWallpaper.PROPVARIANT position);
        void Read(int stream, int flags, out int actual, out int result, out long timestamp, out ISample? sample);
    }
    [ComImport, Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISample
    {
        // 30 inherited IMFAttributes slots.
        void A01(); void A02(); void A03(); void A04(); void A05(); void A06(); void A07(); void A08(); void A09(); void A10();
        void A11(); void A12(); void A13(); void A14(); void A15(); void A16(); void A17(); void A18(); void A19(); void A20();
        void A21(); void A22(); void A23(); void A24(); void A25(); void A26(); void A27(); void A28(); void A29(); void A30();
        void Flags(); void SetFlags(); void Time(); void SetTime();
        [PreserveSig] int Duration(out long ticks);
        void SetDuration(); void Count(); void At();
        void Contiguous(out IBuffer buffer);
    }
    [ComImport, Guid("045fa593-8799-42b8-bc8d-8968c6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IBuffer
    {
        void Lock(out IntPtr data, out int capacity, out int length);
        void Unlock();
    }

    [ComImport, Guid("33ae5ea6-4316-436f-8ddd-d73d22f829ec"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IBuffer2D
    {
        void Lock2D(); void Unlock2D(); void Scanline(); void IsContiguous(); void Size(); void CopyTo(); void CopyFrom();
        void Lock2DSize(int flags, out IntPtr firstRow, out int pitch, out IntPtr start, out uint length);
    }

    private static Bitmap CopyImage(IBuffer2D buffer, int width, int height, int w, int h)
    {
        // GPU buffers may be top-down even when the media type advertises a negative default stride.
        buffer.Lock2DSize(1, out var row, out int pitch, out var start, out uint length);
        try
        {
            long top = row.ToInt64() - start.ToInt64(), bottom = top + (long)pitch * (height - 1);
            if (start == IntPtr.Zero || row == IntPtr.Zero || Math.Abs((long)pitch) < width * 4 ||
                Math.Min(top, bottom) < 0 || Math.Max(top, bottom) + width * 4 > length)
                throw new InvalidDataException();
            using var bitmap = new Bitmap(width, height, pitch, PixelFormat.Format32bppRgb, row);
            return VideoWallpaper.Cover(bitmap, w, h);
        }
        finally { buffer.Unlock2D(); }
    }

    private static readonly Guid AdvancedProcessing = new("0f81da2c-b537-4672-a8b2-a681b17307a3");
    private static readonly Guid DeviceManager = new("ec822da2-e1e9-4b29-a0d8-563c719f5269");

    [DllImport("d3d11.dll", PreserveSig = false)]
    private static extern void D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, uint flags,
        IntPtr levels, uint count, uint sdk, [MarshalAs(UnmanagedType.IUnknown)] out object device, IntPtr level, IntPtr context);
    [DllImport("mfplat.dll", PreserveSig = false)]
    private static extern void MFCreateDXGIDeviceManager(out uint token, out IDxgiManager manager);

    [ComImport, Guid("eb533d5d-2db6-40f8-97a9-494692014f07"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDxgiManager
    {
        void Close(); void Service(); void Lock(); void Open();
        void ResetDevice([MarshalAs(UnmanagedType.IUnknown)] object device, uint token);
    }
    [ComImport, Guid("9b7e4e00-342c-4106-a19f-4f2704f689f0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMultithread
    {
        void Enter(); void Leave();
        [PreserveSig] int SetMultithreadProtected(int enabled);
    }

    // Let the reader own the device only until the chosen frame has been copied to GDI.
    private static void EnableAcceleration(IAttributes settings)
    {
        const int Hardware = 1, SdkVersion = 7;
        const uint VideoSupport = 0x800, BgraSupport = 0x20;
        D3D11CreateDevice(IntPtr.Zero, Hardware, IntPtr.Zero, VideoSupport | BgraSupport, IntPtr.Zero, 0,
            SdkVersion, out var device, IntPtr.Zero, IntPtr.Zero);
        try
        {
            ((IMultithread)device).SetMultithreadProtected(1);
            MFCreateDXGIDeviceManager(out uint token, out var manager);
            try
            {
                manager.ResetDevice(device, token);
                settings.SetUnknown(DeviceManager, manager);
                settings.SetUInt32(AdvancedProcessing, 1);
            }
            finally { Marshal.ReleaseComObject(manager); }
        }
        finally { Marshal.ReleaseComObject(device); }
    }

    internal static Bitmap Read(string path, long ticks, int w, int h, CancellationToken token = default)
    {
        // First-frame startup does not need a graphics device. A seek may require decoding
        // hundreds of frames from the preceding key frame. Prefer DXVA for that work.
        if (ticks > 0)
        {
            try { return ReadCore(path, ticks, w, h, true, token); }
            catch (Exception ex) when (ex is COMException or InvalidCastException or InvalidDataException
                or NotSupportedException or ArgumentException or EntryPointNotFoundException or DllNotFoundException)
            {
                token.ThrowIfCancellationRequested();
                Config.Log("Wallpaper: software decoding fallback " + ex.GetType().Name);
            }
        }
        return ReadCore(path, ticks, w, h, false, token);
    }

    internal static Bitmap ReadCore(string path, long ticks, int w, int h, bool accelerate, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        MFStartup(0x20070, 0);
        IReader? reader = null;
        IAttributes? attributes = null;
        IMediaType? output = null, actual = null;
        try
        {
            MFCreateAttributes(out attributes, 2);
            if (accelerate) EnableAcceleration(attributes);
            else attributes.SetUInt32(Processing, 1);
            MFCreateSourceReaderFromURL(path, attributes, out reader);
            reader.Select(-2, 0);
            reader.Select(Video, 1);
            MFCreateMediaType(out output);
            output.SetGuid(Major, VideoType);
            output.SetGuid(Subtype, Rgb32);
            reader.SetType(Video, IntPtr.Zero, output);
            reader.Current(Video, out actual);
            actual.GetUInt64(FrameSize, out ulong size);
            int width = (int)(size >> 32), height = (int)(size & uint.MaxValue);
            if (width is < 1 or > 16384 || height is < 1 or > 16384) throw new InvalidDataException();
            if (actual.GetUInt32(Stride, out int pitch) < 0) pitch = -width * 4;
            if (Math.Abs((long)pitch) < width * 4) throw new InvalidDataException();
            if (ticks > 0) reader.Seek(Guid.Empty, new VideoWallpaper.PROPVARIANT { vt = 20, hVal = ticks });
            // Never replace the pause image with an unrelated frame on an unusually long GOP.
            // If we cannot reach it within budget, keep the paused player in place.
            long deadline = Environment.TickCount64 + 7500;
            for (int i = 0; i < 1200 && Environment.TickCount64 < deadline; i++)
            {
                token.ThrowIfCancellationRequested();
                reader.Read(Video, 0, out _, out int flags, out long time, out var sample);
                try
                {
                    if ((flags & 3) != 0) break;
                    if (sample == null) continue;
                    if (time < ticks)
                    {
                        if (sample.Duration(out long duration) < 0 || duration <= 0) duration = 200000;
                        if (ticks - time >= duration) continue;
                    }
                    token.ThrowIfCancellationRequested();
                    sample.Contiguous(out var buffer);
                    try
                    {
                        if (buffer is IBuffer2D surface) return CopyImage(surface, width, height, w, h);
                        if (accelerate) throw new InvalidDataException("Unavailable video surface stride");
                        buffer.Lock(out var data, out _, out int length);
                        try
                        {
                            if (data == IntPtr.Zero || Math.Abs((long)pitch) * height > length) throw new InvalidDataException();
                            if (pitch < 0) data += -pitch * (height - 1);
                            using var bitmap = new Bitmap(width, height, pitch, PixelFormat.Format32bppRgb, data);
                            return VideoWallpaper.Cover(bitmap, w, h);
                        }
                        finally { buffer.Unlock(); }
                    }
                    finally { Marshal.ReleaseComObject(buffer); }
                }
                finally { if (sample != null) Marshal.ReleaseComObject(sample); }
            }
            throw new InvalidDataException("No video frame available");
        }
        finally
        {
            if (actual != null) Marshal.ReleaseComObject(actual);
            if (output != null) Marshal.ReleaseComObject(output);
            if (reader != null) Marshal.ReleaseComObject(reader);
            if (attributes != null) Marshal.ReleaseComObject(attributes);
            MFShutdown();
        }
    }
}
