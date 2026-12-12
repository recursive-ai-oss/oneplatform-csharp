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
| `FileChooserPortal` | `org.freedesktop.portal.FileChooser` (phones: `MobileShell`, `docs/mobile.md`) |
| `ScreenshotPortal` | `org.freedesktop.portal.Screenshot` |
| `GlobalShortcutsSession` | `org.freedesktop.portal.GlobalShortcuts` |
| `Geolocation` | `org.freedesktop.GeoClue2` on the system bus (client, `Start`, `LocationUpdated`; `docs/mobile.md`) |
| `NotificationService` | `org.freedesktop.portal.Notification`, falling back to `org.freedesktop.Notifications` (phones: `MobileShell`) |
| `TrayIcon` | `org.kde.StatusNotifierItem` with a `com.canonical.dbusmenu` menu, registered with the StatusNotifierWatcher; icon from a themed name, or from `IconImage` pictures published as `IconPixmap` (see `desktop-windows.md`, "Window icons") |

## Menu bar in the global menu

Desktops with a global menu (KDE Plasma's panel applet or titlebar menu button) draw a window's menu bar outside the window. `LinuxMenuBar`
serves a window's `NativeMenu` list as a `com.canonical.dbusmenu` object on the session bus, the same object type the tray uses, and tells
the desktop where it is:

| Window system | How the desktop learns the address |
|---|---|
| Wayland | `org_kde_kwin_appmenu_manager.create` for the window's surface, then `org_kde_kwin_appmenu.set_address(service, path)`; `release` takes it back. Offered by KWin. |
| X11 | The `_KDE_NET_WM_APPMENU_SERVICE_NAME` and `_KDE_NET_WM_APPMENU_OBJECT_PATH` string properties on the window, and `com.canonical.AppMenu.Registrar.RegisterWindow(windowId, path)` (`UnregisterWindow` on dispose). |

```csharp
var status = LinuxMenuBar.Probe(connection, window);
if (status.IsAvailable)
{
    using var bar = LinuxMenuBar.Create(connection, window,
        [new NativeMenu("File", [new TrayMenuItem { Label = "Open", Shortcut = "Ctrl+O", Click = Open }])]);
    bar.SetMenus(next);   // later: a label or check mark that changed goes out as a property update
}
else
{
    // status.Reason: WindowCannotCarryAddress or NoMenuHost; draw the menu strip in the window instead
}
```

- `Probe` is true only when the window can carry the address (`Window.CanSetAppMenuAddress`) and something owns
  `com.canonical.AppMenu.Registrar` on the bus, which is what a running global menu does. A desktop without one never shows the bar, so
  the app keeps its own.
- Items: `Label` (a literal underscore is doubled for the protocol), `Enabled`, `Visible`, `Checked` with `Radio`, `IconName`, `Shortcut`
  (sent as the `shortcut` property, for example `Ctrl+Shift+S` becomes `Control`, `Shift`, `S`), submenus, separators. `Event` with
  `clicked` runs `Click` on the connection's dispatcher; a disabled item and a separator ignore it.
- Item ids are positions in a depth-first walk. `SetMenus` with the same shape sends `ItemsPropertiesUpdated` for the properties that
  changed; with items added or removed it raises the layout revision and sends `LayoutUpdated`.
- The bus name is the connection's unique name; the object path is `/MenuBar/<n>`.

### When the service is not there

A service or interface that is not on the bus (no XDG Desktop Portal, a portal with no backend for the desktop, no notification server,
no tray host) makes `FileChooserPortal`, `ScreenshotPortal`, `GlobalShortcutsSession.CreateAsync`, `NotificationService.CreateAsync` and
`TrayIcon.CreateAsync` throw `PortalUnavailableException`, a `ShellUnavailableException` like the rest of the shell's missing-capability
errors. Its message names what was expected and what to install, for example:

`File chooser is not available: org.freedesktop.portal.FileChooser was not found on the session bus (expected from org.freedesktop.portal.Desktop). Install xdg-desktop-portal with a backend for the desktop, such as xdg-desktop-portal-gtk or xdg-desktop-portal-kde.`

`BusName` and `Interface` carry the names, and `InnerException` is the `DBusServiceUnavailableException` from the bus. To ask first,
call `FileChooserPortal.IsAvailableAsync()`, `ScreenshotPortal.IsAvailableAsync()` or `GlobalShortcutsSession.IsAvailableAsync(connection)`;
they return false instead of throwing. OnePlatform has no fallback file dialog: an app on a bare window manager with no portal backend
can offer a text field for the path, or tell the user what to install.

The portal frontend hands file choosers, screenshots, global shortcuts, printing, notifications, background requests and remote desktop
sessions to a backend, a program that owns a bus name `org.freedesktop.impl.portal.*` (for example `...desktop.kde` or `...desktop.gtk`).
With none running or activatable, the frontend accepts the request and never answers it, which looks the same as a dialog the user has
not closed, so a clock cannot tell them apart and a dialog must never time out. These calls therefore ask the bus (`ListNames`,
`ListActivatableNames`) whether a backend exists, and throw `PortalUnavailableException` at once when none does; `IsAvailableAsync`
returns false. Inside a Flatpak or Snap the bus proxy hides other services' names, so the check is skipped there. A backend that is
installed but dead is caught by the bounds on the portal's first answer (5 s) and on a request's acknowledgement (10 s); once a dialog
is up it is waited for as long as it takes. A test stand-in for the portal must own an `org.freedesktop.impl.portal.*` name too.

## Telling the portal which app is calling

`xdg-desktop-portal` attributes each request to an application id. It works the id out from how the program was started (a
`.desktop` activation or a systemd scope named `app-<id>…`). A program started directly, such as an AppImage that was never installed or a
build output, has neither, and the portal refuses global shortcuts with `org.freedesktop.portal.Error.NotAllowed: An app id is required`.

The portal's `org.freedesktop.host.portal.Registry` interface lets a program that is not sandboxed declare its id on its own bus
connection. Set `DBusConnection.PortalAppId` right after connecting; the first call made through `FileChooserPortal`, `ScreenshotPortal`,
`GlobalShortcutsSession` or `NotificationService` on that connection registers it first (the portal accepts the call only before any other
portal call, and only once). `DBusConnection.PortalRegistration` reports `Registered`, `Unavailable` (a portal without the interface: the
calls behave as before) or `Failed` (the portal refused, with its reason).

The portal only accepts an id that matches an `applications/<id>.desktop` file in the user's or the system's data directories ("App info
not found"). Set `DBusConnection.PortalCreateDesktopEntry = true` to have a hidden entry (`NoDisplay=true`, `Exec` the running program or
`$APPIMAGE`, `Name` from `PortalAppName`) written to `$XDG_DATA_HOME/applications` first when none exists. It is never overwritten or
removed, and nothing is written unless the app sets the property. The desktop shows `PortalAppName` in its shortcut dialog.

When the portal still answers "An app id is required", the call throws `PortalAppIdRequiredException` (a `DBusException`; the portal's
`DBusErrorException` is its `InnerException`) whose message says whether an id was declared and why registering did not work.
`tests/OnePlatform.ShortcutProof` binds a shortcut this way from a directly started program.

## Tests

Tests start their own `dbus-daemon` with a minimal configuration (no service activation) and pass its address explicitly; they skip
when the daemon is not installed. The portals, the tray watcher and the notification server are fakes in the tests, written from the
interface documentation. `tests/OnePlatform.DBusFuzz` is a mutation fuzzer for the message reader.

## Dialogs attached to the app window

`FileChooserOptions.Window`, `ColorChooserOptions.Window` and `PrintDialogOptions.Window` take the window a dialog belongs to; set one and the dialog's
parent is `Window.GetPortalParent()`, so a person cannot lose it behind the app and a modal dialog blocks the right window. The names are those of
the portal specification: `x11:<hex window id>` on X11 and `wayland:<handle>` on Wayland, where the handle comes from an `xdg-foreign` export of the
window's surface (`zxdg_exporter_v2`, or `zxdg_exporter_v1` when that is all the compositor has). The export is made on the first call and kept
until the window closes, so every dialog of the window reuses it. A compositor with neither exporter gives an empty name, and the dialog is
unparented. `ParentWindow`, when set, wins over `Window`. Resolve the name from the thread that runs the window's events.

Handles of the two xdg-foreign versions do not mix, and the portal backend imports with the version it was built for: version 2 is the one current
toolkits import, so it is exported when offered.

`ONEPLATFORM_XDG_FOREIGN=1` exports a version 1 handle instead of version 2 where the compositor offers both, for a portal backend that imports with
version 1 only. A backend built on GTK 3 imports with version 1 alone, so on a compositor that offers only version 2 it cannot parent a dialog:
the backend logs that it failed to set the transient parent and shows an ordinary window. KDE's backend imports version 2.

Checked on KWin 5.27 and 6.6: both offer `zxdg_exporter_v2` and `zxdg_importer_v2` and no version 1, the export reaches the compositor, and the GTK 3 portal backend
then logs "Server is missing xdg_foreign support" (it looks for the version 1 importer) and shows its dialog unparented. That is the backend's limit, not
the handle: there is no version 1 exporter to fall back to. Install the KDE portal backend (`xdg-desktop-portal-kde`) on a KDE session, which imports version 2.

With KWin 6.6 and `xdg-desktop-portal-kde` 6.6 the Wayland traffic shows the whole path: our `export_toplevel`, the handle in the dialog's `parent_window`, then the backend's
`import_toplevel` with that handle and `set_parent_of` on its dialog's surface, for the file chooser and the print dialog alike, and no warning in the portal's log.
