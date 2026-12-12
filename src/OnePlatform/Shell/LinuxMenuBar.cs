using System.Linq;
using System.Threading;
using OnePlatform.DBus;

namespace OnePlatform.Shell;

/// <summary>Why a desktop's global menu cannot show a window's menu bar.</summary>
public enum GlobalMenuReason
{
    /// <summary>It can: the window can carry a menu address and a program that draws global menus is on the session bus.</summary>
    None,

    /// <summary>The window cannot tell the desktop where its menu is: the compositor lacks <c>org_kde_kwin_appmenu_manager</c>, the window is a popup or overlay, or this is not X11 or Wayland.</summary>
    WindowCannotCarryAddress,

    /// <summary>Nothing on the session bus owns <c>com.canonical.AppMenu.Registrar</c>, so no panel or decoration is drawing global menus.</summary>
    NoMenuHost,
}

/// <summary>Whether a desktop shows the menu bar of a window in its own global menu.</summary>
/// <param name="IsAvailable">True when <see cref="LinuxMenuBar.Create"/> will put the menu where the user sees it.</param>
/// <param name="Reason">Why not; <see cref="GlobalMenuReason.None"/> when available.</param>
/// <param name="Message">The reason in words for the developer; empty when available.</param>
public readonly record struct GlobalMenuStatus(bool IsAvailable, GlobalMenuReason Reason, string Message);

/// <summary>
/// A window's menu bar on a Linux desktop that draws global menus (KDE Plasma's panel applet or window-title button, and other desktops that
/// follow the same convention). The menus are served as a <c>com.canonical.dbusmenu</c> object on the session bus; the desktop is told where
/// the object is through <c>org_kde_kwin_appmenu</c> on Wayland, or the <c>_KDE_NET_WM_APPMENU_*</c> window properties and the
/// <c>com.canonical.AppMenu.Registrar</c> on X11. Choosing an item runs its <see cref="TrayMenuItem.Click"/>.
/// </summary>
/// <remarks>
/// Ask <see cref="Probe"/> first. Where it says no, the app keeps drawing its own menu strip in the window: a menu bar that no program shows
/// would simply be missing. Create and use the object on the UI thread; item handlers run through the connection's
/// <see cref="DBusConnection.Dispatcher"/>, so set that to the UI thread's queue.
/// </remarks>
public sealed class LinuxMenuBar : IDisposable
{
    private const string RegistrarName = "com.canonical.AppMenu.Registrar";
    private const string RegistrarPath = "/com/canonical/AppMenu/Registrar";
    private static int _counter;

    private readonly DBusConnection _connection;
    private readonly Window _window;
    private readonly DBusMenu _menu = new();
    private readonly bool _registered;
    private IReadOnlyList<NativeMenu> _menus;
    private bool _disposed;

    private LinuxMenuBar(DBusConnection connection, Window window, IReadOnlyList<NativeMenu> menus)
    {
        _connection = connection;
        _window = window;
        _menus = menus;
        ObjectPath = "/MenuBar/" + Interlocked.Increment(ref _counter);
        ServiceName = connection.UniqueName;
        _menu.Set(Convert(menus));
        connection.Export(ObjectPath, _menu);
        try
        {
            window.SetAppMenuAddress(ServiceName, ObjectPath);
            if (window.NativeHandle.Kind == NativeWindowKind.X11)
            {
                // X11 desktops find the menu through the registrar, which is told which window it belongs to.
                connection.Call(DBusMessage.MethodCall(RegistrarName, RegistrarPath, RegistrarName, "RegisterWindow",
                    DBusValue.FromUInt32((uint)window.NativeHandle.Window), DBusValue.FromObjectPath(ObjectPath)), connection.PortalProbeTimeout);
                _registered = true;
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>The bus name that serves the menu: the connection's unique name.</summary>
    public string ServiceName { get; }

    /// <summary>The object path of the <c>com.canonical.dbusmenu</c> object.</summary>
    public string ObjectPath { get; }

    /// <summary>The menus now shown.</summary>
    public IReadOnlyList<NativeMenu> Menus => _menus;

    /// <summary>
    /// Asks whether the desktop would show a menu bar for <paramref name="window"/>: the window must be able to carry the address
    /// (<see cref="Window.CanSetAppMenuAddress"/>) and a program that draws global menus must own <c>com.canonical.AppMenu.Registrar</c> on the bus.
    /// </summary>
    /// <param name="connection">The session bus connection.</param>
    /// <param name="window">The window that would carry the menu.</param>
    /// <returns>The answer, with the reason when it is no.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="DBusException">The bus did not answer.</exception>
    public static GlobalMenuStatus Probe(DBusConnection connection, Window window)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(window);
        if (!window.CanSetAppMenuAddress || window.IsClosed)
        {
            return new(false, GlobalMenuReason.WindowCannotCarryAddress,
                "The window cannot tell the desktop where its menu is: it needs X11, or a Wayland compositor with org_kde_kwin_appmenu_manager, and an ordinary window.");
        }

        if (!connection.NameHasOwner(RegistrarName))
        {
            return new(false, GlobalMenuReason.NoMenuHost,
                "No program on the session bus owns com.canonical.AppMenu.Registrar, so the desktop is not showing global menus. On KDE Plasma add the Global Menu widget to a panel or the menu button to the window titlebar.");
        }

        return new(true, GlobalMenuReason.None, "");
    }

    /// <summary>Puts <paramref name="menus"/> in the desktop's global menu for <paramref name="window"/>.</summary>
    /// <param name="connection">The session bus connection; set its <see cref="DBusConnection.Dispatcher"/> so item handlers run on the UI thread.</param>
    /// <param name="window">The window the menu belongs to.</param>
    /// <param name="menus">The menus, left to right.</param>
    /// <returns>The menu bar; dispose it to take the menu away.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ShellUnavailableException"><see cref="Probe"/> says no.</exception>
    public static LinuxMenuBar Create(DBusConnection connection, Window window, IReadOnlyList<NativeMenu> menus)
    {
        ArgumentNullException.ThrowIfNull(menus);
        var status = Probe(connection, window);
        if (!status.IsAvailable)
        {
            throw new ShellUnavailableException("Global menu", status.Message);
        }

        return new LinuxMenuBar(connection, window, menus);
    }

    /// <summary>
    /// Replaces the menus. When only labels, check marks, enabled state and the like changed, the desktop is sent just those properties; when
    /// items came or went it reads the layout again.
    /// </summary>
    /// <param name="menus">The new menus.</param>
    /// <exception cref="ArgumentNullException"><paramref name="menus"/> is null.</exception>
    /// <exception cref="ObjectDisposedException">The menu bar was disposed.</exception>
    public void SetMenus(IReadOnlyList<NativeMenu> menus)
    {
        ArgumentNullException.ThrowIfNull(menus);
        ObjectDisposedException.ThrowIf(_disposed, this);
        _menus = menus;
        _menu.Replace(_connection, ObjectPath, Convert(menus));
    }

    /// <summary>Takes the menu bar away from the desktop.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            if (_registered)
            {
                _connection.Call(RegistrarName, RegistrarPath, RegistrarName, "UnregisterWindow", DBusValue.FromUInt32((uint)_window.NativeHandle.Window));
            }
        }
        catch (DBusException)
        {
        }

        if (!_window.IsClosed)
        {
            _window.SetAppMenuAddress(null, null);
        }

        _connection.Unexport(ObjectPath);
    }

    private static TrayMenuItem[] Convert(IReadOnlyList<NativeMenu> menus) =>
        menus.Select(m => new TrayMenuItem { Label = m.Title, Children = m.Items }).ToArray();
}
