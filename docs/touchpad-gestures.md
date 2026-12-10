# Touchpad gestures

A touchpad moves the pointer, so its gestures are not touch-screen contacts (those are `TouchDown`, `TouchMove`, `TouchUp`). A window reports them as `PlatformEventKind.TouchpadGesture` events, and `Window.TouchpadGestures` says which ones the window system can deliver, so an app can tell "no pinch happened" from "this system cannot say".

## The event

| `PlatformEvent` field | Meaning |
|---|---|
| `Gesture` | `Pinch`, `Swipe`, `Hold` or `SmartMagnify` |
| `GesturePhase` | `Begin`, `Update`, `End` or `Cancel`. A `Cancel` means the system took the gesture back: settle, do not commit |
| `Fingers` | How many fingers; 0 where the system does not say (macOS) |
| `GestureScale` | Pinch only: the size relative to the begin event, 1 at `Begin`, above 1 as the fingers spread. A total, not a step |
| `GestureRotation` | Pinch only: degrees clockwise since `Begin`. A total |
| `DeltaX`, `DeltaY` | Movement since the previous event in window pixels: the pinch's centre, or a swipe's fingers |
| `X`, `Y` | Where the pointer is, in window pixels |
| `Modifiers` | Keys held |

Every gesture has exactly one `Begin` and one `End` or `Cancel`; an update with no begin is dropped, and a gesture still open when another begins (or when the pointer device goes away) is cancelled first. `Hold` has only begin and end. `SmartMagnify` and a macOS swipe have no duration: one event, phase `Update`.

A pinch to zoom is `GestureScale` against the scale the page had at `Begin`; read the totals, do not add up deltas.

## Per system

- **Wayland**: `zwp_pointer_gestures_v1` (pinch and swipe from version 1, hold from version 3). Deltas are surface coordinates times the window scale. The protocol gives the pinch's scale as a total and its rotation as the change since the previous event; the window sums the rotation.
- **X11**: XInput 2.4 (`XI_GesturePinch*`, `XI_GestureSwipe*`), selected on each top-level window for the master pointers. Pinch and swipe only; XInput has no hold. A server older than 2.4, or a machine without libXi, reports `GestureSupport.None`. `ONEPLATFORM_X11_GESTURES=off` turns it off. The server only generates the events when the touchpad's driver is libinput's.
- **macOS**: `magnifyWithEvent:`, `rotateWithEvent:`, `swipeWithEvent:` and `smartMagnifyWithEvent:` on the content view. AppKit sends magnify and rotate as two streams; the window folds them into one pinch that ends when both have. Swipe is reported as the direction the fingers went (-1, 0 or 1 per axis, y down). Pinch, swipe and smart magnify.
- **Windows**: none. A precision touchpad's pinch arrives as `PointerWheel` with `KeyModifiers.Control` held, the same message as Ctrl plus the wheel, and nothing in the window messages tells them apart. `TouchpadGestures` is `None`; an app that zooms on Ctrl plus wheel already handles it.
- **Headless**: all four, through `InputInjector.Gesture`, which posts one event with the totals it is given.
- **Android, iOS, browser**: none (touch screens use the touch events).

## Testing

`InputInjector.Gesture(windowId, gesture, phase, fingers, scale, rotation, deltaX, deltaY)` makes the same events on any backend, at the current pointer position.
