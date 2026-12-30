using System;
using System.Text;

namespace WinBar;

// Shell copy dialogs can be owned windows without an independent taskbar
// button. Limit this fallback to the exact Windows operation window class.
internal sealed class FileOperationActivity
{
    private LiveActivity? _finished;
    private IntPtr _lastWindow;

    internal static IntPtr Find()
    {
        IntPtr handle = IntPtr.Zero;
        for (int i = 0; i < 8; i++)
        {
            handle = Native.FindWindowEx(IntPtr.Zero, handle, LiveActivity.OperationClass, null);
            if (handle == IntPtr.Zero || Native.IsWindowVisible(handle)) return handle;
        }
        return IntPtr.Zero;
    }

    internal LiveActivity? Read(DateTimeOffset now)
    {
        var handle = Find();
        LiveActivity? current = null;
        if (handle != IntPtr.Zero && Native.ClassOf(handle) == LiveActivity.OperationClass)
        {
            var title = new StringBuilder(384);
            ManagedShell.Interop.NativeMethods.GetWindowText(handle, title, title.Capacity);
            current = LiveActivity.FromWindow(LiveSource.Explorer, 0, 0, title.ToString(), now);
        }
        return Update(current, handle, now);
    }

    internal LiveActivity? Update(LiveActivity? current, IntPtr handle, DateTimeOffset now)
    {
        // Never promote a cancelled operation to success simply because the
        // dialog disappeared. Retain only an actual 100% edge, once per job.
        if (current != null && (current.Phase != LivePhase.Complete || _lastWindow != handle))
            _finished = null;
        _lastWindow = handle;
        if (current is { Phase: not LivePhase.Complete }) return current;
        _finished ??= current;
        return _finished != null && now - _finished.Updated < TimeSpan.FromSeconds(10) ? _finished : null;
    }
}
