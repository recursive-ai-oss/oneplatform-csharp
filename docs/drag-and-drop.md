# Drag and drop

A window can take what other programs drag onto it (files, text, HTML, links) and can start a drag of its own. Both use each system's own drag-and-drop service, so the cursor, the drop highlight and the file manager behave as users expect.

## Taking drops

```csharp
window.AcceptDrops = true;   // off by default: the system shows its "no drop" cursor over a window that did not ask

while (app.TryGetEvent(out var e))
{
    switch (e.Kind)
    {
        case PlatformEventKind.DragEnter:
        case PlatformEventKind.DragOver:
            // e.X, e.Y: window pixels, as in pointer events. Answer with the action you would take.
            e.Drag!.Accept(e.Drag.HasFiles ? DragActions.Copy : DragActions.None);
            break;
        case PlatformEventKind.Drop:
            _ = TakeAsync(e.Drag!);
            break;
        case PlatformEventKind.DragLeave:
            break;
    }
}

static async Task TakeAsync(DragOffer offer)
{
    var paths = await offer.ReadFilesAsync();      // absolute paths
    var text = await offer.ReadTextAsync();         // null when the drag has none
    offer.Finish(paths.Count > 0 ? DragActions.Copy : DragActions.None);
}
```

- **Answering.** The system asks "what would you do here?" all the time, but the app answers from its event loop, so the answer reaches the system a frame late. Until the app answers, a drag is refused. `Accept` takes one action from `DragOffer.AllowedActions` (what the source permits) or `None`.
- **Reading.** `DragOffer.Formats` lists MIME types (`text/uri-list`, `text/plain`, `text/html`). A URI list holds files and links: `ReadFilesAsync` returns the `file:` entries as paths, `ReadUrlsAsync` the others. Reads are limited to `DragFormats.MaxBytes` and `DragFormats.MaxUris`; a malformed entry is left out. Read after `Drop`. On Wayland, X11 and macOS the source program fills the data in, so the task completes later; Windows and macOS data is read when the drop happens and is still there afterwards.
- **Finishing.** Call `Finish(action)` when done reading. A source that offered `Move` deletes its original when told `Move`. On X11 and Wayland the source waits for it.
- The offer ends with `DragLeave` or `Finish`, or when the window closes.

## Starting a drag

```csharp
var data = new DragData { Text = "hello" };
data.Files.Add("/home/me/report.pdf");
// from the handler of the PointerMoved that decided a drag began, with a button held:
DragActions took = await window.StartDragAsync(data, DragActions.Copy | DragActions.Move);
```

The task completes with the action the target took, or `DragActions.None` when the user cancelled or dropped where nothing accepts it. `StartDragAsync` returns at once; the drag runs in the system. It throws `InvalidOperationException` on X11, Wayland and macOS when no pointer button is down: the system starts a drag from that press. The headless backend holds no pointer and starts a drag without one, so a test can call `StartDragAsync` directly.

## Where it works

| System | Target | Source | Protocol |
|---|---|---|---|
| Wayland | yes | yes (copy, move) | `wl_data_device`, `wl_data_offer`, `wl_data_source` (core protocol). No link action exists there. |
| X11 | yes | yes | XDND version 5. `INCR` transfers are not read. The enter event waits for the first position message, which carries the position. |
| Windows | yes | yes | OLE `IDropTarget`, `IDropSource`, `IDataObject`: `CF_HDROP`, `CF_UNICODETEXT`, `HTML Format`, `UniformResourceLocatorW`. Needs a single-threaded COM apartment on the window's thread: mark `Main` with `[STAThread]`, or `AcceptDrops = true` and `StartDragAsync` throw `DragDropUnavailableException`. |
| macOS | yes | yes | `NSDraggingDestination` on the view, `beginDraggingSessionWithItems:event:source:`; file URLs, URLs, text, HTML. |
| Browser | text, HTML, links | no | the canvas's HTML drag events. A page is never told a dropped file's path, so files are not offered. |
| Android, iOS, Wayland without a data device manager | no | no | `IsDragTargetSupported` and `IsDragSourceSupported` are false; `AcceptDrops = true` and `StartDragAsync` throw `DragDropUnavailableException`. |

Custom formats (`DragData.Set("application/x-notes", bytes)`) travel as MIME types on Wayland and X11, as registered clipboard formats on Windows and as pasteboard types on macOS, so another program sees them only if it knows the name.

A window receives custom formats on Wayland and X11, where `DragOffer.Formats` lists every MIME type the source offers and `ReadAsync` reads any of them; the headless test hooks do the same. On Windows, macOS and in a browser an offer lists the standard formats only (files and links, text, HTML), so code that must work there cannot rely on a custom one arriving.

## Tests

`Window.TestHooks` works on every backend: `DragEnter(data, allowed, x, y)`, `DragOver`, `DragLeave`, `Drop` inject a drag through the same event path a real one takes (the window must have `AcceptDrops` on), `DragAnswer` and `DropResult` read what the app answered, and `StartedDrag`, `StartedDragAllowed` and `CompleteDrag(action)` observe and end a drag the app started on the headless backend.

`tests/OnePlatform.DragProbe` is a small program for trying it between two real processes: `DragProbe target` takes drops and prints each event, `DragProbe source --file PATH` starts a drag from the first pointer press and move in its window, `DragProbe drive x1 y1 x2 y2` moves the pointer through the system's input.
