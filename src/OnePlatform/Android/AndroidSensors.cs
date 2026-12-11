using System.Threading;
using System.Threading.Tasks;
using OnePlatform.Shell;

namespace OnePlatform;

/// <summary>
/// Position on Android through <c>LocationManager</c> (the framework class, no Google services): updates from the GPS and, unless high
/// accuracy is asked for, the network provider. The permission prompt is the system's, shown through the activity's permission request.
/// </summary>
internal sealed class AndroidGeolocation : GeolocationBackend
{
    private readonly AndroidActivityHost _host;

    public AndroidGeolocation(AndroidActivityHost host) => _host = host;

    public override IDisposable Start(GeolocationOptions options, Action<GeoPosition> position, Action<Exception> error)
    {
        var run = new Run();
        _host.RunOnAppThread(() => _ = Begin(run, options.EnableHighAccuracy, position, error));
        return run;
    }

    private sealed class Run : IDisposable
    {
        public volatile bool Stopped;
        public int Stream = -1;
        public AndroidActivityHost? Host;

        public void Dispose()
        {
            Stopped = true;
            Host?.RunOnAppThread(() =>
            {
                if (Stream >= 0)
                {
                    Host.StopLocation(Stream);
                    Stream = -1;
                }
            });
        }
    }

    private async Task Begin(Run run, bool high, Action<GeoPosition> position, Action<Exception> error)
    {
        try
        {
            if (!_host.HasLocation)
            {
                throw new ShellUnavailableException("Geolocation", "the package's activity class with the location hooks (build/android/OnePlatformActivity.dex of this version)");
            }

            var status = _host.PermissionState(PermissionKind.Location);
            if (status == PermissionStatus.NotDetermined)
            {
                status = await _host.RequestPermission(PermissionKind.Location).ConfigureAwait(false);
            }

            if (status != PermissionStatus.Granted)
            {
                throw new PermissionDeniedException(PermissionKind.Location, status);
            }

            // The answer to the prompt arrives on another thread; the stream table belongs to the app thread.
            _host.RunOnAppThread(() => Launch(run, high, position, error));
        }
        catch (Exception e) when (e is ShellUnavailableException or MobileCapabilityException)
        {
            error(e);
        }
    }

    private void Launch(Run run, bool high, Action<GeoPosition> position, Action<Exception> error)
    {
        if (run.Stopped)
        {
            return;
        }

        run.Host = _host;
        run.Stream = _host.StartLocation(high, text =>
        {
            if (run.Stopped)
            {
                return;
            }

            if (text == "!denied")
            {
                End(run, error, new PermissionDeniedException(PermissionKind.Location, PermissionStatus.Denied));
            }
            else if (text.StartsWith('!'))
            {
                End(run, error, new ShellUnavailableException("Geolocation", text[1..]));
            }
            else if (GeoPosition.TryParse(text, out var p))
            {
                position(p);
            }
        });
    }

    private static void End(Run run, Action<Exception> error, Exception e)
    {
        run.Dispose();
        error(e);
    }
}

/// <summary>The biometric prompt on Android: <c>android.hardware.biometrics.BiometricPrompt</c>, API 28 and later.</summary>
internal sealed class AndroidUserPresence : UserPresenceBackend
{
    private readonly AndroidActivityHost _host;

    public AndroidUserPresence(AndroidActivityHost host) => _host = host;

    internal static UserPresenceResult Map(string text) => text switch
    {
        "success" => UserPresenceResult.Success,
        "cancelled" => UserPresenceResult.Cancelled,
        "notenrolled" => UserPresenceResult.NotEnrolled,
        "lockedout" => UserPresenceResult.LockedOut,
        _ => UserPresenceResult.NotAvailable,
    };

    public override UserPresenceResult Check(UserPresenceOptions options) =>
        _host.HasBiometrics ? Map(_host.BiometricStatus(options.AllowDeviceCredential)) : UserPresenceResult.NotAvailable;

    public override async Task<UserPresenceResult> Confirm(string reason, UserPresenceOptions options, CancellationToken cancellation)
    {
        if (!_host.HasBiometrics)
        {
            return UserPresenceResult.NotAvailable;
        }

        cancellation.ThrowIfCancellationRequested();
        var pending = _host.Biometric(options.Title ?? reason, reason, options.CancelLabel ?? "Cancel", options.AllowDeviceCredential, out var request);
        using var registration = cancellation.Register(() => _host.RunOnAppThread(() => _host.CancelBiometric(request)));
        return Map(await pending.ConfigureAwait(false));
    }
}
