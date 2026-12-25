using System.Threading;
using System.Threading.Tasks;
using OnePlatform.DBus;
using OnePlatform.Shell;

namespace OnePlatform;

/// <summary>A capability the system lets the user allow or refuse for an app.</summary>
public enum PermissionKind : byte
{
    /// <summary>Cameras.</summary>
    Camera,

    /// <summary>Microphones.</summary>
    Microphone,

    /// <summary>Showing notifications (Android 13 and later, iOS, macOS apps in a bundle).</summary>
    Notifications,

    /// <summary>The device's position, while the app is in use.</summary>
    Location,
}

/// <summary>What the system says about a <see cref="PermissionKind"/>.</summary>
public enum PermissionStatus : byte
{
    /// <summary>The app may use it. Also the answer where the system has no such gate (most desktop capabilities).</summary>
    Granted,

    /// <summary>The user has not been asked; <see cref="PlatformApp.RequestPermissionAsync"/> shows the system's prompt.</summary>
    NotDetermined,

    /// <summary>The user refused. Android and iOS ask only once: after this the user must change it in Settings.</summary>
    Denied,

    /// <summary>A policy (parental controls, device management) forbids it and the user cannot allow it.</summary>
    Restricted,

    /// <summary>There is nothing to ask for: no such device (a camera portal that reports no camera), or this backend cannot ask (the browser, where the page's own prompts apply).</summary>
    Unavailable,
}

public sealed partial class PlatformApp
{
    /// <summary>
    /// Asks the system whether the app may use a capability, without prompting. Android reports <see cref="PermissionStatus.NotDetermined"/>
    /// until the app has asked once, then <see cref="PermissionStatus.Denied"/> if it was refused. Desktop systems answer what they
    /// can read: Windows' privacy switches for camera, microphone and location, macOS's authorization for camera, microphone, notifications and
    /// location, the Camera portal on Linux inside a sandbox; anything else is <see cref="PermissionStatus.Granted"/>.
    /// </summary>
    /// <param name="permission">The capability.</param>
    /// <param name="cancellation">Cancels the wait.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="permission"/> is not a defined value.</exception>
    public Task<PermissionStatus> GetPermissionStatusAsync(PermissionKind permission, CancellationToken cancellation = default)
    {
        CheckPermission(permission);
        return _backend.Permission(permission, request: false, cancellation);
    }

    /// <summary>
    /// Shows the system's permission prompt when the user has not been asked yet, and returns the answer (or the standing answer when there is
    /// nothing to ask). Android: <c>requestPermissions</c>; iOS and macOS: the authorization request of AVFoundation, UserNotifications or
    /// CoreLocation; Linux: the Camera portal's <c>AccessCamera</c>. The caller's thread may be any thread; the prompt belongs to the
    /// foreground window, and the task completes when the user answers. On iOS and macOS the app's <c>Info.plist</c> must carry the usage text
    /// for the capability (<c>NSCameraUsageDescription</c>, <c>NSMicrophoneUsageDescription</c>, <c>NSLocationWhenInUseUsageDescription</c>),
    /// and on Android the manifest must declare the permission; without them the system ends the app or answers <see cref="PermissionStatus.Denied"/>.
    /// </summary>
    /// <param name="permission">The capability.</param>
    /// <param name="cancellation">Stops waiting (the prompt stays on the screen until the user answers it).</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="permission"/> is not a defined value.</exception>
    public Task<PermissionStatus> RequestPermissionAsync(PermissionKind permission, CancellationToken cancellation = default)
    {
        CheckPermission(permission);
        return _backend.Permission(permission, request: true, cancellation);
    }

    private static void CheckPermission(PermissionKind permission)
    {
        if (!Enum.IsDefined(permission))
        {
            throw new ArgumentOutOfRangeException(nameof(permission));
        }
    }
}

/// <summary>What the desktop systems can say without a prompt of their own.</summary>
internal static class DesktopPermissions
{
    internal const string ConsentStore = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\";

    public static Task<PermissionStatus> Run(PermissionKind permission, bool request, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            return Task.FromResult(WindowsStatus(new WindowsRegistry(), permission));
        }

        if (OperatingSystem.IsLinux() && permission == PermissionKind.Camera && Autostart.IsSandboxed())
        {
            return CameraPortal(request, ct);
        }

        return Task.FromResult(PermissionStatus.Granted);
    }

    /// <summary>
    /// Windows keeps the user's privacy switches under <c>CapabilityAccessManager\ConsentStore</c> as <c>Allow</c> or <c>Deny</c>. A prompt is not
    /// something an unpackaged app can raise, so a request returns the same answer.
    /// </summary>
    internal static PermissionStatus WindowsStatus(IRegistryStore registry, PermissionKind permission)
    {
        var name = permission switch
        {
            PermissionKind.Camera => "webcam",
            PermissionKind.Microphone => "microphone",
            PermissionKind.Location => "location",
            _ => null,
        };
        return name is not null && registry.GetString(ConsentStore + name, "Value") is { } v && v.Equals("Deny", StringComparison.OrdinalIgnoreCase)
            ? PermissionStatus.Denied
            : PermissionStatus.Granted;
    }

    internal static DBusValue CameraOptions(string token) => DBusValue.FromOptions([new("handle_token", DBusValue.FromString(token))]);

    // org.freedesktop.portal.Camera: the IsCameraPresent property, then AccessCamera(options) answered by a Response signal (0 granted, 1 refused).
    private static async Task<PermissionStatus> CameraPortal(bool request, CancellationToken ct)
    {
        try
        {
            using var c = DBusConnection.ConnectSession();
            var present = await c.CallAsync(Portal.Service, Portal.Path, "org.freedesktop.DBus.Properties", "Get",
                DBusValue.FromString("org.freedesktop.portal.Camera"), DBusValue.FromString("IsCameraPresent")).ConfigureAwait(false);
            if (present.Body.Count == 0 || !present.Body[0].GetVariant().GetBoolean())
            {
                return PermissionStatus.Unavailable;
            }

            if (!request)
            {
                return PermissionStatus.NotDetermined;
            }

            var (code, _) = await Portal.RequestAsync(c, "org.freedesktop.portal.Camera", "AccessCamera",
                token => [CameraOptions(token)], ct).ConfigureAwait(false);
            return code == 0 ? PermissionStatus.Granted : PermissionStatus.Denied;
        }
        catch (DBusException)
        {
            return PermissionStatus.Unavailable;
        }
    }
}
