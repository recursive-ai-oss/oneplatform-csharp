# Desktop windows

How windows behave as desktop-app windows on Linux, and on macOS where the section says so.

## Ordinary windows

`PlatformApp.CreateWindow(WindowOptions)` makes a decorated, movable, resizable window.

| Option | Wayland | X11 |
|---|---|---|
| `Title` | `xdg_toplevel.set_title` | `_NET_WM_NAME` and `WM_NAME` |
| `AppId` | `xdg_toplevel.set_app_id`, which the compositor matches to the app's `.desktop` file | `WM_CLASS` (instance and class) |
| `MinWidth`..`MaxHeight`, `Window.SetSizeLimits` | `set_min_size`, `set_max_size` (a client-side title bar is added to the heights) | `WM_NORMAL_HINTS` |
| `Parent` (dialog) | `xdg_toplevel.set_parent` | `WM_TRANSIENT_FOR` and the dialog window type |
| `Decorations` | see below | `Auto` and `ClientSide`: the window manager; `None`: `_MOTIF_WM_HINTS` |

`Window.Role` tells ordinary windows, dialogs, overlays and popups apart; `Window.Parent` names the parent.

### Frames on Wayland

`DecorationPreference.Auto` asks the compositor for server-side decorations (`zxdg_decoration_manager_v1`, bound at version 1) and follows its answer. If the compositor does not offer the protocol, or answers `client_side`, the platform layer draws a frame: a title bar (title, minimize, maximize/restore, close) and an invisible 8-pixel resize border, built from four `wl_subsurface`s around the window's own surface, so the content, CPU or GPU drawn, is untouched. The frame needs `wl_subcompositor`; without it `Window.Decoration` is `DecorationKind.None`.

The frame hands moves and resizes to the compositor (`xdg_toplevel.move` and `resize` with the serial of the click), opens the window menu on a right click (`show_window_menu`), maximizes on a double click, and sets resize cursors through `wp_cursor_shape_v1`. Closing sends `PlatformEventKind.WindowCloseRequested`; the program decides.

`DecorationPreference.ClientSide` forces the client-side frame. `PlatformOptions.UseServerDecorations = false` does not bind the decoration protocol at all, which is how the no-manager path is exercised. `Window.Decoration` reports who draws the frame now.

The size a program sees (`Window.Width`, `Height`, `WindowResized`) is always the content area, below the title bar.

`WindowOptions.Width`, `Height` and the size limits are physical pixels on every system. Set `SizeInLogicalUnits` to give them in logical units (96 to the inch, like CSS pixels) instead: they are multiplied by the window's scale at creation (Windows: the opening monitor's DPI, the parent's for a dialog; X11: the desktop scale; macOS: points; Wayland: kept logical when the compositor announces the scale after the window is shown). A saved `Placement` is always pixels.

**Fractional scale on Wayland.** Where the compositor offers `wp_fractional_scale_v1` and `wp_viewporter` (KWin does), `Window.Scale` is the surface's preferred scale (sent in 120ths, so 1.25 and 1.5 are exact) and `DensityDpi` is 96 times it. Toplevels, popups and layer-shell overlays each follow their own surface. Window sizes are `round(logical size x scale)` physical pixels, and a picture of that size is shown 1:1: the buffer keeps `buffer_scale` 1 and `wp_viewport.set_destination` is the logical size, so one-pixel lines stay one pixel and the compositor does not resample. Pointer and touch positions are window pixels (surface coordinates times the scale), as on the other systems. A scale change raises `WindowScaleChanged`, and `WindowResized` when the pixel size follows. Compositors without the protocol use `preferred_buffer_scale` or `wl_output.scale` (whole numbers) with `set_buffer_scale`. A picture whose size is not `round(logical x scale)` for a whole logical size is scaled by the compositor; ask for sizes through `SizeInLogicalUnits` to avoid it. The client-side frame (title bar and resize border) is drawn the same way: each of its four pieces is a buffer of `round(logical size x scale)` pixels shown through its own viewport, so its edges and text are as crisp as the content.

## Overlays

`WindowOptions.Overlay` makes a keep-on-top window (`OverlayOptions`: layer, anchors, margins, exclusive zone, keyboard behavior).

- Wayland: a `zwlr_layer_shell_v1` surface, bound at version 4. Layer `Overlay` or `Top`; the compositor answers with the final size. If the compositor lacks the protocol, `CreateWindow` throws `OverlayUnavailableException` ("zwlr_layer_shell_v1 not offered by the compositor ..."); with `OverlayOptions.FallbackToToplevel` it makes an ordinary window instead (`Role` is `Toplevel`).
- X11: a window of type `_NET_WM_WINDOW_TYPE_DOCK` with `_NET_WM_STATE_ABOVE`, `SKIP_TASKBAR` and `SKIP_PAGER`, placed from the anchors and margins on the screen. Anchoring to opposite edges stretches it. A positive exclusive zone along one edge sets `_NET_WM_STRUT_PARTIAL`. The keyboard setting is ignored.

Overlays have no frame (`Decoration` is `None`).

## Popups

`PlatformApp.CreatePopup(parent, PopupOptions)` makes a menu, drop-down or tooltip attached to a rectangle of the parent (in the parent's pixels).

- Wayland: an `xdg_popup` with an `xdg_positioner` (anchor rectangle, anchor, gravity, offset, constraint adjustment). A popup may also belong to another popup or to an overlay (`zwlr_layer_surface_v1.get_popup`). With `Grab` the popup needs a recent click or key press in the app; `popup_done` ends it. Clicks inside the app's own windows are the app's input; a click outside them dismisses the popup.
- X11: an override-redirect window placed by `PopupPlacement` (the same arithmetic as the positioner, constrained to the screen) with an owner-events pointer grab; a press that no window of the app receives dismisses it. Keyboard input stays with the parent window.

Dismissal posts `PlatformEventKind.PopupDismissed` with the popup's window id, then closes the popup. `Window.PositionInParent` is where the system put the popup, relative to the parent's content area, in pixels.

## macOS (Cocoa)

- Ordinary windows are titled `NSWindow`s: the system draws the frame (`Decoration` is `ServerSide`; `Auto` and `ClientSide` are the same here, `None` is borderless). `Resizable = false` drops the resize control. `MinWidth`..`MaxHeight` and `SetSizeLimits` set `contentMinSize` and `contentMaxSize` (pixels divided by the scale). `AppId` has no AppKit counterpart.
- A dialog (`Parent`) is a child window (`addChildWindow:ordered:`): above its parent, moving and minimizing with it.
- An overlay is a borderless window at a window level: `Overlay` is `NSStatusWindowLevel`, `Top` is `NSFloatingWindowLevel`. It is on every Space, shown beside full-screen windows, not movable, and placed from the anchors and margins on the main screen without AppKit moving it clear of the menu bar. With `Keyboard = None` it never becomes the key window. `ExclusiveZone` is ignored. `CreateWindow` never throws `OverlayUnavailableException` on macOS.
- A popup is a borderless child window at `NSPopUpMenuWindowLevel`, placed by `PopupPlacement` inside the parent screen's visible area, and never takes the keyboard. AppKit has no pointer grab, so with `Grab` the loop watches the global mouse buttons (about 60 times a second, only while such a popup is open): a press that lands outside every window of the app posts `PopupDismissed` and closes the popup. A press in one of the app's own windows is the app's input.
- `StartMove` calls `performWindowDragWithEvent:` with the left-button press being handled, so a borderless window with its own title strip can be dragged. AppKit has no call that starts a resize, so `StartResize` follows the pointer itself from the press until the left button goes up and sets the window frame within the size limits (a framed window has the system's own handles and ignores it). `ShowWindowMenu` does nothing (`CanShowWindowMenu` is false), since macOS has no window menu to ask for. `RequestSize` keeps to the limits set with `SetSizeLimits`. The normal rectangle in `Placement` is held still while AppKit animates into fullscreen or zoom (`windowWillEnterFullScreen:`, `windowShouldZoom:toFrame:`). `FillSolid` sets the window layer's background colour, which shows wherever nothing has been presented.
- `Activate` of a popup throws `ActivationUnavailableException`.

## Showing CPU pixels

`Window.CanPresentPixels` says whether a window can show an image drawn by the CPU, for a program with no usable graphics device (or one that asks for CPU drawing). `Window.PresentPixels(bgra, width, height)` takes the window's client area as 4 bytes per pixel in blue, green, red, unused order, top row first, and the unused byte is ignored: the picture is opaque.

| Backend | `CanPresentPixels` |
|---|---|
| Win32 | true (`SetDIBitsToDevice`; redrawn on `WM_PAINT`) |
| Wayland toplevel, layer-shell and popup windows | true, when the compositor offers `wl_shm` (always, by the core protocol) |
| Android, iOS | true (the activity or view shows the image; see `mobile.md`) |
| X11 | true on a server whose default visual is 24- or 32-bit little-endian TrueColor in the usual red, green, blue layout (every common server; `PutImage`, redrawn on `Expose`) |
| Cocoa, browser | false; `PresentPixels` throws `NotSupportedException` |

### Presenting only what changed

`Window.PresentPixels(bgra, width, height, dirty)` takes the same whole image plus the rectangles (`PixelRect`, in image pixels) that differ from the previous image of that size, so a blinking caret or a hover highlight costs a small copy instead of a whole frame. The image must still be correct everywhere: a window that cannot do better takes all of it, and the first image and the first after a size change are always taken whole whatever the rectangles say. An empty list means nothing changed. Rectangles are clipped to the image and may overlap or lie outside it.

| Backend | What a partial present does |
|---|---|
| X11 | copies each rectangle into the window's kept picture and sends each with its own `PutImage` |
| Wayland | copies only the bounds of what the chosen buffer lacks (below) and attaches with `wl_surface.damage_buffer` for the bounds of what changed since the last commit (`wl_surface.damage` in surface units on compositors older than version 4), in buffer pixels, so scale does not change the rectangle |
| Win32 | copies each rectangle and blits each with `SetDIBitsToDevice`; a transparent (layered) window takes the whole picture, as `UpdateLayeredWindow` shows exactly the bitmap it is given |
| Android | asks `ANativeWindow_lock` for the bounds, and copies the region the system answers with (it may be larger, because its buffers rotate) |
| iOS | takes the whole image (the layer shows one `CGImage`) |
| Other windows | the overload draws the whole image |

A reused Wayland buffer holds the picture it was last drawn with, which can be several pictures old, so each buffer remembers the bounds where it is behind the newest picture; a present copies that bounds joined with the new change, and a buffer made new is behind everywhere. With two buffers alternating, a caret blink copies the caret's old and new places into each, and about 1.3 KB per present in a 300 × 200 window where a whole image is 240 KB.

On X11 the image is sent to the server with the core protocol's `PutImage` at the window's top left corner, unscaled and clipped to the window, and the window keeps a copy to draw again when the server sends `Expose` (a plain X window has no contents of its own). A window that is larger than the picture shows the window's black background around it; nothing is drawn on a timer. A server with another visual makes `CanPresentPixels` false.

On Wayland the image is copied into one of a few reusable `wl_shm` buffers (XRGB8888), attached, damaged and committed; nothing is allocated per picture. A buffer the compositor still holds (until its `release` event) is never drawn into, so a window cycles through two or three buffers, and a fourth is made only if the compositor keeps all of them. A picture of a new size drops the old-size buffers as they are released. The surface is sized to the picture: its logical size is the pixel size divided by the window's scale (through `wp_viewport` where offered, `wl_surface.set_buffer_scale` otherwise), so pass the window's pixel size (`Window.Width` and `Window.Height`, which follow `WindowResized`) for a window that fills exactly. A picture presented before the first configure is kept and appears with it. The compositor keeps showing the last committed buffer, so nothing is drawn on a timer or frame callback: call `PresentPixels` when the picture changes, and an idle window costs no CPU. A popup's picture is committed after its first configure, like a window's, and its position and dismissal (`popup_done`) are unchanged. A configure or a scale change recommits the last picture without copying it again (a configure to a new size shows it stretched to that size, through `wp_viewport`, until the program presents one of the new size, because the compositor places a window resized from its left or top edge by the surface size it has at that commit); the program is told about the new size through `WindowResized` and presents a picture of that size.

## Window icons

A desktop normally takes a window's icon from the application's installed launcher entry (on Linux a `.desktop` file named by the app id, with an icon in the icon theme). An application that runs without being installed, such as an AppImage launched directly, has none, and the system shows a placeholder. `Window.SetIcon(images, name)` gives the window its own icon: pass one or more `IconImage` pictures (straight RGBA, top row first); a single square picture also supplies the smaller standard sizes (16, 22, 24, 32, 48, 64, 128 and 256 pixels that are below it).

| Backend | `SetIcon` |
|---|---|
| Wayland toplevels | yes, through `xdg_toplevel_icon_manager_v1` (staging protocol; KWin 6.6 offers it) with one `wl_shm` buffer per square picture and the themed `name` when given; applied with the toplevel's next commit |
| Wayland, a compositor without that protocol; popups and overlays | returns false: the icon comes from the installed launcher entry |
| X11 | yes, `_NET_WM_ICON` |
| Win32, Cocoa | returns false for now |

The same pictures go to the tray icon: `TrayIcon.CreateAsync(connection, id, title, images)` publishes them as the StatusNotifierItem `IconPixmap` (each size as width, height and ARGB bytes in network byte order) and `SetIcon(images)` changes them and emits `NewIcon`. With no themed name the item's `IconName` is empty, so the host has only the pictures to draw; with a name it may prefer the themed icon, and a host that cannot resolve the name may draw nothing, so give a name only when the theme has it. Plasma on KWin 6.6 drew the pictures with an unresolvable name set; do not depend on that elsewhere.

## Several windows

Any number of ordinary windows can be open; every event carries its window id, and closing one leaves the others alone.

## Moves and resizes started by the program

`Window.StartMove()`, `StartResize(ResizeEdge)` and `ShowWindowMenu(x, y)` call from a pointer-button-down handler. On Wayland they quote the serial of the latest button or key press. On X11 `StartMove` and `StartResize` send `_NET_WM_MOVERESIZE`; `ShowWindowMenu` does nothing there. On macOS `StartMove` starts the window server's drag with the press being handled, `StartResize` follows the pointer until the button is released, and `ShowWindowMenu` does nothing. `CanShowWindowMenu` says where it does something (Wayland, Windows).

## Hiding a window and the screens

`Window.Hide()` takes a window off the screen without closing it and `Show()` puts it back (`CanHide`, `IsVisible`). Windows uses `SW_HIDE`; X11 withdraws the window (ICCCM 4.1.4); macOS uses `orderOut:` and `orderFront:`; the headless backend records the state. xdg-shell has no hide request, so Wayland unmaps the toplevel by attaching no buffer. That makes the compositor forget the title, app id, size limits and maximized state, so `Show` sends them again, commits without a buffer and presents when the compositor's configure arrives. A GPU swapchain that presents while the window is hidden maps it again, so draw nothing in between.

`PlatformApp.GetDisplays()` lists the screens with their logical rectangle, scale and, where the system says, work area. Only Wayland fills it so far: `wl_output` gives the position, mode and integer scale, xdg-output (when the compositor has it) the logical position and size, and the scale is the mode over the logical size, so a 3840 wide mode shown as 2560 logical is 1.5. No Wayland protocol reports the area panels take, so `WorkArea` is null there, and the compositor's first output is reported primary. `PlatformEventKind.DisplaysChanged` follows a screen being added, removed or changed.

On macOS a frameless window is borderless and resizable, so AppKit sizes it, enters a full-screen Space at the screen's size and keeps `isZoomed` honest; it has no zoom button, so `Maximize` and `Restore` set the frame to the screen's visible area and back, and a resize by hand ends the maximized state. A click on the Dock icon of a running app posts `PlatformEventKind.AppReopened` (`PlatformEvent.Focused` says whether a window is on screen); an app that hid its windows shows one in answer.

## Frameless windows on Windows

A maximized window without a caption fits the monitor's work area (`WM_GETMINMAXINFO` sets the maximized rectangle from `MONITORINFO.rcWork`, wider by the invisible frame that `WM_NCCALCSIZE` takes back), so the taskbar stays visible.

## Bringing a window forward

`Window.Activate(token)` raises a window, un-minimizes it and gives it the keyboard. Window systems refuse a program that tries this unprompted, so the request carries proof that a user action started it.

- Wayland: `xdg_activation_v1`. A token from the launcher (`XDG_ACTIVATION_TOKEN`, or `ActivationRequest.ActivationToken` when a second launch forwarded it) is used as it is. Without one, the platform layer asks the compositor for a token tied to the window's surface and the latest input serial and activates when it arrives; the compositor may still refuse a window that has had no recent input and show a taskbar hint instead. A compositor without the protocol makes `Activate` throw `ActivationUnavailableException` whose `Requirement` is `xdg_activation_v1`. Popups cannot be activated. Wayland announces no minimized state, so `IsMinimized` is true after `Minimize()` and false again once the compositor shows the window: a configure with the activated state, keyboard focus, or the pointer entering it. A compositor whose `xdg_toplevel.wm_capabilities` omits minimize makes `CanMinimize` false and `Minimize()` throw `MinimizeUnavailableException`.
- X11: the token is a startup-notification id (`DESKTOP_STARTUP_ID`), stored as `_NET_STARTUP_ID`. A minimized window is mapped again (ICCCM), then `_NET_ACTIVE_WINDOW` goes to the root with source "application" and the time of the latest key or button press. With no window manager the window raises itself and takes the focus.
- Win32: `ShowWindow(SW_RESTORE)` and `SetForegroundWindow`. Windows only lets the foreground process, or one it permitted, do that, so the second launch calls `WindowActivation.AllowForeground(firstInstanceProcessId)` before it exits. If Windows still refuses, the call retries with the foreground thread's input queue attached for a moment.
- Cocoa: `deminiaturize:`, `activateIgnoringOtherApps:` and `makeKeyAndOrderFront:`.

A second launch under a launcher inherits the token in its environment; `SingleInstance.Acquire` forwards it in `platform_data` (`activation-token`, `desktop-startup-id`) and the running instance passes `request.ActivationToken` to `Activate`. A launcher that finds the app D-Bus activatable (`DBusActivatable=true`) calls `org.freedesktop.Application.Activate` or `Open` on the running instance itself and puts the same keys in `platform_data`; the token arrives the same way. A launcher makes a token only for an entry that asks for startup notification, so the app's `.desktop` file needs `StartupNotify=true`; without it a second launch has no token and the compositor may only flag the window.

## Keeping a window on top

`Window.SetKeepAbove(bool)` is the toggle for an ordinary decorated window (not for overlays, which are placed with `WindowOptions.Overlay`). `Window.KeepAbove` is the state, and `Window.CanKeepAbove` says whether it can work right now. Where it cannot, `SetKeepAbove` throws `KeepAboveUnavailableException` (a `PlatformException`; `Requirement` names what is missing). Call all three on the UI thread.

- X11: the `_NET_WM_STATE` client message with `_NET_WM_STATE_ABOVE` (EWMH). It needs a window manager; without one `CanKeepAbove` is false. `KeepAbove` is read back from the property, so a change the person makes in the window menu shows up.
- Win32: `SetWindowPos` with `HWND_TOPMOST` or `HWND_NOTOPMOST`, without moving, sizing or activating; the state read back is the `WS_EX_TOPMOST` bit.
- Cocoa: the window level, floating (3) or normal (0).
- Headless: the state only.
- Wayland: `xdg-toplevel` has no keep-above request, and there is no cross-compositor protocol for it. Under KWin, and only there, the platform layer uses KWin's scripting interface on the session bus (`org.kde.KWin`, `/Scripting`). Each change writes one small script into `XDG_RUNTIME_DIR`, loads and runs it, waits for its report, then unloads it and deletes the file, all before the call returns, so nothing stays loaded. The script lists windows with `workspace.windowList()` (KWin 6) or `workspace.clientList()` (KWin 5.2x), whichever the running KWin has, and the loaded script is started at `/Scripting/Script<id>` (KWin 6) or `/<id>` (KWin 5). It finds windows whose `resourceClass` or `desktopFileName` equals the `WindowOptions.AppId` the window was created with and sets or clears their `keepAbove`; it reads no title or size and writes no other property. KWin gives a client no way to name one of its own windows, so every window of the same app id changes together. The call blocks for the answer (normally milliseconds; at most 3 s, then it throws). It throws the typed error when the session bus has no KWin (any other compositor), when scripting is refused, or when KWin knows no window with the app id yet (ask again once the window is shown). `CanKeepAbove` asks the bus whether KWin is there.

## Protocols

Bound versions: `xdg_wm_base` 5, `zxdg_decoration_manager_v1` 1, `zwlr_layer_shell_v1` 4, `wl_subcompositor` 1, `wp_cursor_shape_manager_v1` 1, `xdg_activation_v1` 1, `xdg_toplevel_icon_manager_v1` 1, `org_kde_kwin_appmenu_manager` 1, `zwp_pointer_gestures_v1` 3 (when offered). Tables are generated by `tools/WaylandGen` from `tools/WaylandGen/protocols`.

## A window with nothing to draw (Wayland)

xdg-shell maps a toplevel only after its surface has committed a buffer. A window with no `SoftwareSurface`, no `PresentPixels` picture and no GPU swapchain yet therefore gets one blank shared-memory buffer (its `FillSolid` colour, window size, declared in logical units) on the first configure and on scale changes. The swapchain's first present (`Window.OnPresenting`) releases it, and a picture from `PresentPixels` replaces it; neither shows a wrong size.

## Windows: the system's own loops

On Windows the system runs a loop of its own while a title bar or edge is dragged and while a system menu is open, and the program's loop does not run meanwhile. Set `PlatformApp.ModalLoopTick` to run one turn of your loop (take the queued events, draw what changed) in them: it is called on the UI thread about every 15 ms, and after each size change of an edge drag, so content follows the edge. Do not call `PumpEvents` from it. Alt+Space still opens the system menu; a lone Alt tap in a window with no `NativeMenu` bar does nothing, instead of entering a keyboard menu loop that would hold the program until a key ended it.

Input-method keys have names: `Key.KanjiMode` (Kanji, Zenkaku/Hankaku, IME on and off), `KanaMode`, `Convert`, `NonConvert`, `Lang1`, `Lang2` and `Process`. On Windows they come from the virtual key, since Zenkaku/Hankaku shares a scan code with the backquote key; on Linux they come from the key code. `Process` is a key sent as `VK_PROCESSKEY` without a scan code; a physical key an input method took keeps its own name.
