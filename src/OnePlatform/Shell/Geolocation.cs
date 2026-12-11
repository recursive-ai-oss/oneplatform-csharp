using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace OnePlatform.Shell;

/// <summary>
/// A position fix, with the fields of the W3C Geolocation API's <c>GeolocationCoordinates</c> and its timestamp, so a browser host maps
/// one to one.
/// </summary>
/// <param name="Latitude">Degrees north, −90 to 90 (WGS 84).</param>
/// <param name="Longitude">Degrees east, −180 to 180 (WGS 84).</param>
/// <param name="Accuracy">Radius of the 68 % confidence circle around the position, in metres; zero or more.</param>
/// <param name="Altitude">Metres above the WGS 84 ellipsoid, or null when the system does not know.</param>
/// <param name="AltitudeAccuracy">Accuracy of <paramref name="Altitude"/> in metres, or null.</param>
/// <param name="Heading">Direction of travel in degrees clockwise from true north, 0 to 360, or null when still or unknown.</param>
/// <param name="Speed">Ground speed in metres per second, or null when unknown.</param>
/// <param name="Timestamp">When the system took the fix.</param>
public readonly record struct GeoPosition(
    double Latitude,
    double Longitude,
    double Accuracy,
    double? Altitude,
    double? AltitudeAccuracy,
    double? Heading,
    double? Speed,
    DateTimeOffset Timestamp)
{
    /// <summary>
    /// Reads the activity's position text: eight fields separated by U+001F (latitude, longitude, accuracy, altitude, altitude accuracy,
    /// heading, speed, Unix time in milliseconds), an empty field meaning unknown. Text from another process, so a malformed or
    /// out-of-range value is rejected rather than trusted.
    /// </summary>
    private static double? Field(ReadOnlySpan<char> text, Range range)
    {
        var s = text[range];
        return s.Length > 0 && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : null;
    }

    internal static bool TryParse(ReadOnlySpan<char> text, out GeoPosition position)
    {
        position = default;
        Span<Range> parts = stackalloc Range[9];
        if (text.Split(parts, '\u001f', StringSplitOptions.None) != 8)
        {
            return false;
        }

        var lat = Field(text, parts[0]);
        var lon = Field(text, parts[1]);
        var ms = Field(text, parts[7]);
        if (lat is null or < -90 or > 90 || lon is null or < -180 or > 180 || ms is null or < 0 || ms > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
        {
            return false;
        }

        var accuracy = Field(text, parts[2]) is { } a and >= 0 ? a : 0;
        double? altitudeAccuracy = Field(text, parts[4]) is { } aa and >= 0 ? aa : null;
        double? heading = Field(text, parts[5]) is { } h and >= 0 and <= 360 ? h : null;
        double? speed = Field(text, parts[6]) is { } sp and >= 0 ? sp : null;
        position = new GeoPosition(lat.Value, lon.Value, accuracy, Field(text, parts[3]), altitudeAccuracy, heading, speed, DateTimeOffset.FromUnixTimeMilliseconds((long)ms.Value));
        return true;
    }
}

/// <summary>What <see cref="Geolocation"/> may spend to answer; the members of the W3C <c>PositionOptions</c>.</summary>
public sealed class GeolocationOptions
{
    /// <summary>Ask for the best fix the device can give (GPS) at the cost of power and time. Default false.</summary>
    public bool EnableHighAccuracy { get; init; }

    /// <summary>How long <see cref="Geolocation.GetCurrentAsync"/> waits for a fix before it throws <see cref="GeolocationException"/> with <see cref="GeolocationError.Timeout"/>. Default 30 seconds; <see cref="System.Threading.Timeout.InfiniteTimeSpan"/> waits for ever.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The oldest fix, by its <see cref="GeoPosition.Timestamp"/>, that <see cref="Geolocation.GetCurrentAsync"/> accepts. Default zero: a fresh fix.</summary>
    public TimeSpan MaximumAge { get; init; }

    /// <summary>
    /// Linux only: the app's desktop-file id without <c>.desktop</c>, which GeoClue shows in its permission prompt and checks against the
    /// user's allowed apps. Default: the executable's name.
    /// </summary>
    public string? DesktopId { get; init; }
}

/// <summary>Why a position could not be had, with the numbers of the W3C <c>GeolocationPositionError</c> (permission denied is <see cref="PermissionDeniedException"/>).</summary>
public enum GeolocationError
{
    /// <summary>The system could not work out a position (no signal, location services off, no provider).</summary>
    PositionUnavailable = 2,

    /// <summary>No fix arrived within <see cref="GeolocationOptions.Timeout"/>.</summary>
    Timeout = 3,
}

/// <summary>A position request that failed after the service was reached.</summary>
public sealed class GeolocationException : PlatformException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="code">What went wrong.</param>
    /// <param name="message">A sentence saying what to try.</param>
    public GeolocationException(GeolocationError code, string message)
        : base(message)
    {
        Code = code;
    }

    /// <summary>What went wrong.</summary>
    public GeolocationError Code { get; }
}

/// <summary>Thrown when the user, or a policy, has refused the app a capability: camera, location or biometrics. Only the user can change it, in the system settings.</summary>
public sealed class PermissionDeniedException : ShellUnavailableException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="permission">The capability that was refused.</param>
    /// <param name="status">What the system says: <see cref="PermissionStatus.Denied"/> or <see cref="PermissionStatus.Restricted"/>.</param>
    public PermissionDeniedException(PermissionKind permission, PermissionStatus status)
        : base(permission.ToString(), status == PermissionStatus.Restricted
            ? "a policy on this device forbids it for the app"
            : "the user has not allowed it for the app; only they can turn it on in the system settings")
    {
        Permission = permission;
        Status = status;
    }

    /// <summary>The capability that was refused.</summary>
    public PermissionKind Permission { get; }

    /// <summary>The system's answer.</summary>
    public PermissionStatus Status { get; }
}

/// <summary>A running <see cref="Geolocation.Watch"/>. Dispose it to stop.</summary>
public sealed class GeoWatch : IDisposable
{
    private IDisposable? _source;
    private int _stopped;

    internal GeoWatch(Func<GeoWatch, IDisposable> start)
    {
        _source = start(this);
        if (Volatile.Read(ref _stopped) != 0)
        {
            Interlocked.Exchange(ref _source, null)?.Dispose();
        }
    }

    internal bool IsStopped => Volatile.Read(ref _stopped) != 0;

    /// <summary>Stops the updates. The callbacks are not called after this returns; one already running may finish. Any thread; repeating is harmless.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 0)
        {
            Interlocked.Exchange(ref _source, null)?.Dispose();
        }
    }
}

/// <summary>The platform half of <see cref="Geolocation"/>: starts updates and delivers every fix, errors included, until stopped.</summary>
internal abstract class GeolocationBackend
{
    /// <summary>Starts updates. May deliver a cached fix first (the caller filters by age). Must not throw for a refused permission or a missing service: report it through <paramref name="error"/>.</summary>
    public abstract IDisposable Start(GeolocationOptions options, Action<GeoPosition> position, Action<Exception> error);

    /// <summary>Picks the backend of the running platform.</summary>
    public static GeolocationBackend Create()
    {
        if (OperatingSystem.IsIOS() || OperatingSystem.IsMacOS())
        {
            return new AppleGeolocation();
        }

        if (RunningOn.Android && AndroidActivityHost.Current is { } host)
        {
            return new AndroidGeolocation(host);
        }

        if (OperatingSystem.IsLinux() && !RunningOn.Android)
        {
            return new GeoClueGeolocation(null);
        }

        return new UnavailableGeolocation(OperatingSystem.IsWindows()
            ? "the Windows location API (Windows.Devices.Geolocation) is not reached by this version"
            : "this platform has no location service the package reaches");
    }
}

/// <summary>A platform with no location service we reach.</summary>
internal sealed class UnavailableGeolocation(string why) : GeolocationBackend
{
    public override IDisposable Start(GeolocationOptions options, Action<GeoPosition> position, Action<Exception> error)
    {
        error(new ShellUnavailableException("Geolocation", why));
        return EmptyDisposable.Instance;
    }
}

internal sealed class EmptyDisposable : IDisposable
{
    public static readonly EmptyDisposable Instance = new();

    public void Dispose()
    {
    }
}

/// <summary>
/// The device's position, with the shape of the W3C Geolocation API: <see cref="GetCurrentAsync"/> is <c>getCurrentPosition</c> and
/// <see cref="Watch"/> with the <see cref="GeoWatch"/> it returns is <c>watchPosition</c> and <c>clearWatch</c>. Android uses
/// <c>LocationManager</c> (no Google services), iOS and macOS <c>CLLocationManager</c>, Linux the GeoClue2 service on the session's system
/// bus; Windows is reported as not available.
/// </summary>
/// <remarks>
/// The app must be allowed to ask: <c>ACCESS_FINE_LOCATION</c> in the Android manifest, <c>NSLocationWhenInUseUsageDescription</c> in the
/// Info.plist. The first request shows the system prompt; a refusal is a <see cref="PermissionDeniedException"/>. On phones call from the
/// app thread. Callbacks run on a thread the platform picks (the app thread on Android, the main thread on Apple systems, a worker on
/// Linux): post to your own loop.
/// </remarks>
public static class Geolocation
{
    private static GeolocationBackend? s_backend;

    // Tests give their own backend.
    internal static GeolocationBackend? Backend
    {
        get => s_backend ??= GeolocationBackend.Create();
        set => s_backend = value;
    }

    /// <summary>True when the platform has a location service this package reaches. It does not say the user has allowed it, or that a fix exists.</summary>
    public static bool IsSupported =>
        OperatingSystem.IsIOS() || OperatingSystem.IsMacOS() || OperatingSystem.IsLinux() || (RunningOn.Android && AndroidActivityHost.Current is not null);

    /// <summary>Gets one position: the first fix that is no older than <see cref="GeolocationOptions.MaximumAge"/>.</summary>
    /// <param name="options">What to spend; null is a normal-accuracy fix within 30 seconds.</param>
    /// <param name="cancellation">Cancels the wait.</param>
    /// <returns>The fix.</returns>
    /// <exception cref="PermissionDeniedException">The user or a policy refused location to the app.</exception>
    /// <exception cref="ShellUnavailableException">There is no location service on this system or the app lacks what it needs (the message says what).</exception>
    /// <exception cref="GeolocationException">The system could not work out a position, or none arrived in time.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public static async Task<GeoPosition> GetCurrentAsync(GeolocationOptions? options = null, CancellationToken cancellation = default)
    {
        options ??= new GeolocationOptions();
        var tcs = new TaskCompletionSource<GeoPosition>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watch = Start(options, p =>
        {
            if (options.MaximumAge == TimeSpan.MaxValue || DateTimeOffset.UtcNow - p.Timestamp <= options.MaximumAge + TimeSpan.FromSeconds(1))
            {
                tcs.TrySetResult(p);
            }
        }, e => tcs.TrySetException(e));
        try
        {
            return await tcs.Task.WaitAsync(options.Timeout, cancellation).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new GeolocationException(GeolocationError.Timeout, $"No position arrived within {options.Timeout.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture)} seconds.");
        }
    }

    /// <summary>Starts reporting positions as they change, until the returned <see cref="GeoWatch"/> is disposed.</summary>
    /// <param name="onPosition">Called with each fix; the first may be a cached one.</param>
    /// <param name="onError">Called when updates cannot continue (a <see cref="PermissionDeniedException"/>, <see cref="ShellUnavailableException"/> or <see cref="GeolocationException"/>); null ignores errors. The watch is then over.</param>
    /// <param name="options">What to spend; null is normal accuracy.</param>
    /// <returns>The running watch.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="onPosition"/> is null.</exception>
    public static GeoWatch Watch(Action<GeoPosition> onPosition, Action<Exception>? onError = null, GeolocationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(onPosition);
        return Start(options ?? new GeolocationOptions(), onPosition, onError ?? (_ => { }));
    }

    private static GeoWatch Start(GeolocationOptions options, Action<GeoPosition> onPosition, Action<Exception> onError)
    {
        var backend = Backend!;
        return new GeoWatch(watch =>
        {
            void Position(GeoPosition p)
            {
                if (!watch.IsStopped)
                {
                    onPosition(p);
                }
            }

            void Error(Exception e)
            {
                if (!watch.IsStopped)
                {
                    onError(e);
                }
            }

            return backend.Start(options, Position, Error);
        });
    }
}
