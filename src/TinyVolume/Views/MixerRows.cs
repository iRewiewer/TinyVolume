using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using TinyVolume.Audio;

namespace TinyVolume.Views;

internal abstract class MixerVolumeRow : INotifyPropertyChanged
{
    private string _name = string.Empty;
    private double _volume;
    private double _observedVolume;
    private long _lastVolumeEdit;
    private bool _isMuted;

    protected MixerVolumeRow(string deviceId, Action<MixerVolumeRow, float> setVolume)
    {
        DeviceId = deviceId;
        SetVolume = setVolume;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string DeviceId { get; }
    private Action<MixerVolumeRow, float> SetVolume { get; }

    public string Name => _name;
    public string VolumeLabel => $"{Name} volume";
    public string MuteLabel => $"{(IsMuted ? "Unmute" : "Mute")} {Name}";
    public bool IsMuted => _isMuted;

    public double Volume
    {
        get => _volume;
        set
        {
            if (Set(ref _volume, value))
            {
                _lastVolumeEdit = Environment.TickCount64;
                SetVolume(this, (float)(value / 100));
            }
        }
    }

    public void RevertVolume(float failedValue)
    {
        if (Math.Abs(Volume - failedValue * 100) < 0.1)
        {
            _lastVolumeEdit = 0;
            Set(ref _volume, _observedVolume, nameof(Volume));
        }
    }

    protected void UpdateVolume(string name, float volume, bool muted, long now)
    {
        if (Set(ref _name, name, nameof(Name)))
        {
            Notify(nameof(VolumeLabel));
            Notify(nameof(MuteLabel));
        }

        if (Set(ref _isMuted, muted, nameof(IsMuted)))
        {
            Notify(nameof(MuteLabel));
        }

        _observedVolume = Math.Round(Math.Clamp(volume, 0, 1) * 100);
        // Audio callbacks can briefly report earlier positions after a slider drag.
        if (_observedVolume == Volume || now - _lastVolumeEdit >= 500)
        {
            _lastVolumeEdit = 0;
            Set(ref _volume, _observedVolume, nameof(Volume));
        }
    }

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string property = "")
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        Notify(property);
        return true;
    }

    protected void Notify(string property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}

internal sealed class MixerSessionRow : MixerVolumeRow
{
    private const int RecentSignalMilliseconds = 1800;

    private string _activity = string.Empty;
    private double _peakPercent;
    private long? _recentSignalUntil;
    private bool _hasSignal;
    private bool _canRoute;
    private ImageSource? _icon;
    private MixerIcons? _icons;

    public MixerSessionRow(string deviceId, AudioSession session, Action<MixerVolumeRow, float> setVolume)
        : base(deviceId, setVolume)
    {
        Session = session;
    }

    public AudioSession Session { get; private set; }
    public string Activity => _activity;
    public bool HasSignal => _hasSignal;
    public bool CanRoute => _canRoute;
    public double PeakPercent => _peakPercent;
    public string RouteLabel => $"Move {Name} to another output";
    public string SignalLabel => $"{Name} signal";
    public ImageSource? Icon => _icon;
    public bool IsSystemSounds => Session.IsSystemSounds;
    public bool CanCollapse => !HasSignal && (!Session.IsActive || Session.Peak.HasValue);
    public long? SignalExpiresAt => _recentSignalUntil;

    public void Update(AudioSession session, long now)
    {
        var oldName = Name;
        var wasPlaying = DetectSignal(Session);
        var oldSystemSounds = Session.IsSystemSounds;
        var oldExecutable = Session.ExecutablePath;
        Session = session;
        UpdateVolume(session.AppName, session.Volume, session.IsMuted, now);
        if (oldName != Name)
        {
            Notify(nameof(RouteLabel));
            Notify(nameof(SignalLabel));
        }

        if (oldSystemSounds != session.IsSystemSounds)
        {
            Notify(nameof(IsSystemSounds));
        }

        if (_icons is not null && (oldSystemSounds != session.IsSystemSounds || oldExecutable != session.ExecutablePath))
        {
            LoadIcon();
        }

        var signal = DetectSignal(session);
        if (signal)
        {
            _recentSignalUntil = null;
        }
        else if (wasPlaying)
        {
            _recentSignalUntil = now + RecentSignalMilliseconds;
        }

        Set(ref _peakPercent, Math.Round(Math.Clamp(session.Peak.GetValueOrDefault(), 0, 1) * 100), nameof(PeakPercent));
        Set(ref _canRoute, !session.IsSystemSounds && session.ProcessId != 0, nameof(CanRoute));
        RefreshActivity(now);
    }

    public void RefreshActivity(long now)
    {
        // A brief silence should not rearrange controls during speech or between sounds.
        if (_recentSignalUntil <= now)
        {
            _recentSignalUntil = null;
        }

        var signal = DetectSignal(Session);
        var recentSignal = _recentSignalUntil.HasValue;
        Set(ref _hasSignal, signal || recentSignal, nameof(HasSignal));
        var activity = "Idle";
        if (signal)
        {
            activity = "Playing";
        }
        else if (recentSignal)
        {
            activity = "Played recently";
        }
        else if (Session.IsActive)
        {
            activity = Session.Peak.HasValue ? "Quiet" : "No meter";
        }

        Set(ref _activity, activity, nameof(Activity));
    }

    public static bool DetectSignal(AudioSession session) => session.Peak is > 0.0001f;

    public void RequestIcon(MixerIcons icons)
    {
        if (_icons is null)
        {
            _icons = icons;
            LoadIcon();
        }
    }

    private async void LoadIcon()
    {
        var path = Session.ExecutablePath;
        Set(ref _icon, null, nameof(Icon));
        if (_icons is not null && !Session.IsSystemSounds && !string.IsNullOrWhiteSpace(path))
        {
            var icon = await _icons.GetAsync(path);
            if (Session.ExecutablePath == path && !Session.IsSystemSounds)
            {
                Set(ref _icon, icon, nameof(Icon));
            }
        }
    }
}

internal sealed class MixerDeviceRow : MixerVolumeRow
{
    private readonly Dictionary<string, MixerSessionRow> _rows = new(StringComparer.Ordinal);
    private readonly Action<MixerVolumeRow, float> _setVolume;
    private bool _isDefault;

    public MixerDeviceRow(string deviceId, Action<MixerVolumeRow, float> setVolume) : base(deviceId, setVolume)
    {
        _setVolume = setVolume;
    }

    public ObservableCollection<MixerSessionRow> Sessions { get; } = [];
    public ObservableCollection<MixerSessionRow> QuietSessions { get; } = [];
    public IEnumerable<MixerSessionRow> SessionRows => _rows.Values;
    public string QuietLabel => $"Quiet sessions ({QuietSessions.Count})";
    public bool IsDefault => _isDefault;
    public string DefaultLabel => $"Set {Name} as the default output";
    public bool IsQuietExpanded { get; set; }

    public void Update(AudioDevice device, long now)
    {
        var oldName = Name;
        UpdateVolume(device.Name, device.Volume, device.IsMuted, now);
        if (oldName != Name)
        {
            Notify(nameof(DefaultLabel));
        }

        Set(ref _isDefault, device.IsDefault, nameof(IsDefault));
        if (_rows.Count > 0)
        {
            var sessionIds = device.Sessions.Select(session => session.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var removed in _rows.Keys.Where(id => !sessionIds.Contains(id)).ToArray())
            {
                _rows.Remove(removed);
            }
        }

        foreach (var session in device.Sessions)
        {
            if (!_rows.TryGetValue(session.Id, out var row))
            {
                row = new MixerSessionRow(DeviceId, session, _setVolume);
                _rows.Add(session.Id, row);
            }

            row.Update(session, now);
        }
    }

    public void RefreshGroups(IReadOnlyDictionary<string, HashSet<string>> signalOutputs, MixerSessionRow? focusedRow)
    {
        var main = new List<MixerSessionRow>();
        var quiet = new List<MixerSessionRow>();
        foreach (var row in _rows.Values)
        {
            var signalElsewhere = signalOutputs.TryGetValue(row.Session.AppKey, out var outputs)
                && (outputs.Count > 1 || !outputs.Contains(DeviceId));
            var collapse = ReferenceEquals(row, focusedRow) ? QuietSessions.Contains(row) : row.CanCollapse && signalElsewhere;
            var destination = collapse ? quiet : main;
            destination.Add(row);
        }

        var oldQuietCount = QuietSessions.Count;
        MixerRows.Synchronize(Sessions, main);
        MixerRows.Synchronize(QuietSessions, quiet);
        if (oldQuietCount != QuietSessions.Count)
        {
            Notify(nameof(QuietLabel));
        }
    }
}

internal static class MixerRows
{
    public static void Synchronize<T>(ObservableCollection<T> target, IReadOnlyList<T> rows) where T : class
    {
        for (var index = target.Count - 1; index >= 0; index--)
        {
            if (!rows.Contains(target[index]))
            {
                target.RemoveAt(index);
            }
        }

        for (var index = 0; index < rows.Count; index++)
        {
            var current = target.IndexOf(rows[index]);
            if (current < 0)
            {
                target.Insert(index, rows[index]);
            }
            else if (current != index)
            {
                target.Move(current, index);
            }
        }
    }
}
