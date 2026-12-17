using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace TinyVolume.Audio;

internal sealed record AudioProcessIdentity(string Key, string Name, long StartedAt, string? ExecutablePath = null)
{
    private const uint QueryLimitedInformation = 0x1000;

    internal static AudioProcessIdentity Read(uint processId)
    {
        using var process = OpenProcess(QueryLimitedInformation, false, processId);
        if (process.IsInvalid)
        {
            return new($"pid:{processId}", $"App {processId}", 0);
        }

        var image = ReadImage(process);
        var appId = new StringBuilder(384);
        var appIdLength = (uint)appId.Capacity;
        var result = GetApplicationUserModelId(process, ref appIdLength, appId);
        var key = result == 0 ? $"appid:{appId}" : image is null ? $"pid:{processId}" : $"exe:{image.ToUpperInvariant()}";
        GetProcessTimes(process, out var startedAt, out _, out _, out _);

        var name = image is null ? $"App {processId}" : Path.GetFileNameWithoutExtension(image);
        if (image is not null)
        {
            try
            {
                var description = FileVersionInfo.GetVersionInfo(image).FileDescription;
                if (!string.IsNullOrWhiteSpace(description))
                {
                    name = description.Trim();
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine(exception);
            }
        }

        return new(key, name, startedAt, image);
    }

    internal static SafeProcessHandle OpenRunning(uint processId, long startedAt)
    {
        var process = OpenProcess(QueryLimitedInformation, false, processId);
        if (process.IsInvalid || !GetProcessTimes(process, out var currentStart, out var exitedAt, out _, out _) ||
            exitedAt != 0 || (startedAt != 0 && currentStart != startedAt))
        {
            process.Dispose();
            throw new InvalidOperationException("The app has closed or restarted. Play audio again and retry the output change.");
        }

        return process;
    }

    private static string? ReadImage(SafeProcessHandle process)
    {
        var image = new StringBuilder(512);
        var length = (uint)image.Capacity;
        if (QueryFullProcessImageName(process, 0, image, ref length))
        {
            return image.ToString();
        }

        if (Marshal.GetLastPInvokeError() == 122 /* ERROR_INSUFFICIENT_BUFFER */)
        {
            image.EnsureCapacity(32768);
            length = (uint)image.Capacity;
            if (QueryFullProcessImageName(process, 0, image, ref length))
            {
                return image.ToString();
            }
        }

        return null;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder image, ref uint length);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetApplicationUserModelId(SafeProcessHandle process, ref uint length, StringBuilder id);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);
}
