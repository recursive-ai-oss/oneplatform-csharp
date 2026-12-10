using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace OnePlatform.Cocoa;

/// <summary>
/// Camera, microphone, notification and location authorization on macOS and iOS: <c>AVCaptureDevice</c> (AVFoundation),
/// <c>UNUserNotificationCenter</c> (UserNotifications) and <c>CLLocationManager</c> (CoreLocation), through the Objective-C runtime. The
/// completion handlers are blocks whose context names the waiting task.
/// </summary>
internal static class ApplePermissions
{
    private const string AvFoundation = "/System/Library/Frameworks/AVFoundation.framework/AVFoundation";
    private const string UserNotifications = "/System/Library/Frameworks/UserNotifications.framework/UserNotifications";
    private const string CoreLocation = "/System/Library/Frameworks/CoreLocation.framework/CoreLocation";

    private static readonly ConcurrentDictionary<nint, TaskCompletionSource<PermissionStatus>> Waiting = new();
    private static long s_next;
    private static nint s_locationManager;

    /// <summary>Reads or asks. <paramref name="onMain"/> runs a piece of work on the thread UIKit or AppKit wants it on (CoreLocation needs a run loop).</summary>
    public static Task<PermissionStatus> Run(PermissionKind kind, bool request, Action<Action> onMain, CancellationToken ct)
    {
        try
        {
            return kind switch
            {
                PermissionKind.Camera => Media("AVMediaTypeVideo", request, ct),
                PermissionKind.Microphone => Media("AVMediaTypeAudio", request, ct),
                PermissionKind.Notifications => Notifications(request, ct),
                _ => Location(request, onMain, ct),
            };
        }
        catch (EntryPointNotFoundException)
        {
            return Task.FromResult(PermissionStatus.Unavailable);
        }
    }

    // AVAuthorizationStatus: 0 not determined, 1 restricted, 2 denied, 3 authorized. UNAuthorizationStatus: 0, 1 denied, 2 authorized, 3 provisional, 4 ephemeral.
    // CLAuthorizationStatus: 0 not determined, 1 restricted, 2 denied, 3 always, 4 when in use.
    private static PermissionStatus FromAv(nint s) => s switch { 3 => PermissionStatus.Granted, 2 => PermissionStatus.Denied, 1 => PermissionStatus.Restricted, _ => PermissionStatus.NotDetermined };

    private static PermissionStatus FromUn(nint s) => s switch { 2 or 3 or 4 => PermissionStatus.Granted, 1 => PermissionStatus.Denied, _ => PermissionStatus.NotDetermined };

    private static PermissionStatus FromCl(nint s) => s switch { 3 or 4 => PermissionStatus.Granted, 2 => PermissionStatus.Denied, 1 => PermissionStatus.Restricted, _ => PermissionStatus.NotDetermined };

    private static unsafe nint Constant(string library, string symbol)
    {
        if (!NativeLibrary.TryLoad(library, out var h) || !NativeLibrary.TryGetExport(h, symbol, out var p))
        {
            return 0;
        }

        return *(nint*)p;
    }

    private static unsafe Task<PermissionStatus> Media(string symbol, bool request, CancellationToken ct)
    {
        var type = Constant(AvFoundation, symbol);
        var cls = ObjC.Class("AVCaptureDevice");
        if (type == 0 || cls == 0)
        {
            return Task.FromResult(PermissionStatus.Unavailable);
        }

        var status = FromAv(Msg.Obj(cls, ObjC.Sel("authorizationStatusForMediaType:"), type));
        if (!request || status != PermissionStatus.NotDetermined)
        {
            return Task.FromResult(status);
        }

        var (id, tcs) = Start();
        var block = ObjC.MakeBlock((nint)(delegate* unmanaged<nint, byte, void>)&MediaDone, id);
        Msg.Void(cls, ObjC.Sel("requestAccessForMediaType:completionHandler:"), type, block);
        return tcs.Task.WaitAsync(ct);
    }

    [UnmanagedCallersOnly]
    private static void MediaDone(nint block, byte granted) =>
        Finish(ObjC.BlockContext(block), granted != 0 ? PermissionStatus.Granted : PermissionStatus.Denied);

    private static unsafe Task<PermissionStatus> Notifications(bool request, CancellationToken ct)
    {
        _ = NativeLibrary.TryLoad(UserNotifications, out _);
        var cls = ObjC.Class("UNUserNotificationCenter");
        var bundle = Msg.Obj(ObjC.Class("NSBundle"), ObjC.Sel("mainBundle"));
        if (cls == 0 || bundle == 0 || Msg.Obj(bundle, ObjC.Sel("bundleIdentifier")) == 0)
        {
            // The notification center needs an app bundle; a bare executable has none.
            return Task.FromResult(PermissionStatus.Unavailable);
        }

        var center = Msg.Obj(cls, ObjC.Sel("currentNotificationCenter"));
        var (id, tcs) = Start();
        var read = ObjC.MakeBlock((nint)(delegate* unmanaged<nint, nint, void>)&SettingsDone, id);
        Msg.Void(center, ObjC.Sel("getNotificationSettingsWithCompletionHandler:"), read);
        return request ? AskNotifications(center, tcs.Task, ct) : tcs.Task.WaitAsync(ct);
    }

    private static async Task<PermissionStatus> AskNotifications(nint center, Task<PermissionStatus> current, CancellationToken ct)
    {
        var status = await current.WaitAsync(ct).ConfigureAwait(false);
        if (status != PermissionStatus.NotDetermined)
        {
            return status;
        }

        var (id, tcs) = Start();
        var block = AuthorizationBlock(id);
        // Alert, badge and sound: UNAuthorizationOptionBadge 1, Sound 2, Alert 4.
        Msg.Void(center, ObjC.Sel("requestAuthorizationWithOptions:completionHandler:"), (nuint)7, block);
        return await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    private static unsafe nint AuthorizationBlock(nint id) => ObjC.MakeBlock((nint)(delegate* unmanaged<nint, byte, nint, void>)&AuthorizationDone, id);

    [UnmanagedCallersOnly]
    private static void SettingsDone(nint block, nint settings) =>
        Finish(ObjC.BlockContext(block), FromUn(Msg.Obj(settings, ObjC.Sel("authorizationStatus"))));

    [UnmanagedCallersOnly]
    private static void AuthorizationDone(nint block, byte granted, nint error) =>
        Finish(ObjC.BlockContext(block), granted != 0 ? PermissionStatus.Granted : PermissionStatus.Denied);

    private static async Task<PermissionStatus> Location(bool request, Action<Action> onMain, CancellationToken ct)
    {
        _ = NativeLibrary.TryLoad(CoreLocation, out _);
        var cls = ObjC.Class("CLLocationManager");
        if (cls == 0)
        {
            return PermissionStatus.Unavailable;
        }

        var status = FromCl(Msg.Obj(cls, ObjC.Sel("authorizationStatus")));
        if (!request || status != PermissionStatus.NotDetermined)
        {
            return status;
        }

        // The manager must outlive the prompt and be made where a run loop runs. The answer shows in the class's status, which is polled:
        // the delegate callback would need a class of our own for one value.
        onMain(() =>
        {
            if (s_locationManager == 0)
            {
                s_locationManager = Msg.Obj(Msg.Obj(cls, ObjC.Sel("alloc")), ObjC.Sel("init"));
            }

            Msg.Void(s_locationManager, ObjC.Sel("requestWhenInUseAuthorization"));
        });
        while (true)
        {
            await Task.Delay(250, ct).ConfigureAwait(false);
            status = FromCl(Msg.Obj(cls, ObjC.Sel("authorizationStatus")));
            if (status != PermissionStatus.NotDetermined)
            {
                return status;
            }
        }
    }

    private static (nint Id, TaskCompletionSource<PermissionStatus> Tcs) Start()
    {
        var id = (nint)Interlocked.Increment(ref s_next);
        var tcs = new TaskCompletionSource<PermissionStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        Waiting[id] = tcs;
        return (id, tcs);
    }

    private static void Finish(nint id, PermissionStatus status)
    {
        if (Waiting.TryRemove(id, out var tcs))
        {
            tcs.TrySetResult(status);
        }
    }
}
