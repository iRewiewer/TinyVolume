using System.Diagnostics;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace TinyVolume.Shell;

internal sealed class TrayIcon : IDisposable
{
    private const uint Add = 0;
    private const uint Modify = 1;
    private const uint Delete = 2;
    private const uint SetFocus = 3;
    private const uint SetVersion = 4;
    private const uint Version4 = 4;
    private const uint IconId = 1;
    private const int TrayMessage = 0x8001;
    private const int LeftButtonUp = 0x0202;
    private const int RightButtonUp = 0x0205;
    private const int ContextMenu = 0x007B;
    private const int KeySelect = 0x0401;
    private const int Select = 0x0400;
    private const int SettingChange = 0x001A;
    private const int ThemeChanged = 0x031A;
    private const uint SettingsCommand = 1;
    private const uint ExitCommand = 2;

    private readonly HwndSource _source;
    private readonly uint _taskbarCreated;
    private bool _installed;
    private bool _usesVersion4;
    private Color? _iconColor;
    private int _lastActivationMessage;
    private long _lastActivation;

    public TrayIcon()
    {
        _taskbarCreated = TrayNative.RegisterWindowMessage("TaskbarCreated");
        _source = new HwndSource(new HwndSourceParameters("TinyVolume Tray")
        {
            WindowStyle = unchecked((int)0x80000000),
            Width = 0,
            Height = 0,
        });
        _source.AddHook(HandleMessage);
        PublishIcon();
    }

    public event Action? Activated;
    public event Action? MenuOpening;
    public event Action? SettingsSelected;
    public event Action? ExitSelected;

    public TrayNative.Rect GetAnchor()
    {
        if (TryGetIconRect(out var rect))
        {
            return rect;
        }

        TrayNative.GetCursorPos(out var cursor);
        return new TrayNative.Rect { Left = cursor.X, Right = cursor.X + 1, Top = cursor.Y, Bottom = cursor.Y + 1 };
    }

    public bool IsMousePressOnIcon()
    {
        return TrayNative.GetAsyncKeyState(0x01) < 0 &&
            TrayNative.GetCursorPos(out var cursor) && TryGetIconRect(out var rect) && rect.Contains(cursor);
    }

    public void Dispose()
    {
        var data = CreateData();
        TrayNative.NotifyIcon(Delete, ref data);
        _source.Dispose();
    }

    private bool TryGetIconRect(out TrayNative.Rect rect)
    {
        var identifier = new TrayNative.NotifyIconIdentifier
        {
            Size = (uint)Marshal.SizeOf<TrayNative.NotifyIconIdentifier>(),
            Window = _source.Handle,
            Id = IconId,
        };
        return TrayNative.Shell_NotifyIconGetRect(ref identifier, out rect) == 0 && rect.Width > 0 && rect.Height > 0;
    }

    private nint HandleMessage(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == _taskbarCreated)
        {
            _installed = false;
            PublishIcon();
        }
        else if (message is SettingChange or ThemeChanged)
        {
            PublishIcon();
        }
        else if (message == TrayMessage)
        {
            var notification = (int)lParam & 0xFFFF;
            if (notification is LeftButtonUp or Select or KeySelect)
            {
                DispatchActivation(notification);
            }
            else if (notification == ContextMenu || (notification == RightButtonUp && !_usesVersion4))
            {
                var location = _usesVersion4
                    ? new TrayNative.Point { X = (short)(long)wParam, Y = (short)((long)wParam >> 16) }
                    : GetAnchor().Center;
                if (location.X == -1 && location.Y == -1)
                {
                    location = GetAnchor().Center;
                }

                _source.Dispatcher.BeginInvoke(DispatcherPriority.Input, () => OpenMenu(location));
            }

            handled = true;
        }

        return 0;
    }

    private void DispatchActivation(int notification)
    {
        var now = Environment.TickCount64;
        // Explorer can report both a mouse-up and an accessibility activation for one click.
        if (notification != KeySelect && _lastActivationMessage != KeySelect &&
            notification != _lastActivationMessage && now - _lastActivation < 100)
        {
            return;
        }

        _lastActivation = now;
        _lastActivationMessage = notification;
        _source.Dispatcher.BeginInvoke(DispatcherPriority.Input, () => Activated?.Invoke());
    }

    private void OpenMenu(TrayNative.Point location)
    {
        MenuOpening?.Invoke();
        var menu = TrayNative.CreatePopupMenu();
        if (menu == 0)
        {
            return;
        }

        uint command;
        try
        {
            TrayNative.AppendMenu(menu, 0, SettingsCommand, "&Settings");
            TrayNative.AppendMenu(menu, 0, ExitCommand, "E&xit");
            TrayNative.SetForegroundWindow(_source.Handle);
            const uint rightButtonReturnCommand = 0x0002 | 0x0100;
            command = TrayNative.TrackPopupMenuEx(menu, rightButtonReturnCommand, location.X, location.Y, _source.Handle, 0);
            TrayNative.PostMessage(_source.Handle, 0, 0, 0);
        }
        finally
        {
            TrayNative.DestroyMenu(menu);
        }

        switch (command)
        {
            case SettingsCommand:
                SettingsSelected?.Invoke();
                break;
            case ExitCommand:
                ExitSelected?.Invoke();
                break;
            default:
                var data = CreateData();
                TrayNative.NotifyIcon(SetFocus, ref data);
                break;
        }
    }

    private void PublishIcon()
    {
        var color = GetIconColor();
        if (_installed && _iconColor == color)
        {
            return;
        }

        var icon = DrawIcon(color);
        try
        {
            var data = CreateData();
            data.Flags = 0x01 | 0x02 | 0x04 | 0x80; // callback, icon, tooltip and show tooltip
            data.CallbackMessage = TrayMessage;
            data.Icon = icon;
            data.Tooltip = "TinyVolume";

            if (_installed && TrayNative.NotifyIcon(Modify, ref data))
            {
                _iconColor = color;
                return;
            }

            _installed = TrayNative.NotifyIcon(Add, ref data);
            _iconColor = color;
            if (_installed)
            {
                data.Version = Version4;
                _usesVersion4 = TrayNative.NotifyIcon(SetVersion, ref data);
            }
            else
            {
                Debug.WriteLine("TinyVolume is waiting for the Windows notification area.");
            }
        }
        finally
        {
            TrayNative.DestroyIcon(icon);
        }
    }

    private TrayNative.NotifyIconData CreateData() => new()
    {
        Size = (uint)Marshal.SizeOf<TrayNative.NotifyIconData>(),
        Window = _source.Handle,
        Id = IconId,
        Tooltip = "",
        Info = "",
        InfoTitle = "",
    };

    private static Color GetIconColor()
    {
        if (SystemParameters.HighContrast)
        {
            return SystemColors.WindowTextColor;
        }

        var theme = Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", 0);
        return theme is 1 ? Colors.Black : Colors.White;
    }

    private static nint DrawIcon(Color color)
    {
        const int size = 32;
        var drawing = new DrawingVisual();
        var glyph = new FormattedText("\uE767", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface("Segoe Fluent Icons, Segoe MDL2 Assets"), 24, Brushes.White, 1);
        var geometry = glyph.BuildGeometry(new System.Windows.Point());
        var bounds = geometry.Bounds;
        using (var context = drawing.RenderOpen())
        {
            context.PushTransform(new TranslateTransform(
                (size - bounds.Width) / 2 - bounds.Left,
                (size - bounds.Height) / 2 - bounds.Top));
            context.DrawGeometry(new SolidColorBrush(color), null, geometry);
            context.Pop();
        }

        var raster = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        raster.Render(drawing);
        var pixels = new byte[size * size * 4];
        raster.CopyPixels(pixels, size * 4, 0);
        using var bitmap = new System.Drawing.Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        var data = bitmap.LockBits(new System.Drawing.Rectangle(0, 0, size, size),
            ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        try
        {
            for (var y = 0; y < size; y++)
            {
                Marshal.Copy(pixels, y * size * 4, data.Scan0 + y * data.Stride, size * 4);
            }
        }
        finally
        {
            bitmap.UnlockBits(data);
        }

        return bitmap.GetHicon();
    }
}
