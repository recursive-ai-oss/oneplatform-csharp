namespace OnePlatform;

/// <summary>
/// The Android backend: one window that is the activity's drawing surface. It runs on the app thread; the activity host hands it the
/// callbacks the system made as commands, and the input queue to read.
/// </summary>
internal sealed unsafe class AndroidBackend : PlatformBackend
{
    private readonly AndroidActivityHost _host;
    private readonly Dictionary<int, int> _pads = [];
    private readonly Dictionary<int, float[]> _padAxes = [];
    private readonly float[] _lastX = new float[32];
    private readonly float[] _lastY = new float[32];
    private int _nextPadId = 1;
    private AndroidWindow? _window;
    private bool _lossPending;
    private int _mouseButtons;

    public AndroidBackend(PlatformApp app, AndroidActivityHost host)
        : base(app)
    {
        _host = host;
    }

    public override PlatformBackendKind Kind => PlatformBackendKind.Android;

    public override bool ClipboardAvailable => _host.HasActivityHooks;

    public override System.Threading.Tasks.Task<PermissionStatus> Permission(PermissionKind permission, bool request, System.Threading.CancellationToken cancellation)
    {
        var current = _host.PermissionState(permission);
        return !request || current is PermissionStatus.Granted or PermissionStatus.Unavailable
            ? System.Threading.Tasks.Task.FromResult(current)
            : _host.RequestPermission(permission).WaitAsync(cancellation);
    }

    internal override IAppearanceSource? CreateAppearanceSource() => new AndroidAppearanceSource(_host);

    internal override PowerProvider CreatePower(PlatformApp app) => new AndroidPower(app, _host);

    public override string? ClipboardGet(ClipboardSelection selection) => _host.ClipboardGet();

    public override bool ClipboardSet(ClipboardSelection selection, string text) => _host.ClipboardSet(text);

    // Android's clipboard carries text and HTML (ClipData.newHtmlText); file lists need content URIs a plain path cannot make, so they are not offered.
    // Images travel as content URIs served by the app's clip provider (see docs/mobile.md); ClipData has no inline bytes.
    public override byte[]? ClipboardGetData(ClipboardSelection selection, string mime) =>
        mime.Equals(ClipboardFormats.Png, StringComparison.OrdinalIgnoreCase) ? _host.ClipboardGetImage() :
        mime.Equals(ClipboardFormats.Html, StringComparison.OrdinalIgnoreCase) ? (_host.ClipboardGetHtml() is { } h ? System.Text.Encoding.UTF8.GetBytes(h) : null) : base.ClipboardGetData(selection, mime);

    public override bool ClipboardSetFormats(ClipboardSelection selection, IReadOnlyList<ClipboardFormat> formats)
    {
        byte[]? text = null, html = null;
        foreach (var f in formats)
        {
            if (f.Mime.Equals(ClipboardFormats.Png, StringComparison.OrdinalIgnoreCase))
            {
                // One clip holds one kind of item; the image wins over text offered beside it.
                return _host.ClipboardSetImage(f.Data);
            }

            if (f.Mime.Equals(ClipboardFormats.Text, StringComparison.OrdinalIgnoreCase))
            {
                text = f.Data;
            }
            else if (f.Mime.Equals(ClipboardFormats.Html, StringComparison.OrdinalIgnoreCase))
            {
                html = f.Data;
            }
        }

        if (html is not null)
        {
            // newHtmlText needs a plain alternative; the markup stands in when the caller gave none.
            var plain = text is null ? System.Text.Encoding.UTF8.GetString(html) : System.Text.Encoding.UTF8.GetString(text);
            return _host.ClipboardSetHtml(plain, System.Text.Encoding.UTF8.GetString(html));
        }

        return text is not null && _host.ClipboardSet(System.Text.Encoding.UTF8.GetString(text));
    }

    public override void OpenUrl(string url) => _host.OpenUrl(url);

    public override void Share(ShareRequest request) => _host.Share(request);

    public override System.Threading.Tasks.Task<ShareResult> ShareAsync(ShareRequest request, Window? owner, System.Threading.CancellationToken cancellation) =>
        _host.ShareAsync(request, cancellation);

    public override Window CreateWindow(WindowOptions options, int id)
    {
        if (_window is not null)
        {
            throw new PlatformException("An Android app has one window: the activity's surface.");
        }

        // The surface arrives a moment after the activity starts; the first frame needs its size.
        var have = _host.WaitForFirstSurface(5000);
        _window = new AndroidWindow(App, id, options, _host);
        Pump(0);
        if (!have)
        {
            // No surface yet (the app started in the background): the window keeps the requested size until one arrives.
            _window.UpdateScale(_host.Density);
        }

        return _window;
    }

    public override void Wake() => _host.WakeLooper();

    public override void Pump(int timeoutMilliseconds)
    {
        if (_lossPending)
        {
            // The app has handled the SurfaceLost event by now (it drops its swapchain when it sees it); let the system go on.
            _lossPending = false;
            _host.SurfaceLossHandled();
        }

        var timeout = Math.Max(0, timeoutMilliseconds);
        while (true)
        {
            var result = AndroidNative.ALooper_pollOnce(timeout, null, null, null);
            timeout = 0;
            while (_host.TryDequeue(out var command))
            {
                Apply(command);
            }

            _host.DrainInput(HandleInput);
            if (result is AndroidNative.LooperPollTimeout or AndroidNative.LooperPollError)
            {
                break;
            }
        }
    }

    public override void Dispose()
    {
        _window = null;
        base.Dispose();
    }

    private AndroidShell? _documents;

    // The record is the picker's own, so it is read by the same bounded parser and becomes the same PickedFile.
    private void PostDocuments(string reply)
    {
        try
        {
            _documents ??= new AndroidShell(_host);
        }
        catch (MobileCapabilityException e)
        {
            Console.Error.WriteLine("oneplatform: a document was offered but cannot be read: " + e.Message);
            return;
        }

        foreach (var r in Shell.PickerRecords.Parse(reply))
        {
            if (!r.IsFolder)
            {
                App.PostDocument(Shell.OpenedDocument.FromPicked(_documents.Wrap(r)));
            }
        }
    }

    private void Apply(AndroidActivityHost.Command c)
    {
        switch (c.Kind)
        {
            case AndroidActivityHost.CommandKind.Work:
                // Work an accessibility service's request handed to the app thread.
                c.Work?.Invoke();
                break;
            case AndroidActivityHost.CommandKind.Resume:
                AppearanceHints.Raise(); // the animation scale is changed in system settings, which pauses the app
                App.Post(new PlatformEvent { Kind = PlatformEventKind.AppLifecycle, Lifecycle = AppLifecycleState.Resumed });
                break;
            case AndroidActivityHost.CommandKind.Pause:
                App.Post(new PlatformEvent { Kind = PlatformEventKind.AppLifecycle, Lifecycle = AppLifecycleState.Paused });
                break;
            case AndroidActivityHost.CommandKind.Url:
                _ = App.PostUrl(c.Text ?? "");
                break;
            case AndroidActivityHost.CommandKind.Document:
                PostDocuments(c.Text ?? "");
                break;
            case AndroidActivityHost.CommandKind.LowMemory:
                App.Post(new PlatformEvent { Kind = PlatformEventKind.AppLifecycle, Lifecycle = AppLifecycleState.LowMemory });
                break;
            case AndroidActivityHost.CommandKind.Focus:
                _window?.SetFocus(c.A != 0);
                break;
            case AndroidActivityHost.CommandKind.WindowCreated:
                _window?.SetSurface(c.Pointer, _host.Density);
                break;
            case AndroidActivityHost.CommandKind.WindowResized:
                _window?.Resize(c.Pointer);
                break;
            case AndroidActivityHost.CommandKind.WindowDestroyed:
                if (_window is not null && _window.ClearSurface(c.Pointer))
                {
                    _lossPending = true;
                }
                else
                {
                    // A surface that was replaced before this command ran: nothing of ours uses it.
                    _host.SurfaceLossHandled();
                }

                break;
            case AndroidActivityHost.CommandKind.ConfigurationChanged:
                _window?.UpdateScale(_host.Density);
                AppearanceHints.Raise(); // night mode and font scale are part of the configuration
                break;
            case AndroidActivityHost.CommandKind.Insets:
                _window?.SetSafeArea(c.Insets);
                if (c.A >= 0)
                {
                    _window?.SetKeyboard(c.A);
                }

                _window?.SetRotation(_host.ReadRotation());
                break;
            case AndroidActivityHost.CommandKind.Keyboard:
                if (c.A == 0)
                {
                    // The keyboard is gone (the user pressed Back, or the field was hidden): the next SetTextInput(true) shows it again.
                    _window?.ForgetShownKeyboard();
                }

                _window?.SetKeyboard(c.A);
                break;
            case AndroidActivityHost.CommandKind.TextCommit:
                if (_window is not null && c.Text is not null)
                {
                    App.Post(new PlatformEvent { Kind = PlatformEventKind.TextComposition, WindowId = _window.Id, Text = "", CursorStart = -1, CursorEnd = -1 });
                    App.Post(new PlatformEvent { Kind = PlatformEventKind.TextInput, WindowId = _window.Id, Text = c.Text });
                }

                break;
            case AndroidActivityHost.CommandKind.Composition:
                if (_window is not null && c.Text is not null)
                {
                    App.Post(new PlatformEvent { Kind = PlatformEventKind.TextComposition, WindowId = _window.Id, Text = c.Text, CursorStart = c.A, CursorEnd = c.B });
                }

                break;
            case AndroidActivityHost.CommandKind.EditorAction:
                if (_window is not null)
                {
                    // The action key (Done, Go, Next ...) is Enter to the app, whatever its label.
                    App.Post(new PlatformEvent { Kind = PlatformEventKind.KeyDown, WindowId = _window.Id, Key = Key.Enter });
                    App.Post(new PlatformEvent { Kind = PlatformEventKind.KeyUp, WindowId = _window.Id, Key = Key.Enter });
                }

                break;
            case AndroidActivityHost.CommandKind.Destroy:
                App.Post(new PlatformEvent { Kind = PlatformEventKind.QuitRequested });
                break;
        }
    }

    // ---- input events ----

    // Returns whether the app used the event (false lets the system act on it, as it does for the volume keys).
    private bool HandleInput(nint ev)
    {
        var window = _window;
        if (window is null)
        {
            return false;
        }

        var source = AndroidNative.AInputEvent_getSource(ev);
        return AndroidNative.AInputEvent_getType(ev) switch
        {
            AndroidNative.EventTypeKey => HandleKey(ev, window, source),
            AndroidNative.EventTypeMotion => HandleMotion(ev, window, source),
            _ => false,
        };
    }

    private bool HandleKey(nint ev, AndroidWindow window, int source)
    {
        var action = AndroidNative.AKeyEvent_getAction(ev);
        if (action is not (AndroidNative.KeyActionDown or AndroidNative.KeyActionUp))
        {
            return false;
        }

        var down = action == AndroidNative.KeyActionDown;
        var code = AndroidNative.AKeyEvent_getKeyCode(ev);
        var meta = AndroidNative.AKeyEvent_getMetaState(ev);
        var device = AndroidNative.AInputEvent_getDeviceId(ev);
        var repeat = AndroidNative.AKeyEvent_getRepeatCount(ev) > 0;

        if (code == AndroidKeys.KeyBack)
        {
            if (!down)
            {
                App.Post(new PlatformEvent { Kind = PlatformEventKind.BackRequested, WindowId = window.Id });
            }

            return true;
        }

        if ((source & AndroidNative.SourceGamepad) == AndroidNative.SourceGamepad || AndroidKeys.IsDigitalTrigger(code))
        {
            if (AndroidKeys.IsDigitalTrigger(code))
            {
                return true;
            }

            if (AndroidKeys.ToGamepadButton(code) is { } button)
            {
                var pad = PadFor(device);
                App.Post(new PlatformEvent { Kind = down ? PlatformEventKind.GamepadButtonDown : PlatformEventKind.GamepadButtonUp, GamepadId = pad, GamepadButton = button });
                return true;
            }
        }

        var key = AndroidKeys.ToKey(code);
        if (key == Key.Unknown)
        {
            // Volume, camera and the like stay with the system.
            return false;
        }

        var mods = AndroidKeys.ToModifiers(meta);
        App.Post(new PlatformEvent { Kind = down ? PlatformEventKind.KeyDown : PlatformEventKind.KeyUp, WindowId = window.Id, Key = key, Modifiers = mods, IsRepeat = down && repeat });

        // Text comes from the device's key layout. This is how a soft keyboard's letters arrive when the activity has no text editor of
        // its own, and how `adb shell input text` types (see docs/interfaces/platform.md, "Android").
        if (down && (mods & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) == 0 && _host.GameJni is { } jni)
        {
            var ch = jni.GetUnicodeChar(device, code, meta);
            if (ch >= 0x20 && ch != 0x7f)
            {
                App.Post(new PlatformEvent { Kind = PlatformEventKind.TextInput, WindowId = window.Id, Text = char.ConvertFromUtf32(ch), Modifiers = mods });
            }
        }

        return true;
    }

    private bool HandleMotion(nint ev, AndroidWindow window, int source)
    {
        if ((source & AndroidNative.SourceJoystick) == AndroidNative.SourceJoystick)
        {
            HandleJoystick(ev);
            return true;
        }

        var action = AndroidNative.AMotionEvent_getAction(ev);
        var kind = action & AndroidNative.MotionActionMask;
        var index = (nuint)((action & AndroidNative.MotionActionPointerIndexMask) >> AndroidNative.MotionActionPointerIndexShift);

        if ((source & AndroidNative.SourceMouse) == AndroidNative.SourceMouse && AndroidNative.AMotionEvent_getToolType(ev, 0) == AndroidNative.ToolTypeMouse)
        {
            HandleMouse(ev, window, kind);
            return true;
        }

        // A pen on the screen reports the touch screen and the stylus source together; a finger the touch screen alone.
        if ((source & AndroidNative.SourceTouchscreen) != AndroidNative.SourceTouchscreen)
        {
            return false;
        }

        switch (kind)
        {
            case AndroidNative.MotionDown:
            case AndroidNative.MotionPointerDown:
                Touch(ev, window, PlatformEventKind.TouchDown, index);
                break;
            case AndroidNative.MotionUp:
            case AndroidNative.MotionPointerUp:
                Touch(ev, window, PlatformEventKind.TouchUp, index);
                break;
            case AndroidNative.MotionMove:
                var count = AndroidNative.AMotionEvent_getPointerCount(ev);
                for (nuint i = 0; i < count; i++)
                {
                    var id = AndroidNative.AMotionEvent_getPointerId(ev, i);
                    var x = AndroidNative.AMotionEvent_getX(ev, i);
                    var y = AndroidNative.AMotionEvent_getY(ev, i);
                    if ((uint)id < (uint)_lastX.Length && _lastX[id] == x && _lastY[id] == y)
                    {
                        continue;
                    }

                    Touch(ev, window, PlatformEventKind.TouchMove, i);
                }

                break;
            case AndroidNative.MotionCancel:
                var live = AndroidNative.AMotionEvent_getPointerCount(ev);
                for (nuint i = 0; i < live; i++)
                {
                    Touch(ev, window, PlatformEventKind.TouchCancel, i);
                }

                break;
        }

        return true;
    }

    private void Touch(nint ev, AndroidWindow window, PlatformEventKind kind, nuint index)
    {
        var id = AndroidNative.AMotionEvent_getPointerId(ev, index);
        var x = AndroidNative.AMotionEvent_getX(ev, index);
        var y = AndroidNative.AMotionEvent_getY(ev, index);
        if ((uint)id < (uint)_lastX.Length)
        {
            _lastX[id] = x;
            _lastY[id] = y;
        }

        App.Post(new PlatformEvent
        {
            Kind = kind,
            WindowId = window.Id,
            TouchId = id,
            X = x,
            Y = y,
            Pressure = kind is PlatformEventKind.TouchUp or PlatformEventKind.TouchCancel ? 0f : Math.Clamp(AndroidNative.AMotionEvent_getPressure(ev, index), 0f, 1f),
            PointerType = AndroidInputMap.Pointer(AndroidNative.AMotionEvent_getToolType(ev, index)),
        });

        // A floating action mode closes when the user touches outside it, but touches reach this window through the native input queue, not
        // the view hierarchy that mode watches, so the same rule is applied here.
        if (kind == PlatformEventKind.TouchDown)
        {
            window.DismissTextMenuOnTouch();
        }
    }

    private void HandleMouse(nint ev, AndroidWindow window, int kind)
    {
        var x = AndroidNative.AMotionEvent_getX(ev, 0);
        var y = AndroidNative.AMotionEvent_getY(ev, 0);
        var buttons = AndroidNative.AMotionEvent_getButtonState(ev);
        if (kind == AndroidNative.MotionScroll)
        {
            App.Post(new PlatformEvent
            {
                Kind = PlatformEventKind.PointerWheel,
                WindowId = window.Id,
                DeltaX = AndroidNative.AMotionEvent_getAxisValue(ev, AndroidNative.AxisHScroll, 0),
                DeltaY = AndroidNative.AMotionEvent_getAxisValue(ev, AndroidNative.AxisVScroll, 0),
            });
            return;
        }

        App.Post(new PlatformEvent { Kind = PlatformEventKind.PointerMoved, WindowId = window.Id, X = x, Y = y });
        Transition(window, buttons, AndroidNative.ButtonPrimary, MouseButton.Left, x, y);
        Transition(window, buttons, AndroidNative.ButtonSecondary, MouseButton.Right, x, y);
        Transition(window, buttons, AndroidNative.ButtonTertiary, MouseButton.Middle, x, y);
        _mouseButtons = buttons;
    }

    private void Transition(AndroidWindow window, int now, int flag, MouseButton button, float x, float y)
    {
        var was = (_mouseButtons & flag) != 0;
        var isNow = (now & flag) != 0;
        if (was != isNow)
        {
            App.Post(new PlatformEvent { Kind = isNow ? PlatformEventKind.PointerButtonDown : PlatformEventKind.PointerButtonUp, WindowId = window.Id, Button = button, X = x, Y = y });
        }
    }

    // Android already presents pads in the standard layout (A south, B east, sticks X/Y and Z/RZ, triggers, hat).
    private void HandleJoystick(nint ev)
    {
        var pad = PadFor(AndroidNative.AInputEvent_getDeviceId(ev));
        var v = _padAxes[pad];
        var dead = App.Options.StickDeadZone;

        float Axis(int axis) => AndroidNative.AMotionEvent_getAxisValue(ev, axis, 0);
        float Stick(float value) => Math.Abs(value) < dead ? 0f : value;

        var rx = Axis(AndroidNative.AxisZ);
        var ry = Axis(AndroidNative.AxisRz);
        if (rx == 0 && ry == 0)
        {
            rx = Axis(AndroidNative.AxisRx);
            ry = Axis(AndroidNative.AxisRy);
        }

        Set(pad, v, GamepadAxis.LeftX, Stick(Axis(AndroidNative.AxisX)));
        Set(pad, v, GamepadAxis.LeftY, Stick(Axis(AndroidNative.AxisY)));
        Set(pad, v, GamepadAxis.RightX, Stick(rx));
        Set(pad, v, GamepadAxis.RightY, Stick(ry));
        var lt = Math.Max(Axis(AndroidNative.AxisLTrigger), Axis(AndroidNative.AxisBrake));
        var rt = Math.Max(Axis(AndroidNative.AxisRTrigger), Axis(AndroidNative.AxisGas));
        var tdead = App.Options.TriggerDeadZone;
        Set(pad, v, GamepadAxis.LeftTrigger, lt < tdead ? 0f : lt);
        Set(pad, v, GamepadAxis.RightTrigger, rt < tdead ? 0f : rt);
    }

    private void Set(int pad, float[] cache, GamepadAxis axis, float value)
    {
        if (cache[(int)axis] == value)
        {
            return;
        }

        cache[(int)axis] = value;
        App.Post(new PlatformEvent { Kind = PlatformEventKind.GamepadAxisMoved, GamepadId = pad, GamepadAxis = axis, Value = value });
    }

    private int PadFor(int deviceId)
    {
        if (_pads.TryGetValue(deviceId, out var id))
        {
            return id;
        }

        id = _nextPadId++;
        _pads[deviceId] = id;
        _padAxes[id] = new float[6];
        App.Gamepads.RegisterSynthetic(id, "Android gamepad " + deviceId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return id;
    }
}

/// <summary>The activity's drawing surface as a platform window.</summary>
internal sealed class AndroidWindow : Window
{
    private readonly AndroidActivityHost _host;
    private nint _surface;

    public AndroidWindow(PlatformApp app, int id, WindowOptions options, AndroidActivityHost host)
        : base(app, id)
    {
        _host = host;
        Width = options.Width;
        Height = options.Height;
        Title = options.Title;
        IsFocused = true;
        SetSystemBars(options.SystemBars);
        SetSystemBarStyle(options.SystemBarStyle);
        host.AutofillFilled = (id, text) =>
        {
            // Only fields the app described can be filled: an id the app no longer has is dropped.
            if (HasAutofillField(AutofillFields, id))
            {
                PostAutofillFill(id, text);
            }
        };
        host.TextMenuChosen = ChooseTextMenuItem;
        host.TextMenuDismissed = ReportTextEditDismissed;
    }

    // ---- autofill: the activity's AfView describes the fields to the system's autofill framework (OnePlatformActivity.opAutofill) ----

    public override AutofillCapabilities Autofill => _host.AutofillSupported
        ? new AutofillCapabilities(AutofillSupport.Hints | AutofillSupport.Fill | AutofillSupport.Save, AutofillCapabilities.MaskOf(h => AutofillMaps.Android(h) is not null), "List and date fields are described as text.")
        : AutofillCapabilities.None;

    private protected override void ApplyAutofill() => _host.SetAutofill(AutofillMaps.EncodeAndroid(AutofillFields), AutofillFocusedId);

    private protected override void ApplyAutofillEnd(bool commit) => _host.EndAutofill(commit);

    // ---- floating text menu: ActionMode.TYPE_FLOATING in the activity (see OnePlatformActivity.opShowTextMenu) ----

    // Menu item ids the activity uses for the standard actions; custom items keep their own ids (100 and up).
    private static readonly (TextEditActions Flag, TextEditAction Action, int Id)[] StandardItems =
    {
        (TextEditActions.Cut, TextEditAction.Cut, 1),
        (TextEditActions.Copy, TextEditAction.Copy, 2),
        (TextEditActions.Paste, TextEditAction.Paste, 3),
        (TextEditActions.SelectAll, TextEditAction.SelectAll, 4),
        (TextEditActions.Share, TextEditAction.Share, 5),
    };

    public override bool IsTextEditMenuSupported => _host.HasTextMenu;

    private protected override void ShowTextEditMenuCore(in TextEditMenu menu, ScreenRect anchor)
    {
        var standard = 0;
        foreach (var (flag, _, id) in StandardItems)
        {
            if (menu.Standard.HasFlag(flag))
            {
                standard |= 1 << id;
            }
        }

        // Custom items travel as "id US label" records separated by RS; Look Up has no Android counterpart and is left out.
        var extras = new System.Text.StringBuilder();
        if (menu.Extra is { } extra)
        {
            foreach (var item in extra)
            {
                extras.Append(item.Id).Append('\u001F').Append(item.Label.Replace('\u001F', ' ').Replace('\u001E', ' ')).Append('\u001E');
            }
        }

        _host.ShowTextMenu(standard, extras.ToString(), anchor.X, anchor.Y, anchor.X + anchor.Width, anchor.Y + anchor.Height);
    }

    private protected override void HideTextEditMenuCore() => _host.HideTextMenu();

    internal void DismissTextMenuOnTouch()
    {
        if (TextEditMenuVisible)
        {
            _host.HideTextMenu();
            ReportTextEditDismissed();
        }
    }

    private void ChooseTextMenuItem(int id)
    {
        foreach (var (_, action, standardId) in StandardItems)
        {
            if (standardId == id)
            {
                ReportTextEditChoice(new TextEditChoice(action));
                return;
            }
        }

        ReportTextEditChoice(new TextEditChoice(TextEditAction.Custom, id));
    }

    private protected override void ApplySystemBarStyle(SystemBarStyle style) => _host.SetSystemBarStyle(style);

    private protected override void ApplySystemBars(SystemBars bars)
    {
        _host.SetSystemBars(bars == SystemBars.Hidden);
        IsFullscreen = bars == SystemBars.Hidden;
    }

    public override NativeWindowHandle NativeHandle => _surface == 0 ? default : new NativeWindowHandle(NativeWindowKind.Android, 0, _surface);

    // Android's logical unit is the dp, 160 per inch; one logical unit of ours is one dp so touch targets keep their physical size.
    public void UpdateScale(int density) => ApplyScale(density / 160f);

    public void SetFocus(bool focused) => ApplyFocus(focused);

    public void SetSafeArea(EdgeInsets insets) => ApplySafeArea(insets);

    public void SetKeyboard(int height) => ApplyKeyboard(height);

    private protected override OnePlatform.Accessibility.IAccessibilityPlatform? CreateAccessibilityPlatform(OnePlatform.Accessibility.WindowAccessibility owner) =>
        AndroidAccessibility.IsAvailable(_host) ? new AndroidAccessibility(owner, _host) : null;

    public void SetRotation(int rotation) => ApplyOrientation(AndroidInputMap.Orientation(rotation, Width, Height));

    public override float DensityDpi => _host.Density;

    // ---- CPU presentation ----

    private byte[]? _image;
    private int _imageWidth;
    private int _imageHeight;

    public override bool CanPresentPixels => true;

    public override void PresentPixels(ReadOnlySpan<byte> bgra, int width, int height) => PresentCore(bgra, width, height, false, default);

    public override void PresentPixels(ReadOnlySpan<byte> bgra, int width, int height, ReadOnlySpan<PixelRect> dirty) => PresentCore(bgra, width, height, true, dirty);

    private void PresentCore(ReadOnlySpan<byte> bgra, int width, int height, bool partial, ReadOnlySpan<PixelRect> dirty)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        var need = checked(width * height * 4);
        ArgumentOutOfRangeException.ThrowIfLessThan(bgra.Length, need);
        var whole = !partial || _image is null || _image.Length != need || _imageWidth != width || _imageHeight != height;
        if (_image is null || _image.Length != need)
        {
            _image = new byte[need];
        }

        _imageWidth = width;
        _imageHeight = height;
        if (whole)
        {
            bgra[..need].CopyTo(_image);
            PixelBytesCopied += need;
            DrawImage(null);
            return;
        }

        var area = PixelRect.Bounds(dirty, width, height);
        if (!area.IsEmpty)
        {
            PixelBytesCopied += PixelRect.CopyArea(bgra, _image, width, area);
            DrawImage(area);
        }
    }

    // The window keeps the picture and draws it again whenever a new surface appears or the surface changes size.
    private void DrawImage(PixelRect? area = null)
    {
        if (_surface == 0 || _image is null)
        {
            return;
        }

        AndroidNativeWindowBuffer(area);
    }

    // With an area, the system is asked to lock only that region (ARect in native_window.h: left, top, right, bottom). Its buffers rotate,
    // so it answers with the region it needs drawn, which can be larger (or the whole surface); that answer is what is copied.
    private unsafe void AndroidNativeWindowBuffer(PixelRect? area)
    {
        // The system starts a native activity's surface at 16 bits per pixel; switch it to RGBA_8888 (format 1) before the first lock.
        if (AndroidNative.ANativeWindow_getFormat(_surface) is not (1 or 2))
        {
            _ = AndroidNative.ANativeWindow_setBuffersGeometry(_surface, 0, 0, 1);
        }

        ANativeWindowBuffer buffer;
        var rect = stackalloc int[4];
        if (area is { } a)
        {
            rect[0] = a.X;
            rect[1] = a.Y;
            rect[2] = a.Right;
            rect[3] = a.Bottom;
        }

        if (AndroidNative.ANativeWindow_lock(_surface, &buffer, area is null ? 0 : (nint)rect) != 0)
        {
            throw new PlatformException("The window's surface cannot be drawn into from the CPU: a GPU swapchain owns it, or the system has taken it away.");
        }

        try
        {
            // WINDOW_FORMAT_RGBA_8888 is 1 and RGBX_8888 is 2: four bytes per pixel in red, green, blue order.
            if (buffer.Format is not (1 or 2))
            {
                throw new PlatformException("The window's surface has pixel format " + buffer.Format.ToString(System.Globalization.CultureInfo.InvariantCulture) + ", which the CPU presenter cannot fill (it needs RGBA_8888 or RGBX_8888).");
            }

            var region = area is null ? PixelRect.Full(_imageWidth, _imageHeight) : new PixelRect(rect[0], rect[1], rect[2] - rect[0], rect[3] - rect[1]);
            AndroidInputMap.CopyBgraToRgba(_image, _imageWidth, _imageHeight, buffer.Bits, buffer.Width, buffer.Height, buffer.Stride, region);
        }
        finally
        {
            _ = AndroidNative.ANativeWindow_unlockAndPost(_surface);
        }
    }

    public void SetSurface(nint surface, int density)
    {
        _surface = surface;
        UpdateScale(density);
        Resize(surface);
        IsMinimized = false;
        App.Post(new PlatformEvent { Kind = PlatformEventKind.SurfaceCreated, WindowId = Id });
        if (_image is not null)
        {
            DrawImage();
        }
    }

    public void Resize(nint surface)
    {
        if (surface == 0 || surface != _surface)
        {
            return;
        }

        var w = AndroidNative.ANativeWindow_getWidth(surface);
        var h = AndroidNative.ANativeWindow_getHeight(surface);
        if (w > 0 && h > 0)
        {
            ApplySize(w, h);
            // The view was laid out again: hand the system the claim once more, for the new size.
            ApplyGestureClaims();
            if (_image is not null)
            {
                DrawImage();
            }
        }
    }

    // Android lets an app exclude at most 200 dp of height along each edge; the rest of the list is ignored by the system.
    public override int GestureClaimLimit => (int)(200 * Scale);

    private protected override void ApplyGestureClaims()
    {
        var claims = ClaimedGestureRegions;
        var ltrb = new int[claims.Count * 4];
        for (var i = 0; i < claims.Count; i++)
        {
            var r = claims[i];
            ltrb[i * 4] = Math.Max(0, r.X);
            ltrb[i * 4 + 1] = Math.Max(0, r.Y);
            ltrb[i * 4 + 2] = Math.Min(Width, r.X + r.Width);
            ltrb[i * 4 + 3] = Math.Min(Height, r.Y + r.Height);
        }

        _host.SetGestureRects(ltrb);
    }

    // Returns false when the destroyed surface is not the current one.
    public bool ClearSurface(nint surface)
    {
        if (_surface != surface)
        {
            return false;
        }

        _surface = 0;
        IsMinimized = true;
        App.Post(new PlatformEvent { Kind = PlatformEventKind.SurfaceLost, WindowId = Id });
        return true;
    }

    public override void SetTitle(string title) => Title = title;

    public override void RequestSize(int width, int height)
    {
        // The system decides the size of an app window.
    }

    public override void SetFullscreen(bool fullscreen)
    {
        SetSystemBars(fullscreen ? SystemBars.Hidden : SystemBars.Visible);
        // An Android app window always covers the screen; SafeArea says what to keep clear.
    }

    public override void Minimize()
    {
        // The user sends an app to the background, not the app.
    }

    public override void SetCursorHidden(bool hidden) => CursorHidden = hidden;

    public override void SetCursorLocked(bool locked)
    {
        // Pointer capture needs a Java view; a touch screen has no cursor to lock.
    }

    // What the keyboard was last shown for. SetTextInput(true) is also how an app moves the caret, so the keyboard is shown when a field
    // is activated, when its options change, or after the system took the keyboard away, not on every call.
    private TextInputOptions? _keyboardShownFor;

    internal void ForgetShownKeyboard() => _keyboardShownFor = null;

    private protected override void ApplyTextInput()
    {
        if (!TextInputActive)
        {
            _keyboardShownFor = null;
            _host.ShowKeyboard(false, TextInputOptions);
        }
        else if (_keyboardShownFor != TextInputOptions)
        {
            _host.ShowKeyboard(true, TextInputOptions);
            _keyboardShownFor = TextInputOptions;
        }
    }

    private protected override void DestroyNative() => AndroidNative.ANativeActivity_finish(_host.Activity);
}
