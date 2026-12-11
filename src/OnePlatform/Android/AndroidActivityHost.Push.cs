using System.Runtime.InteropServices;

namespace OnePlatform;

// Push registration and messages through the activity's receiver (opPushRegister and friends in OnePlatformActivity). The answers arrive
// through two natives that are registered apart, so an activity built before them still starts and PushService says what is missing.
public sealed unsafe partial class AndroidActivityHost
{
    private nint _pushRegisterMethod, _pushUnregisterMethod, _takePushMethod;
    private readonly Queue<(char Kind, string A, string B)> _unclaimedPush = new();
    private Action<char, string, string>? _pushHandler;

    private void BindPushHooks(nint cls)
    {
        if (!_mainJni.RegisterNatives(cls,
            [
                ("nativePushToken", "(Ljava/lang/String;Ljava/lang/String;)V", (nint)(delegate* unmanaged<nint, nint, nint, nint, void>)&NativePushToken),
                ("nativePush", "(Ljava/lang/String;I)V", (nint)(delegate* unmanaged<nint, nint, nint, int, void>)&NativePush),
            ]))
        {
            return;
        }

        _pushRegisterMethod = _mainJni.GetMethodId(cls, "opPushRegister", "(Ljava/lang/String;)Ljava/lang/String;");
        _pushUnregisterMethod = _mainJni.GetMethodId(cls, "opPushUnregister", "()Ljava/lang/String;");
        _takePushMethod = _mainJni.GetMethodId(cls, "opTakePush", "()Ljava/lang/String;");
        if (_takePushMethod != 0)
        {
            // Records kept while the library was not loaded (a message that started the process, a notification that started the app).
            foreach (var record in CallString(_mainJni, _takePushMethod).Split('\u001e', StringSplitOptions.RemoveEmptyEntries))
            {
                var fields = record.Split('\u001f', 3);
                if (fields.Length >= 2 && fields[0].Length == 1 && _unclaimedPush.Count < 64)
                {
                    _unclaimedPush.Enqueue((fields[0][0], fields[1], fields.Length > 2 ? fields[2] : ""));
                }
            }
        }
    }

    /// <summary>Whether the activity has the push hooks.</summary>
    internal bool HasPush => HasActivityHooks && _pushRegisterMethod != 0 && _pushUnregisterMethod != 0;

    /// <summary>Asks Google Play services to register; returns an empty string once asked, or <c>!</c> and a reason. App thread.</summary>
    internal string PushRegister(string sender) =>
        Java(jni =>
        {
            var s = jni.NewString(sender);
            try
            {
                return CallString(jni, _pushRegisterMethod, s);
            }
            finally
            {
                jni.DeleteLocal(s);
            }
        }, Refused);

    /// <summary>Asks Google Play services to drop the registration; an empty string once asked, or <c>!</c> and a reason. App thread.</summary>
    internal string PushUnregister() => Java(jni => CallString(jni, _pushUnregisterMethod), Refused);

    /// <summary>
    /// The handler for registration answers (kind <c>t</c>: token, error) and messages (<c>m</c> received, <c>o</c> opened: JSON, unused).
    /// Set on the app thread; events that arrived while nobody listened are delivered at once.
    /// </summary>
    internal void SetPushHandler(Action<char, string, string>? handler)
    {
        _pushHandler = handler;
        while (handler is not null && _unclaimedPush.TryDequeue(out var e))
        {
            var (kind, a, b) = e;
            RunOnAppThread(() => handler(kind, a, b));
        }
    }

    private void PushArrived(char kind, string a, string b)
    {
        if (_pushHandler is { } handler)
        {
            handler(kind, a, b);
        }
        else if (_unclaimedPush.Count < 64)
        {
            _unclaimedPush.Enqueue((kind, a, b));
        }
    }

    [UnmanagedCallersOnly]
    private static void NativePushToken(nint env, nint cls, nint token, nint error)
    {
        var host = Host;
        bool longToken = false, longError = false;
        var t = host?.ReadCallerString(env, token, 8192, out longToken);
        var e = host?.ReadCallerString(env, error, 4096, out longError);
        if (host is null || t is null || e is null || longToken || longError)
        {
            return;
        }

        host.RunOnAppThread(() => host.PushArrived('t', t, e));
    }

    [UnmanagedCallersOnly]
    private static void NativePush(nint env, nint cls, nint json, int opened)
    {
        var host = Host;
        var tooLong = false;
        var s = host?.ReadCallerString(env, json, PushMessageLimit, out tooLong);
        if (host is null || string.IsNullOrEmpty(s) || tooLong)
        {
            return;
        }

        host.RunOnAppThread(() => host.PushArrived(opened != 0 ? 'o' : 'm', s, ""));
    }

    private const int PushMessageLimit = 128 * 1024;
}
