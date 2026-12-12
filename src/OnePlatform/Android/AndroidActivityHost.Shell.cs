using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace OnePlatform;

// The activity's file picker, document access and notification hooks (opPick, opOpenFd, opList, opNotify in OnePlatformActivity). Their
// answers arrive through two natives that are registered apart, so an activity built before them still starts and says what is missing.
public sealed unsafe partial class AndroidActivityHost
{
    private nint _pickMethod, _openFdMethod, _fileErrorMethod, _listMethod, _forgetGrantMethod, _reopenMethod, _listPersistedMethod, _notifyMethod, _cancelNotificationMethod, _takeNotificationMethod;
    private nint _captureMethod, _deleteMediaMethod, _locationStartMethod, _locationStopMethod, _biometricStatusMethod, _biometricMethod, _biometricCancelMethod;
    private readonly Dictionary<int, Action<string>> _streams = [];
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
        _reopenMethod = _mainJni.GetMethodId(cls, "opReopen", "(Ljava/lang/String;)Ljava/lang/String;");
        _listPersistedMethod = _mainJni.GetMethodId(cls, "opListPersisted", "()Ljava/lang/String;");
        _notifyMethod = _mainJni.GetMethodId(cls, "opNotify", "(Ljava/lang/String;Ljava/lang/String;Ljava/lang/String;Ljava/lang/String;Ljava/lang/String;I)Ljava/lang/String;");
        _cancelNotificationMethod = _mainJni.GetMethodId(cls, "opCancelNotification", "(Ljava/lang/String;)V");
        _takeNotificationMethod = _mainJni.GetMethodId(cls, "opTakeNotification", "()Ljava/lang/String;");
        _captureMethod = _mainJni.GetMethodId(cls, "opCapture", "(IZIZZ)V");
        _deleteMediaMethod = _mainJni.GetMethodId(cls, "opDeleteMedia", "(Ljava/lang/String;)V");
        _locationStartMethod = _mainJni.GetMethodId(cls, "opLocationStart", "(IZ)V");
        _locationStopMethod = _mainJni.GetMethodId(cls, "opLocationStop", "(I)V");
        _biometricStatusMethod = _mainJni.GetMethodId(cls, "opBiometricStatus", "(Z)Ljava/lang/String;");
        _biometricMethod = _mainJni.GetMethodId(cls, "opBiometric", "(ILjava/lang/String;Ljava/lang/String;Ljava/lang/String;Z)V");
        _biometricCancelMethod = _mainJni.GetMethodId(cls, "opBiometricCancel", "(I)V");
        BindPickerHooks(cls);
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

    /// <summary>Whether the activity has the camera capture hooks.</summary>
    internal bool HasCapture => HasActivityHooks && _captureMethod != 0 && _deleteMediaMethod != 0;

    /// <summary>Whether the activity has the location hooks.</summary>
    internal bool HasLocation => HasActivityHooks && _locationStartMethod != 0 && _locationStopMethod != 0;

    /// <summary>Whether the activity has the biometric hooks.</summary>
    internal bool HasBiometrics => HasActivityHooks && _biometricStatusMethod != 0 && _biometricMethod != 0 && _biometricCancelMethod != 0;

    private int NewRequest() => (++_nextPickRequest & 0x3FFF) + 0x100;

    /// <summary>Starts a one-answer activity operation: <paramref name="start"/> gets the request number and the answer text comes back as the task's result. App thread.</summary>
    internal Task<string> Begin(Action<AndroidJni, int> start, out int request)
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var id = request = NewRequest();
        _pickRequests[id] = tcs;
        var failed = Java(jni =>
        {
            start(jni, id);
            return false;
        }, true);
        if (failed)
        {
            _pickRequests.Remove(id);
            tcs.TrySetResult(Refused);
        }

        return tcs.Task;
    }

    /// <summary>Starts a stream of answers: each one calls <paramref name="handler"/> on the app thread until <see cref="EndStream"/>. App thread.</summary>
    internal int BeginStream(Action<AndroidJni, int> start, Action<string> handler)
    {
        var id = NewRequest();
        _streams[id] = handler;
        if (Java(jni =>
        {
            start(jni, id);
            return false;
        }, true))
        {
            _streams.Remove(id);
            handler(Refused);
        }

        return id;
    }

    /// <summary>Stops delivering a stream's answers. App thread.</summary>
    internal void EndStream(int request) => _streams.Remove(request);

    /// <summary>Takes a photo or video; the reply is a picker record, empty, or <c>!reason</c>. App thread.</summary>
    internal Task<string> Capture(bool video, int maxSeconds, bool front, bool keep) =>
        Begin((jni, id) => jni.CallVoid(_activity->Clazz, _captureMethod, id, video ? 1 : 0, maxSeconds, front ? 1 : 0, keep ? 1 : 0), out _);

    /// <summary>Deletes an item the camera capture made. Any thread.</summary>
    internal void DeleteMedia(string uri) =>
        Java(jni =>
        {
            var u = jni.NewString(uri);
            try
            {
                jni.CallVoid(_activity->Clazz, _deleteMediaMethod, u);
            }
            finally
            {
                jni.DeleteLocal(u);
            }

            return 0;
        }, 0);

    /// <summary>Starts location updates; each reply is a position record or <c>!reason</c>. Returns the stream number. App thread.</summary>
    internal int StartLocation(bool high, Action<string> handler) =>
        BeginStream((jni, id) => jni.CallVoid(_activity->Clazz, _locationStartMethod, id, high ? 1 : 0), handler);

    /// <summary>Ends location updates. App thread.</summary>
    internal void StopLocation(int stream)
    {
        EndStream(stream);
        Java(jni =>
        {
            jni.CallVoid(_activity->Clazz, _locationStopMethod, stream);
            return 0;
        }, 0);
    }

    /// <summary>Whether the biometric prompt could show: success, notenrolled, notavailable or lockedout. Any thread.</summary>
    internal string BiometricStatus(bool credential) => Java(jni => CallString(jni, _biometricStatusMethod, credential ? 1 : 0), Refused);

    /// <summary>Shows the biometric prompt. App thread.</summary>
    internal Task<string> Biometric(string title, string reason, string cancel, bool credential, out int request) =>
        Begin((jni, id) =>
        {
            nint t = jni.NewString(title), r = jni.NewString(reason), c = jni.NewString(cancel);
            try
            {
                jni.CallVoid(_activity->Clazz, _biometricMethod, id, t, r, c, credential ? 1 : 0);
            }
            finally
            {
                jni.DeleteLocal(c);
                jni.DeleteLocal(r);
                jni.DeleteLocal(t);
            }
        }, out request);

    /// <summary>Dismisses the biometric prompt of a request; the prompt then answers cancelled. App thread.</summary>
    internal void CancelBiometric(int request)
    {
        Java(jni =>
        {
            jni.CallVoid(_activity->Clazz, _biometricCancelMethod, request);
            return 0;
        }, 0);
    }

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
            if (host._streams.TryGetValue(request, out var stream))
            {
                stream(reply);
                return;
            }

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

    /// <summary>Whether the activity can reopen saved addresses.</summary>
    internal bool HasReopen => HasFiles && _reopenMethod != 0 && _listPersistedMethod != 0;

    /// <summary>Reopens a saved address: a record, or <c>!revoked</c>, <c>!gone</c>, <c>!invalid</c> with an optional reason. Any thread.</summary>
    internal string Reopen(string uri) =>
        Java(jni =>
        {
            var u = jni.NewString(uri);
            try
            {
                return CallString(jni, _reopenMethod, u);
            }
            finally
            {
                jni.DeleteLocal(u);
            }
        }, Refused);

    /// <summary>Every persisted grant as records. Any thread.</summary>
    internal string ListPersisted() => Java(jni => CallString(jni, _listPersistedMethod), Refused);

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
