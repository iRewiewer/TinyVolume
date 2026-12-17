# TinyVolume project notes

## Application structure

- `src/TinyVolume/App.xaml.cs` coordinates the single per-session process, native tray icon, mixer, and Settings. It coalesces audio snapshots before dispatching them to the UI thread.
- `src/TinyVolume/Shell/` owns Windows notification-area messages and per-monitor placement. The speaker icon is rendered from a glyph installed with Windows. Explorer's `TaskbarCreated` message triggers re-registration.
- `src/TinyVolume/Audio/` owns Core Audio endpoint and session objects on a background COM MTA thread. Public operations take endpoint and session instance IDs. `AppKey` is for display grouping and playback observation. Prefer notification callbacks for state changes and meter only while the flyout needs samples.
- `src/TinyVolume/Audio/WindowsAudioPolicy.cs` isolates the undocumented Windows interfaces for changing the default output and app preferences. Keep failure handling local to those commands. The app preference call can succeed before a stream adopts the new route.
- `src/TinyVolume/Views/` contains the Fluent-style WPF mixer and Settings window. The mixer uses measured per-session peaks for activity. It keeps separate session controls for simultaneous outputs and exposes quiet copies through expansion.
- `src/TinyVolume/Configuration/` stores only display order and visibility in a per-user JSON file. Stable endpoint IDs are preferred, with an endpoint ID fallback. Remembered settings survive temporary disconnection.

## Verification

From the repository root, build with `dotnet build src/TinyVolume/TinyVolume.csproj -c Release`. Use `run.bat` to verify the normal launch path on Windows.

1. Left-click the tray speaker twice, then reopen it and press Escape. Reopen it and click another window. Verify each dismissal and that operating a slider leaves the mixer open.
2. Right-click the speaker. Open Settings, reorder two outputs and hide one. Reopen the mixer and verify the order and hidden output. Exit, relaunch, and restore the hidden output in Settings.
3. With a browser playing on one output, check the meter, device and app volume, and both mute controls. If Windows reports quiet copies on other outputs, expand their device details and check that they remain accessible. Exercise simultaneous playback on two outputs when available.
4. Route a playing app to a second device. Verify actual playback there before considering the move confirmed. Test an app that needs playback reopened and restore the app's original preference when finished.
5. Reconnect a USB playback device and check that device list, volume state, and saved layout recover. Check flyout position on a secondary display at a different scale if available.

Local diagnostics and scratch work belong in the ignored `.codex/` directory. A checkout can build and run based on [the README](../README.md).
