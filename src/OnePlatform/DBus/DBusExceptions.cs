namespace OnePlatform.DBus;

/// <summary>Base class for failures talking to a D-Bus peer: no bus, a closed connection, a refused request.</summary>
public class DBusException : Exception
{
    /// <summary>Creates the exception.</summary>
    public DBusException(string message) : base(message)
    {
    }

    /// <summary>Creates the exception with the failure that caused it.</summary>
    public DBusException(string message, Exception inner) : base(message, inner)
    {
    }
}

/// <summary>A peer answered a method call with a D-Bus error.</summary>
public sealed class DBusErrorException : DBusException
{
    /// <summary>Creates an error to throw from an exported method (it becomes the error reply) or to report a received one.</summary>
    /// <param name="errorName">The D-Bus error name, e.g. <c>org.freedesktop.DBus.Error.InvalidArgs</c>.</param>
    /// <param name="message">Human-readable text sent with the error.</param>
    public DBusErrorException(string errorName, string message) : base(errorName + ": " + message)
    {
        ErrorName = errorName;
        ErrorText = message;
    }

    /// <summary>The D-Bus error name.</summary>
    public string ErrorName { get; }

    /// <summary>The text the peer sent with the error.</summary>
    public string ErrorText { get; }
}

/// <summary>
/// A service or interface this feature needs is not on the bus (no portal, no tray watcher, no notification server). The message names
/// both so the app can tell the user what is missing.
/// </summary>
public sealed class DBusServiceUnavailableException : DBusException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="service">The bus name expected, e.g. <c>org.freedesktop.portal.Desktop</c>.</param>
    /// <param name="iface">The interface expected, e.g. <c>org.freedesktop.portal.GlobalShortcuts</c>.</param>
    /// <param name="inner">The error the bus returned, if any.</param>
    public DBusServiceUnavailableException(string service, string iface, Exception? inner = null)
        : base(iface + " not available on the session bus (service " + service + ").", inner!)
    {
        Service = service;
        Interface = iface;
    }

    /// <summary>Creates the exception for a service that is on the bus but did not answer in time, which is how a portal whose backend is dead or missing behaves.</summary>
    /// <param name="service">The bus name that was asked.</param>
    /// <param name="iface">The interface that was asked.</param>
    /// <param name="waited">How long the caller waited.</param>
    /// <param name="inner">The timeout.</param>
    internal DBusServiceUnavailableException(string service, string iface, TimeSpan waited, TimeoutException inner)
        : base(iface + " on " + service + " did not answer within " + waited.TotalSeconds.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)
            + " seconds (the service is running but its backend is dead or missing).", inner)
    {
        Service = service;
        Interface = iface;
        NoAnswer = true;
    }

    /// <summary>Marks a portal frontend that has no backend to carry a request out (no <c>org.freedesktop.impl.portal.*</c> service is running or installed).</summary>
    internal static readonly DBusException NoBackendCause = new("no portal backend is running or installed");

    /// <summary>The bus name that was expected.</summary>
    public string Service { get; }

    /// <summary>The interface that was expected.</summary>
    public string Interface { get; }

    /// <summary>True when the service exists but gave no answer within the bound, rather than being absent from the bus.</summary>
    internal bool NoAnswer { get; }
}

/// <summary>
/// The desktop portal could not tell which application is calling ("An app id is required"). A program that is not sandboxed is
/// identified by its launch context (a <c>.desktop</c> activation or a systemd scope named for it); a program started directly has
/// neither. Registering the app id on the connection (<see cref="DBusConnection.PortalAppId"/>) fixes it where the portal offers
/// <c>org.freedesktop.host.portal.Registry</c>; the message says whether that was available.
/// </summary>
public sealed class PortalAppIdRequiredException : DBusException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="message">What was missing and how to fix it.</param>
    /// <param name="inner">The portal's error.</param>
    public PortalAppIdRequiredException(string message, Exception inner) : base(message, inner)
    {
    }
}
