# Changelog

All notable changes to this project are documented in this file. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

## [Unreleased]

### Added
- `Window.Activate(string? activationToken = null)`: brings a window to the front, un-minimizes it and gives it the keyboard focus, on Wayland (`xdg_activation_v1`, with the token a launcher passed in or one requested from the latest input), X11 (`_NET_ACTIVE_WINDOW` with source and input time, `_NET_STARTUP_ID`, map to un-iconify), Win32 (`ShowWindow(SW_RESTORE)`, `SetForegroundWindow` with an input-queue attach fallback) and Cocoa (`deminiaturize:`, `activateIgnoringOtherApps:`, `makeKeyAndOrderFront:`). `ActivationUnavailableException` (with `Requirement`) names the missing protocol. `WindowActivation.AllowForeground(processId)` is the Windows launcher's half. `ActivationRequest.ActivationToken` returns the token or startup id a second launch forwarded, and `SingleInstance.Acquire` has an overload taking the token to forward (it also forwards `DESKTOP_STARTUP_ID` now). See `docs/desktop-windows.md`.
- `OnePlatform.DBus`: a BCL-only D-Bus client (marshalling, authentication, calls, signals, exported objects, name ownership) and `OnePlatform.Shell`: single-instance activation, the FileChooser, Screenshot, GlobalShortcuts and Notification portals (with the `org.freedesktop.Notifications` fallback) and a StatusNotifierItem tray icon with a dbusmenu menu. See `docs/linux-shell.md`.
- The platform layer: windows, input, IME, clipboard, displays, gamepads and haptics, the headless backend and `InputInjector`, and the Win32, Cocoa, X11, Wayland, Android, iOS and browser backends, in namespace `OnePlatform`.
- Desktop windows on Wayland and X11: decorated, movable and resizable by default (`xdg-decoration` server-side frames, a client-side frame where the compositor has none, `WM_CLASS`/`_NET_WM_NAME` on X11), application id, size limits, dialogs with a parent, `StartMove`/`StartResize`/`ShowWindowMenu`, keep-on-top overlays (`wlr-layer-shell`; dock-type `_NET_WM_STATE_ABOVE` windows on X11) through `WindowOptions.Overlay`, and popups with an anchor, gravity, constraint adjustment and grab through `PlatformApp.CreatePopup`. See `docs/desktop-windows.md`.
- `tools/WaylandGen` and its protocol XML, which produce the Wayland protocol tables.
