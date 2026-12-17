using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using TinyVolume.Audio;

namespace TinyVolume.Views;

public partial class MixerWindow : Window
{
    private const int RouteVerificationMilliseconds = 12000;

    private readonly IAudioBackend _audio;
    private readonly MixerIcons _icons = new();
    private readonly DispatcherTimer _refreshTimer;
    private readonly ObservableCollection<MixerDeviceRow> _rows = [];
    private readonly Dictionary<string, MixerDeviceRow> _deviceRows = new(StringComparer.Ordinal);
    private IReadOnlyList<AudioDevice> _visibleDevices = [];
    private IReadOnlyList<AudioDevice> _allDevices = [];
    private ContextMenu? _routeMenu;
    private PendingRoute? _pendingRoute;
    private long? _nextRefresh;
    private int _routeVersion;

    public MixerWindow(IAudioBackend audio)
    {
        _audio = audio;
        InitializeComponent();
        DeviceList.ItemsSource = _rows;
        _refreshTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher);
        _refreshTimer.Tick += (_, _) =>
        {
            _refreshTimer.Stop();
            RefreshDerivedState(Environment.TickCount64);
        };
        IsVisibleChanged += (_, _) => RefreshDerivedState(Environment.TickCount64);
    }

    public event EventHandler? SettingsRequested;
    public Func<bool>? IsTrayClickInProgress { get; set; }

    public void UpdateSnapshot(AudioSnapshot visible, IReadOnlyList<AudioDevice> allDevices)
    {
        _visibleDevices = visible.Devices;
        _allDevices = allDevices;
        var now = Environment.TickCount64;
        var visibleIds = visible.Devices.Select(device => device.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var removed in _deviceRows.Keys.Where(id => !visibleIds.Contains(id)).ToArray())
        {
            _deviceRows.Remove(removed);
        }

        var orderedDevices = new List<MixerDeviceRow>(visible.Devices.Count);
        foreach (var device in visible.Devices)
        {
            if (!_deviceRows.TryGetValue(device.Id, out var row))
            {
                row = new MixerDeviceRow(device.Id, SetVolume);
                _deviceRows.Add(device.Id, row);
            }

            orderedDevices.Add(row);
            row.Update(device, now);
        }

        MixerRows.Synchronize(_rows, orderedDevices);
        EmptyNotice.Visibility = orderedDevices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SnapshotError.Text = visible.Error ?? string.Empty;
        SnapshotError.Visibility = string.IsNullOrWhiteSpace(visible.Error) ? Visibility.Collapsed : Visibility.Visible;
        VerifyRoute();
        RefreshDerivedState(now);
    }

    private void RefreshDerivedState(long now)
    {
        if (_pendingRoute is { } pending && pending.Deadline <= now)
        {
            _pendingRoute = null;
            ShowStatus($"Output preference saved for {pending.Session.AppName}. Couldn’t verify playback on {pending.DestinationLabel}. Play audio to check the route.", showWindowsMixer: true);
        }

        var nextRefresh = _pendingRoute?.Deadline;
        var signalOutputs = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var row in _rows)
        {
            foreach (var session in row.SessionRows)
            {
                session.RefreshActivity(now);
                if (session.SignalExpiresAt is long expires && (nextRefresh is null || expires < nextRefresh))
                {
                    nextRefresh = expires;
                }

                if (!session.HasSignal)
                {
                    continue;
                }

                if (!signalOutputs.TryGetValue(session.Session.AppKey, out var outputs))
                {
                    outputs = new HashSet<string>(StringComparer.Ordinal);
                    signalOutputs.Add(session.Session.AppKey, outputs);
                }

                outputs.Add(row.DeviceId);
            }
        }

        var focusedRow = (Keyboard.FocusedElement as FrameworkElement)?.DataContext as MixerSessionRow;
        foreach (var row in _rows)
        {
            row.RefreshGroups(signalOutputs, focusedRow);
        }

        ScheduleRefresh(now, nextRefresh);
    }

    private void ScheduleRefresh(long now, long? deadline)
    {
        if (!IsVisible || deadline is null)
        {
            _refreshTimer.Stop();
        }
        else if (!_refreshTimer.IsEnabled || _nextRefresh != deadline)
        {
            _refreshTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, deadline.Value - now));
            _refreshTimer.Start();
        }

        _nextRefresh = deadline;
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        if (!IsKeyboardFocusWithin)
        {
            SettingsButton.Focus();
        }
    }

    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);
        HideIfUnfocused();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Key == Key.Escape && _routeMenu?.IsOpen != true)
        {
            e.Handled = true;
            Hide();
        }
    }

    private void HideIfUnfocused()
    {
        if (IsVisible && !IsActive && _routeMenu?.IsOpen != true && IsTrayClickInProgress?.Invoke() != true)
        {
            Hide();
        }
    }

    private void SettingsClicked(object sender, RoutedEventArgs e)
    {
        Hide();
        SettingsRequested?.Invoke(this, EventArgs.Empty);
    }

    private void CloseClicked(object sender, RoutedEventArgs e) => Hide();

    private void SessionIconLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: MixerSessionRow row })
        {
            row.RequestIcon(_icons);
        }
    }

    private async void SetVolume(MixerVolumeRow row, float volume)
    {
        try
        {
            if (row is MixerSessionRow session)
            {
                await _audio.SetSessionVolumeAsync(row.DeviceId, session.Session.Id, volume);
            }
            else
            {
                await _audio.SetDeviceVolumeAsync(row.DeviceId, volume);
            }
        }
        catch (Exception exception)
        {
            row.RevertVolume(volume);
            ShowStatus($"Couldn’t change volume for {row.Name}. {exception.Message}");
        }
    }

    private async void MuteClicked(object sender, RoutedEventArgs e)
    {
        var row = (MixerVolumeRow)((FrameworkElement)sender).DataContext;
        try
        {
            if (row is MixerSessionRow session)
            {
                await _audio.SetSessionMutedAsync(row.DeviceId, session.Session.Id, !row.IsMuted);
            }
            else
            {
                await _audio.SetDeviceMutedAsync(row.DeviceId, !row.IsMuted);
            }
        }
        catch (Exception exception)
        {
            ShowStatus($"Couldn’t change mute for {row.Name}. {exception.Message}");
        }
    }

    private async void DefaultClicked(object sender, RoutedEventArgs e)
    {
        var row = (MixerDeviceRow)((FrameworkElement)sender).DataContext;
        try
        {
            await _audio.SetDefaultOutputAsync(row.DeviceId);
        }
        catch (Exception exception)
        {
            ShowStatus($"Couldn’t make {row.Name} the default output. {exception.Message}", showWindowsMixer: true);
        }
    }

    private void RouteClicked(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        var row = (MixerSessionRow)button.DataContext;
        var menu = new ContextMenu { PlacementTarget = button, Placement = PlacementMode.Bottom };
        menu.Items.Add(CreateRouteItem(row, null, "Follow Windows default"));
        menu.Items.Add(new Separator());

        var visibleIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var output in _visibleDevices)
        {
            visibleIds.Add(output.Id);
            menu.Items.Add(CreateRouteItem(row, output, RouteItemLabel(row, output)));
        }

        var hidden = new MenuItem { Header = "Hidden outputs" };
        foreach (var output in _allDevices.Where(device => !visibleIds.Contains(device.Id)))
        {
            hidden.Items.Add(CreateRouteItem(row, output, RouteItemLabel(row, output)));
        }

        if (hidden.Items.Count > 0)
        {
            menu.Items.Add(hidden);
        }

        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(_routeMenu, menu))
            {
                _routeMenu = null;
            }

            _ = Dispatcher.BeginInvoke(HideIfUnfocused, DispatcherPriority.Background);
        };
        _routeMenu = menu;
        menu.IsOpen = true;
    }

    private static string RouteItemLabel(MixerSessionRow row, AudioDevice destination) => destination.Id == row.DeviceId
        ? $"{destination.Name} (this output)"
        : destination.Name;

    private MenuItem CreateRouteItem(MixerSessionRow row, AudioDevice? destination, string label)
    {
        var item = new MenuItem { Header = label };
        item.Click += async (_, _) => await ChangeRouteAsync(row, destination);
        return item;
    }

    private async Task ChangeRouteAsync(MixerSessionRow row, AudioDevice? destination)
    {
        var version = ++_routeVersion;
        _pendingRoute = null;
        var session = row.Session;
        var destinationName = destination?.Name ?? "the Windows default output";
        ShowStatus($"Setting {row.Name} to use {destinationName}…");
        try
        {
            await _audio.SetPreferredOutputAsync(row.DeviceId, session.Id, destination?.Id);
            if (version == _routeVersion)
            {
                var now = Environment.TickCount64;
                _pendingRoute = new PendingRoute(row.DeviceId, session, destination?.Id, destinationName,
                    _allDevices, now + RouteVerificationMilliseconds);
                ShowStatus($"{row.Name} is set to use {destinationName}. Waiting for playback there.");
                RefreshDerivedState(now);
            }
        }
        catch (Exception exception)
        {
            if (version == _routeVersion)
            {
                ShowStatus($"Couldn’t change output for {row.Name}. {exception.Message}", showWindowsMixer: true);
            }
        }
    }

    private void VerifyRoute()
    {
        if (_pendingRoute is not { } pending || ReferenceEquals(pending.DevicesWhenRequested, _allDevices))
        {
            return;
        }

        var destination = pending.DestinationId is null
            ? _allDevices.FirstOrDefault(device => device.IsDefault)
            : _allDevices.FirstOrDefault(device => device.Id == pending.DestinationId);
        if (destination is null || !destination.Sessions.Any(session =>
                session.AppKey == pending.Session.AppKey && MixerSessionRow.DetectSignal(session)))
        {
            return;
        }

        // The destination may have already been playing this app. A still-running unmetered
        // source cannot verify a move, and a source that still has signal should stay visible.
        if (destination.Id != pending.SourceId && _allDevices.Any(device => device.Id == pending.SourceId &&
                device.Sessions.Any(session => session.Id == pending.Session.Id &&
                    (MixerSessionRow.DetectSignal(session) || (session.IsActive && !session.Peak.HasValue)))))
        {
            return;
        }

        _pendingRoute = null;
        ShowStatus($"{pending.Session.AppName} is playing on {destination.Name}.");
    }

    private void WindowsMixerClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("ms-settings:apps-volume") { UseShellExecute = true });
            Hide();
        }
        catch (Exception exception)
        {
            ShowStatus($"Open Settings → System → Sound → Volume mixer. {exception.Message}");
        }
    }

    private void ShowStatus(string message, bool showWindowsMixer = false)
    {
        OperationStatus.Text = message;
        StatusPanel.Visibility = Visibility.Visible;
        WindowsMixerButton.Visibility = showWindowsMixer ? Visibility.Visible : Visibility.Collapsed;
        UIElementAutomationPeer.CreatePeerForElement(OperationStatus)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private sealed record PendingRoute(string SourceId, AudioSession Session, string? DestinationId, string DestinationLabel,
        IReadOnlyList<AudioDevice> DevicesWhenRequested, long Deadline);
}
