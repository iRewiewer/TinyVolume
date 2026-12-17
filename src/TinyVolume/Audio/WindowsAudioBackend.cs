using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TinyVolume.Audio;

internal sealed class WindowsAudioBackend : IAudioBackend
{
    private const int MeterIntervalMs = 50;
    private const int RetryIntervalMs = 3000;
    private const int MaxJobsPerPass = 64;

    private readonly object _gate = new();
    private readonly Queue<Job> _jobs = new();
    private readonly AutoResetEvent _wake = new(false);
    private Thread? _thread;
    private bool _stopping;
    private bool _metering;
    private Changes _changes = Changes.Endpoints | Changes.Levels;

    // Audio handles are owned by the MTA thread and are never exposed to the UI.
    private readonly Dictionary<string, AudioEndpoint> _endpoints = new(StringComparer.Ordinal);
    private readonly WindowsAudioPolicy _policy = new();
    private IMMDeviceEnumerator? _enumerator;
    private DeviceEvents? _deviceEvents;
    private AudioSnapshot? _lastSnapshot;
    private string? _defaultId;
    private string? _error;
    private long _retryAt = long.MaxValue;

    public event Action<AudioSnapshot>? SnapshotChanged;

    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopping, this);
            if (_thread is not null)
            {
                return;
            }

            _thread = new Thread(Run) { IsBackground = true, Name = "TinyVolume audio" };
            // WASAPI session creation callbacks require a non-UI multithreaded COM apartment.
            _thread.SetApartmentState(ApartmentState.MTA);
            _thread.Start();
        }
    }

    public void SetMeteringEnabled(bool enabled)
    {
        lock (_gate)
        {
            if (!_stopping && _metering != enabled)
            {
                _metering = enabled;
                _changes |= Changes.Metering;
                _wake.Set();
            }
        }
    }

    public Task SetDeviceVolumeAsync(string deviceId, float volume) =>
        Invoke(() => GetEndpoint(deviceId).SetVolume(ValidateVolume(volume)));

    public Task SetDeviceMutedAsync(string deviceId, bool muted) =>
        Invoke(() => GetEndpoint(deviceId).SetMuted(muted));

    public Task SetSessionVolumeAsync(string deviceId, string sessionId, float volume) =>
        Invoke(() => GetEndpoint(deviceId).GetSession(sessionId).SetVolume(ValidateVolume(volume)));

    public Task SetSessionMutedAsync(string deviceId, string sessionId, bool muted) =>
        Invoke(() => GetEndpoint(deviceId).GetSession(sessionId).SetMuted(muted));

    public Task SetDefaultOutputAsync(string deviceId) => Invoke(() =>
    {
        var target = GetEndpoint(deviceId);
        try
        {
            _policy.SetDefault(target.Id, ReadDefault());
        }
        catch (Exception exception) when (CoreAudioNative.IsInteropFailure(exception))
        {
            throw new InvalidOperationException("Windows could not change the default output. Try changing it in Windows Sound settings.", exception);
        }
        finally
        {
            Signal(Changes.Endpoints | Changes.Levels);
        }
    });

    public Task SetPreferredOutputAsync(string deviceId, string sessionId, string? destinationDeviceId) => Invoke(() =>
    {
        var origin = GetEndpoint(deviceId).GetSession(sessionId);
        var destination = destinationDeviceId is null ? null : GetEndpoint(destinationDeviceId).Id;
        try
        {
            origin.SetPreferredOutput(_policy, destination);
        }
        catch (Exception exception) when (CoreAudioNative.IsInteropFailure(exception))
        {
            throw new InvalidOperationException("Windows could not set this app’s output. Try the app’s audio settings or Windows Volume Mixer.", exception);
        }
    });

    private static float ValidateVolume(float volume) => float.IsFinite(volume) && volume is >= 0 and <= 1
        ? volume
        : throw new ArgumentOutOfRangeException(nameof(volume), "Audio volume must be between 0 and 1.");

    private AudioEndpoint GetEndpoint(string deviceId) => _endpoints.TryGetValue(deviceId, out var endpoint)
        ? endpoint
        : throw new InvalidOperationException("This playback device is no longer available.");

    private Task Invoke(Action action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!TryEnqueue(() =>
        {
            try
            {
                action();
                completion.SetResult();
            }
            catch (Exception exception)
            {
                completion.SetException(exception);
            }
            finally
            {
                Signal(Changes.Levels);
            }
        }, () => completion.TrySetCanceled()))
        {
            completion.SetException(new InvalidOperationException("The audio backend is not running."));
        }

        return completion.Task;
    }

    private bool TryEnqueue(Action run, Action cancel)
    {
        lock (_gate)
        {
            if (_stopping || _thread is null)
            {
                return false;
            }

            _jobs.Enqueue(new Job(run, cancel));
            _wake.Set();
            return true;
        }
    }

    private void Signal(Changes change)
    {
        lock (_gate)
        {
            if (!_stopping)
            {
                _changes |= change;
                _wake.Set();
            }
        }
    }

    private void Run()
    {
        try
        {
            RunWorker();
        }
        catch (Exception exception)
        {
            Trace.TraceError(exception.ToString());
            Publish(new AudioSnapshot([], "The Windows audio connection stopped. Restart TinyVolume to reconnect."));
        }
        finally
        {
            lock (_gate)
            {
                _stopping = true;
            }

            try
            {
                ResetAudio();
                _policy.Dispose();
            }
            finally
            {
                lock (_gate)
                {
                    while (_jobs.TryDequeue(out var job))
                    {
                        job.Cancel();
                    }

                    _wake.Dispose();
                }
            }
        }
    }

    private void RunWorker()
    {
        var nextMeterAt = 0L;
        while (true)
        {
            var pending = DrainJobs();
            Changes changes;
            bool metering;
            lock (_gate)
            {
                if (_stopping)
                {
                    return;
                }

                changes = _changes;
                _changes = Changes.None;
                metering = _metering;
            }

            var now = Environment.TickCount64;
            if ((changes & Changes.Endpoints) != 0 || now >= _retryAt)
            {
                RefreshEndpoints();
                changes |= Changes.Levels;
            }

            var sample = metering && (now >= nextMeterAt || (changes & Changes.Metering) != 0);
            if (sample || changes != Changes.None)
            {
                BuildSnapshot((changes & Changes.Levels) != 0, metering, sample);
                if (sample)
                {
                    nextMeterAt = Environment.TickCount64 + MeterIntervalMs;
                }
            }

            if (!pending)
            {
                var next = metering ? Math.Min(_retryAt, nextMeterAt) : _retryAt;
                var delay = next == long.MaxValue ? Timeout.Infinite : (int)Math.Max(0, next - Environment.TickCount64);
                _wake.WaitOne(delay);
            }
        }
    }

    private bool DrainJobs()
    {
        for (var index = 0; index < MaxJobsPerPass; index++)
        {
            Job job;
            lock (_gate)
            {
                if (_stopping || !_jobs.TryDequeue(out job))
                {
                    return false;
                }
            }

            try
            {
                job.Run();
            }
            catch (Exception exception) when (CoreAudioNative.IsInteropFailure(exception))
            {
                Trace.TraceWarning(exception.ToString());
                ScheduleRetry("A Windows audio session changed unexpectedly. TinyVolume is reconnecting.");
            }
        }

        return true;
    }

    private void RefreshEndpoints()
    {
        _error = null;
        _retryAt = long.MaxValue;
        try
        {
            EnsureEnumerator();
            _defaultId = ReadDefault();
            _enumerator!.EnumAudioEndpoints(DataFlow.Render, CoreAudioNative.DeviceStateActive, out var devices);
            try
            {
                RefreshEndpointList(devices);
            }
            finally
            {
                CoreAudioNative.Release(devices);
            }
        }
        catch (Exception exception) when (CoreAudioNative.IsInteropFailure(exception))
        {
            Trace.TraceWarning(exception.ToString());
            ResetAudio();
            ScheduleRetry("Windows audio is unavailable. TinyVolume will retry automatically.");
        }
    }

    private void EnsureEnumerator()
    {
        if (_enumerator is null)
        {
            _enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(CoreAudioNative.DeviceEnumeratorClass, throwOnError: true)!)!;
            var events = new DeviceEvents(() => Signal(Changes.Endpoints));
            _enumerator.RegisterEndpointNotificationCallback(events);
            _deviceEvents = events;
        }
    }

    private string? ReadDefault()
    {
        try
        {
            _enumerator!.GetDefaultAudioEndpoint(DataFlow.Render, AudioRole.Console, out var device);
            try
            {
                device.GetId(out var id);
                return id;
            }
            finally
            {
                CoreAudioNative.Release(device);
            }
        }
        catch (COMException exception) when (exception.HResult == CoreAudioNative.NoDefaultEndpoint)
        {
            return null;
        }
    }

    private void RefreshEndpointList(IMMDeviceCollection devices)
    {
        var present = new HashSet<string>(StringComparer.Ordinal);
        devices.GetCount(out var count);
        for (uint index = 0; index < count; index++)
        {
            devices.Item(index, out var device);
            try
            {
                device.GetId(out var id);
                present.Add(id);
                if (_endpoints.TryGetValue(id, out var existing))
                {
                    existing.UpdateProperties(device);
                    ConnectSessions(existing, device);
                    continue;
                }

                var endpoint = new AudioEndpoint(id, () => Signal(Changes.Levels), () => Signal(Changes.Endpoints | Changes.Levels), TryEnqueue);
                try
                {
                    endpoint.Initialize(device);
                    _endpoints.Add(id, endpoint);
                }
                catch
                {
                    endpoint.Dispose();
                    throw;
                }

                ConnectSessions(endpoint, device);
            }
            catch (Exception exception) when (CoreAudioNative.IsInteropFailure(exception))
            {
                Trace.TraceWarning(exception.ToString());
                ScheduleRetry("One or more playback devices are unavailable. TinyVolume will retry automatically.");
            }
            finally
            {
                CoreAudioNative.Release(device);
            }
        }

        foreach (var id in _endpoints.Keys.Where(id => !present.Contains(id)).ToArray())
        {
            RemoveEndpoint(id);
        }
    }

    private void ConnectSessions(AudioEndpoint endpoint, IMMDevice device)
    {
        try
        {
            endpoint.EnsureSessions(device);
        }
        catch (Exception exception) when (CoreAudioNative.IsInteropFailure(exception))
        {
            Trace.TraceWarning(exception.ToString());
            ScheduleRetry("Windows could not read apps on one or more playback devices. Device volume is still available.");
        }
    }

    private void BuildSnapshot(bool refresh, bool metering, bool sample)
    {
        var devices = new List<AudioDevice>(_endpoints.Count);
        List<string>? unavailable = null;
        foreach (var endpoint in _endpoints.Values)
        {
            try
            {
                devices.Add(endpoint.Read(_defaultId, refresh, metering, sample));
            }
            catch (Exception exception) when (CoreAudioNative.IsInteropFailure(exception))
            {
                Trace.TraceWarning(exception.ToString());
                (unavailable ??= []).Add(endpoint.Id);
                ScheduleRetry("One or more playback devices disconnected. TinyVolume will retry automatically.");
            }
        }

        if (unavailable is not null)
        {
            foreach (var id in unavailable)
            {
                RemoveEndpoint(id);
            }
        }

        Publish(new AudioSnapshot(devices, _error));
    }

    private void ScheduleRetry(string error)
    {
        _error = error;
        _retryAt = Math.Min(_retryAt, Environment.TickCount64 + RetryIntervalMs);
    }

    private void Publish(AudioSnapshot snapshot)
    {
        if (_lastSnapshot is not null && SameSnapshot(_lastSnapshot, snapshot))
        {
            return;
        }

        _lastSnapshot = snapshot;
        try
        {
            SnapshotChanged?.Invoke(snapshot);
        }
        catch (Exception exception)
        {
            Trace.TraceError(exception.ToString());
        }
    }

    private static bool SameSnapshot(AudioSnapshot previous, AudioSnapshot current)
    {
        if (previous.Error != current.Error || previous.Devices.Count != current.Devices.Count)
        {
            return false;
        }

        for (var index = 0; index < previous.Devices.Count; index++)
        {
            var before = previous.Devices[index];
            var after = current.Devices[index];
            if (before != (after with { Sessions = before.Sessions }) || !before.Sessions.SequenceEqual(after.Sessions))
            {
                return false;
            }
        }

        return true;
    }

    private void RemoveEndpoint(string id)
    {
        if (_endpoints.Remove(id, out var endpoint))
        {
            endpoint.Dispose();
        }
    }

    private void ResetAudio()
    {
        if (_enumerator is not null && _deviceEvents is not null)
        {
            CoreAudioNative.Unregister(() => _enumerator.UnregisterEndpointNotificationCallback(_deviceEvents));
        }

        foreach (var endpoint in _endpoints.Values)
        {
            endpoint.Dispose();
        }

        _endpoints.Clear();
        _defaultId = null;
        CoreAudioNative.Release(_enumerator);
        _enumerator = null;
        _deviceEvents = null;
    }

    public void Dispose()
    {
        Thread? thread;
        lock (_gate)
        {
            if (_stopping)
            {
                return;
            }

            _stopping = true;
            thread = _thread;
            if (thread is null)
            {
                _wake.Dispose();
                return;
            }

            _wake.Set();
        }

        // A Windows driver call may be slow. Leave final cleanup on the background owner thread.
        if (thread != Thread.CurrentThread)
        {
            thread.Join(1000);
        }
    }

    private readonly record struct Job(Action Run, Action Cancel);

    [Flags]
    private enum Changes { None = 0, Endpoints = 1, Levels = 2, Metering = 4 }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class DeviceEvents(Action changed) : IDeviceNotification
    {
        private int Notify()
        {
            changed();
            return 0;
        }

        public int OnDeviceStateChanged(string id, uint state) => Notify();
        public int OnDeviceAdded(string id) => Notify();
        public int OnDeviceRemoved(string id) => Notify();
        public int OnDefaultDeviceChanged(DataFlow flow, AudioRole role, string? id) => flow == DataFlow.Render ? Notify() : 0;
        public int OnPropertyValueChanged(string id, PropertyKey key) => key == CoreAudioNative.FriendlyName || key == CoreAudioNative.StableId ? Notify() : 0;
    }
}
