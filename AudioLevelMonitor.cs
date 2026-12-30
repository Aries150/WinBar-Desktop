using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Threading;

namespace WinBar;

internal static partial class AudioController
{
    [ComVisible(true), Guid("657804FA-D6AD-4496-8A60-352752AF4F89"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IVolumeEvents
    {
        [PreserveSig] int OnNotify(IntPtr data);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PropertyKey { public Guid Format; public uint Id; }

    [ComVisible(true), Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IDeviceEvents
    {
        [PreserveSig] int OnDeviceStateChanged(IntPtr id, uint state);
        [PreserveSig] int OnDeviceAdded(IntPtr id);
        [PreserveSig] int OnDeviceRemoved(IntPtr id);
        [PreserveSig] int OnDefaultDeviceChanged(int flow, int role, IntPtr id);
        [PreserveSig] int OnPropertyValueChanged(IntPtr id, PropertyKey key);
    }

    // No audio streams or microphone access. Core Audio's callback threads only
    // signal the dispatcher. All COM reads and unregistration stay outside callbacks.
    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    internal sealed class LevelMonitor(Dispatcher ui, Action<(int volume, bool muted), bool> report)
        : IVolumeEvents, IDeviceEvents, IDisposable
    {
        private const int Changed = 1, Reconnect = 2;
        private IMMDeviceEnumerator? _devices;
        private IAudioEndpointVolume? _output;
        private int _queued;
        private volatile bool _disposed;
        internal bool Listening => _output != null;
        internal bool FollowsDefault => _devices != null;

        internal void Start()
        {
            if (_disposed) return;
            if (_devices == null)
            {
                try
                {
                    var devices = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                    if (devices.RegisterEndpointNotificationCallback(this) >= 0) _devices = devices;
                }
                catch (Exception ex) { Config.Log("Audio device notifications: " + ex.GetType().Name); }
            }
            Disconnect();
            try
            {
                var ep = GetEndpoint();
                if (ep != null && ep.RegisterControlChangeNotify(this) >= 0) _output = ep;
                if (Read(ep) is { } level) report(level, true);
            }
            catch (Exception ex) { Config.Log("Audio level notifications: " + ex.GetType().Name); }
        }

        private void Signal(int flags)
        {
            if (_disposed || Interlocked.Or(ref _queued, flags) != 0) return;
            try { ui.BeginInvoke(DispatcherPriority.Input, Apply); }
            catch (InvalidOperationException) { Interlocked.Exchange(ref _queued, 0); }
        }

        private void Apply()
        {
            int flags = Interlocked.Exchange(ref _queued, 0);
            if (_disposed) return;
            if ((flags & Reconnect) != 0) { Start(); return; }
            try
            {
                if (Read(_output) is { } level) report(level, false);
                else Disconnect();
            }
            catch (COMException) { Disconnect(); }
        }

        int IVolumeEvents.OnNotify(IntPtr data) { Signal(Changed); return 0; }
        int IDeviceEvents.OnDefaultDeviceChanged(int flow, int role, IntPtr id)
        {
            if (flow == Render && role == 0) Signal(Reconnect);
            return 0;
        }
        int IDeviceEvents.OnDeviceStateChanged(IntPtr id, uint state) => 0;
        int IDeviceEvents.OnDeviceAdded(IntPtr id) => 0;
        int IDeviceEvents.OnDeviceRemoved(IntPtr id) => 0;
        int IDeviceEvents.OnPropertyValueChanged(IntPtr id, PropertyKey key) => 0;

        private void Disconnect()
        {
            try { _output?.UnregisterControlChangeNotify(this); }
            catch (COMException) { }
            _output = null;
        }

        public void Dispose()
        {
            _disposed = true;
            try { _devices?.UnregisterEndpointNotificationCallback(this); }
            catch (COMException) { }
            _devices = null;
            Disconnect();
        }
    }
}
