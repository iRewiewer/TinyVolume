using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TinyVolume.Audio;

internal sealed class AudioEndpoint : IDisposable
{
    private readonly Dictionary<string, AudioSessionHandle> _sessions = new(StringComparer.Ordinal);
    private readonly Action _changed;
    private readonly Action _endpointsChanged;
    private readonly Func<Action, Action, bool> _enqueue;
    private IEndpointVolume? _volume;
    private ISessionManager? _manager;
    private EndpointVolumeEvents? _volumeEvents;
    private SessionCreatedEvents? _sessionEvents;
    private bool _disposed;
    private bool _reconnectSessions;
    private float _level;
    private bool _isMuted;

    internal AudioEndpoint(string id, Action changed, Action endpointsChanged, Func<Action, Action, bool> enqueue)
    {
        Id = id;
        PersistentId = id;
        Name = "Playback device";
        _changed = changed;
        _endpointsChanged = endpointsChanged;
        _enqueue = enqueue;
    }

    internal string Id { get; }
    internal string PersistentId { get; private set; }
    internal string Name { get; private set; }

    internal void Initialize(IMMDevice device)
    {
        UpdateProperties(device);
        _volume = CoreAudioNative.Activate<IEndpointVolume>(device);
        var volumeEvents = new EndpointVolumeEvents(_changed);
        _volume.RegisterControlChangeNotify(volumeEvents);
        _volumeEvents = volumeEvents;
    }

    internal void EnsureSessions(IMMDevice device)
    {
        if (_manager is not null && !Volatile.Read(ref _reconnectSessions))
        {
            return;
        }

        DisconnectSessions();
        Volatile.Write(ref _reconnectSessions, false);
        try
        {
            _manager = CoreAudioNative.Activate<ISessionManager>(device);
            var sessionEvents = new SessionCreatedEvents(QueueSession);
            _manager.RegisterSessionNotification(sessionEvents);
            _sessionEvents = sessionEvents;

            _manager.GetSessionEnumerator(out var enumerator);
            try
            {
                // GetCount enables creation callbacks. AddSession de-duplicates callbacks received during enumeration.
                enumerator.GetCount(out var count);
                for (var index = 0; index < count; index++)
                {
                    enumerator.GetSession(index, out var session);
                    AddSession(session);
                }
            }
            finally
            {
                CoreAudioNative.Release(enumerator);
            }
        }
        catch
        {
            DisconnectSessions();
            throw;
        }
    }

    internal void UpdateProperties(IMMDevice device)
    {
        device.OpenPropertyStore(0 /* STGM_READ */, out var properties);
        try
        {
            Name = CoreAudioNative.ReadString(properties, CoreAudioNative.FriendlyName) ?? Name;
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100))
            {
                try
                {
                    PersistentId = CoreAudioNative.ReadString(properties, CoreAudioNative.StableId) ?? Id;
                }
                catch (Exception exception) when (CoreAudioNative.IsInteropFailure(exception))
                {
                    Debug.WriteLine(exception);
                }
            }
        }
        finally
        {
            CoreAudioNative.Release(properties);
        }
    }

    internal AudioDevice Read(string? defaultId, bool refresh, bool metering, bool sample)
    {
        if (refresh)
        {
            _volume!.GetMasterVolumeLevelScalar(out _level);
            _volume.GetMute(out _isMuted);
        }

        var sessions = new List<AudioSession>(_sessions.Count);
        List<AudioSessionHandle>? expired = null;
        foreach (var session in _sessions.Values)
        {
            try
            {
                var snapshot = session.Read(refresh, metering, sample);
                if (snapshot is not null)
                {
                    sessions.Add(snapshot);
                    continue;
                }
            }
            catch (COMException exception) when (exception.HResult == CoreAudioNative.DeviceInvalidated)
            {
                Debug.WriteLine(exception);
            }

            (expired ??= []).Add(session);
        }

        if (expired is not null)
        {
            foreach (var session in expired)
            {
                _sessions.Remove(session.Id);
                session.Dispose();
            }
        }

        return new AudioDevice(Id, PersistentId, Name, defaultId == Id, _level, _isMuted, sessions);
    }

    internal AudioSessionHandle GetSession(string sessionId) =>
        _sessions.TryGetValue(sessionId, out var session) && !session.IsExpired
            ? session
            : throw new InvalidOperationException("The audio session is no longer available. Play audio again and retry.");

    internal void SetVolume(float volume) => _volume!.SetMasterVolumeLevelScalar(volume, Guid.Empty);
    internal void SetMuted(bool muted) => _volume!.SetMute(muted, Guid.Empty);

    private void QueueSession(SessionCreatedEvents source, nint session)
    {
        // Core Audio owns the callback pointer until return. Retain one native reference for the MTA worker.
        Marshal.AddRef(session);
        if (!_enqueue(() =>
        {
            if (ReferenceEquals(source, _sessionEvents))
            {
                AddSession(session);
            }
            else
            {
                Marshal.Release(session);
            }
        }, () => Marshal.Release(session)))
        {
            Marshal.Release(session);
        }
    }

    private void AddSession(nint pointer)
    {
        object? reference = null;
        try
        {
            if (_disposed)
            {
                return;
            }

            reference = Marshal.GetObjectForIUnknown(pointer);
            var control = (ISessionControl)reference;
            control.GetSessionInstanceIdentifier(out var id);
            control.GetState(out var state);
            if (state == SessionState.Expired || _sessions.ContainsKey(id))
            {
                return;
            }

            _sessions.Add(id, new AudioSessionHandle(control, id, _changed, RequestSessionReconnect));
            reference = null; // The session handle now owns the RCW reference.
            _changed();
        }
        catch (COMException exception) when (exception.HResult == CoreAudioNative.DeviceInvalidated)
        {
            Debug.WriteLine(exception);
        }
        finally
        {
            CoreAudioNative.Release(reference);
            Marshal.Release(pointer);
        }
    }

    private void RequestSessionReconnect()
    {
        Volatile.Write(ref _reconnectSessions, true);
        _endpointsChanged();
    }

    private void DisconnectSessions()
    {
        if (_sessionEvents is not null)
        {
            CoreAudioNative.Unregister(() => _manager!.UnregisterSessionNotification(_sessionEvents));
            _sessionEvents = null;
        }

        foreach (var session in _sessions.Values)
        {
            session.Dispose();
        }

        _sessions.Clear();
        CoreAudioNative.Release(_manager);
        _manager = null;
    }

    public void Dispose()
    {
        _disposed = true;
        DisconnectSessions();
        if (_volumeEvents is not null)
        {
            CoreAudioNative.Unregister(() => _volume!.UnregisterControlChangeNotify(_volumeEvents));
        }

        CoreAudioNative.Release(_volume);
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class EndpointVolumeEvents(Action changed) : IEndpointVolumeNotification
    {
        public int OnNotify(nint data)
        {
            changed();
            return 0;
        }
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class SessionCreatedEvents(Action<SessionCreatedEvents, nint> onCreated) : ISessionNotification
    {
        public int OnSessionCreated(nint session)
        {
            if (session != 0)
            {
                onCreated(this, session);
            }

            return 0;
        }
    }
}
