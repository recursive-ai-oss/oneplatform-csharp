using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace OnePlatform;

/// <summary>
/// The program side of an Android native activity. The app's shared library exports <c>ANativeActivity_onCreate</c> and passes the
/// activity here along with the app's <c>Main</c>; the app then runs on its own thread while the activity's callbacks (which arrive
/// on the system's main thread and must return quickly) only queue what they were told. The input queue is read on the app thread.
/// </summary>
/// <remarks>
/// Command-line arguments come from the launch intent's string extra <c>oneplatform.args</c> (for example
/// <c>adb shell am start -n app/android.app.NativeActivity -e oneplatform.args "--headless --frames 3"</c>). Standard output and error go to
/// logcat (tag <c>oneplatform</c>) and to <c>oneplatform-stdout.txt</c> in the app's files folder; the exit code of <c>Main</c> is written to
/// <c>oneplatform-exit.txt</c> there when it returns, which is how a tool waits for a headless run to finish.
/// </remarks>
public sealed unsafe partial class AndroidActivityHost
{
    internal const string ArgsExtra = "oneplatform.args";
    internal const string StdoutFile = "oneplatform-stdout.txt";
    internal const string ExitFile = "oneplatform-exit.txt";

    private readonly ANativeActivity* _activity;
    private readonly nint _vm;
    private readonly Func<string[], int> _main;
    private readonly ConcurrentQueue<Command> _commands = new();
    private readonly object _inputLock = new();
    private readonly Signal _looperReady = new();
    private readonly Signal _firstSurface = new();
    private readonly Signal _surfaceLossAck = new();
    private readonly AndroidJni _mainJni;
    private Thread? _thread;
    private nint _looper;
    private nint _inputQueue;
    private volatile bool _gameFinished;
    private int _mainWakeRead = -1;
    private int _mainWakeWrite = -1;
    private volatile int[]? _gestureRects;
    private nint _openUrlMethod;
    private nint _permissionStateMethod;
    private nint _permissionRequestMethod;
    private readonly Dictionary<int, System.Threading.Tasks.TaskCompletionSource<PermissionStatus>> _permissionRequests = [];
    private int _nextPermissionRequest;
    private readonly Dictionary<int, System.Threading.Tasks.TaskCompletionSource<string>> _spellRequests = [];
    private int _nextSpellRequest;
    private nint _spellMethod;
    private nint _speechMethod;
    private nint _appearanceMethod;
    private nint _shareMethod;
    private nint _secretMethod;
    private nint _showKeyboardMethod;
    private nint _hideKeyboardMethod;
    private nint _clipboardSetMethod;
    private nint _clipboardGetMethod;
    private nint _clipboardSetHtmlMethod;
    private nint _clipboardGetHtmlMethod;
    private nint _clipboardSetImageMethod;
    private nint _clipboardGetImageMethod;
    private nint _systemBarsMethod;
    private nint _keepScreenOnMethod;
    private nint _powerMethod;
    private nint _barStyleMethod;
    private nint _axNotifyMethod;
    private nint _autofillMethod;
    private nint _autofillEndMethod;
    private nint _autofillSupportedMethod;
    private nint _textMenuShowMethod;
    private nint _textMenuHideMethod;
    private TimeSpan _longPress = PlatformInput.DefaultLongPressTimeout;

    private AndroidActivityHost(ANativeActivity* activity, Func<string[], int> main)
    {
        _activity = activity;
        _vm = activity->Vm;
        _main = main;
        _mainJni = AndroidJni.ForMainThread(activity->Vm, activity->Env);
    }

    internal static AndroidActivityHost? Current { get; private set; }

    internal nint Activity => (nint)_activity;

    // The system frees the native activity record, and the global reference to the Java activity in it, once the destroy callback
    // returns; an activity recreated in the same process gets a new record and a new host. The old app thread can still be winding down,
    // so after destroy it sees no activity: calls on a null receiver do nothing.
    private nint Clazz => _destroyed ? 0 : _activity->Clazz;

    /// <summary>The Java <c>NativeActivity</c> object (a global reference owned by the system).</summary>
    internal nint JavaActivity => Clazz;

    /// <summary>The Java VM, for attaching other threads.</summary>
    internal nint JavaVm => _vm;

    internal string FilesDirectory { get; private set; } = "";

    /// <summary>
    /// Call this from the app's exported <c>ANativeActivity_onCreate</c>. It installs the activity callbacks, reads the launch arguments
    /// and starts the app thread, then returns at once.
    /// </summary>
    /// <param name="activity">The <c>ANativeActivity*</c> the system passed to <c>ANativeActivity_onCreate</c>.</param>
    /// <param name="main">The app's entry point: it receives the launch arguments and returns the exit code.</param>
    public static void Start(nint activity, Func<string[], int> main)
    {
        ArgumentNullException.ThrowIfNull(main);
        if (activity == 0)
        {
            throw new ArgumentException("The activity pointer is null.", nameof(activity));
        }

        var native = (ANativeActivity*)activity;
        var host = new AndroidActivityHost(native, main) { FilesDirectory = Utf8(native->InternalDataPath) };
        Current = host;
        var cb = native->Callbacks;
        cb->OnStart = &OnStart;
        cb->OnResume = &OnResume;
        cb->OnPause = &OnPause;
        cb->OnStop = &OnStop;
        cb->OnDestroy = &OnDestroy;
        cb->OnWindowFocusChanged = &OnWindowFocusChanged;
        cb->OnNativeWindowCreated = &OnNativeWindowCreated;
        cb->OnNativeWindowResized = &OnNativeWindowResized;
        cb->OnNativeWindowRedrawNeeded = &OnNativeWindowRedrawNeeded;
        cb->OnNativeWindowDestroyed = &OnNativeWindowDestroyed;
        cb->OnInputQueueCreated = &OnInputQueueCreated;
        cb->OnInputQueueDestroyed = &OnInputQueueDestroyed;
        cb->OnContentRectChanged = &OnContentRectChanged;
        cb->OnConfigurationChanged = &OnConfigurationChanged;
        cb->OnLowMemory = &OnLowMemory;

        host.RefreshDensity();
        host.WatchMainThreadWake();
        host.BindActivityHooks();
        var args = host._mainJni.GetIntentStringExtra(native->Clazz, ArgsExtra) ?? "";
        host._thread = new Thread(() => host.GameThread(args), 16 * 1024 * 1024) { Name = "oneplatform-game" };
        host._thread.Start();
    }

    // ---- app thread ----

    private void GameThread(string argLine)
    {
        _looper = AndroidNative.ALooper_prepare(AndroidNative.LooperPrepareAllowNonCallbacks);
        // The activity's callbacks keep waking this looper after the app thread has ended (finishing the activity sends them). A looper is
        // destroyed with its thread unless someone holds a reference, and waking a destroyed one aborts the process. One reference is kept for good.
        AndroidNative.ALooper_acquire(_looper);
        _looperReady.Set();
        var jni = AndroidJni.Attach(_vm);
        GameJni = jni;
        var exit = 4;
        try
        {
            var stdout = new AndroidConsole(Path.Combine(FilesDirectory, StdoutFile));
            Console.SetOut(stdout);
            Console.SetError(stdout);
            TryDelete(Path.Combine(FilesDirectory, ExitFile));
            PrepareProcessEnvironment();
            exit = _main(SplitArguments(argLine));
            stdout.Flush();
        }
        catch (Exception ex)
        {
            AndroidNative.WriteLog(AndroidNative.LogError, "oneplatform", "unhandled exception: " + ex);
            try
            {
                File.AppendAllText(Path.Combine(FilesDirectory, StdoutFile), "unhandled exception: " + ex + "\n");
            }
            catch (IOException)
            {
                // The log line above is all there is.
            }
        }
        finally
        {
            try
            {
                File.WriteAllText(Path.Combine(FilesDirectory, ExitFile), exit.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            catch (IOException)
            {
                // Without the marker a waiting tool times out, which is the best that can be said.
            }

            _gameFinished = true;
            jni?.Detach();
            if (!_destroyed)
            {
                AndroidNative.ANativeActivity_finish((nint)_activity);
            }
        }
    }

    // An Android process starts with no home folder, no temporary folder and "/" as its working directory. Point them at the app's own
    // files folder, which is the only place it can write, so library code that asks for them gets a usable answer.
    private void PrepareProcessEnvironment()
    {
        try
        {
            var temp = Path.Combine(FilesDirectory, "tmp");
            Directory.CreateDirectory(temp);
            Environment.SetEnvironmentVariable("HOME", FilesDirectory);
            Environment.SetEnvironmentVariable("TMPDIR", temp);
            Directory.SetCurrentDirectory(FilesDirectory);
            if (!_destroyed)
            {
                ApkContent.Extract(_activity->AssetManager, FilesDirectory);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AndroidNative.WriteLog(AndroidNative.LogError, "oneplatform", "cannot prepare the files folder: " + ex.Message);
        }
    }

    // A quoted run is one argument; everything else splits on white space.
    internal static string[] SplitArguments(string line)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        var quote = '\0';
        var any = false;
        foreach (var c in line)
        {
            if (quote != '\0')
            {
                if (c == quote)
                {
                    quote = '\0';
                }
                else
                {
                    current.Append(c);
                }
            }
            else if (c is '"' or '\'')
            {
                quote = c;
                any = true;
            }
            else if (char.IsWhiteSpace(c))
            {
                if (current.Length > 0 || any)
                {
                    result.Add(current.ToString());
                    current.Clear();
                    any = false;
                }
            }
            else
            {
                current.Append(c);
            }
        }

        if (current.Length > 0 || any)
        {
            result.Add(current.ToString());
        }

        return [.. result];
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // A stale marker is replaced when the run ends.
        }
    }

    internal AndroidJni? GameJni { get; set; }

    internal bool TryDequeue(out Command command) => _commands.TryDequeue(out command);

    internal bool WaitForFirstSurface(int milliseconds) => _firstSurface.Wait(milliseconds);

    internal void SurfaceLossHandled() => _surfaceLossAck.Set();

    internal bool GameFinished => _gameFinished;

    internal nint Looper => _looper;

    // Runs under the input lock so the queue cannot be detached while an event is being read.
    internal void DrainInput(Func<nint, bool> handle)
    {
        lock (_inputLock)
        {
            var queue = _inputQueue;
            if (queue == 0)
            {
                return;
            }

            nint ev;
            while (AndroidNative.AInputQueue_getEvent(queue, &ev) >= 0)
            {
                if (AndroidNative.AInputQueue_preDispatchEvent(queue, ev) != 0)
                {
                    continue;
                }

                AndroidNative.AInputQueue_finishEvent(queue, ev, handle(ev) ? 1 : 0);
            }
        }
    }

    /// <summary>Whether the app's activity is the platform's own (<see cref="MobileHosting.AndroidActivityClass"/>), which carries the input connection, clipboard, browser and share hooks.</summary>
    internal bool HasActivityHooks => _showKeyboardMethod != 0;

    // Looks the platform activity's hook methods up and binds its native callbacks. Main thread, once, from Start. A plain NativeActivity
    // has none of them, and everything that needs them then says so in a typed error.
    private void BindActivityHooks()
    {
        nint cls = 0;
        try
        {
            cls = _mainJni.GetObjectClass(Clazz);
            var show = _mainJni.GetMethodId(cls, "opShowKeyboard", "(II)V");
            if (show == 0)
            {
                return;
            }

            var natives = new (string, string, nint)[]
            {
                ("nativeCommit", "(Ljava/lang/String;)V", (nint)(delegate* unmanaged<nint, nint, nint, void>)&NativeCommit),
                ("nativeComposition", "(Ljava/lang/String;II)V", (nint)(delegate* unmanaged<nint, nint, nint, int, int, void>)&NativeComposition),
                ("nativeEditorAction", "(I)V", (nint)(delegate* unmanaged<nint, nint, int, void>)&NativeEditorAction),
                ("nativeKeyboardHeight", "(I)V", (nint)(delegate* unmanaged<nint, nint, int, void>)&NativeKeyboardHeight),
                ("nativeInsetsChanged", "()V", (nint)(delegate* unmanaged<nint, nint, void>)&NativeInsetsChanged),
                ("nativeAxRoot", "()Ljava/lang/String;", (nint)(delegate* unmanaged<nint, nint, nint>)&NativeAxRoot),
                ("nativeAxNode", "(I)Ljava/lang/String;", (nint)(delegate* unmanaged<nint, nint, int, nint>)&NativeAxNode),
                ("nativeAxPerform", "(IILjava/lang/String;II)Z", (nint)(delegate* unmanaged<nint, nint, int, int, nint, int, int, byte>)&NativeAxPerform),
                ("nativeAutofill", "(ILjava/lang/String;)V", (nint)(delegate* unmanaged<nint, nint, int, nint, void>)&NativeAutofill),
                ("nativeTextMenuChosen", "(I)V", (nint)(delegate* unmanaged<nint, nint, int, void>)&NativeTextMenuChosen),
                ("nativeTextMenuDismissed", "()V", (nint)(delegate* unmanaged<nint, nint, void>)&NativeTextMenuDismissed),
                ("nativeUrl", "(Ljava/lang/String;)V", (nint)(delegate* unmanaged<nint, nint, nint, void>)&NativeUrl),
                ("nativeDocument", "(Ljava/lang/String;)V", (nint)(delegate* unmanaged<nint, nint, nint, void>)&NativeDocument),
                ("nativePermission", "(II)V", (nint)(delegate* unmanaged<nint, nint, int, int, void>)&NativePermission),
                ("nativeSpellResult", "(ILjava/lang/String;)V", (nint)(delegate* unmanaged<nint, nint, int, nint, void>)&NativeSpellResult),
            };
            if (!_mainJni.RegisterNatives(cls, natives))
            {
                AndroidNative.WriteLog(AndroidNative.LogError, "oneplatform", "the activity class has no matching native methods; use the package's build/android/OnePlatformActivity.dex (source: OnePlatformActivity.java)");
                return;
            }

            _permissionStateMethod = _mainJni.GetMethodId(cls, "opPermissionState", "(I)I");
            _permissionRequestMethod = _mainJni.GetMethodId(cls, "opRequestPermission", "(II)V");
            // Optional: an activity built before spell checking lacks it (and its native), and spelling is then unavailable.
            _spellMethod = _mainJni.GetMethodId(cls, "opSpell", "(ILjava/lang/String;Ljava/lang/String;)V");
            // Optional like spelling: speech needs both the op and its event native, registered apart so an older activity still starts.
            if (_mainJni.RegisterNatives(cls, [("nativeSpeechEvent", "(Ljava/lang/String;)V", (nint)(delegate* unmanaged<nint, nint, nint, void>)&NativeSpeechEvent)]))
            {
                _speechMethod = _mainJni.GetMethodId(cls, "opSpeech", "(Ljava/lang/String;)Ljava/lang/String;");
            }

            _hideKeyboardMethod = _mainJni.GetMethodId(cls, "opHideKeyboard", "()V");
            _openUrlMethod = _mainJni.GetMethodId(cls, "opOpenUrl", "(Ljava/lang/String;)Ljava/lang/String;");
            _appearanceMethod = _mainJni.GetMethodId(cls, "opAppearance", "()Ljava/lang/String;");
            _shareMethod = _mainJni.GetMethodId(cls, "opShare", "(Ljava/lang/String;Ljava/lang/String;)Ljava/lang/String;");
            BindShareHook(cls);
            // Optional: an activity built before secret storage lacks it, and SecretStore then says so.
            _secretMethod = _mainJni.GetMethodId(cls, "opSecret", "(ILjava/lang/String;Ljava/lang/String;)Ljava/lang/String;");
            BindSecurityHooks(cls);
            BindShellHooks(cls);
            BindPushHooks(cls);
            _clipboardSetMethod = _mainJni.GetMethodId(cls, "opClipboardSet", "(Ljava/lang/String;)Z");
            _systemBarsMethod = _mainJni.GetMethodId(cls, "opSetSystemBars", "(Z)V");
            _keepScreenOnMethod = _mainJni.GetMethodId(cls, "opKeepScreenOn", "(Z)V");
            _powerMethod = _mainJni.GetMethodId(cls, "opPower", "()Ljava/lang/String;");
            _barStyleMethod = _mainJni.GetMethodId(cls, "opSetBarStyle", "(I)V");
            _axNotifyMethod = _mainJni.GetMethodId(cls, "opAxNotify", "(IILjava/lang/String;)V");
            _autofillMethod = _mainJni.GetMethodId(cls, "opAutofill", "(Ljava/lang/String;I)V");
            _autofillEndMethod = _mainJni.GetMethodId(cls, "opAutofillEnd", "(Z)V");
            _autofillSupportedMethod = _mainJni.GetMethodId(cls, "opAutofillSupported", "()Z");
            _clipboardGetMethod = _mainJni.GetMethodId(cls, "opClipboardGet", "()Ljava/lang/String;");
            // Optional: an activity built before HTML support lacks them, and then the clipboard carries text only.
            _clipboardSetHtmlMethod = _mainJni.GetMethodId(cls, "opClipboardSetHtml", "(Ljava/lang/String;Ljava/lang/String;)Z");
            _clipboardGetHtmlMethod = _mainJni.GetMethodId(cls, "opClipboardGetHtml", "()Ljava/lang/String;");
            _clipboardSetImageMethod = _mainJni.GetMethodId(cls, "opClipboardSetImage", "([B)Z");
            _clipboardGetImageMethod = _mainJni.GetMethodId(cls, "opClipboardGetImage", "()[B");
            _textMenuShowMethod = _mainJni.GetMethodId(cls, "opShowTextMenu", "(ILjava/lang/String;IIII)V");
            _textMenuHideMethod = _mainJni.GetMethodId(cls, "opHideTextMenu", "()V");
            var longPress = _mainJni.GetMethodId(cls, "opLongPressTimeout", "()I");
            if (longPress != 0)
            {
                // ViewConfiguration.getLongPressTimeout is the user's own "touch and hold delay" accessibility setting (developer.android.com).
                var ms = _mainJni.CallInt(Clazz, longPress);
                if (ms is > 0 and < 10_000)
                {
                    _longPress = TimeSpan.FromMilliseconds(ms);
                }
            }

            _showKeyboardMethod = show;
        }
        finally
        {
            _mainJni.DeleteLocal(cls);
        }
    }

    private static void RequireHooks(string capability) =>
        throw new MobileCapabilityException(capability, "the activity class " + MobileHosting.AndroidActivityClass + " in the manifest (the package ships it as build/android/OnePlatformActivity.dex)");

    internal void ShowKeyboard(bool show, TextInputOptions options)
    {
        if (HasActivityHooks && GameJni is { } jni)
        {
            if (show)
            {
                var (type, ime) = AndroidInputMap.Map(options);
                jni.CallVoid(Clazz, _showKeyboardMethod, type, ime);
            }
            else
            {
                jni.CallVoid(Clazz, _hideKeyboardMethod);
            }

            return;
        }

        if (show && AndroidInputMap.NeedsInputConnection(options))
        {
            throw new TextInputUnavailableException("Soft keyboard types and the action key",
                "the activity class " + MobileHosting.AndroidActivityClass + " in the manifest (the package ships it as build/android/OnePlatformActivity.dex)");
        }

        if (show)
        {
            AndroidNative.ANativeActivity_showSoftInput((nint)_activity, AndroidNative.ShowSoftInputForced);
        }
        else
        {
            AndroidNative.ANativeActivity_hideSoftInput((nint)_activity, 1);
        }
    }

    internal void SetSystemBarStyle(SystemBarStyle style)
    {
        if (!HasActivityHooks || _barStyleMethod == 0 || GameJni is not { } jni)
        {
            if (style != SystemBarStyle.Auto)
            {
                RequireHooks("The status bar style");
            }

            return;
        }

        jni.CallVoid(Clazz, _barStyleMethod, (int)style);
    }

    /// <summary>Sets or clears the keep-screen-on window flag; false when the activity predates the hook.</summary>
    internal bool KeepScreenOn(bool on)
    {
        if (!HasActivityHooks || _keepScreenOnMethod == 0 || GameJni is not { } jni)
        {
            return false;
        }

        jni.CallVoid(Clazz, _keepScreenOnMethod, on ? 1 : 0);
        return true;
    }

    /// <summary>The activity's report of the power source ("plugged=1;percent=80"), or null.</summary>
    internal string? ReadPower()
    {
        if (!HasActivityHooks || _powerMethod == 0 || GameJni is not { } jni)
        {
            return null;
        }

        var result = jni.CallObject(Clazz, _powerMethod);
        try
        {
            return jni.GetStringBounded(result, 256, out _);
        }
        finally
        {
            jni.DeleteLocal(result);
        }
    }

    internal void SetSystemBars(bool hidden)
    {
        if (!HasActivityHooks || GameJni is not { } jni)
        {
            if (hidden)
            {
                RequireHooks("Hiding the system bars");
            }

            return;
        }

        jni.CallVoid(Clazz, _systemBarsMethod, hidden ? 1 : 0);
    }

    internal bool ClipboardSet(string text)
    {
        if (!HasActivityHooks || GameJni is not { } jni)
        {
            return false;
        }

        var s = jni.NewString(text);
        try
        {
            return jni.CallBool(Clazz, _clipboardSetMethod, s);
        }
        finally
        {
            jni.DeleteLocal(s);
        }
    }

    /// <summary>Sets text with an HTML alternative (<c>ClipData.newHtmlText</c>); false when the activity predates it or the system refused.</summary>
    internal bool ClipboardSetHtml(string text, string html)
    {
        if (!HasActivityHooks || _clipboardSetHtmlMethod == 0 || GameJni is not { } jni)
        {
            return false;
        }

        var t = jni.NewString(text);
        var h = jni.NewString(html);
        try
        {
            return jni.CallBool(Clazz, _clipboardSetHtmlMethod, t, h);
        }
        finally
        {
            jni.DeleteLocal(h);
            jni.DeleteLocal(t);
        }
    }

    /// <summary>
    /// Puts a PNG on the clipboard through the app's clip provider (<c>OnePlatformClipProvider</c>, declared in the manifest). False when the
    /// activity predates it, the provider is not declared, or the system refused.
    /// </summary>
    internal bool ClipboardSetImage(byte[] png)
    {
        if (!HasActivityHooks || _clipboardSetImageMethod == 0 || GameJni is not { } jni)
        {
            return false;
        }

        var array = jni.NewByteArray(png);
        if (array == 0)
        {
            return false;
        }

        try
        {
            return jni.CallBool(Clazz, _clipboardSetImageMethod, array);
        }
        finally
        {
            jni.DeleteLocal(array);
        }
    }

    /// <summary>The clipboard's first image as PNG bytes (other image types are converted by the activity), or null.</summary>
    internal byte[]? ClipboardGetImage()
    {
        if (!HasActivityHooks || _clipboardGetImageMethod == 0 || GameJni is not { } jni)
        {
            return null;
        }

        var result = jni.CallObject(Clazz, _clipboardGetImageMethod);
        try
        {
            return jni.GetByteArrayBounded(result, PlatformClipboard.MaxDataBytes);
        }
        finally
        {
            jni.DeleteLocal(result);
        }
    }

    internal string? ClipboardGetHtml()
    {
        if (!HasActivityHooks || _clipboardGetHtmlMethod == 0 || GameJni is not { } jni)
        {
            return null;
        }

        var result = jni.CallObject(Clazz, _clipboardGetHtmlMethod);
        try
        {
            return jni.GetStringBounded(result, PlatformClipboard.MaxDataBytes, out _);
        }
        finally
        {
            jni.DeleteLocal(result);
        }
    }

    internal string? ClipboardGet()
    {
        if (!HasActivityHooks || GameJni is not { } jni)
        {
            return null;
        }

        var result = jni.CallObject(Clazz, _clipboardGetMethod);
        try
        {
            return jni.GetStringBounded(result, PlatformClipboard.MaxTextBytes, out _);
        }
        finally
        {
            jni.DeleteLocal(result);
        }
    }

    /// <summary>The activity's report of the user's appearance settings (see <c>opAppearance</c> in OnePlatformActivity.java), or null when the app's activity is not the platform's own or predates the hook.</summary>
    internal string? ReadAppearance()
    {
        if (!HasActivityHooks || _appearanceMethod == 0 || GameJni is not { } jni)
        {
            return null;
        }

        var result = jni.CallObject(Clazz, _appearanceMethod);
        try
        {
            return jni.GetStringBounded(result, AppearanceText.MaxLength, out _);
        }
        finally
        {
            jni.DeleteLocal(result);
        }
    }

    internal void OpenUrl(string url)
    {
        if (!HasActivityHooks || GameJni is not { } jni)
        {
            RequireHooks("Opening a web address");
            return;
        }

        var u = jni.NewString(url);
        var reply = jni.CallObject(Clazz, _openUrlMethod, u);
        var failure = jni.GetString(reply);
        jni.DeleteLocal(reply);
        jni.DeleteLocal(u);
        if (!string.IsNullOrEmpty(failure))
        {
            throw new MobileCapabilityException("Opening " + url, "an installed app that handles the address (" + failure + ")");
        }
    }

    /// <summary>True when the activity has the Keystore-backed secret hook.</summary>
    internal bool HasSecretHook => HasActivityHooks && _secretMethod != 0;

    /// <summary>
    /// Runs one secret operation in the activity (see <c>opSecret</c> in the activity source). May be called from any thread: a thread other
    /// than the app thread attaches to the Java VM for the call.
    /// </summary>
    /// <returns>The activity's answer: <c>ok</c>, <c>ok:</c> and Base64, <c>none</c>, or <c>!</c> and a reason.</returns>
    internal string SecretOperation(int op, string name, string valueBase64)
    {
        if (!HasSecretHook)
        {
            throw new MobileCapabilityException("Secret storage", "the activity class " + MobileHosting.AndroidActivityClass + " from this version of the package (build/android/OnePlatformActivity.dex)");
        }

        var jni = GameJni is { } own && own.ThreadId == Environment.CurrentManagedThreadId ? own : AndroidJni.Attach(_vm);
        if (jni is null)
        {
            return "!the Java VM refused to attach the thread";
        }

        var attached = !ReferenceEquals(jni, GameJni);
        nint n = 0, v = 0, reply = 0;
        try
        {
            n = jni.NewString(name);
            v = jni.NewString(valueBase64);
            reply = jni.CallObject(Clazz, _secretMethod, op, n, v);
            return jni.GetString(reply) ?? "!the activity returned nothing";
        }
        finally
        {
            jni.DeleteLocal(reply);
            jni.DeleteLocal(v);
            jni.DeleteLocal(n);
            if (attached)
            {
                jni.Detach();
            }
        }
    }

    internal void Share(ShareRequest request)
    {
        if (!HasActivityHooks || GameJni is not { } jni)
        {
            RequireHooks("The share sheet");
            return;
        }

        var text = jni.NewString(request.Text);
        var title = request.Title is null ? 0 : jni.NewString(request.Title);
        var reply = jni.CallObject(Clazz, _shareMethod, text, title);
        var failure = jni.GetString(reply);
        jni.DeleteLocal(reply);
        jni.DeleteLocal(title);
        jni.DeleteLocal(text);
        if (!string.IsNullOrEmpty(failure))
        {
            throw new MobileCapabilityException("The share sheet", "an installed app that takes shared text (" + failure + ")");
        }
    }

    // ---- callbacks the platform activity makes on the main thread (see OnePlatformActivity.java) ----

    private const int MaxImeTextBytes = 64 * 1024;

    [UnmanagedCallersOnly]
    private static void NativeCommit(nint env, nint cls, nint text)
    {
        var host = Host;
        var s = host?.ReadCallerString(env, text, MaxImeTextBytes, out _);
        if (host is not null && !string.IsNullOrEmpty(s))
        {
            host.Post(new Command(CommandKind.TextCommit) { Text = s });
        }
    }

    [UnmanagedCallersOnly]
    private static void NativeComposition(nint env, nint cls, nint text, int cursorStart, int cursorEnd)
    {
        var host = Host;
        var s = host?.ReadCallerString(env, text, MaxImeTextBytes, out _);
        if (host is not null && s is not null)
        {
            host.Post(new Command(CommandKind.Composition) { Text = s, A = cursorStart, B = cursorEnd });
        }
    }

    [UnmanagedCallersOnly]
    private static void NativeEditorAction(nint env, nint cls, int action) =>
        Host?.Post(new Command(CommandKind.EditorAction) { A = action });

    // Called on the main thread from the activity's insets listener, so the JNI reads here see the insets being dispatched.
    [UnmanagedCallersOnly]
    private static void NativeInsetsChanged(nint env, nint cls) => Host?.PostInsets();

    [UnmanagedCallersOnly]
    private static void NativeKeyboardHeight(nint env, nint cls, int pixels) =>
        Host?.Post(new Command(CommandKind.Keyboard) { A = pixels });

    [UnmanagedCallersOnly]
    private static nint NativeAxRoot(nint env, nint cls) => Host is { } h ? AndroidAccessibility.RootText(AndroidJni.ForMainThread(h._vm, env)) : 0;

    [UnmanagedCallersOnly]
    private static nint NativeAxNode(nint env, nint cls, int id) => Host is { } h ? AndroidAccessibility.NodeText(AndroidJni.ForMainThread(h._vm, env), id) : 0;

    [UnmanagedCallersOnly]
    private static byte NativeAxPerform(nint env, nint cls, int id, int action, nint text, int start, int end) =>
        Host is { } h && AndroidAccessibility.Do(AndroidJni.ForMainThread(h._vm, env), id, action, text, start, end) ? (byte)1 : (byte)0;

    [UnmanagedCallersOnly]
    private static void NativeAutofill(nint env, nint cls, int id, nint text)
    {
        var host = Host;
        var s = host?.ReadCallerString(env, text, MaxImeTextBytes, out _);
        if (host is null || s is null)
        {
            return;
        }

        host.RunOnAppThread(() => host.AutofillFilled?.Invoke(id, s));
    }

    [UnmanagedCallersOnly]
    private static void NativeTextMenuChosen(nint env, nint cls, int id) => Host?.PostTextMenu(id);

    [UnmanagedCallersOnly]
    private static void NativeTextMenuDismissed(nint env, nint cls) => Host?.PostTextMenu(-1);

    // A link from an intent. The text is bounded and posted for the app thread, which validates it again before the app sees it.
    [UnmanagedCallersOnly]
    private static void NativeUrl(nint env, nint cls, nint text)
    {
        var host = Host;
        var s = host?.ReadCallerString(env, text, PlatformApp.MaxUrlLength * 3, out _);
        if (host is not null && !string.IsNullOrEmpty(s))
        {
            host.Post(new Command(CommandKind.Url) { Text = s });
        }
    }

    // A document from an intent: the picker's record text, bounded like a link and parsed on the app thread.
    [UnmanagedCallersOnly]
    private static void NativeDocument(nint env, nint cls, nint text)
    {
        var host = Host;
        var s = host?.ReadCallerString(env, text, PlatformApp.MaxUrlLength * 6, out _);
        if (host is not null && !string.IsNullOrEmpty(s))
        {
            host.Post(new Command(CommandKind.Document) { Text = s });
        }
    }

    [UnmanagedCallersOnly]
    private static void NativePermission(nint env, nint cls, int request, int state)
    {
        var host = Host;
        host?.RunOnAppThread(() =>
        {
            if (host._permissionRequests.Remove(request, out var tcs))
            {
                tcs.TrySetResult(PermissionFromState(state));
            }
        });
    }

    [UnmanagedCallersOnly]
    private static void NativeSpellResult(nint env, nint cls, int token, nint text)
    {
        var host = Host;
        var tooLong = false;
        var s = host?.ReadCallerString(env, text, 8 << 20, out tooLong);
        var result = tooLong || s is null ? "!the spell checker's answer was unusable" : s;
        host?.RunOnAppThread(() =>
        {
            if (host._spellRequests.Remove(token, out var tcs))
            {
                tcs.TrySetResult(result);
            }
        });
    }

    /// <summary>
    /// Asks the system spell checker about <paramref name="text"/> and completes with its answer in the activity's line format (see
    /// <c>opSpell</c>), or a string starting with <c>!</c> and the reason. App thread.
    /// </summary>
    internal System.Threading.Tasks.Task<string> SpellQuery(string language, string text)
    {
        if (!HasActivityHooks || _spellMethod == 0 || GameJni is not { } jni)
        {
            return System.Threading.Tasks.Task.FromResult("!the app's activity has no spell checking hook (use the package's OnePlatformActivity.dex)");
        }

        var tcs = new System.Threading.Tasks.TaskCompletionSource<string>(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
        var token = (++_nextSpellRequest & 0x7FFFFF) + 1;
        _spellRequests[token] = tcs;
        var lang = jni.NewString(language);
        var str = jni.NewString(text);
        try
        {
            jni.CallVoid(Clazz, _spellMethod, token, lang, str);
        }
        finally
        {
            jni.DeleteLocal(lang);
            jni.DeleteLocal(str);
        }

        return tcs.Task;
    }

    /// <summary>Raised on the app thread for each event line the activity's speech engine reports (see <c>opSpeech</c>).</summary>
    internal event Action<string>? SpeechEvent;

    [UnmanagedCallersOnly]
    private static void NativeSpeechEvent(nint env, nint cls, nint text)
    {
        // The engine reports from its own binder threads, so the string is read with the environment of the thread that called, never the
        // main thread's: ART aborts the process on a JNIEnv used from another thread.
        var host = Host;
        var tooLong = false;
        var s = host?.ReadCallerString(env, text, 1 << 20, out tooLong);
        if (host is null || s is null || tooLong)
        {
            return;
        }

        host.RunOnAppThread(() => host.SpeechEvent?.Invoke(s));
    }

    /// <summary>Whether the activity has the speech hook.</summary>
    internal bool HasSpeech => HasActivityHooks && _speechMethod != 0;

    /// <summary>Sends one command line to the activity's speech engine and returns its reply: empty for success, or <c>!</c> and a reason. App thread.</summary>
    internal string SpeechCommand(string command)
    {
        if (!HasSpeech || GameJni is not { } jni)
        {
            return "!the app's activity has no speech hook (use the package's OnePlatformActivity.dex)";
        }

        var c = jni.NewString(command);
        try
        {
            var reply = jni.CallObject(Clazz, _speechMethod, c);
            var text = jni.GetString(reply);
            jni.DeleteLocal(reply);
            return text ?? "";
        }
        finally
        {
            jni.DeleteLocal(c);
        }
    }

    // opPermissionState: 0 granted, 1 never asked, 2 refused.
    private static PermissionStatus PermissionFromState(int state) => state switch
    {
        0 => PermissionStatus.Granted,
        1 => PermissionStatus.NotDetermined,
        _ => PermissionStatus.Denied,
    };

    /// <summary>What the system says about a permission, without a prompt. App thread.</summary>
    internal PermissionStatus PermissionState(PermissionKind kind)
    {
        if (!HasActivityHooks || _permissionStateMethod == 0 || GameJni is not { } jni)
        {
            RequireHooks("Permissions");
            return PermissionStatus.Unavailable;
        }

        return PermissionFromState(jni.CallInt(Clazz, _permissionStateMethod, (long)kind));
    }

    /// <summary>Shows the permission prompt and completes with the user's answer. App thread.</summary>
    internal System.Threading.Tasks.Task<PermissionStatus> RequestPermission(PermissionKind kind)
    {
        if (!HasActivityHooks || _permissionRequestMethod == 0 || GameJni is not { } jni)
        {
            RequireHooks("Permissions");
            return System.Threading.Tasks.Task.FromResult(PermissionStatus.Unavailable);
        }

        var tcs = new System.Threading.Tasks.TaskCompletionSource<PermissionStatus>(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
        // The system takes the low 16 bits of the request code.
        var request = (++_nextPermissionRequest & 0x7FFF) + 1;
        _permissionRequests[request] = tcs;
        jni.CallVoid(Clazz, _permissionRequestMethod, (long)kind, request);
        return tcs.Task;
    }

    private void PostTextMenu(int id)
    {
        var chosen = TextMenuChosen;
        var dismissed = TextMenuDismissed;
        RunOnAppThread(() =>
        {
            if (id >= 0)
            {
                chosen?.Invoke(id);
            }
            else
            {
                dismissed?.Invoke();
            }
        });
    }

    /// <summary>The window's handlers for the floating text menu; they run on the app thread.</summary>
    internal Action<int>? TextMenuChosen { get; set; }

    internal Action? TextMenuDismissed { get; set; }

    internal bool HasTextMenu => HasActivityHooks && _textMenuShowMethod != 0;

    internal TimeSpan LongPressTimeout => _longPress;

    /// <summary>Shows or moves the floating action mode (see <c>opShowTextMenu</c>). App thread.</summary>
    internal void ShowTextMenu(int standard, string extras, int left, int top, int right, int bottom)
    {
        if (!HasTextMenu || GameJni is not { } jni)
        {
            throw new TextEditMenuUnavailableException("the activity class " + MobileHosting.AndroidActivityClass + " in the manifest (the package ships it as build/android/OnePlatformActivity.dex)");
        }

        var s = jni.NewString(extras);
        try
        {
            jni.CallVoid(Clazz, _textMenuShowMethod, standard, s, left, top, right, bottom);
        }
        finally
        {
            jni.DeleteLocal(s);
        }
    }

    internal void HideTextMenu()
    {
        if (HasTextMenu && GameJni is { } jni)
        {
            jni.CallVoid(Clazz, _textMenuHideMethod);
        }
    }

    /// <summary>Queues work for the app thread's event loop and wakes it. Any thread; does not wait.</summary>
    internal void RunOnAppThread(Action work) => Post(new Command(CommandKind.Work) { Work = work });

    /// <summary>A value the autofill service filled into a field of the structure given to <see cref="SetAutofill"/>: the field id and the text. App thread.</summary>
    internal Action<int, string>? AutofillFilled { get; set; }

    /// <summary>Whether the system has autofill and the activity can describe fields to it. Any thread.</summary>
    internal bool AutofillSupported
    {
        get
        {
            if (_autofillSupportedMethod == 0 || GameJni is not { } jni)
            {
                return false;
            }

            return jni.CallBool(Clazz, _autofillSupportedMethod);
        }
    }

    /// <summary>Gives the activity's autofill view the fields (see <c>opAutofill</c>). App thread.</summary>
    internal void SetAutofill(string encoded, int focusedId)
    {
        if (_autofillMethod == 0 || GameJni is not { } jni)
        {
            return;
        }

        var s = jni.NewString(encoded);
        try
        {
            jni.CallVoid(Clazz, _autofillMethod, s, focusedId);
        }
        finally
        {
            jni.DeleteLocal(s);
        }
    }

    /// <summary>Ends the autofill session: commit offers to save, cancel forgets (see <c>opAutofillEnd</c>). App thread.</summary>
    internal void EndAutofill(bool commit)
    {
        if (_autofillEndMethod != 0 && GameJni is { } jni)
        {
            jni.CallVoid(Clazz, _autofillEndMethod, commit ? 1 : 0);
        }
    }

    /// <summary>Tells the activity's accessibility view what changed (see <c>opAxNotify</c>). App thread.</summary>
    internal void NotifyAccessibility(int kind, int id, string? text)
    {
        if (_axNotifyMethod == 0 || GameJni is not { } jni)
        {
            return;
        }

        var s = text is null ? 0 : jni.NewString(text);
        try
        {
            jni.CallVoid(Clazz, _axNotifyMethod, kind, id, s);
        }
        finally
        {
            jni.DeleteLocal(s);
        }
    }

    /// <summary>The display rotation as <c>Surface.ROTATION_*</c>, read on the main thread through a wake of its looper; -1 when unknown.</summary>
    internal int ReadRotation() => _rotation;

    private volatile int _rotation = -1;

    // The screen density in dpi. The asset manager it comes from belongs to the system's activity record, which is freed once the
    // activity's destroy callback returns while the app thread can still be running (a rotation or restart gives the old thread
    // three seconds). So it is read only inside the activity's own callbacks, on the main thread, and the app thread reads the copy.
    private volatile int _density = 160;

    // Reads a Java string argument of a native callback with the environment the VM handed that call: a JNIEnv is valid on its own
    // thread only, and the activity's Java side calls some of these from binder or service threads.
    private string? ReadCallerString(nint env, nint text, int maxBytes, out bool tooLong) =>
        AndroidJni.ForMainThread(_vm, env).GetStringBounded(text, maxBytes, out tooLong);

    private volatile bool _destroyed;

    internal int Density => _density;

    private void RefreshDensity()
    {
        if (_destroyed || _activity == null || _activity->AssetManager == 0)
        {
            return;
        }

        var config = AndroidNative.AConfiguration_new();
        if (config == 0)
        {
            return;
        }

        try
        {
            AndroidNative.AConfiguration_fromAssetManager(config, _activity->AssetManager);
            var d = AndroidNative.AConfiguration_getDensity(config);
            _density = d is <= 0 or >= 0xfffe ? 160 : d;
        }
        finally
        {
            AndroidNative.AConfiguration_delete(config);
        }
    }

    // ---- main-thread side ----

    internal void WakeLooper()
    {
        var looper = _looper;
        if (looper != 0 && !_gameFinished)
        {
            AndroidNative.ALooper_wake(looper);
        }
    }

    private void Post(Command command)
    {
        _commands.Enqueue(command);
        if (_looper != 0 && !_gameFinished)
        {
            AndroidNative.ALooper_wake(_looper);
        }
    }

    /// <summary>
    /// Hands the system the rectangles (left, top, right, bottom per rectangle, in window pixels) that drags may not be taken from.
    /// Safe from the app thread: the Java call is made on the main thread, woken through a pipe the main looper watches.
    /// </summary>
    internal void SetGestureRects(int[] ltrb)
    {
        _gestureRects = ltrb;
        if (_mainWakeWrite >= 0)
        {
            byte b = 1;
            Libc.Write(_mainWakeWrite, &b, 1);
        }
    }

    // The activity's Java view may only be touched on the main thread, which has an ALooper of its own: a descriptor watched there runs
    // our callback on that thread, so no Java class of ours is needed to post work to it.
    private void WatchMainThreadWake()
    {
        var looper = AndroidNative.ALooper_forThread();
        if (looper == 0)
        {
            return;
        }

        var fds = stackalloc int[2];
        if (Libc.Pipe2(fds, 0x800 | 0x80000) != 0) // O_NONBLOCK | O_CLOEXEC
        {
            return;
        }

        if (AndroidNative.ALooper_addFd(looper, fds[0], 0, AndroidNative.LooperEventInput, (nint)(delegate* unmanaged<int, int, nint, int>)&OnMainThreadWake, 0) != 1)
        {
            _ = Libc.Close(fds[0]);
            _ = Libc.Close(fds[1]);
            return;
        }

        _mainWakeRead = fds[0];
        _mainWakeWrite = fds[1];
    }

    [UnmanagedCallersOnly]
    private static int OnMainThreadWake(int fd, int events, nint data)
    {
        var host = Host;
        if (host is null)
        {
            return 0;
        }

        var drain = stackalloc byte[64];
        while (Libc.Read(fd, drain, 64) > 0)
        {
        }

        if (host._gestureRects is { } rects)
        {
            host._mainJni.SetGestureExclusion(host.Clazz, rects);
        }

        return 1;
    }

    // The keyboard attaches only to a focused view; see AndroidJni.MakeContentFocusable. Main thread only.
    private void FocusContentView() => _mainJni.MakeContentFocusable(Clazz);

    private void PostInsets()
    {
        _rotation = _mainJni.GetDisplayRotation(Clazz);
        // With the platform activity the keyboard height arrives from its insets listener, at the moment the system dispatches the new insets;
        // reading it here, after a rotation or a resume, can return the previous layout's value. -1 leaves it as it is.
        Post(Command.WithInsets(_mainJni.GetSystemInsets(Clazz), HasActivityHooks ? -1 : _mainJni.GetKeyboardHeight(Clazz)));
    }

    private static string Utf8(byte* p) => p == null ? "" : Marshal.PtrToStringUTF8((nint)p) ?? "";

    private static AndroidActivityHost? Host => Current;

    [UnmanagedCallersOnly]
    private static void OnStart(nint activity) => Host?.Post(new Command(CommandKind.Start));

    [UnmanagedCallersOnly]
    private static void OnResume(nint activity)
    {
        Host?.Post(new Command(CommandKind.Resume));
        Host?.PostInsets();
    }

    [UnmanagedCallersOnly]
    private static void OnPause(nint activity) => Host?.Post(new Command(CommandKind.Pause));

    [UnmanagedCallersOnly]
    private static void OnStop(nint activity) => Host?.Post(new Command(CommandKind.Stop));

    [UnmanagedCallersOnly]
    private static void OnDestroy(nint activity)
    {
        var host = Host;
        if (host is null)
        {
            return;
        }

        host._destroyed = true;
        host.Post(new Command(CommandKind.Destroy));
        host._thread?.Join(4000);
        if (ReferenceEquals(Current, host))
        {
            Current = null;
        }
    }

    [UnmanagedCallersOnly]
    private static void OnWindowFocusChanged(nint activity, int hasFocus)
    {
        Host?.Post(new Command(CommandKind.Focus) { A = hasFocus });
        Host?.PostInsets();
    }

    [UnmanagedCallersOnly]
    private static void OnNativeWindowCreated(nint activity, nint window)
    {
        AndroidNative.ANativeWindow_acquire(window);
        Host?.RefreshDensity();
        Host?.Post(new Command(CommandKind.WindowCreated) { Pointer = window });
        Host?._firstSurface.Set();
        Host?.PostInsets();
        Host?.FocusContentView();
    }

    [UnmanagedCallersOnly]
    private static void OnNativeWindowResized(nint activity, nint window)
    {
        Host?.RefreshDensity();
        Host?.Post(new Command(CommandKind.WindowResized) { Pointer = window });
        Host?.PostInsets();
    }

    [UnmanagedCallersOnly]
    private static void OnNativeWindowRedrawNeeded(nint activity, nint window)
    {
    }

    // The window must not be used once this returns: wait (briefly) until the app thread has dropped its swapchain.
    [UnmanagedCallersOnly]
    private static void OnNativeWindowDestroyed(nint activity, nint window)
    {
        var host = Host;
        if (host is not null && !host._gameFinished)
        {
            host._surfaceLossAck.Reset();
            host.Post(new Command(CommandKind.WindowDestroyed) { Pointer = window });
            host._surfaceLossAck.Wait(1000);
        }

        AndroidNative.ANativeWindow_release(window);
    }

    [UnmanagedCallersOnly]
    private static void OnInputQueueCreated(nint activity, nint queue)
    {
        var host = Host;
        if (host is null)
        {
            return;
        }

        host._looperReady.Wait(2000);
        lock (host._inputLock)
        {
            host._inputQueue = queue;
            AndroidNative.AInputQueue_attachLooper(queue, host._looper, AndroidNative.LooperIdentInput, 0, 0);
        }
    }

    [UnmanagedCallersOnly]
    private static void OnInputQueueDestroyed(nint activity, nint queue)
    {
        var host = Host;
        if (host is null)
        {
            return;
        }

        lock (host._inputLock)
        {
            AndroidNative.AInputQueue_detachLooper(queue);
            host._inputQueue = 0;
        }
    }

    [UnmanagedCallersOnly]
    private static void OnContentRectChanged(nint activity, int* rect) => Host?.PostInsets();

    [UnmanagedCallersOnly]
    private static void OnConfigurationChanged(nint activity)
    {
        Host?.RefreshDensity();
        Host?.Post(new Command(CommandKind.ConfigurationChanged));
        Host?.PostInsets();
    }

    [UnmanagedCallersOnly]
    private static void OnLowMemory(nint activity) => Host?.Post(new Command(CommandKind.LowMemory));

    internal enum CommandKind : byte
    {
        Start,
        Resume,
        Pause,
        Stop,
        Destroy,
        Focus,
        WindowCreated,
        WindowResized,
        WindowDestroyed,
        ConfigurationChanged,
        Insets,
        LowMemory,
        TextCommit,
        Url,
        Document,
        Composition,
        EditorAction,
        Keyboard,
        Work,
    }

    internal readonly record struct Command(CommandKind Kind)
    {
        public int A { get; init; }

        public int B { get; init; }

        public string? Text { get; init; }

        public nint Pointer { get; init; }

        public EdgeInsets Insets { get; init; }

        public Action? Work { get; init; }

        public static Command WithInsets(EdgeInsets insets, int keyboardHeight = 0) => new(CommandKind.Insets) { Insets = insets, A = keyboardHeight };
    }

    // A manual-reset flag with a timed wait. (Monitor based, so the host owns nothing that needs disposing.)
    private sealed class Signal
    {
        private readonly object _gate = new();
        private bool _set;

        public void Set()
        {
            lock (_gate)
            {
                _set = true;
                Monitor.PulseAll(_gate);
            }
        }

        public void Reset()
        {
            lock (_gate)
            {
                _set = false;
            }
        }

        public bool Wait(int milliseconds)
        {
            lock (_gate)
            {
                if (!_set)
                {
                    Monitor.Wait(_gate, milliseconds);
                }

                return _set;
            }
        }
    }

    // Standard output as the platform sees it: lines go to logcat, and everything to a file a tool can read back.
    private sealed class AndroidConsole : TextWriter
    {
        private readonly StreamWriter _file;
        private readonly StringBuilder _line = new();
        private readonly object _gate = new();

        public AndroidConsole(string path)
        {
            _file = new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = true };
        }

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            lock (_gate)
            {
                _file.Write(value);
                if (value == '\n')
                {
                    AndroidNative.WriteLog(AndroidNative.LogInfo, "oneplatform", _line.ToString().TrimEnd('\r'));
                    _line.Clear();
                }
                else
                {
                    _line.Append(value);
                }
            }
        }

        public override void Write(string? value)
        {
            if (value is null)
            {
                return;
            }

            lock (_gate)
            {
                foreach (var c in value)
                {
                    Write(c);
                }
            }
        }

        public override void Flush()
        {
            lock (_gate)
            {
                _file.Flush();
            }
        }
    }
}
