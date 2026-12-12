using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using OnePlatform.Cocoa;
using OnePlatform.Shell;

namespace OnePlatform;

/// <summary>
/// Push on iOS: <c>registerForRemoteNotifications</c> and the application delegate's token and failure callbacks, with
/// <c>UNUserNotificationCenter</c> for delivery (developer.apple.com, "Registering your app with APNs" and "Pushing background updates to
/// your App"). The delegate callbacks arrive on the main thread, possibly before the app opened a <see cref="PushService"/>, so they are
/// queued until it does and raised on the app thread.
/// </summary>
internal sealed class IosPush : PushBackend
{
    private static readonly TimeSpan RegisterTimeout = TimeSpan.FromSeconds(60);
    private static readonly object Gate = new();
    private static readonly Queue<(char Kind, string A, string B)> Unclaimed = new();
    private static IosPush? s_current;

    private TaskCompletionSource<PushToken>? _registering;
    private string? _lastToken;

    public override PushProvider Provider => PushProvider.Apns;

    public void Start()
    {
        List<(char Kind, string A, string B)> early;
        lock (Gate)
        {
            s_current = this;
            early = [.. Unclaimed];
            Unclaimed.Clear();
        }

        IosMobileShell.EnsureCenterDelegate();
        // Delivered on a later turn of the app thread, so the caller can subscribe right after opening the service.
        foreach (var (kind, a, b) in early)
        {
            IosAppHost.Current?.Post(new IosEvent { Kind = IosEventKind.Work, Work = () => OnEvent(kind, a, b) });
        }
    }

    public override async Task<PushToken> Register(bool requestPermission, CancellationToken cancellation)
    {
        if (requestPermission)
        {
            var status = await ApplePermissions.Run(PermissionKind.Notifications, request: true, IosObjc.OnMainWait, cancellation).ConfigureAwait(false);
            if (status is PermissionStatus.Denied or PermissionStatus.Restricted)
            {
                throw new NotificationPermissionException(status);
            }
        }

        var tcs = new TaskCompletionSource<PushToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        _registering = tcs;
        IosObjc.OnMain(() =>
        {
            var app = IosObjc.Obj(IosObjc.Cls("UIApplication"), IosObjc.Sel("sharedApplication"));
            IosObjc.Void(app, IosObjc.Sel("registerForRemoteNotifications"));
        });
        try
        {
            return await tcs.Task.WaitAsync(RegisterTimeout, cancellation).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new PushException(PushFailure.Temporary, "the system gave no token within a minute (no network, or the push service is busy); try again later", "TIMEOUT");
        }
        finally
        {
            if (ReferenceEquals(_registering, tcs))
            {
                _registering = null;
            }
        }
    }

    public override Task Unregister(CancellationToken cancellation)
    {
        IosObjc.OnMain(() =>
        {
            var app = IosObjc.Obj(IosObjc.Cls("UIApplication"), IosObjc.Sel("sharedApplication"));
            IosObjc.Void(app, IosObjc.Sel("unregisterForRemoteNotifications"));
        });
        _lastToken = null;
        return Task.CompletedTask;
    }

    // ---- from the system (main thread) --------------------------------------------------------------------------------------------

    /// <summary><c>application:didRegisterForRemoteNotificationsWithDeviceToken:</c>.</summary>
    internal static unsafe void TokenArrived(nint data)
    {
        if (data == 0)
        {
            return;
        }

        var length = (int)Math.Min(IosObjc.Int(data, IosObjc.Sel("length")), 1024);
        var bytes = IosObjc.Obj(data, IosObjc.Sel("bytes"));
        if (length <= 0 || bytes == 0)
        {
            return;
        }

        FromSystem('t', PushService.Hex(new ReadOnlySpan<byte>((void*)bytes, length)), "");
    }

    /// <summary><c>application:didFailToRegisterForRemoteNotificationsWithError:</c>.</summary>
    internal static void FailureArrived(nint error)
    {
        var code = error == 0 ? 0 : (int)IosObjc.Int(error, IosObjc.Sel("code"));
        var domain = error == 0 ? "" : IosObjc.ToManaged(IosObjc.Obj(error, IosObjc.Sel("domain")));
        var text = error == 0 ? "" : IosObjc.ToManaged(IosObjc.Obj(error, IosObjc.Sel("localizedDescription")));
        FromSystem('e', domain + ":" + code.ToString(System.Globalization.CultureInfo.InvariantCulture), text);
    }

    /// <summary><c>application:didReceiveRemoteNotification:fetchCompletionHandler:</c>: a push with <c>content-available</c>, in front or woken in the background.</summary>
    internal static void SilentArrived(nint userInfo)
    {
        // A push with an alert reaches the app through the notification center (willPresent) while it is in front, so only data-only ones are the app's here.
        if (IsPush(userInfo) && !HasAlert(userInfo) && UserInfoJson(userInfo) is { } json)
        {
            FromSystem('m', json, "");
        }
    }

    /// <summary>
    /// The notification center is about to show a notification while the app is in front. The app decides on its thread whether the
    /// banner shows; <paramref name="handler"/> is the system's completion block and is called once, whatever happens.
    /// </summary>
    internal static void Presenting(nint userInfo, nint handler)
    {
        const nint Show = (1 << 4) | (1 << 3); // Banner | List
        var json = IsPush(userInfo) ? UserInfoJson(userInfo) : null;
        if (json is null)
        {
            ObjC.CallBlock(handler, Show);
            return;
        }

        if (IosAppHost.Current is not { } host)
        {
            FromSystem('m', json, "");
            ObjC.CallBlock(handler, Show);
            return;
        }

        // The completion block is called later, on the app thread, so it has to outlive this callback.
        handler = ObjC.CopyBlock(handler);
        host.Post(new IosEvent
        {
            Kind = IosEventKind.Work,
            Work = () =>
            {
                nint options = Show;
                IosPush? current;
                lock (Gate)
                {
                    current = s_current;
                    if (current is null && Unclaimed.Count < 32)
                    {
                        Unclaimed.Enqueue(('m', json, ""));
                    }
                }

                try
                {
                    if (current is not null)
                    {
                        if (current.ForegroundChoice is { } choose && PushMapping.FromApns(json) is { IsSilent: false } message && !choose(message))
                        {
                            options = 0;
                        }

                        current.OnEvent('m', json, "");
                    }
                }
                catch (Exception e)
                {
                    Console.Error.WriteLine("oneplatform: the foreground choice failed: " + e.Message);
                }
                finally
                {
                    ObjC.CallBlock(handler, options);
                    ObjC.ReleaseBlock(handler);
                }
            },
        });
    }

    /// <summary>The user chose a notification.</summary>
    internal static void Chosen(nint userInfo)
    {
        if (IsPush(userInfo) && UserInfoJson(userInfo) is { } json)
        {
            FromSystem('o', json, "");
        }
    }

    // A local notification of ours carries only "a:" keys; every push has the aps dictionary.
    internal static bool IsPush(nint userInfo) => userInfo != 0 && IosObjc.Obj(userInfo, IosObjc.Sel("objectForKey:"), IosObjc.NSString("aps")) != 0;

    private static bool HasAlert(nint userInfo)
    {
        var aps = IosObjc.Obj(userInfo, IosObjc.Sel("objectForKey:"), IosObjc.NSString("aps"));
        return aps != 0 && IosObjc.Obj(aps, IosObjc.Sel("objectForKey:"), IosObjc.NSString("alert")) != 0;
    }

    private static string? UserInfoJson(nint userInfo)
    {
        var json = IosObjc.Cls("NSJSONSerialization");
        if (!IosObjc.Flag(json, IosObjc.Sel("isValidJSONObject:"), userInfo))
        {
            return null;
        }

        var data = IosObjc.Obj(json, IosObjc.Sel("dataWithJSONObject:options:error:"), userInfo, (nuint)0, (nint)0);
        if (data == 0)
        {
            return null;
        }

        var text = IosObjc.Obj(IosObjc.Alloc(IosObjc.Cls("NSString")), IosObjc.Sel("initWithData:encoding:"), data, (nuint)4);
        if (text == 0)
        {
            return null;
        }

        var s = IosObjc.ToManaged(text);
        IosObjc.objc_release(text);
        return s;
    }

    private static void FromSystem(char kind, string a, string b)
    {
        void Deliver()
        {
            IosPush? current;
            lock (Gate)
            {
                current = s_current;
                if (current is null && Unclaimed.Count < 32)
                {
                    Unclaimed.Enqueue((kind, a, b));
                }
            }

            current?.OnEvent(kind, a, b);
        }

        if (IosAppHost.Current is { } host)
        {
            host.Post(new IosEvent { Kind = IosEventKind.Work, Work = Deliver });
        }
        else
        {
            lock (Gate)
            {
                if (Unclaimed.Count < 32)
                {
                    Unclaimed.Enqueue((kind, a, b));
                }
            }
        }
    }

    // ---- on the app thread ---------------------------------------------------------------------------------------------------------

    private void OnEvent(char kind, string a, string b)
    {
        switch (kind)
        {
            case 't':
                {
                    var token = new PushToken(a, PushProvider.Apns);
                    var changed = _lastToken != a;
                    _lastToken = a;
                    _registering?.TrySetResult(token);
                    if (changed)
                    {
                        RaiseToken(token);
                    }

                    break;
                }

            case 'e':
                _registering?.TrySetException(FromError(a, b));
                break;
            case 'm' or 'o':
                if (PushMapping.FromApns(a) is { } message)
                {
                    if (kind == 'm')
                    {
                        RaiseReceived(message);
                    }
                    else
                    {
                        RaiseOpened(message);
                    }
                }
                else
                {
                    Console.Error.WriteLine("oneplatform: a push message was dropped: it is not a message the app can read");
                }

                break;
        }
    }

    /// <summary>Maps the system's registration error: 3000 is a missing <c>aps-environment</c> entitlement, 3010 a simulator that cannot register.</summary>
    internal static PushException FromError(string code, string text) => code switch
    {
        "NSCocoaErrorDomain:3000" => new PushException(PushFailure.NotAvailable, "the app is signed without the Push Notifications capability: add it in the app's provisioning so the signed entitlements carry aps-environment", code),
        "NSCocoaErrorDomain:3010" => new PushException(PushFailure.NotAvailable, "this simulator cannot register for push; use a device or a simulator on a Mac that supports it", code),
        _ => new PushException(PushFailure.Rejected, "the system could not register for push: " + text, code),
    };

    public override void Dispose()
    {
        lock (Gate)
        {
            if (ReferenceEquals(s_current, this))
            {
                s_current = null;
            }
        }

        base.Dispose();
    }
}
