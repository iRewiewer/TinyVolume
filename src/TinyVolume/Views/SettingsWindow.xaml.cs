using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using TinyVolume.Audio;
using TinyVolume.Configuration;

namespace TinyVolume.Views;

internal partial class SettingsWindow : Window
{
    private const string DeviceDragFormat = "TinyVolume.PlaybackDevice";

    private readonly DeviceLayoutStore _store;
    private readonly ObservableCollection<DeviceRow> _rows = [];
    private readonly HashSet<string> _connectedDeviceIds = new(StringComparer.Ordinal);
    private string? _defaultDeviceId;
    private DeviceRow? _dragCandidate;
    private DeviceRow? _draggedRow;
    private Point _dragStart;
    private long _nextDragScroll;

    public SettingsWindow(DeviceLayoutStore store)
    {
        _store = store;
        InitializeComponent();
        DeviceList.ItemsSource = _rows;
        RefreshRows();
        ShowError(store.LoadError);
    }

    public event Action? LayoutChanged;

    public void UpdateDevices(IReadOnlyList<AudioDevice> devices)
    {
        _store.Observe(devices);
        _connectedDeviceIds.Clear();
        _defaultDeviceId = null;
        foreach (var device in devices)
        {
            _connectedDeviceIds.Add(device.PersistentId);
            if (device.IsDefault)
            {
                _defaultDeviceId = device.PersistentId;
            }
        }

        RefreshRows();
    }

    private void RefreshRows()
    {
        var existingRows = _rows.ToDictionary(row => row.PersistentId, StringComparer.Ordinal);
        for (var index = 0; index < _store.Entries.Count; index++)
        {
            var entry = _store.Entries[index];
            var label = entry.Name;
            if (!_connectedDeviceIds.Contains(entry.PersistentId))
            {
                label += " (disconnected)";
            }
            else if (entry.PersistentId == _defaultDeviceId)
            {
                label += " (default)";
            }

            if (!existingRows.TryGetValue(entry.PersistentId, out var row))
            {
                _rows.Insert(index, new DeviceRow(entry, label));
                continue;
            }

            row.Update(entry, label);
            var currentIndex = _rows.IndexOf(row);
            if (currentIndex != index)
            {
                _rows.Move(currentIndex, index);
            }
        }

        EmptyMessage.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateMoveButtons();
    }

    private void OnVisibilityClick(object sender, RoutedEventArgs args)
    {
        if (sender is CheckBox { DataContext: DeviceRow row } checkBox)
        {
            DeviceList.SelectedItem = row;
            if (!SaveEdit(() => _store.SetHidden(row.PersistentId, checkBox.IsChecked != true)))
            {
                checkBox.GetBindingExpression(ToggleButton.IsCheckedProperty)?.UpdateTarget();
            }
        }
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs args) => UpdateMoveButtons();

    private void UpdateMoveButtons()
    {
        var index = DeviceList.SelectedIndex;
        MoveUpButton.IsEnabled = index > 0;
        MoveDownButton.IsEnabled = index >= 0 && index < _rows.Count - 1;
    }

    private void OnMoveUpClick(object sender, RoutedEventArgs args) => MoveSelected(-1);

    private void OnMoveDownClick(object sender, RoutedEventArgs args) => MoveSelected(1);

    private void MoveSelected(int offset)
    {
        if (DeviceList.SelectedItem is DeviceRow row)
        {
            MoveRow(row, DeviceList.SelectedIndex + offset);
        }
    }

    private void MoveRow(DeviceRow row, int targetIndex)
    {
        if (SaveEdit(() => _store.Move(row.PersistentId, targetIndex)))
        {
            DeviceList.SelectedItem = row;
            DeviceList.ScrollIntoView(row);
        }
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.Escape)
        {
            Close();
            args.Handled = true;
            return;
        }

        if ((Keyboard.Modifiers & ModifierKeys.Alt) != 0 && args.SystemKey is Key.Up or Key.Down)
        {
            MoveSelected(args.SystemKey == Key.Up ? -1 : 1);
            args.Handled = true;
        }
    }

    private void OnDevicePointerPressed(object sender, MouseButtonEventArgs args)
    {
        _dragCandidate = null;
        if (args.OriginalSource is DependencyObject source && FindAncestor<CheckBox>(source) is null &&
            ItemsControl.ContainerFromElement(DeviceList, source) is ListBoxItem { DataContext: DeviceRow row })
        {
            _dragStart = args.GetPosition(DeviceList);
            _dragCandidate = row;
        }
    }

    private void OnDevicePointerReleased(object sender, MouseButtonEventArgs args) => _dragCandidate = null;

    private void OnDevicePointerMoved(object sender, MouseEventArgs args)
    {
        if (args.LeftButton != MouseButtonState.Pressed)
        {
            _dragCandidate = null;
            return;
        }

        if (_dragCandidate is not DeviceRow row)
        {
            return;
        }

        var travel = args.GetPosition(DeviceList) - _dragStart;
        if (Math.Abs(travel.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(travel.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        _dragCandidate = null;
        _draggedRow = row;
        _nextDragScroll = 0;
        try
        {
            DragDrop.DoDragDrop(DeviceList, new DataObject(DeviceDragFormat, row.PersistentId), DragDropEffects.Move);
        }
        finally
        {
            _draggedRow = null;
            DropMarker.Visibility = Visibility.Collapsed;
        }

        args.Handled = true;
    }

    private void OnDeviceDragOver(object sender, DragEventArgs args)
    {
        args.Handled = true;
        if (!IsDeviceDrag(args))
        {
            args.Effects = DragDropEffects.None;
            return;
        }

        var pointer = args.GetPosition(DeviceListArea);
        ScrollNearEdges(pointer.Y);
        if (GetDropInsertionIndex(args, out var markerY) is null)
        {
            args.Effects = DragDropEffects.None;
            DropMarker.Visibility = Visibility.Collapsed;
            return;
        }

        args.Effects = DragDropEffects.Move;
        DropMarker.X1 = 2;
        DropMarker.X2 = DeviceListArea.ActualWidth - 2;
        DropMarker.Y1 = markerY;
        DropMarker.Y2 = markerY;
        DropMarker.Visibility = Visibility.Visible;
    }

    private void OnDeviceDragLeave(object sender, DragEventArgs args) =>
        DropMarker.Visibility = Visibility.Collapsed;

    private void OnDeviceDrop(object sender, DragEventArgs args)
    {
        args.Handled = true;
        DropMarker.Visibility = Visibility.Collapsed;
        if (_draggedRow is not DeviceRow row || !IsDeviceDrag(args) ||
            GetDropInsertionIndex(args, out _) is not int index)
        {
            args.Effects = DragDropEffects.None;
            return;
        }

        if (_rows.IndexOf(row) < index)
        {
            index--;
        }

        MoveRow(row, index);
        args.Effects = DragDropEffects.Move;
    }

    private bool IsDeviceDrag(DragEventArgs args) =>
        _draggedRow is not null &&
        args.Data.GetDataPresent(DeviceDragFormat, autoConvert: false) &&
        args.Data.GetData(DeviceDragFormat, autoConvert: false) as string == _draggedRow.PersistentId;

    private int? GetDropInsertionIndex(DragEventArgs args, out double markerY)
    {
        var pointer = args.GetPosition(DeviceListArea);
        markerY = pointer.Y;
        var item = DeviceList.InputHitTest(args.GetPosition(DeviceList)) as DependencyObject;
        if (item is null || FindAncestor<ScrollBar>(item) is not null)
        {
            return null;
        }

        if (ItemsControl.ContainerFromElement(DeviceList, item) is ListBoxItem { DataContext: DeviceRow target } container)
        {
            var below = args.GetPosition(container).Y >= container.ActualHeight / 2;
            var y = below ? container.ActualHeight : 0;
            markerY = container.TranslatePoint(new Point(0, y), DeviceListArea).Y;
            return _rows.IndexOf(target) + (below ? 1 : 0);
        }

        return pointer.Y < 2 ? 0 : _rows.Count;
    }

    private void ScrollNearEdges(double y)
    {
        const double edgeSize = 24;
        var now = Environment.TickCount64;
        if (now < _nextDragScroll || y >= edgeSize && y <= DeviceListArea.ActualHeight - edgeSize)
        {
            return;
        }

        DeviceList.ApplyTemplate();
        if (FindDescendant<ScrollViewer>(DeviceList) is ScrollViewer scroll)
        {
            var direction = y < edgeSize ? -1 : 1;
            scroll.ScrollToVerticalOffset(scroll.VerticalOffset + direction * edgeSize);
            _nextDragScroll = now + 90;
        }
    }

    private bool SaveEdit(Func<bool> edit)
    {
        try
        {
            if (!edit())
            {
                return false;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            var saveError = $"Device settings could not be saved. {exception.Message}";
            ShowError(_store.LoadError is string loadError ? $"{loadError}\n{saveError}" : saveError);
            return false;
        }

        RefreshRows();
        ShowError(_store.LoadError);
        LayoutChanged?.Invoke();
        return true;
    }

    private void ShowError(string? message)
    {
        ErrorMessage.Text = message ?? string.Empty;
        ErrorMessage.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private static T? FindAncestor<T>(DependencyObject source) where T : DependencyObject
    {
        for (DependencyObject? element = source; element is not null;)
        {
            if (element is T match)
            {
                return match;
            }

            element = element is ContentElement content
                ? ContentOperations.GetParent(content) ?? (content as FrameworkContentElement)?.Parent
                : VisualTreeHelper.GetParent(element);
        }

        return null;
    }

    private static T? FindDescendant<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match)
            {
                return match;
            }

            if (FindDescendant<T>(child) is T descendant)
            {
                return descendant;
            }
        }

        return null;
    }

    private sealed class DeviceRow(DeviceLayoutEntry entry, string label) : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        public string PersistentId => entry.PersistentId;

        public string Label => label;

        public string VisibilityLabel => $"Show {entry.Name} in mixer";

        public bool ShowInMixer => !entry.IsHidden;

        public void Update(DeviceLayoutEntry newEntry, string newLabel)
        {
            if (entry == newEntry && label == newLabel)
            {
                return;
            }

            entry = newEntry;
            label = newLabel;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        }
    }
}
