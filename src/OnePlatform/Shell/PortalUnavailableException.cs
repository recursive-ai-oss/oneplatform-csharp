using OnePlatform.DBus;

namespace OnePlatform.Shell;

/// <summary>
/// A desktop service that lives on the session bus is not there: no XDG Desktop Portal, or a portal with no backend for the interface
/// (for the file chooser, <c>org.freedesktop.portal.FileChooser</c> from a backend such as xdg-desktop-portal-gtk or xdg-desktop-portal-kde),
/// no notification server, no tray host. The message names what was expected and what provides it. Ask beforehand with the
/// <c>IsAvailableAsync</c> methods, for example <see cref="FileChooserPortal.IsAvailableAsync"/>.
/// </summary>
public class PortalUnavailableException : ShellUnavailableException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="service">The feature that is not available, such as <c>File chooser</c>.</param>
    /// <param name="busName">The bus name that was expected, such as <c>org.freedesktop.portal.Desktop</c>.</param>
    /// <param name="interfaceName">The interface that was expected, such as <c>org.freedesktop.portal.FileChooser</c>.</param>
    /// <param name="provider">What to install or run to get it, in words for the user, such as <c>Install xdg-desktop-portal with a backend such as xdg-desktop-portal-gtk or xdg-desktop-portal-kde</c> (a sentence, without a closing period).</param>
    /// <param name="inner">The bus error, if any.</param>
    /// <exception cref="ArgumentNullException">An argument other than <paramref name="inner"/> is null.</exception>
    public PortalUnavailableException(string service, string busName, string interfaceName, string provider, Exception? inner = null)
        : base(service, Describe(busName, interfaceName, provider), inner)
    {
        BusName = busName;
        Interface = interfaceName;
    }

    /// <summary>Creates the exception for a portal that is on the bus but whose backend does not answer.</summary>
    /// <param name="service">The feature that is not available.</param>
    /// <param name="cause">The no-answer error from the bus layer.</param>
    internal PortalUnavailableException(string service, DBusServiceUnavailableException cause)
        : base(service, cause.Message + " Restart xdg-desktop-portal and the portal backend for the desktop.", cause)
    {
        BusName = cause.Service;
        Interface = cause.Interface;
    }

    /// <summary>The bus name that was expected.</summary>
    public string BusName { get; }

    /// <summary>The interface that was expected.</summary>
    public string Interface { get; }

    private static string Describe(string busName, string interfaceName, string provider)
    {
        ArgumentNullException.ThrowIfNull(busName);
        ArgumentNullException.ThrowIfNull(interfaceName);
        ArgumentNullException.ThrowIfNull(provider);
        return $"{interfaceName} was not found on the session bus (expected from {busName}). {provider}";
    }
}
