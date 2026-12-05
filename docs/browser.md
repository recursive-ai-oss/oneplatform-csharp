# Browser pages

The browser backend (`PlatformBackendKind.Browser`, chosen automatically on `browser-wasm`) draws into one canvas and reads input from the page. Its half in JavaScript is `oneplatform.js`.

## Getting the script

`RecursiveAI.OnePlatform` ships `oneplatform.js` as a static web asset (the same mechanism a Razor class library uses for its scripts). An app built with `Microsoft.NET.Sdk.WebAssembly` (or the Blazor WebAssembly SDK) that references the package gets the file in its build and publish output, under the base path `_content/RecursiveAI.OnePlatform/`:

```
wwwroot/_content/RecursiveAI.OnePlatform/oneplatform.js
```

Nothing needs copying. In an app that serves its own folder, the file is served at `/_content/RecursiveAI.OnePlatform/oneplatform.js`.

## Registering it

The program's `[JSImport]`s name the module `oneplatform`, so the page registers the script under that name after creating the runtime and before running the program:

```html
<canvas id="oneplatform-canvas" style="width:100vw;height:100vh"></canvas>
<script type="module">
  import { dotnet } from './_framework/dotnet.js';
  import * as platform from './_content/RecursiveAI.OnePlatform/oneplatform.js';

  const runtime = await dotnet.create();
  runtime.setModuleImports('oneplatform', platform);
  await runtime.runMain();
</script>
```

Without the registration, creating the app fails with a JavaScript interop error that names the missing module.

## The canvas

The window is the canvas whose id is `PlatformOptions.DisplayName`, or `oneplatform-canvas` when that is null. It is sized to the visible part of the page and follows the device pixel ratio, and a page has exactly one window.

## Input and the soft keyboard

- The canvas's `width` and `height` follow the page (device pixels), so `PlatformEvent.X` and `Y` are in window pixels after a resize too.
- `Window.SetTextInput(true, options, ...)` sets four attributes on the page's hidden text field: `inputmode` and `type` from `KeyboardType` (Email: `email`, Number: `decimal`, Phone: `tel`, Url: `url`, Password: type `password`), `enterkeyhint` from `ReturnKey` (none for `Default`; `NewLine` is `enter`) and `autocorrect` from `Autocorrect`.
- A gamepad is `IsMapped` when the browser reports `Gamepad.mapping` as `standard`; any other pad is read with the standard layout assumed.
- `IsFullscreen` and `CursorLocked` follow the page: the browser may refuse either request (it wants a user gesture) or end it by itself (Escape), and the window then reports false. While the cursor is locked the app receives `PointerRelativeMotion` and no `PointerMoved`.
- `tests/OnePlatform.BrowserProbe` publishes a page that exercises these in headless Chrome (`run-probe.mjs`).

## Development control

`BrowserPage.SetControlHandler` lets a development build take control messages from the page's script: the page calls the exported `OnePlatform.BrowserPage.ControlAsync(message)` and gets the answer as text. A release build leaves the handler unset and the function answers with an error text.
