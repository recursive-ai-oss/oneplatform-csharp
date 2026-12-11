# RecursiveAI.OnePlatform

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
| D-Bus and portals | n/a | n/a | `DBusConnection`, `FileChooserPortal`, `ScreenshotPortal`, `GlobalShortcutsSession`, `NotificationService`, `TrayIcon`, `SingleInstance` | n/a | n/a |
| Accessibility | UI Automation provider | NSAccessibility provider | provider model only | UIAccessibility (iOS), `AccessibilityNodeProvider` (Android) | provider model only |
| Injection and capture | `InputInjector`; window and region capture; `SystemInput` and `ScreenCapture` | `InputInjector`; `SystemInput` and `ScreenCapture` | `InputInjector`; screenshot portal; `SystemInput` and `ScreenCapture` | `InputInjector` | `InputInjector` |

"Provider model only" means `Window.Accessibility` keeps the provider and nothing reads it on that system (`WindowAccessibility.IsSupported` is false). The headless backend works everywhere and has no operating-system window.

## Getting started

```csharp
using OnePlatform;

using var app = PlatformApp.Create();                       // picks Wayland, X11, Win32, Cocoa... for this system
var window = app.CreateWindow(new WindowOptions { Title = "Hello", Width = 800, Height = 600 });

var running = true;
while (running)
{
    app.PumpEvents(1000);                                    // sleeps until an event arrives or a second passes
    while (app.TryGetEvent(out var e))
    {
        if (e.Kind == PlatformEventKind.QuitRequested || e.Kind == PlatformEventKind.WindowCloseRequested)
        {
            running = false;
        }
    }
}
```

`window.NativeHandle` gives the native window or view for a renderer, `window.Width`/`Height` are physical pixels and `window.Scale` converts to logical units. For tests, create the app with `Backend = PlatformBackendKind.Headless` and drive it with `app.Injector`. Without touching the code, set the environment variable `ONEPLATFORM_BACKEND` to a backend name (`headless`, `x11`, `wayland`, any case) when the options leave `Backend` as `Auto`; a name that is no backend throws a `PlatformException` listing the valid ones, and a `Backend` set in the options always wins.

## Pointer shapes

`window.SetCursor(SystemCursor.Text)` (or `PointingHand`, `Grab`, `ColResize` and the rest of the CSS `cursor` keywords) changes the pointer over the window on Windows, macOS, X11, Wayland and in the browser; see [Pointer shapes](docs/cursors.md).

`window.ShowContextMenuAsync(items, x, y)` opens the system's popup menu on Windows and macOS, and a floating text edit menu (`ShowTextEditMenu`) appears over a selection on Android and iOS 16+; elsewhere the typed "not available" answer tells the app to draw its own, opened from `PlatformEventKind.ContextMenuRequested`. See [Menus](docs/menus.md).
`window.AcceptDrops = true` takes files, text and links dragged in from other programs (`DragEnter`, `DragOver`, `Drop`), and `window.StartDragAsync` drags data out; see [Drag and drop](docs/drag-and-drop.md).
`app.Appearance` tells the user's color scheme, reduced motion, contrast, text size, accent color and pointing devices on every system, and `PlatformEventKind.AppearanceChanged` says when they change; see [System appearance](docs/appearance.md).

## Browser

On `browser-wasm` the platform's page script, `oneplatform.js`, comes with the package: it is a static web asset, so a .NET WebAssembly app that references `RecursiveAI.OnePlatform` publishes it at `_content/RecursiveAI.OnePlatform/oneplatform.js` with nothing to copy. The app's page imports it and registers it under the module name `oneplatform` before the program starts; the window is the `<canvas>` whose id is `PlatformOptions.DisplayName` (default `oneplatform-canvas`).

```js
import { dotnet } from './_framework/dotnet.js';
import * as platform from './_content/RecursiveAI.OnePlatform/oneplatform.js';

const runtime = await dotnet.create();
runtime.setModuleImports('oneplatform', platform);
await runtime.runMain();
```

See [Browser pages](docs/browser.md) for the canvas, the page functions and development control.

## Documentation

- [Desktop windows](docs/desktop-windows.md): decorations, dialogs, overlays, popups, placement, activation, keep-on-top.
- [Linux desktop services](docs/linux-shell.md): the D-Bus client, portals, notifications, tray, single instance.
- [macOS desktop services](docs/macos-shell.md) and [Windows desktop services](docs/windows-shell.md).
- [System-wide input, display capture, click-through overlays, accessory apps](docs/system-desktop.md).
- [Accessibility](docs/accessibility.md): the provider model and the UI Automation, NSAccessibility, UIAccessibility and Android bridges.
- [Pointer shapes](docs/cursors.md): `Window.SetCursor`, what each system shows, the fallback.
- [Menus](docs/menus.md): the system popup menu, the floating text edit menu, context-menu requests, long-press timing, test hooks.
- [Printing](docs/printing.md): the print dialog and jobs on Linux, Windows and macOS.
- [Spell checking](docs/spelling.md): the system spell checker behind one API; Hunspell dictionaries on Linux.
- [Network and cryptography](docs/network-and-crypto.md): https through `PlatformHttp.CreateHandler`, secure random bytes, SHA-1/2 and HMAC through `PlatformCrypto`; on Android the platform's own providers, because the runtime's need a native library an app does not have.
- [Speech synthesis](docs/speech.md): the system's text-to-speech behind one API shaped for the Web Speech API's `speechSynthesis`; SAPI, AVSpeechSynthesizer, Speech Dispatcher, TextToSpeech.
- [Drag and drop](docs/drag-and-drop.md): taking drops and starting drags on every system, the data formats, the test hooks.
- [System appearance](docs/appearance.md): `PlatformApp.Appearance`, the color scheme, motion, contrast, text size and pointer capabilities, where each system's values come from.
- [Browser pages](docs/browser.md): loading `oneplatform.js` and the canvas.
- [Phones and tablets](docs/mobile.md): Android and iOS hosting, touch, the soft keyboard, insets, lifecycle, open-URL and share.
- [Secret storage and opening files](docs/secrets-and-files.md): `SecretStore` (Secret Service, Keychain, Credential Manager, Android Keystore) and `FileOpener` (open, show in the file manager).
- [Waking the event loop](docs/waking-the-loop.md): ending a blocking wait from another thread.
- [Changelog](CHANGELOG.md)

Licensed under MIT OR Apache-2.0.
