namespace OnePlatform.DBus;

/// <summary>Outcome of declaring an application id to the desktop portal.</summary>
public enum PortalRegistrationState
{
    /// <summary>No portal call has been made yet, or <see cref="DBusConnection.PortalAppId"/> is null.</summary>
    NotRequested,

    /// <summary>The portal accepted the id: its requests are attributed to the app.</summary>
    Registered,

    /// <summary>The portal has no <c>org.freedesktop.host.portal.Registry</c> (an older portal, or none running); behaviour is as if no id was declared.</summary>
    Unavailable,

    /// <summary>The portal refused the id (already registered, or it treats the process as sandboxed); behaviour is as if no id was declared.</summary>
    Failed,
}

/// <summary>The state of <see cref="DBusConnection.PortalAppId"/>'s registration and, when it did not succeed, why.</summary>
/// <param name="State">The outcome.</param>
/// <param name="Note">Human-readable reason; empty unless <paramref name="State"/> is <see cref="PortalRegistrationState.Unavailable"/> or <see cref="PortalRegistrationState.Failed"/>.</param>
public readonly record struct PortalRegistrationResult(PortalRegistrationState State, string Note);
