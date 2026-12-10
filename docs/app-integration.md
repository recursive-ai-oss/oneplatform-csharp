# Taskbar status, login start, links, lifecycle, permissions and transparent windows

What an app does to behave like a native one when the user is not looking at its window. Every call below reports a system that cannot do it
with a typed exception or status, never silently.

## Badge and progress

```csharp
window.SetTaskbarProgress(TaskbarProgressState.Normal, 0.4); // None, Indeterminate, Normal, Error, Paused
window.SetBadgeCount(3);                                     // 0 clears
if (!window.CanShowTaskbarStatus) { /* hide the feature */ }
```

| System | What is used |
|---|---|
| Windows | `ITaskbarList3`: `SetProgressState`/`SetProgressValue`, and an overlay icon (a red disc with the number, `9+` above 9, drawn by the library). The calls are sent again on `TaskbarButtonCreated`, so progress set before Explorer made the button still shows. |
| macOS | `NSApplication.dockTile`: the badge label, and a content view that draws the app icon with an `NSProgressIndicator`. The dock tile belongs to the app, so the last window to set it wins. |
| Linux | the `com.canonical.Unity.LauncherEntry` `Update` signal (`count`, `progress`) for `application://<AppId>.desktop`. KDE Plasma's task manager and several docks show it; a shell that does not simply ignores the signal. `CanShowTaskbarStatus` only says a session bus exists. |
| iOS | the icon badge (`applicationIconBadgeNumber`; the user must have allowed badges, see permissions). Progress throws `ShellUnavailableException`. |
| Android, browser | `CanShowTaskbarStatus` is false; both calls throw `ShellUnavailableException`. |

The window's `AppId` (`WindowOptions.AppId`) must match the installed desktop file name on Linux.

## Start at login

```csharp
await Autostart.EnableAsync(new AutostartOptions { AppId = "org.example.Notes", Name = "Notes", Arguments = ["--minimized"] });
var state = Autostart.Query("org.example.Notes"); // Enabled, Disabled, RequiresApproval, Unknown
await Autostart.DisableAsync("org.example.Notes");
```

Only the app's own entry is written or removed.

| System | Entry |
|---|---|
| Linux | `$XDG_CONFIG_HOME/autostart/<AppId>.desktop` (Desktop Entry, `X-GNOME-Autostart-enabled=true`). Inside a Flatpak sandbox the Background portal's `RequestBackground` with `autostart` is called instead (the user sees its prompt). |
| Windows | a string value named `<AppId>` in `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`. A packaged (MSIX) app declares a start-up task in its manifest instead (`UrlSchemeManifests.MsixStartupTask`); the library does not call the WinRT `StartupTask` API. |
| macOS | an app bundle: `SMAppService.mainAppService` (macOS 13+; the user can switch it in System Settings, Login Items, so `RequiresApproval` is possible). Outside a bundle: `~/Library/LaunchAgents/<AppId>.plist` with `RunAtLoad`. |
| Android, iOS, browser | not supported: `ShellUnavailableException`. |

## URL schemes (deep links)

Links reach the app as `PlatformEventKind.UrlOpened` events whose `Text` is the link. Treat it as untrusted input.

```csharp
var app = PlatformApp.Create(new PlatformOptions { UrlSchemes = ["myapp"] }); // links in this launch's arguments arrive first
UrlSchemes.Register(new UrlSchemeRegistration { Scheme = "myapp", AppId = "org.example.Notes", Name = "Notes" }); // unpackaged Linux/Windows
// a later launch is handed to the running copy by SingleInstance (Linux) or LocalSingleInstance (Windows, macOS):
SingleInstance.Acquire(bus, "org.example.Notes", args, request => app.PostActivation(request));
```

| System | Registration | Delivery |
|---|---|---|
| Linux | `<AppId>.<scheme>-handler.desktop` in `$XDG_DATA_HOME/applications` with `MimeType=x-scheme-handler/<scheme>;` and `Exec=… %u`, and the default in `$XDG_CONFIG_HOME/mimeapps.list`. `Unregister` removes both, and only what carries the library's marker. | the link is an argument; `SingleInstance` hands it to the running copy. |
| Windows | `HKCU\Software\Classes\<scheme>` with `URL Protocol`, `DefaultIcon` and `shell\open\command` (`"exe" "%1"`), plus the value `OneAppId` holding the id (the same value the installer writes) so `Unregister` removes only its own key. MSIX: the protocol extension in the manifest. | the link is an argument; `LocalSingleInstance` hands it over. |
| macOS | `CFBundleURLTypes` in `Info.plist` (LaunchServices reads it; there is no run-time registration). | the `kAEGetURL` Apple Event, at launch and while running. |
| Android | an `intent-filter` for `VIEW` with `<data android:scheme>`; use `launchMode="singleTask"` on the activity. | `onCreate`'s intent and `onNewIntent`. |
| iOS | `CFBundleURLTypes` in `Info.plist`. | `application:openURL:options:` and `scene:openURLContexts:` (and the scene's connection options at launch). |

`http`, `https`, `file`, `ftp`, `mailto`, `javascript`, `data`, `about`, `blob`, `ws` and `wss` are refused. `UrlSchemeManifests` returns the
package fragments (desktop-entry `MimeType`, MSIX protocol and start-up task, `Info.plist` `CFBundleURLTypes`, Android `intent-filter`).

What a packager writes: the desktop file with `MimeType=x-scheme-handler/<scheme>;` and `Exec` ending in `%u`; the MSIX manifest's `uap:Protocol`
(and `desktop:StartupTask` for login start); `Info.plist`'s `CFBundleURLTypes`; `AndroidManifest.xml`'s `intent-filter` (and the permissions
below); the `NS…UsageDescription` keys.

## App lifecycle

`PlatformEventKind.AppLifecycle` carries `AppLifecycleState`:

- `Paused` / `Resumed`: Android `onPause`/`onResume`, iOS scene background/foreground.
- `LowMemory`: Android `onLowMemory`, iOS memory warning.
- `SessionEnding`: the user is logging out or the machine is shutting down. Windows `WM_QUERYENDSESSION` (once, however many windows; the
  system's default answer, "yes", stands, and `WM_ENDSESSION` also queues `QuitRequested`), macOS `NSWorkspaceWillPowerOffNotification` (and
  `applicationShouldTerminate` still queues `QuitRequested`), Linux logind's `PrepareForShutdown(true)` on the system bus (X11 and Wayland
  backends; nothing is watched where there is no system bus; `ONEPLATFORM_NO_SESSION_WATCH=1` turns it off). Save state when it arrives. No
  inhibitor lock is taken, so the app has only what time the system allows.

## Permissions

```csharp
var status = await app.GetPermissionStatusAsync(PermissionKind.Camera);   // never prompts
status = await app.RequestPermissionAsync(PermissionKind.Camera);        // prompts when NotDetermined
```

`PermissionKind`: `Camera`, `Microphone`, `Notifications`, `Location`. `PermissionStatus`: `Granted`, `NotDetermined`, `Denied`, `Restricted`, `Unavailable`.

| System | Source |
|---|---|
| Android | `checkSelfPermission` and `requestPermissions` (the activity's `opPermissionState`, `opRequestPermission`, `onRequestPermissionsResult`; rebuild the dex from `build/android/OnePlatformActivity.java` if you ship your own). Android never says "not asked", so the activity remembers it asked: `NotDetermined` until the first request, then `Denied`. Notifications below Android 13 read `areNotificationsEnabled`. The manifest must declare `CAMERA`, `RECORD_AUDIO`, `POST_NOTIFICATIONS`, `ACCESS_FINE_LOCATION` as used. |
| iOS, macOS | `AVCaptureDevice` authorization, `UNUserNotificationCenter` (app bundles only; a bare executable answers `Unavailable`), `CLLocationManager`. `Info.plist` needs `NSCameraUsageDescription`, `NSMicrophoneUsageDescription`, `NSLocationWhenInUseUsageDescription`. |
| Windows | the privacy switches under `HKCU\Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore` (`webcam`, `microphone`, `location`: `Allow`/`Deny`); an unpackaged app cannot raise a prompt, so a request returns the standing answer. |
| Linux | `Granted`, except in a Flatpak sandbox for the camera: the Camera portal (`IsCameraPresent`, `AccessCamera`). |
| Browser | `Granted` (the page's own prompts apply when the capability is used). |

## Transparent windows

`WindowOptions.Transparent = true` (with `Decorations = DecorationPreference.None` for a frameless window that draws its own outline). Pixels are
premultiplied: `PresentPixels` and `FillSolid` take colour channels already scaled by alpha. Check `Window.IsTransparent`.

| System | How |
|---|---|
| Wayland | `wl_shm` ARGB8888 buffers (no opaque region), so every compositor blends them. |
| X11 | a 32-bit TrueColor visual with its own colormap; needs a compositing manager (`_NET_WM_CM_S<n>` owned), else `CreateWindow` throws and says so. |
| Windows | a layered window updated with `UpdateLayeredWindow` and a premultiplied 32-bit DIB; frameless only; fully clear pixels let the mouse through. This is the CPU path. A GPU swapchain on a layered window needs the graphics layer's own composition support. |
| macOS | a non-opaque `NSWindow` with a clear background and a non-opaque Metal layer (GPU path). |
| Android, iOS, browser | not available: `CreateWindow` throws `PlatformException`. |

## Trying it

`tests/OnePlatform.ShellProof` is a small program that drives each of these on a real system (modes listed at the top of its `Program.cs`).
