using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TinyVolume.Views;

internal sealed class MixerIcons
{
    private readonly Dictionary<string, Task<ImageSource?>> _icons = new(StringComparer.OrdinalIgnoreCase);

    public Task<ImageSource?> GetAsync(string executablePath)
    {
        if (!_icons.TryGetValue(executablePath, out var icon))
        {
            // Only read embedded executable resources. Shell file associations and user-supplied
            // session icon paths can point outside the app that owns the session.
            icon = Task.Run(() => Extract(executablePath));
            _icons.Add(executablePath, icon);
        }

        return icon;
    }

    private static ImageSource? Extract(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            if (root is not { Length: 3 } || root[1] != ':' || !Path.IsPathFullyQualified(path) ||
                !string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase) ||
                new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram) ||
                (File.GetAttributes(path) & FileAttributes.Offline) != 0)
            {
                return null;
            }

            var extracted = ExtractIconExW(path, 0, out var icon, IntPtr.Zero, 1);
            if (icon == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                if (extracted != 1)
                {
                    return null;
                }

                var image = Imaging.CreateBitmapSourceFromHIcon(icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                image.Freeze();
                return image;
            }
            finally
            {
                DestroyIcon(icon);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException or ExternalException)
        {
            return null;
        }
    }

    [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconExW(string file, int iconIndex, out IntPtr largeIcon, IntPtr smallIcon, uint count);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr icon);
}
