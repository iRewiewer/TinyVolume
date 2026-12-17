using System.Text.Json;
using TinyVolume.Audio;

namespace TinyVolume.Configuration;

internal sealed record DeviceLayoutEntry(string PersistentId, string Name, bool IsHidden = false);

internal sealed class DeviceLayoutStore
{
    private const int FileVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private readonly string _filePath;
    private List<DeviceLayoutEntry> _entries = [];
    private bool _preserveOriginal;

    public DeviceLayoutStore(string filePath)
    {
        _filePath = Path.GetFullPath(filePath);
        Load();
    }

    public string? LoadError { get; private set; }

    public IReadOnlyList<DeviceLayoutEntry> Entries => _entries;

    public IReadOnlyList<AudioDevice> Apply(IReadOnlyList<AudioDevice> devices)
    {
        Observe(devices);
        var devicesById = devices.ToLookup(device => device.PersistentId, StringComparer.Ordinal);
        var visibleDevices = new List<AudioDevice>(devices.Count);

        foreach (var entry in _entries)
        {
            if (!entry.IsHidden)
            {
                visibleDevices.AddRange(devicesById[entry.PersistentId]);
            }
        }

        return visibleDevices;
    }

    public void Observe(IReadOnlyList<AudioDevice> devices)
    {
        foreach (var device in devices)
        {
            var index = FindIndex(device.PersistentId);
            if (index < 0)
            {
                _entries.Add(new DeviceLayoutEntry(device.PersistentId, device.Name));
            }
            else if (_entries[index].Name != device.Name)
            {
                _entries[index] = _entries[index] with { Name = device.Name };
            }
        }
    }

    public bool SetHidden(string persistentId, bool isHidden)
    {
        var index = FindIndex(persistentId);
        if (index < 0 || _entries[index].IsHidden == isHidden)
        {
            return false;
        }

        var updated = new List<DeviceLayoutEntry>(_entries);
        updated[index] = updated[index] with { IsHidden = isHidden };
        Save(updated);
        return true;
    }

    public bool Move(string persistentId, int newIndex)
    {
        var oldIndex = FindIndex(persistentId);
        if (oldIndex < 0 || oldIndex == newIndex || newIndex < 0 || newIndex >= _entries.Count)
        {
            return false;
        }

        var updated = new List<DeviceLayoutEntry>(_entries);
        updated.RemoveAt(oldIndex);
        updated.Insert(newIndex, _entries[oldIndex]);
        Save(updated);
        return true;
    }

    private int FindIndex(string persistentId) =>
        _entries.FindIndex(entry => string.Equals(entry.PersistentId, persistentId, StringComparison.Ordinal));

    private void Load()
    {
        try
        {
            using var stream = File.OpenRead(_filePath);
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            var file = root.ValueKind == JsonValueKind.Array
                ? new LayoutFile(FileVersion, root.Deserialize<DeviceLayoutEntry[]>(JsonOptions))
                : root.Deserialize<LayoutFile>(JsonOptions);
            if (file is null || file.Version != FileVersion || file.Devices is null)
            {
                throw new JsonException("Unknown device settings format.");
            }

            var ids = new HashSet<string>(StringComparer.Ordinal);
            var entries = new List<DeviceLayoutEntry>(file.Devices.Length);
            foreach (var entry in file.Devices)
            {
                if (entry is null || string.IsNullOrWhiteSpace(entry.PersistentId) || !ids.Add(entry.PersistentId))
                {
                    throw new JsonException("Device settings contain a missing or duplicate device ID.");
                }

                var name = string.IsNullOrWhiteSpace(entry.Name) ? entry.PersistentId : entry.Name;
                entries.Add(entry with { Name = name });
            }

            _entries = entries;
        }
        catch (FileNotFoundException)
        {
            // Before the first edit there is no settings file.
        }
        catch (DirectoryNotFoundException)
        {
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            _preserveOriginal = true;
            LoadError = $"Device settings could not be loaded. {exception.Message} The original file will be kept as a backup when you save a change.";
        }
    }

    private void Save(List<DeviceLayoutEntry> entries)
    {
        var directory = Path.GetDirectoryName(_filePath)!;
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(directory, $".device-layout-{Guid.NewGuid():N}.tmp");

        try
        {
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, new LayoutFile(FileVersion, entries.ToArray()), JsonOptions);
                stream.Flush(flushToDisk: true);
            }

            if (_preserveOriginal)
            {
                try
                {
                    File.Copy(_filePath, $"{_filePath}.backup-{Guid.NewGuid():N}");
                }
                catch (FileNotFoundException)
                {
                    // The original file may have been removed after loading failed.
                }
            }

            // Keep the temporary file on the same volume so replacement is a single rename.
            File.Move(temporaryPath, _filePath, overwrite: true);
            _entries = entries;
            LoadError = null;
            _preserveOriginal = false;
        }
        finally
        {
            TryDeleteTemporaryFile(temporaryPath);
        }
    }

    private static void TryDeleteTemporaryFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Preserve the original save error if cleanup also fails.
        }
    }

    private sealed record LayoutFile(int Version = FileVersion, DeviceLayoutEntry[]? Devices = null);
}
