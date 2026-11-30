# Changelog

All notable changes to this project are documented in this file. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

## [Unreleased]

### Added
- The platform layer: windows, input, IME, clipboard, displays, gamepads and haptics, the headless backend and `InputInjector`, and the Win32, Cocoa, X11, Wayland, Android, iOS and browser backends, in namespace `OnePlatform`.
- Desktop windows on Wayland and X11: decorated, movable and resizable by default (`xdg-decoration` server-side frames, a client-side frame where the compositor has none, `WM_CLASS`/`_NET_WM_NAME` on X11), application id, size limits, dialogs with a parent, `StartMove`/`StartResize`/`ShowWindowMenu`, keep-on-top overlays (`wlr-layer-shell`; dock-type `_NET_WM_STATE_ABOVE` windows on X11) through `WindowOptions.Overlay`, and popups with an anchor, gravity, constraint adjustment and grab through `PlatformApp.CreatePopup`. See `docs/desktop-windows.md`.
- `tools/WaylandGen` and its protocol XML, which produce the Wayland protocol tables.
