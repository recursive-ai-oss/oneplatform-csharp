# RecursiveAI.OnePlatform

Windows, input, IME, clipboard, displays, gamepads and the app lifecycle for .NET on Windows, macOS, Linux (X11 and Wayland), Android, iOS and the browser. It has no dependency beyond .NET itself, and is NativeAOT- and trim-compatible.

- One `PlatformApp` per process owns the windows, the event queue and the input state.
- Each operating system's own API is used directly: Win32, the Objective-C runtime for Cocoa and UIKit, Xlib and the Wayland client protocol on Linux, the NDK on Android, and a small script on the browser side.
- A headless backend and `InputInjector` drive an app with no display, so tests can click, type and resize without a window.
- Game controllers, haptics, input actions with rebinding, and clipboard access are included.

Source and issues: <https://github.com/recursive-ai-oss/oneplatform-csharp>

Licensed under MIT OR Apache-2.0.
