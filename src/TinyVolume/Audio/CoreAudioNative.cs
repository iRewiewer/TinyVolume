using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TinyVolume.Audio;

internal static class CoreAudioNative
{
    internal static readonly Guid DeviceEnumeratorClass = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    internal static readonly PropertyKey FriendlyName = new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 14);
    internal static readonly PropertyKey StableId = new(new Guid("1DA5D803-D492-4EDD-8C23-E0C0FFEE7F0E"), 12);
    internal const uint DeviceStateActive = 1;
    internal const int NoDefaultEndpoint = unchecked((int)0x80070490);
    internal const int DeviceInvalidated = unchecked((int)0x88890004);

    internal static bool IsInteropFailure(Exception exception) =>
        exception is COMException or InvalidCastException or UnauthorizedAccessException;

    internal static T Activate<T>(IMMDevice device) where T : class
    {
        var iid = typeof(T).GUID;
        device.Activate(in iid, 23 /* CLSCTX_ALL */, 0, out var service);
        try
        {
            return (T)service;
        }
        catch
        {
            Release(service);
            throw;
        }
    }

    internal static string? ReadString(IPropertyStore store, PropertyKey key)
    {
        store.GetValue(in key, out var value);
        try
        {
            return value.Type == 31 /* VT_LPWSTR */ ? Marshal.PtrToStringUni(value.Pointer) : null;
        }
        finally
        {
            PropVariantClear(ref value);
        }
    }

    internal static void Release(object? instance)
    {
        if (instance is not null)
        {
            Marshal.ReleaseComObject(instance);
        }
    }

    internal static void Unregister(Action unregister)
    {
        try
        {
            unregister();
        }
        catch (Exception exception) when (IsInteropFailure(exception))
        {
            // Endpoints and sessions can disappear before their callback can be unregistered.
            Debug.WriteLine(exception);
        }
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int PropVariantClear(ref PropVariant value);
}

internal enum DataFlow { Render, Capture, All }
internal enum AudioRole { Console, Multimedia, Communications }
internal enum SessionState { Inactive, Active, Expired }

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct PropertyKey(Guid Format, uint Id);

[StructLayout(LayoutKind.Explicit)]
internal struct PropVariant
{
    [FieldOffset(0)] internal ushort Type;
    [FieldOffset(8)] internal nint Pointer;
    // The native union also contains a counted array. Its alignment determines the size on x86 and x64.
    [FieldOffset(8)] private CountedArray _array;

    [StructLayout(LayoutKind.Sequential)]
    private struct CountedArray
    {
        private uint _count;
        private nint _pointer;
    }
}

[ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDeviceEnumerator
{
    void EnumAudioEndpoints(DataFlow dataFlow, uint stateMask, out IMMDeviceCollection devices);
    void GetDefaultAudioEndpoint(DataFlow dataFlow, AudioRole role, out IMMDevice device);
    void GetDevice([MarshalAs(UnmanagedType.LPWStr)] string deviceId, out IMMDevice device);
    void RegisterEndpointNotificationCallback(IDeviceNotification callback);
    void UnregisterEndpointNotificationCallback(IDeviceNotification callback);
}

[ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDeviceCollection
{
    void GetCount(out uint count);
    void Item(uint index, out IMMDevice device);
}

[ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDevice
{
    void Activate(in Guid interfaceId, uint classContext, nint activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    void OpenPropertyStore(uint access, out IPropertyStore properties);
    void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
}

[ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPropertyStore
{
    void GetCount(out uint count);
    void GetAt(uint index, out PropertyKey key);
    void GetValue(in PropertyKey key, out PropVariant value);
}

[ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IEndpointVolume
{
    void RegisterControlChangeNotify(IEndpointVolumeNotification callback);
    void UnregisterControlChangeNotify(IEndpointVolumeNotification callback);
    void GetChannelCount(out uint count);
    void SetMasterVolumeLevel(float decibels, in Guid eventContext);
    void SetMasterVolumeLevelScalar(float volume, in Guid eventContext);
    void GetMasterVolumeLevel(out float decibels);
    void GetMasterVolumeLevelScalar(out float volume);
    void SetChannelVolumeLevel(uint channel, float decibels, in Guid eventContext);
    void SetChannelVolumeLevelScalar(uint channel, float volume, in Guid eventContext);
    void GetChannelVolumeLevel(uint channel, out float decibels);
    void GetChannelVolumeLevelScalar(uint channel, out float volume);
    void SetMute([MarshalAs(UnmanagedType.Bool)] bool muted, in Guid eventContext);
    void GetMute([MarshalAs(UnmanagedType.Bool)] out bool muted);
}

[ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ISessionManager
{
    void GetAudioSessionControl(in Guid sessionId, uint flags, out ISessionControl control);
    void GetSimpleAudioVolume(in Guid sessionId, uint flags, out ISessionVolume volume);
    void GetSessionEnumerator(out ISessionEnumerator sessions);
    void RegisterSessionNotification(ISessionNotification callback);
    void UnregisterSessionNotification(ISessionNotification callback);
}

[ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ISessionEnumerator
{
    void GetCount(out int count);
    void GetSession(int index, out nint control);
}

[ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ISessionControl
{
    // IAudioSessionControl2 starts with the IAudioSessionControl vtable.
    void GetState(out SessionState state);
    void GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string displayName);
    void SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string displayName, in Guid eventContext);
    void GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string path);
    void SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string path, in Guid eventContext);
    void GetGroupingParam(out Guid groupingId);
    void SetGroupingParam(in Guid groupingId, in Guid eventContext);
    void RegisterAudioSessionNotification(ISessionEvents callback);
    void UnregisterAudioSessionNotification(ISessionEvents callback);
    void GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
    void GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
    [PreserveSig] int GetProcessId(out uint processId);
    [PreserveSig] int IsSystemSoundsSession();
}

[ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ISessionVolume
{
    void SetMasterVolume(float level, in Guid eventContext);
    void GetMasterVolume(out float level);
    void SetMute([MarshalAs(UnmanagedType.Bool)] bool muted, in Guid eventContext);
    void GetMute([MarshalAs(UnmanagedType.Bool)] out bool muted);
}

[ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ISessionMeter
{
    void GetPeakValue(out float peak);
}

[ComImport, Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IDeviceNotification
{
    [PreserveSig] int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string id, uint state);
    [PreserveSig] int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string id);
    [PreserveSig] int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string id);
    [PreserveSig] int OnDefaultDeviceChanged(DataFlow flow, AudioRole role, [MarshalAs(UnmanagedType.LPWStr)] string? id);
    [PreserveSig] int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string id, PropertyKey key);
}

[ComImport, Guid("657804FA-D6AD-4496-8A60-352752AF4F89"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IEndpointVolumeNotification
{
    [PreserveSig] int OnNotify(nint data);
}

[ComImport, Guid("641DD20B-4D41-49CC-ABA3-174B9477BB08"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ISessionNotification
{
    [PreserveSig] int OnSessionCreated(nint session);
}

[ComImport, Guid("24918ACC-64B3-37C1-8CA9-74A66E9957A8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ISessionEvents
{
    [PreserveSig] int OnDisplayNameChanged([MarshalAs(UnmanagedType.LPWStr)] string name, in Guid eventContext);
    [PreserveSig] int OnIconPathChanged([MarshalAs(UnmanagedType.LPWStr)] string path, in Guid eventContext);
    [PreserveSig] int OnSimpleVolumeChanged(float volume, [MarshalAs(UnmanagedType.Bool)] bool muted, in Guid eventContext);
    [PreserveSig] int OnChannelVolumeChanged(uint count, nint volumes, uint channel, in Guid eventContext);
    [PreserveSig] int OnGroupingParamChanged(in Guid groupingId, in Guid eventContext);
    [PreserveSig] int OnStateChanged(SessionState state);
    [PreserveSig] int OnSessionDisconnected(int reason);
}
