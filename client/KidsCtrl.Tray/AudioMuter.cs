using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace KidsCtrl.Tray;

/// <summary>
/// Mutes the session's programs during downtime and unmutes them afterwards, through Core Audio's per-program volume (the
/// Volume mixer's sessions). Programs keep running behind the downtime screen, so a video would otherwise keep playing.
/// Only what it muted is unmuted later, by instance ID, kept in agent.db so that a restarted screen still knows them.
/// System sounds are left alone. Devices without per-program volume (a remote desktop's "Remote Audio") are muted as a
/// whole (IAudioEndpointVolume), recorded as "endpoint:" + ID.
/// </summary>
public static partial class AudioMuter
{
    const string EndpointPrefix = "endpoint:";

    /// <summary>Everything not muted yet, except <paramref name="exceptPid"/>. Returns what it muted.</summary>
    public static List<string> MuteAll(int exceptPid)
    {
        var muted = new List<string>();
        ForEachDevice((deviceId, device, sessions) =>
        {
            bool needDeviceMute = false;
            foreach (var (control, volume, id) in sessions)
            {
                if (control.IsSystemSoundsSession() == 0) continue; // S_OK: Windows' system sounds
                if (control.GetProcessId(out var pid) == 0 && pid == exceptPid) continue;
                if (volume is null) { needDeviceMute = true; continue; }
                if (volume.GetMute(out var isMuted) != 0 || isMuted) continue;
                var context = Guid.Empty;
                if (volume.SetMute(true, ref context) == 0) muted.Add(id);
            }
            if (needDeviceMute && Endpoint(device) is { } endpoint && endpoint.GetMute(out var deviceMuted) == 0 && !deviceMuted
                && endpoint.SetMute(true, IntPtr.Zero) == 0)
                muted.Add(EndpointPrefix + deviceId);
        });
        return muted;
    }

    /// <summary>Gone IDs are skipped.</summary>
    public static void Unmute(IReadOnlyCollection<string> ids)
    {
        if (ids.Count == 0) return;
        var set = new HashSet<string>(ids, StringComparer.Ordinal);
        ForEachDevice((deviceId, device, sessions) =>
        {
            foreach (var (_, volume, id) in sessions)
            {
                if (volume is null || !set.Contains(id)) continue;
                var context = Guid.Empty;
                volume.SetMute(false, ref context);
            }
            if (set.Contains(EndpointPrefix + deviceId)) Endpoint(device)?.SetMute(false, IntPtr.Zero);
        });
    }

    static IAudioEndpointVolume? Endpoint(IMMDevice device) => Activate(device, IID_IAudioEndpointVolume) as IAudioEndpointVolume;

    /// <summary>IMMDevice.Activate, as a managed object. Null when it fails.</summary>
    static object? Activate(IMMDevice device, Guid iid) =>
        device.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out var unknown) == 0 ? Wrap(unknown) : null;

    /// <summary>A COM pointer as a managed object, which holds its own reference: the caller's is released.</summary>
    static object? Wrap(IntPtr unknown)
    {
        if (unknown == IntPtr.Zero) return null;
        try { return Com.GetOrCreateObjectForComInstance(unknown, CreateObjectFlags.None); }
        finally { Marshal.Release(unknown); }
    }

    /// <summary>
    /// Every active playback device with its sessions: the control, the per-program volume (null when the device has none)
    /// and the instance ID.
    /// </summary>
    static void ForEachDevice(Action<string, IMMDevice, List<(IAudioSessionControl2 Control, ISimpleAudioVolume? Volume, string Id)>> action)
    {
        if (CoCreateInstance(CLSID_MMDeviceEnumerator, IntPtr.Zero, CLSCTX_ALL, IID_IMMDeviceEnumerator, out var raw) != 0) return;
        if (Wrap(raw) is not IMMDeviceEnumerator enumerator) return;
        try
        {
            if (enumerator.EnumAudioEndpoints(EDataFlow.Render, DEVICE_STATE_ACTIVE, out var devices) != 0) return;
            devices.GetCount(out var deviceCount);
            for (uint d = 0; d < deviceCount; d++)
            {
                if (devices.Item(d, out var device) != 0 || device.GetId(out var deviceId) != 0) continue;
                if (Activate(device, IID_IAudioSessionManager2) is not IAudioSessionManager2 manager) continue;
                if (manager.GetSessionEnumerator(out var enumSessions) != 0) continue;
                enumSessions.GetCount(out var count);
                var sessions = new List<(IAudioSessionControl2, ISimpleAudioVolume?, string)>();
                for (int i = 0; i < count; i++)
                {
                    if (enumSessions.GetSession(i, out var session) != 0) continue;
                    try
                    {
                        var control = Wrap(session);
                        if (control is not IAudioSessionControl2 control2) continue;
                        if (control2.GetSessionInstanceIdentifier(out var idPtr) != 0) continue;
                        string id;
                        try { id = Marshal.PtrToStringUni(idPtr) ?? ""; }
                        finally { Marshal.FreeCoTaskMem(idPtr); }
                        if (id.Length > 0) sessions.Add((control2, control as ISimpleAudioVolume, id));
                    }
                    catch (Exception) { /* a session that ended meanwhile */ }
                }
                try { action(deviceId, device, sessions); }
                catch (Exception) { /* a device that went away meanwhile */ }
            }
        }
        finally { ((ComObject)(object)enumerator).FinalRelease(); }
    }

    // ---------------- Core Audio (mmdeviceapi.h, audiopolicy.h) ----------------
    // Source-generated COM ([GeneratedComInterface]), because Native AOT has no built-in COM. Each interface declares its
    // methods in vtable order up to the last one called; parameters of methods never called are plain pointers.
    const uint DEVICE_STATE_ACTIVE = 1;
    const uint CLSCTX_ALL = 23;
    static readonly StrategyBasedComWrappers Com = new();
    static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    static readonly Guid IID_IMMDeviceEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    static readonly Guid IID_IAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");
    static readonly Guid IID_IAudioSessionManager2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");

    internal enum EDataFlow { Render = 0, Capture = 1, All = 2 }

    [DllImport("ole32.dll")]
    static extern int CoCreateInstance(in Guid clsid, IntPtr outer, uint clsCtx, in Guid iid, out IntPtr instance);

    [GeneratedComInterface, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    internal partial interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(EDataFlow dataFlow, uint stateMask, out IMMDeviceCollection devices);
    }

    [GeneratedComInterface, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
    internal partial interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice device);
    }

    [GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16), Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    internal partial interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint clsCtx, IntPtr activationParams, out IntPtr instance);
        [PreserveSig] int OpenPropertyStore(uint access, out IntPtr properties);
        [PreserveSig] int GetId(out string id);   // CoTaskMem string, freed by the marshaller
    }

    [GeneratedComInterface, Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
    internal partial interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int GetChannelCount(out uint count);
        [PreserveSig] int SetMasterVolumeLevel(float level, IntPtr eventContext);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, IntPtr eventContext);
        [PreserveSig] int GetMasterVolumeLevel(out float level);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint channel, float level, IntPtr eventContext);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, IntPtr eventContext);
        [PreserveSig] int GetChannelVolumeLevel(uint channel, out float level);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, IntPtr eventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    [GeneratedComInterface, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F")]
    internal partial interface IAudioSessionManager2
    {
        // IAudioSessionManager
        [PreserveSig] int GetAudioSessionControl(IntPtr sessionGuid, uint streamFlags, out IntPtr control);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr sessionGuid, uint streamFlags, out IntPtr volume);
        // IAudioSessionManager2
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessionEnum);
    }

    [GeneratedComInterface, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8")]
    internal partial interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetSession(int index, out IntPtr session);
    }

    [GeneratedComInterface, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D")]
    internal partial interface IAudioSessionControl2
    {
        // IAudioSessionControl
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName(out IntPtr name);
        [PreserveSig] int SetDisplayName(IntPtr value, IntPtr eventContext);
        [PreserveSig] int GetIconPath(out IntPtr path);
        [PreserveSig] int SetIconPath(IntPtr value, IntPtr eventContext);
        [PreserveSig] int GetGroupingParam(out Guid groupingParam);
        [PreserveSig] int SetGroupingParam(IntPtr groupingParam, IntPtr eventContext);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr client);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr client);
        // IAudioSessionControl2
        [PreserveSig] int GetSessionIdentifier(out IntPtr id);
        [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr id);
        [PreserveSig] int GetProcessId(out int pid);
        [PreserveSig] int IsSystemSoundsSession();
    }

    [GeneratedComInterface, Guid("87CE5498-68D6-44E5-9215-6F24C4E9A36A")]
    internal partial interface ISimpleAudioVolume
    {
        [PreserveSig] int SetMasterVolume(float level, ref Guid eventContext);
        [PreserveSig] int GetMasterVolume(out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid eventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }
}
