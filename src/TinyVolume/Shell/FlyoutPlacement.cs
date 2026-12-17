using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace TinyVolume.Shell;

internal static class FlyoutPlacement
{
    private const int Gap = 8;
    private const uint MoveOnlyWithoutActivation = 0x0001 | 0x0004 | 0x0010;

    public static void Show(Window window, TrayNative.Rect anchor)
    {
        var monitor = GetMonitor(anchor);
        var handle = new WindowInteropHelper(window).EnsureHandle();
        if (monitor.WorkArea.Height > 0)
        {
            // Move the hidden HWND first so WPF lays out the flyout using the destination monitor's DPI.
            Move(handle, monitor.WorkArea.Left + Gap, monitor.WorkArea.Top + Gap);
            var dpi = TrayNative.GetDpiForWindow(handle);
            window.MaxHeight = Math.Max(window.MinHeight, (monitor.WorkArea.Height - 2 * Gap) * 96d / Math.Max(dpi, 96u));
        }

        window.Opacity = 0;
        try
        {
            window.Show();
            window.UpdateLayout();
            Reposition(window, anchor);
        }
        finally
        {
            window.Opacity = 1;
        }

        window.Activate();
    }

    public static void Reposition(Window window, TrayNative.Rect anchor)
    {
        var handle = new WindowInteropHelper(window).Handle;
        var monitor = GetMonitor(anchor);
        if (handle == 0 || monitor.WorkArea.Height <= 0 || !TrayNative.GetWindowRect(handle, out var rect))
        {
            return;
        }

        var area = monitor.WorkArea;
        var point = anchor.Center;
        var x = point.X - rect.Width / 2;
        var y = anchor.Top - rect.Height - Gap;
        if (point.X < area.Left)
        {
            x = anchor.Right + Gap;
            y = point.Y - rect.Height / 2;
        }
        else if (point.X >= area.Right)
        {
            x = anchor.Left - rect.Width - Gap;
            y = point.Y - rect.Height / 2;
        }
        else if (point.Y < area.Top || (y < area.Top && anchor.Bottom + Gap + rect.Height <= area.Bottom))
        {
            y = anchor.Bottom + Gap;
        }

        x = Math.Clamp(x, area.Left + Gap, Math.Max(area.Left + Gap, area.Right - rect.Width - Gap));
        y = Math.Clamp(y, area.Top + Gap, Math.Max(area.Top + Gap, area.Bottom - rect.Height - Gap));
        Move(handle, x, y);
    }

    private static TrayNative.MonitorInfo GetMonitor(TrayNative.Rect anchor)
    {
        var monitor = TrayNative.MonitorFromPoint(anchor.Center, 2);
        var info = new TrayNative.MonitorInfo { Size = (uint)Marshal.SizeOf<TrayNative.MonitorInfo>() };
        TrayNative.GetMonitorInfo(monitor, ref info);
        return info;
    }

    private static void Move(nint handle, int x, int y) =>
        TrayNative.SetWindowPos(handle, 0, x, y, 0, 0, MoveOnlyWithoutActivation);
}
