using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace OnePlatform;

// The activity's file picker, document access and notification hooks (opPick, opOpenFd, opList, opNotify in OnePlatformActivity). Their
// answers arrive through two natives that are registered apart, so an activity built before them still starts and says what is missing.
public sealed unsafe partial class AndroidActivityHost
{
    private nint _pickMethod, _openFdMethod, _fileErrorMethod, _listMethod, _forgetGrantMethod, _notifyMethod, _cancelNotificationMethod, _takeNotificationMethod;
    private readonly Dictionary<int, TaskCompletionSource<string>> _pickRequests = [];
    private int _nextPickRequest;
    private readonly Queue<(string Id, string Action)> _unclaimedActions = new();
    private Action<string, string>? _notificationAction;

    private void BindShellHooks(nint cls)
    {
        if (!_mainJni.RegisterNatives(cls,
            [
                ("nativePicked", "(ILjava/lang/String;)V", (nint)(delegate* unmanaged<nint, nint, int, nint, void>)&NativePicked),
                ("nativeNotification", "(Ljava/lang/String;Ljava/lang/String;)V", (nint)(delegate* unmanaged<nint, nint, nint, nint, void>)&NativeNotification),
            ]))
        {
            return;
        }

        _pickMethod = _mainJni.GetMethodId(cls, "opPick", "(IILjava/lang/String;ZLjava/lang/String;Ljava/lang/String;Z)V");
        _openFdMethod = _mainJni.GetMethodId(cls, "opOpenFd", "(Ljava/lang/String;Ljava/lang/String;)I");
        _fileErrorMethod = _mainJni.GetMethodId(cls, "opFileError", "()Ljava/lang/String;");
        _listMethod = _mainJni.GetMethodId(cls, "opList", "(Ljava/lang/String;)Ljava/lang/String;");
        _forgetGrantMethod = _mainJni.GetMethodId(cls, "opForgetGrant", "(Ljava/lang/String;)V");
        _notifyMethod = _mainJni.GetMethodId(cls, "opNotify", "(Ljava/lang/String;Ljava/lang/String;Ljava/lang/String;Ljava/lang/String;Ljava/lang/String;I)Ljava/lang/String;");
        _cancelNotificationMethod = _mainJni.GetMethodId(cls, "opCancelNotification", "(Ljava/lang/String;)V");
        _takeNotificationMethod = _mainJni.GetMethodId(cls, "opTakeNotification", "()Ljava/lang/String;");
        var take = _takeNotificationMethod;
        if (take != 0)
        {
            // A notification that started the app arrived before the callbacks were bound; keep it for the first MobileShell.
            var text = CallString(_mainJni, take);
            var at = text.IndexOf('\u001f');
            if (at > 0)
            {
                _unclaimedActions.Enqueue((text[..at], text[(at + 1)..]));
            }
        }
    }

    /// <summary>Whether the activity has the picker hooks.</summary>
    internal bool HasFiles => HasActivityHooks && _pickMethod != 0 && _openFdMethod != 0 && _listMethod != 0;

    /// <summary>Whether the activity has the notification hooks.</summary>
    internal bool HasNotifications => HasActivityHooks && _notifyMethod != 0 && _cancelNotificationMethod != 0;

    /// <summary>Starts a picker and completes with its reply text (see <c>opPick</c>). App thread.</summary>
    internal Task<string> Pick(int mode, string types, bool multiple, string name, string initial, bool persist)
    {
        if (!HasFiles || GameJni is not { } jni)
        {
            throw new MobileCapabilityException("File pickers", "the package's activity class with the picker hooks (build/android/OnePlatformActivity.dex, rebuilt from this version)");
        }

        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = (++_nextPickRequest & 0x3FFF) + 0x100;
        _pickRequests[request] = tcs;
        nint t = jni.NewString(types), n = jni.NewString(name), i = jni.NewString(initial);
        try
        {
            jni.CallVoid(Clazz, _pickMethod, request, mode, t, multiple ? 1 : 0, n, i, persist ? 1 : 0);
        }
        finally
        {
            jni.DeleteLocal(i);
            jni.DeleteLocal(n);
            jni.DeleteLocal(t);
        }

        return tcs.Task;
    }

    /// <summary>Drops a pending picker's wait (the system sheet stays). App thread.</summary>
    internal void AbandonPick(Task<string> task)
    {
        foreach (var (key, value) in _pickRequests)
        {
            if (ReferenceEquals(value.Task, task))
            {
                _pickRequests.Remove(key);
                break;
            }
        }
    }

    [UnmanagedCallersOnly]
    private static void NativePicked(nint env, nint cls, int request, nint text)
    {
        var host = Host;
        var tooLong = false;
        var s = host?.ReadCallerString(env, text, 16 << 20, out tooLong);
        var reply = tooLong || s is null ? "!the picker's answer was unusable" : s;
        host?.RunOnAppThread(() =>
        {
            if (host._pickRequests.Remove(request, out var tcs))
            {
                tcs.TrySetResult(reply);
            }
        });
    }

    /// <summary>Opens a document and returns a file descriptor the caller owns, or a negative number and the reason in <paramref name="error"/>. Any thread.</summary>
    internal int OpenDocument(string uri, string mode, out string error)
    {
        string? why = null;
        var fd = Java(jni =>
        {
            nint u = jni.NewString(uri), m = jni.NewString(mode);
            try
            {
                var r = jni.CallInt(_activity->Clazz, _openFdMethod, u, m);
                if (r < 0)
                {
                    why = CallString(jni, _fileErrorMethod);
                }

                return r;
            }
            finally
            {
                jni.DeleteLocal(m);
                jni.DeleteLocal(u);
            }
        }, -1);
        error = why ?? (fd < 0 ? Refused[1..] : "");
        return fd;
    }

    /// <summary>The entries of a folder as the activity's record text. Any thread.</summary>
    internal string ListDocuments(string uri) =>
        Java(jni =>
        {
            var u = jni.NewString(uri);
            try
            {
                return CallString(jni, _listMethod, u);
            }
            finally
            {
                jni.DeleteLocal(u);
            }
        }, Refused);

    /// <summary>Releases a persisted grant. Any thread.</summary>
    internal void ForgetGrant(string uri) =>
        Java(jni =>
        {
            var u = jni.NewString(uri);
            try
            {
                jni.CallVoid(_activity->Clazz, _forgetGrantMethod, u);
            }
            finally
            {
                jni.DeleteLocal(u);
            }

            return 0;
        }, 0);

    /// <summary>Posts a notification; returns an empty string or <c>!</c> and a reason. App thread.</summary>
    internal string Notify(string id, string title, string body, string defaultAction, string buttons, int priority) =>
        Java(jni =>
        {
            nint i = jni.NewString(id), t = jni.NewString(title), b = jni.NewString(body), d = jni.NewString(defaultAction), bs = jni.NewString(buttons);
            try
            {
                return CallString(jni, _notifyMethod, i, t, b, d, bs, priority);
            }
            finally
            {
                jni.DeleteLocal(bs);
                jni.DeleteLocal(d);
                jni.DeleteLocal(b);
                jni.DeleteLocal(t);
                jni.DeleteLocal(i);
            }
        }, Refused);

    /// <summary>Withdraws a notification. Any thread.</summary>
    internal void CancelNotification(string id) =>
        Java(jni =>
        {
            var i = jni.NewString(id);
            try
            {
                jni.CallVoid(_activity->Clazz, _cancelNotificationMethod, i);
            }
            finally
            {
                jni.DeleteLocal(i);
            }

            return 0;
        }, 0);

    /// <summary>
    /// The handler for notification choices; set it on the app thread. Choices that arrived while nobody listened are delivered at once.
    /// </summary>
    internal void SetNotificationHandler(Action<string, string>? handler)
    {
        _notificationAction = handler;
        // Delivered on a later turn of the app thread, so the caller can subscribe right after opening the service.
        while (handler is not null && _unclaimedActions.TryDequeue(out var a))
        {
            var (id, action) = a;
            RunOnAppThread(() => handler(id, action));
        }
    }

    [UnmanagedCallersOnly]
    private static void NativeNotification(nint env, nint cls, nint id, nint action)
    {
        var host = Host;
        bool longId = false, longAction = false;
        var i = host?.ReadCallerString(env, id, 4096, out longId);
        var a = host?.ReadCallerString(env, action, 4096, out longAction);
        if (host is null || string.IsNullOrEmpty(i) || a is null || longId || longAction)
        {
            return;
        }

        host.RunOnAppThread(() =>
        {
            if (host._notificationAction is { } handler)
            {
                handler(i, a);
            }
            else if (host._unclaimedActions.Count < 32)
            {
                host._unclaimedActions.Enqueue((i, a));
            }
        });
    }
}
