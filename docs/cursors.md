# Pointer shapes

`Window.SetCursor(SystemCursor)` changes the picture of the mouse pointer while it is over the window's client area. `SystemCursor` has the keywords of the CSS `cursor` property (CSS Basic User Interface Module Level 4, section 5.1) except `auto` and `none`; `none` is `Window.SetCursorHidden(true)`. Every name is the keyword in PascalCase, except that `pointer` is `PointingHand`.

```csharp
window.SetCursor(SystemCursor.Text);        // over a text field
window.SetCursor(SystemCursor.ColResize);   // over a column divider
window.SetCursor(SystemCursor.Default);     // back to the arrow
```

- It is cheap to call on every pointer move: nothing reaches the system when the shape is unchanged. `Window.Cursor` returns the current shape.
- The shape applies while the pointer is over that window, again each time the pointer enters it, and not over the window's frame (the resize borders keep their own cursors).
- It composes with `SetCursorHidden` and `SetCursorLocked`: a hidden or locked cursor stays invisible, and the shape shows again when it is visible.
- `Window.CursorShapesSupported` is true where the shape is visible: Windows, macOS, X11, Wayland and the browser. A headless window, Android and iOS only record `Cursor`.
- An undefined value throws `ArgumentOutOfRangeException`. Pictures from `url()` are not supported.

## What each system shows

| System | How | Shapes the system has no picture for |
|---|---|---|
| Windows | The predefined system cursors (`LoadCursor` of `IDC_*`), answered for the client area in `WM_SETCURSOR`. | `context-menu`, `alias`, `copy`, `zoom-in`, `zoom-out` show the arrow; `vertical-text` the I-beam; `grabbing` the four-way arrow. |
| macOS | The `NSCursor` class cursors. | There is no public busy cursor (`wait`, `progress`, `help` show the arrow) and no diagonal resize cursor (the four diagonal shapes show the crosshair). `zoom-in` and `zoom-out` use `zoomInCursor` and `zoomOutCursor` when the system has them and show the arrow otherwise. |
| X11 | The user's cursor theme through the Xcursor library (`XCURSOR_THEME`, `XCURSOR_SIZE`), looked up by the freedesktop cursor name and its older aliases. | Without the library or a picture in the theme, a glyph of the core cursor font (a watch for `progress`, the arrow for `alias`, `copy` and the zoom shapes). `default` is the cursor the window's parent shows, which is the desktop's arrow. |
| Wayland | `wp_cursor_shape_v1` when the compositor has it, so the compositor draws the shape from its own theme. | None: the protocol has every shape. |
| Wayland without it | A picture from the Xcursor theme attached with `wl_pointer.set_cursor` (`wl_shm`, buffer scale for the window's scale, hot spot from the file). The theme is `XCURSOR_THEME` (default `default`), searched in `XCURSOR_PATH`, or `$XDG_DATA_HOME/icons`, `~/.icons`, `$XDG_DATA_DIRS/icons` and `/usr/share/pixmaps`, following `Inherits=` in `index.theme`. Animated cursors show their first frame. | A shape the theme lacks shows the theme's arrow. |
| Browser | The canvas's CSS `cursor` property, set to the keyword. | None. |

**The fallback is always the arrow.** If the theme files are missing or unreadable, or a file is not a valid Xcursor file, the pointer shows the theme's arrow, and when there is no theme at all a small arrow drawn in code. The pointer never disappears and nothing throws.

Setting the environment variable `ONEPLATFORM_CURSOR_SHAPE=off` stops the Wayland backend from using `wp_cursor_shape_v1` even when the compositor offers it, which draws every shape from the theme.
