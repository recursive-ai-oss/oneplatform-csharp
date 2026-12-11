# RecursiveAI.OnePlatform

[![NuGet](https://img.shields.io/nuget/v/RecursiveAI.OnePlatform)](https://www.nuget.org/packages/RecursiveAI.OnePlatform)

Open windows, read input and use desktop services from .NET on Windows, macOS, Linux, Android and iOS, with no native library to ship. It calls each system's own API (Win32, Cocoa, Xlib and Wayland, the Android NDK) directly, depends only on the .NET base class library, and is NativeAOT- and trim-compatible. The browser is supported as a canvas.

It is the layer to use where you would otherwise pick SDL, GLFW, Silk.NET's windowing or a UI framework's private windowing code: you get a window, a stream of input events, IME, clipboard, drag and drop, displays and DPI, and the desktop shell around them (menus, tray icon, file dialogs, notifications, global hotkeys, secret storage, single-instance hand-over). It does not draw: the window hands you its native handle and pixel size for whatever renderer you use (or `PresentPixels` for a CPU image).

## Why OnePlatform

- **Nothing to ship or build.** SDL and GLFW (and the .NET bindings that wrap them) need a matching native library per platform and architecture next to your app. OnePlatform calls Win32, the Objective-C runtime, Xlib, the Wayland client library, the Android NDK and the browser directly from C#, so a published or AOT-compiled app is just your assemblies.
- **Windows that behave like windows.** Decorated, movable and resizable by default; on Wayland, server-side decorations through `xdg-decoration` with a client-side fallback, `wlr-layer-shell` for overlays, `xdg_popup` for menus. Per-monitor DPI on every system.
- **The shell is included.** Game-oriented libraries stop at the window. Here the tray icon, notifications, file dialogs, global hotkeys, native menus, secret storage (Keychain, Credential Manager, Secret Service, Android Keystore) and accessibility providers sit beside it, with a D-Bus client of our own for the Linux portals.
- **Testable without a display.** A headless backend and an input injector click, type and resize with no window, so UI logic runs in CI.
- **One event loop that sleeps.** `PumpEvents` blocks until something happens, so an app that has nothing to do uses no CPU.

It is a stable 1.x release on nuget.org.

Limits: OnePlatform is a platform layer, not a toolkit: no widgets, text layout or drawing. On Linux and in the browser, windows keep an accessibility tree for a screen reader but nothing reads it yet (the AT-SPI bridge is in [RecursiveAI.OneApp](https://github.com/recursive-ai-oss/oneapp-csharp), the app framework built on this library), and the browser backend has no desktop shell. [Platform support](https://github.com/recursive-ai-oss/oneplatform-csharp/blob/main/docs/platform-support.md) has the full table.

## Install

```sh
dotnet add package RecursiveAI.OnePlatform
```

Target framework `net10.0`. The namespace is `OnePlatform` (`using OnePlatform;`).

## A window and its input

```csharp
using OnePlatform;

using var app = PlatformApp.Create();                  // Wayland, X11, Win32, Cocoa... as the system offers
var window = app.CreateWindow(new WindowOptions { Title = "Hello", Width = 800, Height = 600 });

var running = true;
while (running)
{
    app.PumpEvents(1000);                              // sleeps until an event arrives or a second passes
    while (app.TryGetEvent(out var e))
    {
        switch (e.Kind)
        {
            case PlatformEventKind.QuitRequested:
            case PlatformEventKind.WindowCloseRequested:
            case PlatformEventKind.KeyDown when e.Key == Key.Escape:
                running = false;
                break;
            case PlatformEventKind.TextInput:
                Console.WriteLine($"typed {e.Text}");
                break;
            case PlatformEventKind.PointerButtonDown:
                Console.WriteLine($"{e.Button} at {e.X / window.Scale:0},{e.Y / window.Scale:0}");
                break;
        }
    }
}
```

`window.NativeHandle` is the native window or view for your renderer; `window.Width` and `Height` are physical pixels and `window.Scale` converts them to logical units. For tests, create the app with `new PlatformOptions { Backend = PlatformBackendKind.Headless }` and drive it with `app.Injector` (`Text`, `KeyPress`, `PointerMove`, `PointerButton`).

More in [Getting started](https://github.com/recursive-ai-oss/oneplatform-csharp/blob/main/docs/getting-started.md).

## Video and audio decoding

`RecursiveAI.OnePlatform.Media` is a separate package that decodes video frames (premultiplied BGRA) and audio from a file or URL with the system's own decoders: Media Foundation on Windows, AVFoundation on macOS and iOS, MediaCodec on Android, and on Linux a hardware decode API (Vulkan Video or VA-API) with AAC, MP3, Opus, Vorbis and FLAC decoded by pure C# code (OneAudio). No codec is bundled, and a codec the system lacks is a typed error. See [Media](https://github.com/recursive-ai-oss/oneplatform-csharp/blob/main/docs/media.md).

```sh
dotnet add package RecursiveAI.OnePlatform.Media
```

## Documentation

- **Start here:** [Getting started](https://github.com/recursive-ai-oss/oneplatform-csharp/blob/main/docs/getting-started.md) and [platform support](https://github.com/recursive-ai-oss/oneplatform-csharp/blob/main/docs/platform-support.md).
- **Windows and input:** [desktop windows](https://github.com/recursive-ai-oss/oneplatform-csharp/blob/main/docs/desktop-windows.md), [menus](https://github.com/recursive-ai-oss/oneplatform-csharp/blob/main/docs/menus.md), [drag and drop](https://github.com/recursive-ai-oss/oneplatform-csharp/blob/main/docs/drag-and-drop.md), [clipboard](https://github.com/recursive-ai-oss/oneplatform-csharp/blob/main/docs/clipboard.md), [phones and tablets](https://github.com/recursive-ai-oss/oneplatform-csharp/blob/main/docs/mobile.md), [browser pages](https://github.com/recursive-ai-oss/oneplatform-csharp/blob/main/docs/browser.md).
- **Desktop shell:** [Linux](https://github.com/recursive-ai-oss/oneplatform-csharp/blob/main/docs/linux-shell.md), [macOS](https://github.com/recursive-ai-oss/oneplatform-csharp/blob/main/docs/macos-shell.md), [Windows](https://github.com/recursive-ai-oss/oneplatform-csharp/blob/main/docs/windows-shell.md), [secrets and files](https://github.com/recursive-ai-oss/oneplatform-csharp/blob/main/docs/secrets-and-files.md), [accessibility](https://github.com/recursive-ai-oss/oneplatform-csharp/blob/main/docs/accessibility.md).
- Also: [system appearance](https://github.com/recursive-ai-oss/oneplatform-csharp/blob/main/docs/appearance.md), [printing](https://github.com/recursive-ai-oss/oneplatform-csharp/blob/main/docs/printing.md), [speech](https://github.com/recursive-ai-oss/oneplatform-csharp/blob/main/docs/speech.md), [network and cryptography](https://github.com/recursive-ai-oss/oneplatform-csharp/blob/main/docs/network-and-crypto.md), [the rest of docs/](https://github.com/recursive-ai-oss/oneplatform-csharp/blob/main/docs/).
- [Changelog](https://github.com/recursive-ai-oss/oneplatform-csharp/blob/main/CHANGELOG.md)

Licensed under MIT OR Apache-2.0.

Source and issues: <https://github.com/recursive-ai-oss/oneplatform-csharp>
