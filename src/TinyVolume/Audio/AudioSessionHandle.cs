using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TinyVolume.Audio;

internal sealed class AudioSessionHandle : IDisposable
{
    private readonly ISessionControl _control;
    private readonly ISessionVolume _volume;
    private readonly ISessionMeter? _meter;
    private readonly SessionEvents _events;
    private readonly AudioProcessIdentity _process;
    private readonly bool _canRoute;
    private readonly bool _systemSounds;
    private readonly uint _processId;
    private SessionState _state;
    private bool _isMuted;
    private float _level;
    private float? _peak;

    internal AudioSessionHandle(ISessionControl control, string id, Action changed, Action reconnect)
    {
        Id = id;
        _control = control;
        _volume = (ISessionVolume)control;
        _meter = control as ISessionMeter;
        var result = control.GetProcessId(out _processId);
        Marshal.ThrowExceptionForHR(result);
        var systemStatus = control.IsSystemSoundsSession();
        Marshal.ThrowExceptionForHR(systemStatus);
        _systemSounds = systemStatus == 0;
        _process = _systemSounds
            ? new("system-sounds", "System Sounds", 0)
            : _processId == 0 ? new($"session:{id}", "Audio session", 0) : AudioProcessIdentity.Read(_processId);
        // A shared session can still identify its initiating process. Applying a preference
        // to that process lets Windows route the owning app even when a media service hosts the stream.
        _canRoute = !_systemSounds && _process.StartedAt != 0;

        control.GetDisplayName(out var displayName);
        _events = new SessionEvents(displayName, changed, reconnect);
        control.RegisterAudioSessionNotification(_events);
    }

    internal string Id { get; }
    internal bool IsExpired => _events.Disconnected || _state == SessionState.Expired;

    internal AudioSession? Read(bool refresh, bool metering, bool sample)
    {
        if (_events.Disconnected)
        {
            return null;
        }

        if (refresh)
        {
            _control.GetState(out _state);
            if (IsExpired)
            {
                return null;
            }

            _volume.GetMasterVolume(out _level);
            _volume.GetMute(out _isMuted);
        }

        var active = _state == SessionState.Active;
        if (!metering || !active)
        {
            _peak = null;
        }
        else if (sample && _meter is not null)
        {
            // A sample reports signal before downstream device volume and mute. Keep mute available separately.
            try
            {
                _meter.GetPeakValue(out var peak);
                _peak = peak;
            }
            catch (Exception exception) when (CoreAudioNative.IsInteropFailure(exception))
            {
                _peak = null;
                Debug.WriteLine(exception);
            }
        }

        var displayName = _events.DisplayName;
        if (_systemSounds || string.IsNullOrWhiteSpace(displayName) || displayName[0] == '@')
        {
            displayName = _process.Name;
        }

        return new AudioSession(Id, _process.Key, displayName, _processId, _systemSounds, active, _level, _isMuted, _peak, _process.ExecutablePath);
    }

    internal void SetVolume(float volume) => _volume.SetMasterVolume(volume, Guid.Empty);
    internal void SetMuted(bool muted) => _volume.SetMute(muted, Guid.Empty);

    internal void SetPreferredOutput(WindowsAudioPolicy policy, string? endpointId)
    {
        if (!_canRoute)
        {
            throw new InvalidOperationException("Windows does not expose an app process that TinyVolume can move for this session.");
        }

        var result = _control.GetProcessId(out var currentPid);
        _control.GetState(out var state);
        if (result < 0 || currentPid != _processId || state == SessionState.Expired || _events.Disconnected)
        {
            throw new InvalidOperationException("This audio session has changed. Play audio again and retry the output change.");
        }

        // Holding this handle prevents Windows from recycling the PID while the policy call is in progress.
        using var process = AudioProcessIdentity.OpenRunning(_processId, _process.StartedAt);
        policy.SetPreferred(currentPid, endpointId);
    }

    public void Dispose()
    {
        CoreAudioNative.Unregister(() => _control.UnregisterAudioSessionNotification(_events));
        CoreAudioNative.Release(_control);
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class SessionEvents(string displayName, Action changed, Action reconnect) : ISessionEvents
    {
        private string _displayName = displayName;
        private bool _disconnected;

        internal string DisplayName => Volatile.Read(ref _displayName);
        internal bool Disconnected => Volatile.Read(ref _disconnected);

        public int OnDisplayNameChanged(string name, in Guid eventContext)
        {
            Volatile.Write(ref _displayName, name);
            changed();
            return 0;
        }

        public int OnIconPathChanged(string path, in Guid eventContext) => 0;

        public int OnSimpleVolumeChanged(float volume, bool muted, in Guid eventContext)
        {
            changed();
            return 0;
        }

        public int OnChannelVolumeChanged(uint count, nint volumes, uint channel, in Guid eventContext) => 0;
        public int OnGroupingParamChanged(in Guid groupingId, in Guid eventContext) => 0;

        public int OnStateChanged(SessionState state)
        {
            changed();
            return 0;
        }

        public int OnSessionDisconnected(int reason)
        {
            Volatile.Write(ref _disconnected, true);
            if (reason == 1 /* DisconnectReasonServerShutdown */)
            {
                reconnect();
            }
            else
            {
                changed();
            }

            return 0;
        }
    }
}
