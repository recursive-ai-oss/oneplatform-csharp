# Linux desktop services

`OnePlatform.DBus` is a D-Bus client written from the D-Bus specification using only the .NET base library. `OnePlatform.Shell` builds
the desktop services apps need on top of it. Everything is typed code: no reflection, no runtime code generation, trimmable and
NativeAOT-clean.

## D-Bus client (`OnePlatform.DBus`)

- `DBusConnection.ConnectSession()` / `Connect(address)`: `unix:path=` and `unix:abstract=` addresses (a `;` list is tried in order),
  SASL `EXTERNAL`, `Hello`. One reader thread blocks on the socket; nothing polls.
- `Call` (blocking), `CallAsync`, `Send`, `EmitSignal`, `Subscribe` (match rules), `RequestName`/`ReleaseName`.
- `Export(path, DBusInterfaceHandler)` serves method calls; `org.freedesktop.DBus.Properties`, `Introspectable` and `Peer` are answered
  by the connection.
- `Dispatcher` is an `Action<Action>`: signal handlers, exported methods and `CallAsync` completions are passed to it so an app can run
  them on its UI thread. Left null, they run on the reader thread.
- `DBusValue` is the typed value tree (all types, variants, structs, dictionaries). `DBusMessage.Parse` reads untrusted bytes with bounds
  checks, both byte orders, and throws only `DBusProtocolException`.

Implemented from the specification: type system and signatures, marshalling and alignment, message and header-field format, the
authentication handshake (`EXTERNAL`), name and match-rule handling on the message bus, the standard interfaces named above.

Not implemented: Unix file descriptor passing (`h` values marshal as indices only), `DBUS_COOKIE_SHA1` authentication, TCP and `unixexec`
transports, `systemd:` addresses, the server side of the bus. Messages are limited to 32 MiB.

## Services (`OnePlatform.Shell`)

| Type | Interface |
|---|---|
| `SingleInstance` | `org.freedesktop.Application` on a bus name equal to the app id |
| `FileChooserPortal` | `org.freedesktop.portal.FileChooser` |
| `ScreenshotPortal` | `org.freedesktop.portal.Screenshot` |
| `GlobalShortcutsSession` | `org.freedesktop.portal.GlobalShortcuts` |
| `NotificationService` | `org.freedesktop.portal.Notification`, falling back to `org.freedesktop.Notifications` |
| `TrayIcon` | `org.kde.StatusNotifierItem` with a `com.canonical.dbusmenu` menu, registered with the StatusNotifierWatcher; icon from a themed name, or from `IconImage` pictures published as `IconPixmap` (see `desktop-windows.md`, "Window icons") |

A service or interface that is not on the bus throws `DBusServiceUnavailableException`, whose message names both, for example
`org.freedesktop.portal.GlobalShortcuts not available on the session bus (service org.freedesktop.portal.Desktop).`

## Tests

Tests start their own `dbus-daemon` with a minimal configuration (no service activation) and pass its address explicitly; they skip
when the daemon is not installed. The portals, the tray watcher and the notification server are fakes in the tests, written from the
interface documentation. `tests/OnePlatform.DBusFuzz` is a mutation fuzzer for the message reader.
