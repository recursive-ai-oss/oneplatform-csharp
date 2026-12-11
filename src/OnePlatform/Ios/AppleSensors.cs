using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using OnePlatform.Shell;

namespace OnePlatform;

/// <summary>
/// Position on iOS and macOS through <c>CLLocationManager</c> (developer.apple.com, Core Location): when-in-use authorization, then
/// continuous updates. The manager belongs to the main thread, which is where its delegate calls arrive; the callbacks of the watch run there.
/// </summary>
internal sealed class AppleGeolocation : GeolocationBackend
{
    private const string CoreLocation = "/System/Library/Frameworks/CoreLocation.framework/CoreLocation";
    private static nint s_delegateClass;
    private static readonly ConcurrentDictionary<nint, Run> Runs = new();

    [StructLayout(LayoutKind.Sequential)]
    private struct Coordinate
    {
        public double Latitude;
        public double Longitude;
    }

    private sealed class Run : IDisposable
    {
        public nint Manager;
        public nint Delegate;
        public required Action<GeoPosition> Position;
        public required Action<Exception> Error;
        public bool Started;
        public bool Stopped;

        public void Dispose() =>
            IosObjc.OnMain(() =>
            {
                if (Stopped)
                {
                    return;
                }

                Stopped = true;
                if (Manager != 0)
                {
                    IosObjc.Void(Manager, IosObjc.Sel("stopUpdatingLocation"));
                    IosObjc.Void(Manager, IosObjc.Sel("setDelegate:"), (nint)0);
                    IosObjc.objc_release(Manager);
                }

                Runs.TryRemove(Delegate, out _);
                if (Delegate != 0)
                {
                    IosObjc.objc_release(Delegate);
                }
            });
    }

    public override unsafe IDisposable Start(GeolocationOptions options, Action<GeoPosition> position, Action<Exception> error)
    {
        _ = NativeLibrary.TryLoad(CoreLocation, out _);
        var cls = IosObjc.Cls("CLLocationManager");
        if (cls == 0)
        {
            error(new ShellUnavailableException("Geolocation", "the CoreLocation framework"));
            return EmptyDisposable.Instance;
        }

        lock (Runs)
        {
            if (s_delegateClass == 0)
            {
                s_delegateClass = IosObjc.DefineClass("OnePlatformLocationDelegate", "NSObject", ["CLLocationManagerDelegate"],
                    [
                        new("locationManager:didUpdateLocations:", (nint)(delegate* unmanaged<nint, nint, nint, nint, void>)&DidUpdate, "v@:@@"),
                        new("locationManager:didFailWithError:", (nint)(delegate* unmanaged<nint, nint, nint, nint, void>)&DidFail, "v@:@@"),
                        new("locationManagerDidChangeAuthorization:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&DidChangeAuthorization, "v@:@"),
                    ]);
            }
        }

        var run = new Run { Position = position, Error = error };
        var high = options.EnableHighAccuracy;
        IosObjc.OnMain(() =>
        {
            if (!IosObjc.Flag(cls, IosObjc.Sel("locationServicesEnabled")))
            {
                error(new ShellUnavailableException("Geolocation", "location services are turned off in the system settings"));
                return;
            }

            run.Delegate = IosObjc.Obj(IosObjc.Alloc(s_delegateClass), IosObjc.Sel("init"));
            Runs[run.Delegate] = run;
            run.Manager = IosObjc.Obj(IosObjc.Alloc(cls), IosObjc.Sel("init"));
            // kCLLocationAccuracyBest is -1; a hundred metres is plenty for "where am I" and saves the radio.
            IosObjc.Void(run.Manager, IosObjc.Sel("setDesiredAccuracy:"), high ? -1.0 : 100.0);
            IosObjc.Void(run.Manager, IosObjc.Sel("setDelegate:"), run.Delegate);
            Authorize(run);
        });
        return run;
    }

    // Starts the updates when the app may use location, asks when it has not been asked, and reports a refusal.
    private static void Authorize(Run run)
    {
        if (run.Stopped)
        {
            return;
        }

        var status = (int)IosObjc.Int(run.Manager, IosObjc.Sel("authorizationStatus"));
        switch (status)
        {
            case 0:
                // The delegate hears the answer through locationManagerDidChangeAuthorization.
                IosObjc.Void(run.Manager, IosObjc.Sel("requestWhenInUseAuthorization"));
                break;
            case 1:
                Fail(run, new PermissionDeniedException(PermissionKind.Location, PermissionStatus.Restricted));
                break;
            case 2:
                Fail(run, new PermissionDeniedException(PermissionKind.Location, PermissionStatus.Denied));
                break;
            default:
                if (!run.Started)
                {
                    run.Started = true;
                    IosObjc.Void(run.Manager, IosObjc.Sel("startUpdatingLocation"));
                }

                break;
        }
    }

    private static void Fail(Run run, Exception e)
    {
        var error = run.Error;
        run.Dispose();
        error(e);
    }

    [UnmanagedCallersOnly]
    private static void DidChangeAuthorization(nint self, nint sel, nint manager)
    {
        if (Runs.TryGetValue(self, out var run))
        {
            Authorize(run);
        }
    }

    [UnmanagedCallersOnly]
    private static void DidFail(nint self, nint sel, nint manager, nint error)
    {
        if (!Runs.TryGetValue(self, out var run))
        {
            return;
        }

        // kCLErrorLocationUnknown (0) means "no fix yet, still trying"; denied (1) ends it.
        switch ((int)IosObjc.Int(error, IosObjc.Sel("code")))
        {
            case 0:
                break;
            case 1:
                Fail(run, new PermissionDeniedException(PermissionKind.Location, PermissionStatus.Denied));
                break;
            default:
                Fail(run, new GeolocationException(GeolocationError.PositionUnavailable, "The system could not work out a position: " + IosObjc.ToManaged(IosObjc.Obj(error, IosObjc.Sel("localizedDescription")))));
                break;
        }
    }

    [UnmanagedCallersOnly]
    private static void DidUpdate(nint self, nint sel, nint manager, nint locations)
    {
        if (!Runs.TryGetValue(self, out var run) || run.Stopped)
        {
            return;
        }

        foreach (var location in IosObjc.Items(locations))
        {
            var c = IosObjc.Ret<Coordinate>(location, IosObjc.Sel("coordinate"));
            var accuracy = IosObjc.Dbl(location, IosObjc.Sel("horizontalAccuracy"));
            if (accuracy < 0 || !double.IsFinite(c.Latitude) || !double.IsFinite(c.Longitude) || c.Latitude is < -90 or > 90 || c.Longitude is < -180 or > 180)
            {
                // A negative accuracy is Core Location's "this coordinate is not valid".
                continue;
            }

            var vertical = IosObjc.Dbl(location, IosObjc.Sel("verticalAccuracy"));
            var course = IosObjc.Dbl(location, IosObjc.Sel("course"));
            var speed = IosObjc.Dbl(location, IosObjc.Sel("speed"));
            var seconds = IosObjc.Dbl(IosObjc.Obj(location, IosObjc.Sel("timestamp")), IosObjc.Sel("timeIntervalSince1970"));
            var when = double.IsFinite(seconds) && seconds is > 0 and < 1e12 ? DateTimeOffset.FromUnixTimeMilliseconds((long)(seconds * 1000)) : DateTimeOffset.UtcNow;
            run.Position(new GeoPosition(
                c.Latitude,
                c.Longitude,
                accuracy,
                vertical >= 0 ? IosObjc.Dbl(location, IosObjc.Sel("altitude")) : null,
                vertical >= 0 ? vertical : null,
                course is >= 0 and <= 360 ? course : null,
                speed >= 0 ? speed : null,
                when));
        }
    }
}

/// <summary>"Confirm it's you" on iOS and macOS through <c>LAContext</c> (LocalAuthentication): the biometric policy, or the device-owner policy when a passcode is allowed.</summary>
internal sealed class AppleUserPresence : UserPresenceBackend
{
    private const string LocalAuthentication = "/System/Library/Frameworks/LocalAuthentication.framework/LocalAuthentication";

    // LAPolicyDeviceOwnerAuthenticationWithBiometrics and LAPolicyDeviceOwnerAuthentication.
    private static nint Policy(UserPresenceOptions o) => o.AllowDeviceCredential ? 2 : 1;

    /// <summary>Maps an <c>LAError</c> code (LocalAuthentication, "LAError.Code") to a result.</summary>
    internal static UserPresenceResult Map(int code) => code switch
    {
        -7 or -5 => UserPresenceResult.NotEnrolled,
        -8 => UserPresenceResult.LockedOut,
        -1 or -2 or -3 or -4 or -9 => UserPresenceResult.Cancelled,
        _ => UserPresenceResult.NotAvailable,
    };

    private static nint NewContext()
    {
        _ = NativeLibrary.TryLoad(LocalAuthentication, out _);
        var cls = IosObjc.Cls("LAContext");
        return cls == 0 ? 0 : IosObjc.Obj(IosObjc.Alloc(cls), IosObjc.Sel("init"));
    }

    public override unsafe UserPresenceResult Check(UserPresenceOptions options)
    {
        var context = NewContext();
        if (context == 0)
        {
            return UserPresenceResult.NotAvailable;
        }

        try
        {
            nint error = 0;
            if (IosObjc.Flag(context, IosObjc.Sel("canEvaluatePolicy:error:"), Policy(options), (nint)(&error)))
            {
                return UserPresenceResult.Success;
            }

            return error == 0 ? UserPresenceResult.NotAvailable : Map((int)IosObjc.Int(error, IosObjc.Sel("code")));
        }
        finally
        {
            IosObjc.objc_release(context);
        }
    }

    public override Task<UserPresenceResult> Confirm(string reason, UserPresenceOptions options, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var context = NewContext();
        if (context == 0)
        {
            return Task.FromResult(UserPresenceResult.NotAvailable);
        }

        var tcs = new TaskCompletionSource<UserPresenceResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (options.CancelLabel is { } label)
        {
            IosObjc.Void(context, IosObjc.Sel("setLocalizedCancelTitle:"), IosObjc.NSString(label));
        }

        if (!options.AllowDeviceCredential)
        {
            // An empty fallback title hides the "Enter Password" button, so only the biometric is offered.
            IosObjc.Void(context, IosObjc.Sel("setLocalizedFallbackTitle:"), IosObjc.NSString(""));
        }

        var gate = new object();
        var done = false;
        var reply = IosMobileShell.Block2((success, error) =>
        {
            lock (gate)
            {
                done = true;
            }

            tcs.TrySetResult((success & 0xFF) != 0 ? UserPresenceResult.Success : error == 0 ? UserPresenceResult.NotAvailable : Map((int)IosObjc.Int(error, IosObjc.Sel("code"))));
            IosObjc.objc_release(context);
        });
        IosObjc.Void(context, IosObjc.Sel("evaluatePolicy:localizedReason:reply:"), Policy(options), IosObjc.NSString(reason), reply);
        // Cancelling dismisses the prompt, which then answers with the app-cancel error; never after the reply released the context.
        var registration = cancellation.Register(() =>
        {
            lock (gate)
            {
                if (!done)
                {
                    IosObjc.Void(context, IosObjc.Sel("invalidate"));
                }
            }
        });
        tcs.Task.ContinueWith(_ => registration.Dispose(), TaskScheduler.Default);
        return tcs.Task;
    }
}
