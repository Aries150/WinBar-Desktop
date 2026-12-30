using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;

namespace WinBar
{
    /// <summary>One program's audio, with every session it has on the output device (a browser often has several).</summary>
    internal sealed class AppAudio
    {
        public int Pid;
        public string Key = "";            // exe path, or "system" for Windows' own sounds
        public string Name = "";
        public string? ExePath;
        public bool IsSystem;
        public int Volume;                  // 0–100, of the loudest session
        public bool Muted;
        internal readonly List<object> Sessions = new();   // ISimpleAudioVolume
    }

    /// <summary>
    /// Minimal Core Audio wrapper: the default speakers and microphone (master volume and mute), and the
    /// per-program volumes of the output device, the same ones the Windows volume mixer shows.
    /// </summary>
    internal static partial class AudioController
    {
        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] internal class MMDeviceEnumeratorCom { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int dataFlow, int mask, out IntPtr devices);
            [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
            [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
            [PreserveSig] int RegisterEndpointNotificationCallback(IDeviceEvents listener);
            [PreserveSig] int UnregisterEndpointNotificationCallback(IDeviceEvents listener);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        }

        [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioEndpointVolume
        {
            [PreserveSig] int RegisterControlChangeNotify(IVolumeEvents listener);
            [PreserveSig] int UnregisterControlChangeNotify(IVolumeEvents listener);
            [PreserveSig] int GetChannelCount(out uint count);
            [PreserveSig] int SetMasterVolumeLevel(float level, ref Guid ctx);
            [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid ctx);
            [PreserveSig] int GetMasterVolumeLevel(out float level);
            [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
            [PreserveSig] int SetChannelVolumeLevel(uint ch, float level, ref Guid ctx);
            [PreserveSig] int SetChannelVolumeLevelScalar(uint ch, float level, ref Guid ctx);
            [PreserveSig] int GetChannelVolumeLevel(uint ch, out float level);
            [PreserveSig] int GetChannelVolumeLevelScalar(uint ch, out float level);
            [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid ctx);
            [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
        }

        [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionManager2
        {
            [PreserveSig] int GetAudioSessionControl(IntPtr guid, int flags, out IntPtr control);
            [PreserveSig] int GetSimpleAudioVolume(IntPtr guid, int flags, out IntPtr volume);
            [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessions);
        }

        [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionEnumerator
        {
            [PreserveSig] int GetCount(out int count);
            [PreserveSig] int GetSession(int index, out IAudioSessionControl2 session);
        }

        [ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionControl2
        {
            // IAudioSessionControl
            [PreserveSig] int GetState(out int state);
            [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string name);
            [PreserveSig] int SetDisplayName(string name, ref Guid ctx);
            [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string path);
            [PreserveSig] int SetIconPath(string path, ref Guid ctx);
            [PreserveSig] int GetGroupingParam(out Guid param);
            [PreserveSig] int SetGroupingParam(ref Guid param, ref Guid ctx);
            [PreserveSig] int RegisterAudioSessionNotification(IntPtr n);
            [PreserveSig] int UnregisterAudioSessionNotification(IntPtr n);
            // IAudioSessionControl2
            [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
            [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
            [PreserveSig] int GetProcessId(out uint pid);
            [PreserveSig] int IsSystemSoundsSession();
            [PreserveSig] int SetDuckingPreference(bool optOut);
        }

        [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ISimpleAudioVolume
        {
            [PreserveSig] int SetMasterVolume(float level, ref Guid ctx);
            [PreserveSig] int GetMasterVolume(out float level);
            [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid ctx);
            [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
        }

        private const int Render = 0, Capture = 1;

        private static IMMDevice? Device(int flow)
        {
            try
            {
                var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                // eConsole: the device Windows calls "default" in Sound settings.
                return enumerator.GetDefaultAudioEndpoint(flow, 0, out var device) == 0 ? device : null;
            }
            catch { return null; }
        }

        private static IAudioEndpointVolume? GetEndpoint(int flow = Render)
        {
            try
            {
                var device = Device(flow);
                if (device == null) return null;
                var iid = typeof(IAudioEndpointVolume).GUID;
                if (device.Activate(ref iid, 0x17 /*CLSCTX_ALL*/, IntPtr.Zero, out object o) != 0) return null;
                return (IAudioEndpointVolume)o;
            }
            catch { return null; }
        }

        private static (int volume, bool muted)? Read(IAudioEndpointVolume? ep)
        {
            if (ep == null) return null;
            if (ep.GetMasterVolumeLevelScalar(out float level) < 0 || ep.GetMute(out bool muted) < 0) return null;
            return ((int)Math.Round(level * 100), muted);
        }

        // Moving the input gain slider must never change the microphone's mute switch.
        internal static bool UnmuteOnVolumeChange(bool microphone, int volume) => !microphone && volume > 0;

        private static void Write(int flow, int? volume, bool? mute)
        {
            var ep = GetEndpoint(flow);
            if (ep == null) return;
            var ctx = Guid.Empty;
            if (volume is int v)
            {
                if (ep.SetMasterVolumeLevelScalar(Math.Clamp(v, 0, 100) / 100f, ref ctx) < 0) return;
                if (mute == null && UnmuteOnVolumeChange(flow == Capture, v)) ep.SetMute(false, ref ctx);
            }
            if (mute is bool m) ep.SetMute(m, ref ctx);
        }

        /// <summary>Speakers: (volume 0-100, muted), or null when there is no output device.</summary>
        public static (int volume, bool muted)? Get() => Read(GetEndpoint());
        public static void SetVolume(int volume) => Write(Render, volume, null);
        public static void SetMute(bool mute) => Write(Render, null, mute);

        /// <summary>Default microphone: (level 0-100, muted), or null when there is none.</summary>
        public static (int volume, bool muted)? GetMic() => Read(GetEndpoint(Capture));
        public static void SetMicVolume(int volume) => Write(Capture, volume, null);
        public static void SetMicMute(bool mute) => Write(Capture, null, mute);

        /// <summary>The programs with audio sessions on the speakers, Windows' own sounds last.</summary>
        public static List<AppAudio> Apps()
        {
            var apps = new Dictionary<string, AppAudio>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var device = Device(Render);
                if (device == null) return new();
                var iid = typeof(IAudioSessionManager2).GUID;
                if (device.Activate(ref iid, 0x17, IntPtr.Zero, out object o) != 0) return new();
                var manager = (IAudioSessionManager2)o;
                if (manager.GetSessionEnumerator(out var sessions) != 0) return new();
                sessions.GetCount(out int count);
                for (int i = 0; i < count; i++)
                {
                    if (sessions.GetSession(i, out var session) != 0 || session == null) continue;
                    session.GetState(out int state);
                    if (state == 2 /*expired*/) continue;
                    session.GetProcessId(out uint pid);
                    bool system = session.IsSystemSoundsSession() == 0;
                    string? exe = null, name;
                    if (system) name = "系统声音";
                    else
                    {
                        try
                        {
                            using var p = Process.GetProcessById((int)pid);
                            // Games and their launchers often run elevated: MainModule fails for those, the
                            // limited query below still gives the path.
                            exe = ImagePath((int)pid);
                            try { name = exe != null ? FileVersionInfo.GetVersionInfo(exe).FileDescription ?? "" : ""; } catch { name = ""; }
                            if (string.IsNullOrWhiteSpace(name)) name = p.ProcessName;
                        }
                        catch { continue; }   // the process is gone
                    }
                    string key = system ? "system" : exe ?? pid.ToString();
                    if (!apps.TryGetValue(key, out var app))
                        apps[key] = app = new AppAudio { Pid = (int)pid, Key = key, Name = name!, ExePath = exe, IsSystem = system, Muted = true };
                    var vol = (ISimpleAudioVolume)session;
                    vol.GetMasterVolume(out float level);
                    vol.GetMute(out bool muted);
                    app.Volume = Math.Max(app.Volume, (int)Math.Round(level * 100));
                    app.Muted &= muted;
                    app.Sessions.Add(vol);
                }
            }
            catch (Exception ex) { Config.Log("Audio sessions: " + ex.Message); }
            return apps.Values.OrderBy(a => a.IsSystem).ThenBy(a => a.Name, StringComparer.CurrentCulture).ToList();
        }

        [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageName(IntPtr h, int flags, System.Text.StringBuilder name, ref int size);

        private static string? ImagePath(int pid)
        {
            var h = OpenProcess(0x1000 /*PROCESS_QUERY_LIMITED_INFORMATION*/, false, pid);
            if (h == IntPtr.Zero) return null;
            try
            {
                var sb = new System.Text.StringBuilder(1024);
                int size = sb.Capacity;
                return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString() : null;
            }
            finally { CloseHandle(h); }
        }

        public static void SetAppVolume(AppAudio app, int volume)
        {
            var ctx = Guid.Empty;
            foreach (ISimpleAudioVolume s in app.Sessions)
                try
                {
                    s.SetMasterVolume(Math.Clamp(volume, 0, 100) / 100f, ref ctx);
                    if (volume > 0) s.SetMute(false, ref ctx);
                }
                catch { }
            app.Volume = volume;
            if (volume > 0) app.Muted = false;
        }

        public static void SetAppMute(AppAudio app, bool mute)
        {
            var ctx = Guid.Empty;
            foreach (ISimpleAudioVolume s in app.Sessions)
                try { s.SetMute(mute, ref ctx); } catch { }
            app.Muted = mute;
        }
    }
}
