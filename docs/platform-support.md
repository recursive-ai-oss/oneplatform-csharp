# Platform support and feature overview

What `RecursiveAI.OnePlatform` provides on each system. The [README](../README.md) has the short version.

Windows, input, IME, clipboard, DPI, displays, gamepads and the desktop shell for .NET applications on Windows, macOS, Linux (Wayland and X11), Android, iOS and the browser. It depends only on the .NET base class library, and is NativeAOT- and trim-compatible.

- One `PlatformApp` per process owns the windows, the event queue and the input state.
- Each operating system's own API is used directly: Win32, the Objective-C runtime for Cocoa and UIKit, Xlib and the Wayland client protocol on Linux, the NDK on Android, and a small script in the browser.
- Desktop windows are decorated, movable and resizable by default, and can be dialogs, always-on-top overlays or popups.
- Desktop services sit beside the windows: a D-Bus client and the Linux portals, the Windows and macOS equivalents (tray icon, notifications, file dialogs, global hotkeys, menu bar, screenshots, single-instance hand-over), and a window accessibility provider that is bridged to UI Automation on Windows, NSAccessibility on macOS, UIAccessibility on iOS and Android's accessibility node provider.
- System-wide input and display capture (`OnePlatform.SystemDesktop`) are opt-in and separate from the app's own event queue. `SystemInput` moves the pointer, clicks, scrolls and types in any program, through `SendInput` on Windows, `CGEventPost` on macOS, XTEST on X11 and the RemoteDesktop portal on Wayland. `ScreenCapture` lists displays and captures one as BGRA pixels, through GDI on Windows, Core Graphics on macOS, `XGetImage` on X11 and the Screenshot portal on Wayland. A missing permission (macOS Accessibility or Screen Recording, a declined portal) throws `OsPermissionException`.
- Overlay windows can be click-through (`OverlayOptions.ClickThrough`), and `PlatformOptions.AccessoryApp` runs a menu-bar-only app on macOS.
- Phones and tablets get touch as pointer input, the soft keyboard (`Window.SetTextInput`, `KeyboardHeight`), safe-area and keyboard insets (`Window.SafeArea`, `ContentInsets`, `VisibleArea`), system bars and their style (`SetSystemBars`, `SetSystemBarStyle`), `PlatformApp.OpenUrl` (also on desktop) and `PlatformApp.Share`.
- A headless backend and `InputInjector` drive an app with no display, so tests can click, type and resize without a window.
- Game controllers, haptics, input actions with rebinding, and text clipboard access are included.

## Support

| | Windows | macOS | Linux | Android, iOS | Browser |
|---|---|---|---|---|---|
| Windows | Win32: ordinary windows, dialogs, overlays, popups, size limits, fullscreen | Cocoa: ordinary windows, dialogs, overlays, popups, size limits, fullscreen | Wayland (`xdg-decoration`, `wlr-layer-shell`, `xdg_popup`) and X11 (EWMH) | one window per activity or scene | one canvas |
| Input | keyboard, mouse, touch, gamepads (XInput) | keyboard, mouse, trackpad, gamepads | keyboard, mouse, touch, gamepads (evdev) | touch, keyboard, gamepads | keyboard, mouse, touch, Gamepad API |
| IME | `WM_IME_*` | `NSTextInputClient` | `text-input-v3` on Wayland; composed keys on X11 | system soft keyboard | page text input |
| Clipboard (text everywhere; HTML, files and custom formats where the system has them, see docs/clipboard.md) | yes | yes | yes (X11 primary selection too) | yes | yes |
| DPI and displays | per-monitor v2 | backing scale | `wp_fractional_scale`, `wp_viewporter`, X11 scale | system scale | `devicePixelRatio` |
| Shell services | `WindowsDesktop`: tray icon, notifications, file dialogs, global hotkeys, menu bar, screenshots; `LocalSingleInstance` | `MacDesktop`: menu bar, status item, file panels, notifications, hotkeys; `LocalSingleInstance` | portals and notification, tray and single-instance services over D-Bus | `OpenUrl`, `Share`, system bars and style, safe area and keyboard insets | none |
| Camera, position, confirm it's you | not offered; position and confirmation: typed "not available" | `Geolocation` and `UserPresence` (`CLLocationManager`, `LAContext`) | `Geolocation` over GeoClue2; confirmation `NotAvailable` | `MobileShell.CaptureAsync`, `Geolocation`, `UserPresence` (`docs/mobile.md`) | none |
| D-Bus and portals | n/a | n/a | `DBusConnection`, `FileChooserPortal`, `ScreenshotPortal`, `GlobalShortcutsSession`, `NotificationService`, `TrayIcon`, `SingleInstance` | n/a | n/a |
| Accessibility | UI Automation provider | NSAccessibility provider | provider model only | UIAccessibility (iOS), `AccessibilityNodeProvider` (Android) | provider model only |
| Injection and capture | `InputInjector`; window and region capture; `SystemInput` and `ScreenCapture` | `InputInjector`; `SystemInput` and `ScreenCapture` | `InputInjector`; screenshot portal; `SystemInput` and `ScreenCapture` | `InputInjector` | `InputInjector` |

"Provider model only" means `Window.Accessibility` keeps the provider and nothing reads it on that system (`WindowAccessibility.IsSupported` is false). The headless backend works everywhere and has no operating-system window.
