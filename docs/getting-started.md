# Getting started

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

`window.SetCursor(SystemCursor.Text)` (or `PointingHand`, `Grab`, `ColResize` and the rest of the CSS `cursor` keywords) changes the pointer over the window on Windows, macOS, X11, Wayland and in the browser; see [Pointer shapes](cursors.md).

`window.ShowContextMenuAsync(items, x, y)` opens the system's popup menu on Windows and macOS, and a floating text edit menu (`ShowTextEditMenu`) appears over a selection on Android and iOS 16+; elsewhere the typed "not available" answer tells the app to draw its own, opened from `PlatformEventKind.ContextMenuRequested`. See [Menus](menus.md).
`window.AcceptDrops = true` takes files, text and links dragged in from other programs (`DragEnter`, `DragOver`, `Drop`), and `window.StartDragAsync` drags data out; see [Drag and drop](drag-and-drop.md).
`app.Appearance` tells the user's color scheme, reduced motion, contrast, text size, accent color and pointing devices on every system, and `PlatformEventKind.AppearanceChanged` says when they change; see [System appearance](appearance.md).

## Browser

On `browser-wasm` the platform's page script, `oneplatform.js`, comes with the package: it is a static web asset, so a .NET WebAssembly app that references `RecursiveAI.OnePlatform` publishes it at `_content/RecursiveAI.OnePlatform/oneplatform.js` with nothing to copy. The app's page imports it and registers it under the module name `oneplatform` before the program starts; the window is the `<canvas>` whose id is `PlatformOptions.DisplayName` (default `oneplatform-canvas`).

```js
import { dotnet } from './_framework/dotnet.js';
import * as platform from './_content/RecursiveAI.OnePlatform/oneplatform.js';

const runtime = await dotnet.create();
runtime.setModuleImports('oneplatform', platform);
await runtime.runMain();
```

See [Browser pages](browser.md) for the canvas, the page functions and development control.
