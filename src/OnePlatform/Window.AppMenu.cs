using OnePlatform.Shell;

namespace OnePlatform;

public abstract partial class Window
{
    /// <summary>
    /// Where the desktop should find this window's application menu, as last set with <see cref="SetAppMenuAddress"/>: the D-Bus name of the
    /// program that serves a <c>com.canonical.dbusmenu</c> object and the path of that object. Null when none is set.
    /// </summary>
    public (string ServiceName, string ObjectPath)? AppMenuAddress { get; private protected set; }

    /// <summary>
    /// Whether <see cref="SetAppMenuAddress"/> can reach the desktop for this window: true on X11 (window properties) and on Wayland when the
    /// compositor offers <c>org_kde_kwin_appmenu_manager</c> (KWin does), and on the headless backend, which only remembers the address. False
    /// for other compositors, for popups and overlay windows, and on the other systems. It says nothing about whether a program is showing the
    /// menu: <see cref="Shell.LinuxMenuBar"/> asks the session bus that.
    /// </summary>
    public virtual bool CanSetAppMenuAddress => false;

    /// <summary>
    /// Tells the desktop where this window's menu bar is served, so a panel or window decoration with a global menu can draw it: the
    /// <c>org_kde_kwin_appmenu</c> object's <c>set_address</c> on Wayland, the <c>_KDE_NET_WM_APPMENU_SERVICE_NAME</c> and
    /// <c>_KDE_NET_WM_APPMENU_OBJECT_PATH</c> window properties on X11. <see cref="LinuxMenuBar"/> calls it and also registers with the
    /// menu registrar; use it directly only to serve the menu object yourself. Call it on the UI thread.
    /// </summary>
    /// <param name="serviceName">The bus name that serves the menu, or null with a null <paramref name="objectPath"/> to take the address back.</param>
    /// <param name="objectPath">The object path of the <c>com.canonical.dbusmenu</c> object, or null to take the address back.</param>
    /// <exception cref="ArgumentException">Only one of the two is null, or a name or path is empty or not valid for D-Bus.</exception>
    /// <exception cref="ShellUnavailableException">The window system has no way to carry the address (see <see cref="CanSetAppMenuAddress"/>).</exception>
    /// <exception cref="ObjectDisposedException">The window is closed.</exception>
    public void SetAppMenuAddress(string? serviceName, string? objectPath)
    {
        ObjectDisposedException.ThrowIf(IsClosed, this);
        if ((serviceName is null) != (objectPath is null))
        {
            throw new ArgumentException("Give both the service name and the object path, or neither to take the address back.");
        }

        if (serviceName is not null && (!DBus.DBusText.IsValidBusName(serviceName) || !DBus.DBusText.IsValidPath(objectPath)))
        {
            throw new ArgumentException("The service name or the object path is not valid for D-Bus.");
        }

        if (!CanSetAppMenuAddress)
        {
            throw new ShellUnavailableException("Application menu", "a compositor with org_kde_kwin_appmenu_manager, or an X11 display");
        }

        AppMenuCore(serviceName, objectPath);
        AppMenuAddress = serviceName is null ? null : (serviceName, objectPath!);
    }

    /// <summary>Does the platform's part of <see cref="SetAppMenuAddress"/>; the base never runs because <see cref="CanSetAppMenuAddress"/> is false.</summary>
    private protected virtual void AppMenuCore(string? serviceName, string? objectPath)
    {
    }
}
