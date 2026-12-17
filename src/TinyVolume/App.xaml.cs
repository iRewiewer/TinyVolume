using System.Windows;
using System.Windows.Threading;
using TinyVolume.Audio;
using TinyVolume.Configuration;
using TinyVolume.Shell;
using TinyVolume.Views;

namespace TinyVolume;

public partial class App : Application
{
    private Mutex? _instance;
    private TrayIcon? _tray;
    private IAudioBackend? _audio;
    private DeviceLayoutStore? _layout;
    private MixerWindow? _mixer;
    private SettingsWindow? _settings;
    private TrayNative.Rect _mixerAnchor;
    private AudioSnapshot _snapshot = new(Array.Empty<AudioDevice>());
    private AudioSnapshot? _pendingSnapshot;
    private int _snapshotQueued;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100))
        {
            MessageBox.Show("TinyVolume requires Windows 11 24H2 or later.", "TinyVolume", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        _instance = new Mutex(initiallyOwned: false, @"Local\TinyVolume", out var created);
        if (!created)
        {
            Shutdown();
            return;
        }

        var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        try
        {
            _layout = new DeviceLayoutStore(Path.Combine(localData, "TinyVolume", "device-layout.json"));
            _audio = new WindowsAudioBackend();
            _audio.SnapshotChanged += QueueSnapshot;
            _tray = new TrayIcon();
            _tray.Activated += ToggleMixer;
            _tray.MenuOpening += HideMixer;
            _tray.SettingsSelected += OpenSettings;
            _tray.ExitSelected += () => Shutdown();
            _audio.Start();
        }
        catch (Exception exception)
        {
            MessageBox.Show(exception.Message, "TinyVolume could not start", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        if (_audio is not null)
        {
            _audio.SnapshotChanged -= QueueSnapshot;
            _audio.Dispose();
        }

        _instance?.Dispose();
        base.OnExit(e);
    }

    private void QueueSnapshot(AudioSnapshot snapshot)
    {
        Interlocked.Exchange(ref _pendingSnapshot, snapshot);
        if (Interlocked.Exchange(ref _snapshotQueued, 1) == 0 && !Dispatcher.HasShutdownStarted)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, (Action)ApplyPendingSnapshot);
        }
    }

    private void ApplyPendingSnapshot()
    {
        Interlocked.Exchange(ref _snapshotQueued, 0);
        var latest = Interlocked.Exchange(ref _pendingSnapshot, null);
        if (latest is null)
        {
            return;
        }

        _snapshot = latest;
        RefreshMixer();
        _settings?.UpdateDevices(_snapshot.Devices);
    }

    private void RefreshMixer()
    {
        var devices = _layout!.Apply(_snapshot.Devices);
        if (_mixer is { IsVisible: true })
        {
            _mixer.UpdateSnapshot(_snapshot with { Devices = devices }, _snapshot.Devices);
        }
    }

    private void ToggleMixer()
    {
        if (_mixer is { IsVisible: true })
        {
            HideMixer();
            return;
        }

        if (_mixer is null)
        {
            var mixer = new MixerWindow(_audio!)
            {
                IsTrayClickInProgress = _tray!.IsMousePressOnIcon,
                WindowStartupLocation = WindowStartupLocation.Manual,
            };
            mixer.IsVisibleChanged += (_, _) => _audio?.SetMeteringEnabled(mixer.IsVisible);
            mixer.SizeChanged += (_, _) =>
            {
                if (mixer.IsVisible)
                {
                    FlyoutPlacement.Reposition(mixer, _mixerAnchor);
                }
            };
            mixer.SettingsRequested += (_, _) => OpenSettings();
            mixer.Closed += (_, _) => _mixer = null;
            _mixer = mixer;
        }

        _mixerAnchor = _tray!.GetAnchor();
        _mixer.UpdateSnapshot(_snapshot with { Devices = _layout!.Apply(_snapshot.Devices) }, _snapshot.Devices);
        FlyoutPlacement.Show(_mixer, _mixerAnchor);
    }

    private void HideMixer()
    {
        _mixer?.Hide();
    }

    private void OpenSettings()
    {
        HideMixer();
        if (_settings is null)
        {
            var settings = new SettingsWindow(_layout!);
            settings.LayoutChanged += RefreshMixer;
            settings.Closed += (_, _) => _settings = null;
            settings.UpdateDevices(_snapshot.Devices);
            _settings = settings;
        }

        _settings.Show();
        if (_settings.WindowState == WindowState.Minimized)
        {
            _settings.WindowState = WindowState.Normal;
        }

        _settings.Activate();
    }
}
