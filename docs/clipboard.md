# Clipboard

`PlatformApp.Clipboard` reads and writes the system clipboard. Use it from the thread that pumps events.

| Call | What it does |
|---|---|
| `GetText`, `SetText` | UTF-8 text, up to `MaxTextBytes`. |
| `GetHtml`, `SetHtml(html, plainText)` | An HTML fragment (the markup that goes inside `body`). |
| `GetFiles`, `SetFiles(paths)` | A list of local files, as a file manager copies them. |
| `GetData(mime)`, `Has(mime)` | Any format by media type (`application/x-notes-item`). |
| `Set(ClipboardContent)` | Several formats at once, so a program takes the richest one it understands. A write replaces everything. |

Content over `MaxDataBytes` is treated as absent. A custom name must look like a media type (`type/subtype`).

## Where each format goes

| System | HTML | Files | Custom |
|---|---|---|---|
| Windows | `HTML Format` (the `StartFragment` offsets are read and written) | `CF_HDROP` | a format registered under the media type |
| macOS | `public.html` | one pasteboard item per file with `public.file-url` | the `UTType` of the media type |
| Wayland | `text/html` | `text/uri-list` | the media type as a data-offer type |
| X11 | `text/html` selection target | `text/uri-list` target | the media type as a target |
| Android | `ClipData.newHtmlText` (needs the package's activity) | not offered | not offered |
| iOS | `public.html` | not offered (an app reaches files through pickers) | the media type as a pasteboard type |
| Headless | kept in the process | kept in the process | kept in the process |

On Wayland a program hears about another program's clipboard when its window has the keyboard focus, as the protocol says; a read made while another application's window has the focus sees an empty clipboard.

HTML read from another program is decoded as UTF-8 or UTF-16 with a byte-order mark, and a trailing NUL is dropped. A `text/uri-list` that names something other than a local file contributes nothing to `GetFiles`.

macOS tests set `ONEPLATFORM_PASTEBOARD` to a name, which makes the clipboard use that named pasteboard instead of the user's.
