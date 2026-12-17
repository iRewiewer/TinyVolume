# TinyVolume

TinyVolume is a Windows tray mixer for controlling app and device volumes, moving apps between playback outputs, and keeping a long device list manageable.

## Run from source

1. Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) on Windows 11 24H2 or later.
2. Run `run.bat` from the checkout. On Windows with Git Bash, use `./run.sh`.
3. Find the speaker icon with the **TinyVolume** tooltip. Open the taskbar overflow if Windows put it there.

Run TinyVolume in the Windows desktop session you want to control. It uses that session's taskbar and Core Audio devices. The first build may download .NET Windows targeting packs.

## Use the mixer

- Left-click TinyVolume's speaker icon to open or close the mixer. Escape and clicking away also close it.
- Adjust volume and mute for an output or an app. Use an app's output control to set its preferred device. Apps on more than one device keep separate volume controls.
- Live indicators show which rows have recently registered an audio signal. Quiet copies of a playing app can be expanded from their device's hidden-session row.
- Right-click the tray icon and choose **Settings** to reorder or hide devices. Restore them from the same window. Visibility controls which outputs appear in TinyVolume's flyout.
- To stop the app, right-click the tray icon and choose **Exit**.

Some apps adopt a new Windows output preference only when playback is reopened. Apps with their own device picker can keep using that selection. TinyVolume checks for signal on the requested device and offers a link to Windows Volume Mixer if the preference cannot be applied or playback cannot be confirmed.

Device layout is saved to `%LOCALAPPDATA%\TinyVolume\device-layout.json`. [Project notes](.codex-docs/README.md) cover architecture and verification.
