namespace TinyVolume.Audio;

public sealed record AudioSession(
    string Id,
    string AppKey,
    string AppName,
    uint ProcessId,
    bool IsSystemSounds,
    bool IsActive,
    float Volume,
    bool IsMuted,
    float? Peak,
    string? ExecutablePath = null);

public sealed record AudioDevice(
    string Id,
    string PersistentId,
    string Name,
    bool IsDefault,
    float Volume,
    bool IsMuted,
    IReadOnlyList<AudioSession> Sessions);

public sealed record AudioSnapshot(IReadOnlyList<AudioDevice> Devices, string? Error = null);

public interface IAudioBackend : IDisposable
{
    event Action<AudioSnapshot>? SnapshotChanged;

    void Start();
    void SetMeteringEnabled(bool enabled);
    Task SetDeviceVolumeAsync(string deviceId, float volume);
    Task SetDeviceMutedAsync(string deviceId, bool muted);
    Task SetSessionVolumeAsync(string deviceId, string sessionId, float volume);
    Task SetSessionMutedAsync(string deviceId, string sessionId, bool muted);
    Task SetDefaultOutputAsync(string deviceId);
    Task SetPreferredOutputAsync(string deviceId, string sessionId, string? destinationDeviceId);
}
