using System.Runtime.InteropServices;

namespace OnePlatform;

/// <summary>
/// The few Java calls the native activity cannot avoid, made through the JNI function table (JNI specification, "JNI Functions": the
/// table index of each function is part of the published interface). Every call checks for a pending Java exception and clears it.
/// </summary>
internal sealed unsafe class AndroidJni
{
    // Indexes into JNINativeInterface (JNI specification, "Table of JNI Functions").
    private const int GetVersionIndex = 4;
    private const int FindClassIndex = 6;
    private const int ExceptionOccurredIndex = 15;
    private const int ExceptionClearIndex = 17;
    private const int NewGlobalRefIndex = 21;
    private const int PushLocalFrameIndex = 19;
    private const int PopLocalFrameIndex = 20;
    private const int DeleteGlobalRefIndex = 22;
    private const int DeleteLocalRefIndex = 23;
    private const int GetObjectClassIndex = 31;
    private const int GetFieldIdIndex = 94;
    private const int GetIntFieldIndex = 100;
    private const int GetMethodIdIndex = 33;
    private const int NewObjectAIndex = 30;
    private const int CallObjectMethodAIndex = 36;
    private const int CallBooleanMethodAIndex = 39;
    private const int CallIntMethodAIndex = 51;
    private const int CallLongMethodAIndex = 54;
    private const int GetLongFieldIndex = 101;
    private const int GetArrayLengthIndex = 171;
    private const int GetObjectArrayElementIndex = 173;
    private const int NewByteArrayIndex = 176;
    private const int GetByteArrayRegionIndex = 200;
    private const int SetByteArrayRegionIndex = 208;
    private const int GetDirectBufferAddressIndex = 230;
    private const int CallVoidMethodAIndex = 63;
    private const int GetStaticMethodIdIndex = 113;
    private const int CallStaticObjectMethodAIndex = 116;
    private const int CallStaticVoidMethodAIndex = 143;
    private const int NewStringUtfIndex = 167;
    private const int GetStringUtfLengthIndex = 168;
    private const int GetStringUtfCharsIndex = 169;
    private const int ReleaseStringUtfCharsIndex = 170;
    private const int RegisterNativesIndex = 215;
    private const int ExceptionCheckIndex = 228;

    // Indexes into JNIInvokeInterface.
    private const int AttachCurrentThreadIndex = 4;
    private const int DetachCurrentThreadIndex = 5;

    private readonly nint _vm;
    private readonly nint _env;

    private AndroidJni(nint vm, nint env)
    {
        _vm = vm;
        _env = env;
        ThreadId = Environment.CurrentManagedThreadId;
    }

    /// <summary>The managed thread this environment belongs to; a JNI environment must only be used on its own thread.</summary>
    public int ThreadId { get; }

    /// <summary>The environment of the thread that received the activity's callback (the main thread).</summary>
    public static AndroidJni ForMainThread(nint vm, nint env) => new(vm, env);

    /// <summary>Attaches the calling thread to the Java VM and returns its environment; null if the VM refuses.</summary>
    public static AndroidJni? Attach(nint vm)
    {
        nint env = 0;
        var table = *(nint**)vm;
        var attach = (delegate* unmanaged<nint, nint*, nint, int>)table[AttachCurrentThreadIndex];
        return attach(vm, &env, 0) == 0 ? new AndroidJni(vm, env) : null;
    }

    private static uint s_exitKey;
    private static bool s_exitKeyMade;
    private static readonly object s_exitLock = new();

    /// <summary>
    /// Attaches the calling thread like <see cref="Attach"/> and arranges for the VM to detach it when the thread ends. A thread that exits while
    /// attached stops the process, and a caller on a pool or short-lived thread has no place to detach. The JNI tips ask for exactly this: a
    /// <c>pthread_key_create</c> destructor that calls <c>DetachCurrentThread</c>. The destructor is the VM's own <c>DetachCurrentThread</c>
    /// function and the stored value is the <c>JavaVM*</c> it takes as its argument, so no managed code runs while the thread is torn down.
    /// </summary>
    public static AndroidJni? AttachUntilThreadExit(nint vm)
    {
        var jni = Attach(vm);
        if (jni is null)
        {
            return null;
        }

        lock (s_exitLock)
        {
            if (!s_exitKeyMade)
            {
                var table = *(nint**)vm;
                uint key;
                if (AndroidNative.pthread_key_create(&key, table[DetachCurrentThreadIndex]) != 0)
                {
                    return jni;     // no key: the caller must detach itself, as before
                }

                s_exitKey = key;
                s_exitKeyMade = true;
            }
        }

        _ = AndroidNative.pthread_setspecific(s_exitKey, vm);   // a refusal only leaves the thread to detach itself
        return jni;
    }

    /// <summary>Detaches the calling thread from the Java VM.</summary>
    public void Detach()
    {
        var table = *(nint**)_vm;
        ((delegate* unmanaged<nint, int>)table[DetachCurrentThreadIndex])(_vm);
    }

    /// <summary>The JNI version the VM reports; 0x00010006 or later on every supported Android.</summary>
    public int Version => ((delegate* unmanaged<nint, int>)Table[GetVersionIndex])(_env);

    private nint* Table => *(nint**)_env;

    public nint FindClass(string name)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(name + "\0");
        fixed (byte* p = bytes)
        {
            return Checked(((delegate* unmanaged<nint, byte*, nint>)Table[FindClassIndex])(_env, p));
        }
    }

    public nint GetObjectClass(nint obj) => Checked(((delegate* unmanaged<nint, nint, nint>)Table[GetObjectClassIndex])(_env, obj));

    public nint GetMethodId(nint cls, string name, string signature) => MethodId(GetMethodIdIndex, cls, name, signature);

    public nint GetFieldId(nint cls, string name, string signature) => MethodId(GetFieldIdIndex, cls, name, signature);

    /// <summary>Reads an int field.</summary>
    public int GetIntField(nint obj, nint field)
    {
        var r = ((delegate* unmanaged<nint, nint, nint, int>)Table[GetIntFieldIndex])(_env, obj, field);
        Clear();
        return r;
    }

    public nint GetStaticMethodId(nint cls, string name, string signature) => MethodId(GetStaticMethodIdIndex, cls, name, signature);

    /// <summary>Constructs an object with the constructor <paramref name="ctor"/> (a method id from <c>GetMethodId(cls, "&lt;init&gt;", ...)</c>).</summary>
    public nint NewObject(nint cls, nint ctor, params ReadOnlySpan<long> args)
    {
        fixed (long* a = args)
        {
            return Checked(((delegate* unmanaged<nint, nint, nint, long*, nint>)Table[NewObjectAIndex])(_env, cls, ctor, a));
        }
    }

    /// <summary>Calls an instance method returning an object. Arguments are jvalues: an int or a reference widened to 64 bits.</summary>
    public nint CallObject(nint obj, nint method, params ReadOnlySpan<long> args)
    {
        // A null receiver is an activity that has been destroyed; its calls do nothing instead of faulting in the VM.
        if (obj == 0)
        {
            return 0;
        }

        fixed (long* a = args)
        {
            return Checked(((delegate* unmanaged<nint, nint, nint, long*, nint>)Table[CallObjectMethodAIndex])(_env, obj, method, a));
        }
    }

    /// <summary>Calls an instance method returning an int.</summary>
    public int CallInt(nint obj, nint method, params ReadOnlySpan<long> args)
    {
        // A null receiver is an activity that has been destroyed; its calls do nothing instead of faulting in the VM.
        if (obj == 0)
        {
            return 0;
        }

        fixed (long* a = args)
        {
            var r = ((delegate* unmanaged<nint, nint, nint, long*, int>)Table[CallIntMethodAIndex])(_env, obj, method, a);
            Clear();
            return r;
        }
    }

    /// <summary>Calls an instance method returning nothing.</summary>
    public void CallVoid(nint obj, nint method, params ReadOnlySpan<long> args)
    {
        // A null receiver is an activity that has been destroyed; its calls do nothing instead of faulting in the VM.
        if (obj == 0)
        {
            return;
        }

        fixed (long* a = args)
        {
            ((delegate* unmanaged<nint, nint, nint, long*, void>)Table[CallVoidMethodAIndex])(_env, obj, method, a);
            Clear();
        }
    }

    /// <summary>
    /// Binds Java <c>native</c> methods of a class to functions of ours (<c>RegisterNatives</c>). Each entry is the method's name, its JNI
    /// signature and an <c>[UnmanagedCallersOnly]</c> function pointer. Returns false when the VM refuses (a name or signature the class lacks).
    /// </summary>
    public bool RegisterNatives(nint cls, params ReadOnlySpan<(string Name, string Signature, nint Function)> methods)
    {
        var table = (nint*)NativeMemory.AllocZeroed((nuint)(methods.Length * 3 * sizeof(nint)));
        var strings = new List<nint>();
        try
        {
            for (var i = 0; i < methods.Length; i++)
            {
                var name = Marshal.StringToCoTaskMemUTF8(methods[i].Name);
                var signature = Marshal.StringToCoTaskMemUTF8(methods[i].Signature);
                strings.Add(name);
                strings.Add(signature);
                table[i * 3] = name;
                table[i * 3 + 1] = signature;
                table[i * 3 + 2] = methods[i].Function;
            }

            var result = ((delegate* unmanaged<nint, nint, nint*, int, int>)Table[RegisterNativesIndex])(_env, cls, table, methods.Length);
            Clear();
            return result == 0;
        }
        finally
        {
            foreach (var s in strings)
            {
                Marshal.FreeCoTaskMem(s);
            }

            NativeMemory.Free(table);
        }
    }

    /// <summary>Calls an instance method returning a boolean.</summary>
    public bool CallBool(nint obj, nint method, params ReadOnlySpan<long> args)
    {
        // A null receiver is an activity that has been destroyed; its calls do nothing instead of faulting in the VM.
        if (obj == 0)
        {
            return false;
        }

        fixed (long* a = args)
        {
            var r = ((delegate* unmanaged<nint, nint, nint, long*, byte>)Table[CallBooleanMethodAIndex])(_env, obj, method, a);
            Clear();
            return r != 0;
        }
    }

    /// <summary>Calls a static method returning an object.</summary>
    public nint CallStaticObject(nint cls, nint method, params ReadOnlySpan<long> args)
    {
        fixed (long* a = args)
        {
            return Checked(((delegate* unmanaged<nint, nint, nint, long*, nint>)Table[CallStaticObjectMethodAIndex])(_env, cls, method, a));
        }
    }

    /// <summary>Calls a static method returning nothing.</summary>
    public void CallStaticVoid(nint cls, nint method, params ReadOnlySpan<long> args)
    {
        fixed (long* a = args)
        {
            ((delegate* unmanaged<nint, nint, nint, long*, void>)Table[CallStaticVoidMethodAIndex])(_env, cls, method, a);
            Clear();
        }
    }

    /// <summary>
    /// Finds a class of the app itself (not the platform) through the activity's class loader. <c>FindClass</c> on a thread the app attached
    /// uses the system loader and cannot see the app's classes. Returns 0 when the class is not in the app.
    /// </summary>
    public nint LoadAppClass(nint activity, string dottedName)
    {
        nint activityClass = 0, loader = 0, loaderClass = 0, name = 0;
        try
        {
            activityClass = GetObjectClass(activity);
            var getLoader = GetMethodId(activityClass, "getClassLoader", "()Ljava/lang/ClassLoader;");
            loader = getLoader == 0 ? 0 : CallObject(activity, getLoader);
            if (loader == 0)
            {
                return 0;
            }

            loaderClass = GetObjectClass(loader);
            var load = GetMethodId(loaderClass, "loadClass", "(Ljava/lang/String;)Ljava/lang/Class;");
            name = NewString(dottedName);
            return load == 0 ? 0 : CallObject(loader, load, name);
        }
        finally
        {
            DeleteLocal(name);
            DeleteLocal(loaderClass);
            DeleteLocal(loader);
            DeleteLocal(activityClass);
        }
    }

    /// <summary>Reads a Java string only when its UTF-8 form is at most <paramref name="maxBytes"/> long, so a hostile string is never copied whole. Null stays null.</summary>
    public string? GetStringBounded(nint jstring, int maxBytes, out bool tooLong)
    {
        tooLong = false;
        if (jstring == 0)
        {
            return null;
        }

        var length = ((delegate* unmanaged<nint, nint, int>)Table[GetStringUtfLengthIndex])(_env, jstring);
        if (length < 0 || length > maxBytes)
        {
            tooLong = true;
            return null;
        }

        return GetString(jstring);
    }

    /// <summary>Makes a Java string; pass the handle to a call as a long.</summary>
    public nint NewString(string text)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(text + "\0");
        fixed (byte* p = bytes)
        {
            return Checked(((delegate* unmanaged<nint, byte*, nint>)Table[NewStringUtfIndex])(_env, p));
        }
    }

    /// <summary>Reads a Java string. Null stays null.</summary>
    public string? GetString(nint jstring)
    {
        if (jstring == 0)
        {
            return null;
        }

        var chars = ((delegate* unmanaged<nint, nint, byte*, byte*>)Table[GetStringUtfCharsIndex])(_env, jstring, null);
        if (chars == null)
        {
            Clear();
            return null;
        }

        var length = 0;
        while (chars[length] != 0)
        {
            length++;
        }

        var text = System.Text.Encoding.UTF8.GetString(chars, length);
        ((delegate* unmanaged<nint, nint, byte*, void>)Table[ReleaseStringUtfCharsIndex])(_env, jstring, chars);
        return text;
    }

    /// <summary>Turns a local reference into one that stays valid on every thread until the process ends; the local one is released.</summary>
    public nint ToGlobal(nint local)
    {
        if (local == 0)
        {
            return 0;
        }

        var global = ((delegate* unmanaged<nint, nint, nint>)Table[NewGlobalRefIndex])(_env, local);
        DeleteLocal(local);
        return global;
    }

    /// <summary>
    /// Starts a local reference frame with room for <paramref name="capacity"/> references. Every local reference created until the matching
    /// <see cref="PopFrame"/> is released there, so a long loop on one thread does not fill the thread's reference table (it aborts the process at
    /// 512 entries). Frames nest; a reference that must outlive the frame is turned into a global one first.
    /// </summary>
    public void PushFrame(int capacity = 32) => ((delegate* unmanaged<nint, int, int>)Table[PushLocalFrameIndex])(_env, capacity);

    /// <summary>Ends the frame <see cref="PushFrame"/> started and releases every local reference made inside it.</summary>
    public void PopFrame() => ((delegate* unmanaged<nint, nint, nint>)Table[PopLocalFrameIndex])(_env, 0);

    /// <summary>Releases a reference made with <see cref="ToGlobal"/>. Valid on any attached thread.</summary>
    public void DeleteGlobal(nint reference)
    {
        if (reference != 0)
        {
            ((delegate* unmanaged<nint, nint, void>)Table[DeleteGlobalRefIndex])(_env, reference);
        }
    }

    public void DeleteLocal(nint reference)
    {
        if (reference != 0)
        {
            ((delegate* unmanaged<nint, nint, void>)Table[DeleteLocalRefIndex])(_env, reference);
        }
    }

    /// <summary>Reads the string extra <paramref name="key"/> of the activity's intent; null when absent.</summary>
    public string? GetIntentStringExtra(nint activity, string key)
    {
        if (activity == 0)
        {
            return null;
        }

        var activityClass = GetObjectClass(activity);
        var getIntent = GetMethodId(activityClass, "getIntent", "()Landroid/content/Intent;");
        var intent = getIntent == 0 ? 0 : CallObject(activity, getIntent);
        if (intent == 0)
        {
            DeleteLocal(activityClass);
            return null;
        }

        var intentClass = GetObjectClass(intent);
        var getExtra = GetMethodId(intentClass, "getStringExtra", "(Ljava/lang/String;)Ljava/lang/String;");
        var jkey = NewString(key);
        var value = getExtra == 0 ? 0 : CallObject(intent, getExtra, jkey);
        var text = GetString(value);
        DeleteLocal(value);
        DeleteLocal(jkey);
        DeleteLocal(intentClass);
        DeleteLocal(intent);
        DeleteLocal(activityClass);
        return text;
    }

    /// <summary>
    /// Lets the activity's content view take focus. The system keyboard only attaches to a view that has focus (it logs "view is not served"
    /// and ignores the request otherwise), and the platform's native content view is not focusable on its own. Call on the main thread once
    /// the window exists. Returns whether the view ended up focused.
    /// </summary>
    public bool MakeContentFocusable(nint activity)
    {
        if (activity == 0)
        {
            return false;
        }

        nint activityClass = 0, content = 0, contentClass = 0, view = 0, viewClass = 0;
        try
        {
            activityClass = GetObjectClass(activity);
            var find = GetMethodId(activityClass, "findViewById", "(I)Landroid/view/View;");
            content = find == 0 ? 0 : CallObject(activity, find, 0x01020002); // android.R.id.content
            if (content == 0)
            {
                return false;
            }

            contentClass = GetObjectClass(content);
            var childAt = GetMethodId(contentClass, "getChildAt", "(I)Landroid/view/View;");
            view = childAt == 0 ? 0 : CallObject(content, childAt, 0);
            if (view == 0)
            {
                return false;
            }

            viewClass = GetObjectClass(view);
            var setFocusable = GetMethodId(viewClass, "setFocusable", "(Z)V");
            var setTouchFocusable = GetMethodId(viewClass, "setFocusableInTouchMode", "(Z)V");
            var request = GetMethodId(viewClass, "requestFocus", "()Z");
            if (setFocusable == 0 || setTouchFocusable == 0 || request == 0)
            {
                return false;
            }

            CallVoid(view, setFocusable, 1);
            CallVoid(view, setTouchFocusable, 1);
            return CallBool(view, request);
        }
        finally
        {
            DeleteLocal(viewClass);
            DeleteLocal(view);
            DeleteLocal(contentClass);
            DeleteLocal(content);
            DeleteLocal(activityClass);
        }
    }

    /// <summary>
    /// Sets the activity's content view's system gesture exclusion rectangles (<c>View.setSystemGestureExclusionRects</c>, API 29): drags
    /// that start inside them are the app's and not the system's back gesture. <paramref name="ltrb"/> holds left, top, right, bottom per
    /// rectangle in view pixels. Main thread only. Returns false when the view or the call is missing (before API 29).
    /// </summary>
    public bool SetGestureExclusion(nint activity, ReadOnlySpan<int> ltrb)
    {
        if (activity == 0)
        {
            return false;
        }

        nint activityClass = 0, content = 0, contentClass = 0, view = 0, viewClass = 0, listClass = 0, list = 0, rectClass = 0;
        try
        {
            activityClass = GetObjectClass(activity);
            var find = GetMethodId(activityClass, "findViewById", "(I)Landroid/view/View;");
            content = find == 0 ? 0 : CallObject(activity, find, 0x01020002); // android.R.id.content
            if (content == 0)
            {
                return false;
            }

            contentClass = GetObjectClass(content);
            var childAt = GetMethodId(contentClass, "getChildAt", "(I)Landroid/view/View;");
            view = childAt == 0 ? 0 : CallObject(content, childAt, 0);
            if (view == 0)
            {
                return false;
            }

            viewClass = GetObjectClass(view);
            var set = GetMethodId(viewClass, "setSystemGestureExclusionRects", "(Ljava/util/List;)V");
            listClass = FindClass("java/util/ArrayList");
            rectClass = FindClass("android/graphics/Rect");
            if (set == 0 || listClass == 0 || rectClass == 0)
            {
                return false;
            }

            var listInit = GetMethodId(listClass, "<init>", "()V");
            var add = GetMethodId(listClass, "add", "(Ljava/lang/Object;)Z");
            var rectInit = GetMethodId(rectClass, "<init>", "(IIII)V");
            list = listInit == 0 ? 0 : NewObject(listClass, listInit);
            if (list == 0 || add == 0 || rectInit == 0)
            {
                return false;
            }

            for (var i = 0; i + 3 < ltrb.Length; i += 4)
            {
                var rect = NewObject(rectClass, rectInit, ltrb[i], ltrb[i + 1], ltrb[i + 2], ltrb[i + 3]);
                if (rect != 0)
                {
                    CallBool(list, add, rect);
                    DeleteLocal(rect);
                }
            }

            CallVoid(view, set, list);
            return true;
        }
        finally
        {
            DeleteLocal(list);
            DeleteLocal(rectClass);
            DeleteLocal(listClass);
            DeleteLocal(viewClass);
            DeleteLocal(view);
            DeleteLocal(contentClass);
            DeleteLocal(content);
            DeleteLocal(activityClass);
        }
    }

    /// <summary>
    /// The distances the window must keep from each screen edge: system bars, the display cut-out and the gesture area
    /// (<c>View.getRootWindowInsets().getSystemWindowInset*()</c>). All zero when the window is not attached yet.
    /// </summary>
    public EdgeInsets GetSystemInsets(nint activity)
    {
        if (activity == 0)
        {
            return default;
        }

        nint activityClass = 0, window = 0, decor = 0, insets = 0, windowClass = 0, viewClass = 0, insetsClass = 0;
        try
        {
            activityClass = GetObjectClass(activity);
            var getWindow = GetMethodId(activityClass, "getWindow", "()Landroid/view/Window;");
            window = getWindow == 0 ? 0 : CallObject(activity, getWindow);
            if (window == 0)
            {
                return default;
            }

            windowClass = GetObjectClass(window);
            var getDecor = GetMethodId(windowClass, "getDecorView", "()Landroid/view/View;");
            decor = getDecor == 0 ? 0 : CallObject(window, getDecor);
            if (decor == 0)
            {
                return default;
            }

            viewClass = GetObjectClass(decor);
            var getInsets = GetMethodId(viewClass, "getRootWindowInsets", "()Landroid/view/WindowInsets;");
            insets = getInsets == 0 ? 0 : CallObject(decor, getInsets);
            if (insets == 0)
            {
                return default;
            }

            insetsClass = GetObjectClass(insets);

            // WindowInsets.getInsets(typeMask) (API 30): the status and navigation bars, caption bar and the display cut-out, for the bars that
            // are showing. The mandatory system-gesture band is left out: it stays after the bars are hidden (84 px at the bottom and the whole
            // cut-out at the top on the test emulator), so including it kept the safe area from following SetSystemBars(Hidden). The older getSystemWindowInset* calls report zero under the enforced
            // edge-to-edge window of targetSdk 36 even though the bars and the cut-out are there.
            var getInsetsOf = GetMethodId(insetsClass, "getInsets", "(I)Landroid/graphics/Insets;");
            if (getInsetsOf != 0)
            {
                const int mask = 1 | 2 | 4 | 128; // statusBars, navigationBars, captionBar, displayCutout
                var typed = CallObject(insets, getInsetsOf, mask);
                if (typed != 0)
                {
                    nint typedClass = 0;
                    try
                    {
                        typedClass = GetObjectClass(typed);
                        nint l = GetFieldId(typedClass, "left", "I"), t = GetFieldId(typedClass, "top", "I"), r = GetFieldId(typedClass, "right", "I"), b = GetFieldId(typedClass, "bottom", "I");
                        if (l != 0 && t != 0 && r != 0 && b != 0)
                        {
                            return new EdgeInsets(GetIntField(typed, l), GetIntField(typed, t), GetIntField(typed, r), GetIntField(typed, b));
                        }
                    }
                    finally
                    {
                        DeleteLocal(typedClass);
                        DeleteLocal(typed);
                    }
                }
            }

            int Read(string name)
            {
                var m = GetMethodId(insetsClass, name, "()I");
                return m == 0 ? 0 : CallInt(insets, m);
            }

            return new EdgeInsets(Read("getSystemWindowInsetLeft"), Read("getSystemWindowInsetTop"), Read("getSystemWindowInsetRight"), Read("getSystemWindowInsetBottom"));
        }
        finally
        {
            DeleteLocal(insetsClass);
            DeleteLocal(insets);
            DeleteLocal(viewClass);
            DeleteLocal(decor);
            DeleteLocal(windowClass);
            DeleteLocal(window);
            DeleteLocal(activityClass);
        }
    }

    /// <summary>
    /// How far the soft keyboard covers the window from the bottom (<c>WindowInsets.getInsets(Type.ime()).bottom</c>, API 30). 0 when it is
    /// hidden, when the window is not attached, and before API 30 (where the activity class of the platform reports it instead).
    /// </summary>
    public int GetKeyboardHeight(nint activity)
    {
        if (activity == 0)
        {
            return 0;
        }

        nint activityClass = 0, window = 0, decor = 0, insets = 0, windowClass = 0, viewClass = 0, insetsClass = 0, typed = 0, typedClass = 0;
        try
        {
            activityClass = GetObjectClass(activity);
            var getWindow = GetMethodId(activityClass, "getWindow", "()Landroid/view/Window;");
            window = getWindow == 0 ? 0 : CallObject(activity, getWindow);
            if (window == 0)
            {
                return 0;
            }

            windowClass = GetObjectClass(window);
            var getDecor = GetMethodId(windowClass, "getDecorView", "()Landroid/view/View;");
            decor = getDecor == 0 ? 0 : CallObject(window, getDecor);
            if (decor == 0)
            {
                return 0;
            }

            viewClass = GetObjectClass(decor);
            var getInsets = GetMethodId(viewClass, "getRootWindowInsets", "()Landroid/view/WindowInsets;");
            insets = getInsets == 0 ? 0 : CallObject(decor, getInsets);
            if (insets == 0)
            {
                return 0;
            }

            insetsClass = GetObjectClass(insets);
            var getInsetsOf = GetMethodId(insetsClass, "getInsets", "(I)Landroid/graphics/Insets;");
            // Only while the window says the keyboard is visible: the inset can be non-zero while it is hidden, such as during a rotation.
            var isVisible = GetMethodId(insetsClass, "isVisible", "(I)Z");
            if (isVisible != 0 && !CallBool(insets, isVisible, 8))
            {
                return 0;
            }

            typed = getInsetsOf == 0 ? 0 : CallObject(insets, getInsetsOf, 8); // WindowInsets.Type.ime()
            if (typed == 0)
            {
                return 0;
            }

            typedClass = GetObjectClass(typed);
            var bottom = GetFieldId(typedClass, "bottom", "I");
            return bottom == 0 ? 0 : GetIntField(typed, bottom);
        }
        finally
        {
            DeleteLocal(typedClass);
            DeleteLocal(typed);
            DeleteLocal(insetsClass);
            DeleteLocal(insets);
            DeleteLocal(viewClass);
            DeleteLocal(decor);
            DeleteLocal(windowClass);
            DeleteLocal(window);
            DeleteLocal(activityClass);
        }
    }

    /// <summary>The display's rotation as <c>Surface.ROTATION_*</c> (0, 1, 2, 3), or -1 when the system will not say. Main thread only.</summary>
    public int GetDisplayRotation(nint activity)
    {
        if (activity == 0)
        {
            return -1;
        }

        nint activityClass = 0, manager = 0, managerClass = 0, display = 0, displayClass = 0;
        try
        {
            activityClass = GetObjectClass(activity);
            var getManager = GetMethodId(activityClass, "getWindowManager", "()Landroid/view/WindowManager;");
            manager = getManager == 0 ? 0 : CallObject(activity, getManager);
            if (manager == 0)
            {
                return -1;
            }

            managerClass = GetObjectClass(manager);
            var getDisplay = GetMethodId(managerClass, "getDefaultDisplay", "()Landroid/view/Display;");
            display = getDisplay == 0 ? 0 : CallObject(manager, getDisplay);
            if (display == 0)
            {
                return -1;
            }

            displayClass = GetObjectClass(display);
            var getRotation = GetMethodId(displayClass, "getRotation", "()I");
            return getRotation == 0 ? -1 : CallInt(display, getRotation);
        }
        finally
        {
            DeleteLocal(displayClass);
            DeleteLocal(display);
            DeleteLocal(managerClass);
            DeleteLocal(manager);
            DeleteLocal(activityClass);
        }
    }

    /// <summary>
    /// The character a key produces in the device's layout (<c>KeyCharacterMap.load(deviceId).get(keyCode, metaState)</c>), or 0 for
    /// keys that type nothing. Dead keys and combining accents give 0 as well.
    /// </summary>
    public int GetUnicodeChar(int deviceId, int keyCode, int metaState)
    {
        nint mapClass = 0, map = 0;
        try
        {
            mapClass = FindClass("android/view/KeyCharacterMap");
            if (mapClass == 0)
            {
                return 0;
            }

            var load = GetStaticMethodId(mapClass, "load", "(I)Landroid/view/KeyCharacterMap;");
            map = load == 0 ? 0 : CallStaticObject(mapClass, load, deviceId);
            if (map == 0)
            {
                return 0;
            }

            var get = GetMethodId(mapClass, "get", "(II)I");
            var c = get == 0 ? 0 : CallInt(map, get, keyCode, metaState);
            return c < 0 || (c & 0x80000000) != 0 ? 0 : c;
        }
        finally
        {
            DeleteLocal(map);
            DeleteLocal(mapClass);
        }
    }

    private nint MethodId(int index, nint cls, string name, string signature)
    {
        var n = System.Text.Encoding.UTF8.GetBytes(name + "\0");
        var s = System.Text.Encoding.UTF8.GetBytes(signature + "\0");
        fixed (byte* np = n)
        fixed (byte* sp = s)
        {
            return Checked(((delegate* unmanaged<nint, nint, byte*, byte*, nint>)Table[index])(_env, cls, np, sp));
        }
    }

    private bool Pending() => ((delegate* unmanaged<nint, byte>)Table[ExceptionCheckIndex])(_env) != 0;

    private void Clear()
    {
        if (Pending())
        {
            Threw = true;
            var ex = _describing ? 0 : ((delegate* unmanaged<nint, nint>)Table[ExceptionOccurredIndex])(_env);
            ((delegate* unmanaged<nint, void>)Table[ExceptionClearIndex])(_env);
            if (ex != 0)
            {
                LastException = Describe(ex);
            }
        }
    }

    private bool _describing;

    // The throwable's toString(), for a message that says what the system refused. Best effort: any failure here leaves the text empty.
    private string? Describe(nint throwable)
    {
        _describing = true;
        try
        {
            var cls = ((delegate* unmanaged<nint, nint, nint>)Table[GetObjectClassIndex])(_env, throwable);
            var toString = MethodId(GetMethodIdIndex, cls, "toString", "()Ljava/lang/String;");
            var text = toString == 0 ? 0 : ((delegate* unmanaged<nint, nint, nint, long*, nint>)Table[CallObjectMethodAIndex])(_env, throwable, toString, null);
            if (Pending())
            {
                ((delegate* unmanaged<nint, void>)Table[ExceptionClearIndex])(_env);
                text = 0;
            }

            var result = text == 0 ? null : GetString(text);
            DeleteLocal(text);
            DeleteLocal(cls);
            DeleteLocal(throwable);
            return result;
        }
        finally
        {
            _describing = false;
        }
    }

    /// <summary>The <c>toString()</c> of the last Java exception a call raised and this wrapper cleared (for example <c>java.lang.IllegalStateException</c> and its message); null when none was recorded.</summary>
    public string? LastException { get; private set; }

    /// <summary>True once any call on this environment raised (and cleared) a Java exception since <see cref="ResetThrew"/>; lets a caller tell a failed call from a call that returned 0.</summary>
    public bool Threw { get; private set; }

    /// <summary>Forgets earlier exceptions before a call whose failure matters.</summary>
    public void ResetThrew() => Threw = false;

    /// <summary>Calls an instance method returning a long.</summary>
    public long CallLong(nint obj, nint method, params ReadOnlySpan<long> args)
    {
        fixed (long* a = args)
        {
            var r = ((delegate* unmanaged<nint, nint, nint, long*, long>)Table[CallLongMethodAIndex])(_env, obj, method, a);
            Clear();
            return r;
        }
    }

    /// <summary>Reads a long field.</summary>
    public long GetLongField(nint obj, nint field)
    {
        var r = ((delegate* unmanaged<nint, nint, nint, long>)Table[GetLongFieldIndex])(_env, obj, field);
        Clear();
        return r;
    }

    /// <summary>The length of a Java array.</summary>
    public int GetArrayLength(nint array)
    {
        var r = ((delegate* unmanaged<nint, nint, int>)Table[GetArrayLengthIndex])(_env, array);
        Clear();
        return r;
    }

    /// <summary>A new Java <c>byte[]</c> holding a copy of <paramref name="data"/> (a new local reference), or 0 when the VM could not allocate it.</summary>
    public nint NewByteArray(ReadOnlySpan<byte> data)
    {
        var array = Checked(((delegate* unmanaged<nint, int, nint>)Table[NewByteArrayIndex])(_env, data.Length));
        if (array == 0)
        {
            return 0;
        }

        fixed (byte* p = data)
        {
            ((delegate* unmanaged<nint, nint, int, int, byte*, void>)Table[SetByteArrayRegionIndex])(_env, array, 0, data.Length, p);
        }

        Clear();
        return array;
    }

    /// <summary>Copies a Java <c>byte[]</c> out, or returns null when it is longer than <paramref name="maxBytes"/>.</summary>
    public byte[]? GetByteArrayBounded(nint array, int maxBytes)
    {
        if (array == 0)
        {
            return null;
        }

        var length = GetArrayLength(array);
        if (length < 0 || length > maxBytes)
        {
            return null;
        }

        var bytes = new byte[length];
        fixed (byte* p = bytes)
        {
            ((delegate* unmanaged<nint, nint, int, int, byte*, void>)Table[GetByteArrayRegionIndex])(_env, array, 0, length, p);
        }

        Clear();
        return bytes;
    }

    /// <summary>An element of an object array (a new local reference).</summary>
    public nint GetObjectArrayElement(nint array, int index) => Checked(((delegate* unmanaged<nint, nint, int, nint>)Table[GetObjectArrayElementIndex])(_env, array, index));

    /// <summary>The address of a direct <c>java.nio.ByteBuffer</c>'s memory, or 0 when the buffer is not direct.</summary>
    public nint GetDirectBufferAddress(nint buffer)
    {
        var r = ((delegate* unmanaged<nint, nint, nint>)Table[GetDirectBufferAddressIndex])(_env, buffer);
        Clear();
        return r;
    }

    // A call that raised a Java exception returns 0 and leaves the exception pending, which would abort the next JNI call.
    private nint Checked(nint result)
    {
        if (Pending())
        {
            Clear();
            return 0;
        }

        return result;
    }
}
