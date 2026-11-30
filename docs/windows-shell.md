# Windows

What the Win32 backend does as a desktop-app backend, and what it leaves to the app. Game windows keep working as before.

## Windows

| Feature | How |
|---|---|
| Ordinary window | Decorated, movable, resizable, with the system frame, snap layouts and per-monitor v2 DPI (`WM_DPICHANGED` applies the rectangle Windows suggests, so a window dragged between monitors keeps its physical size). |
| Size limits | `MinWidth`..`MaxHeight` and `Window.SetSizeLimits` answer `WM_GETMINMAXINFO`; the limits are client sizes and the frame is added. |
| Dialog | `WindowOptions.Parent` makes an owned window: it stays above its parent, is centred over it when no placement is given, minimizes and closes with it, and has no taskbar button. |
| Overlay | `WindowOptions.Overlay` makes a topmost tool window placed from its anchors and margins on the primary work area. `OverlayKeyboard.None` also sets `WS_EX_NOACTIVATE`, so clicking it never steals the focus. |
| Popup | `PlatformApp.CreatePopup` makes a borderless owned window placed against the anchor rectangle, flipped when it would leave the work area. With `Grab`, the application losing the foreground (`WM_ACTIVATEAPP`) posts `PopupDismissed` and closes it. |
| Frameless | `Decorations = None` is a popup-style window that keeps its resize edges (`WM_NCCALCSIZE` gives the client the whole window); `StartMove`/`StartResize` hand a drag to the system (`SC_MOVE`/`SC_SIZE`). |
| Keep above | `SetKeepAbove` uses `HWND_TOPMOST` without activating or moving the window. |
| Activation | `Window.Activate` restores a minimized window and takes the foreground. Windows only allows that to a process that has the foreground, was started by the foreground process or was granted it, so the call falls back to briefly joining the foreground thread's input queue. |
| `FillSolid` | Paints the client area with a GDI brush, also on `WM_PAINT`, for tests and placeholders. |
| Pointer capture and input method | The window captures the mouse while a button is down; `WM_IME_*` composition and candidate messages become text-input events and report the caret rectangle. |

A window belongs to the thread that created it: create it, pump it and call its members on one thread. An `await` that resumes on another thread cannot pump the window's messages.

## Second launch

`LocalSingleInstance` works on Windows over a Unix-domain socket in the per-user temp folder (the same transport as on macOS). The running copy sends its process id first; the second launch, which the user just started and so may give the foreground away, calls `WindowActivation.AllowForeground(pid)` and then sends its arguments. The running copy then calls `Window.Activate`.

## Not here

The Win32 backend has no tray icon, notifications, file or folder dialogs, global hotkeys, native menu bar or screenshots; `SingleInstance` (D-Bus) and the portals are Linux only. An app on Windows needs separate shell services for these. UI Automation is not implemented (`Window.Accessibility` reports `IsSupported = false`). Overlays are placed on the primary monitor only. Everything here was run on Windows 11 in a virtual machine with a software display; no GPU, multiple monitors, high-DPI scaling or real input-method editor were available.
