using System.Globalization;

namespace OnePlatform;

/// <summary>
/// The iOS backend: one window that is the app's scene, drawn through a <c>CAMetalLayer</c>. It runs on the app thread; the UIKit
/// callbacks on the main thread queue events (see <see cref="IosAppHost"/>) and this class turns them into platform events.
/// Gamepads come from the GameController framework and are read here, on the app thread, once per pump.
/// </summary>
internal sealed unsafe partial class IosBackend : PlatformBackend
{
    private readonly IosAppHost _host;
    private readonly List<IosEvent> _scratch = [];
    private readonly Dictionary<nint, IosPad> _pads = [];
    private readonly List<nint> _seen = [];
    private int _nextPadId = 1;
    private int _pausedCount;
    private int _resumedCount;
    private IosWindow? _window;

    public IosBackend(PlatformApp app, IosAppHost host)
        : base(app)
    {
        _host = host;
        if (app.Options.EnableGamepadDevices)
        {
            IosObjc.LoadFrameworks();
        }
    }

    public override PlatformBackendKind Kind => PlatformBackendKind.Ios;

    public override bool ClipboardAvailable => true;

    internal override IAppearanceSource? CreateAppearanceSource() => new IosAppearanceSource();

    internal override PowerProvider CreatePower(PlatformApp app) => new IosPower(app);

    public override System.Threading.Tasks.Task<PermissionStatus> Permission(PermissionKind permission, bool request, System.Threading.CancellationToken cancellation) =>
        OnePlatform.Cocoa.ApplePermissions.Run(permission, request, IosObjc.OnMainWait, cancellation);

    public override void Wake() => _host.Wake();

    public override void OpenUrl(string url) => IosShell.OpenUrl(url);

    public override void Share(ShareRequest request) => IosShell.Share(request.Text);

    public override System.Threading.Tasks.Task<ShareResult> ShareAsync(ShareRequest request, Window? owner, System.Threading.CancellationToken cancellation) =>
        IosShell.ShareAsync(request, cancellation);

    public override Window CreateWindow(WindowOptions options, int id)
    {
        if (_window is not null)
        {
            throw new PlatformException("An iOS app has one window: the scene's.");
        }

        if (!_host.WaitForScene(10000))
        {
            throw new PlatformException("The UIKit scene did not connect within 10 seconds, so there is no window to draw into.");
        }

        _window = new IosWindow(App, id, options, _host);
        if (_host.TryGetLayout(out var layout))
        {
            _window.ApplyLayout(layout);
        }

        Pump(0);
        return _window;
    }

    public override void Pump(int timeoutMilliseconds)
    {
        var pool = IosObjc.objc_autoreleasePoolPush();
        try
        {
            _scratch.Clear();
            _host.Drain(_scratch, Math.Max(0, timeoutMilliseconds));
            foreach (var e in _scratch)
            {
                Apply(e);
            }

            if (App.Options.EnableGamepadDevices)
            {
                PollPads();
            }
        }
        finally
        {
            IosObjc.objc_autoreleasePoolPop(pool);
        }
    }

    private void Apply(in IosEvent e)
    {
        if (e.Kind == IosEventKind.Work)
        {
            // Work the main thread handed to the app thread (an accessibility client's request); it does not need the window.
            e.Work?.Invoke();
            return;
        }

        var window = _window;
        if (window is null)
        {
            return;
        }

        switch (e.Kind)
        {
            case IosEventKind.TouchDown or IosEventKind.TouchMove or IosEventKind.TouchUp or IosEventKind.TouchCancel when e.Flag:
                // A trackpad or mouse on an iPad: a pointer, not a finger.
                App.Post(new PlatformEvent { Kind = PlatformEventKind.PointerMoved, WindowId = window.Id, X = e.X, Y = e.Y, PointerType = PointerKind.Mouse });
                if (e.Kind != IosEventKind.TouchMove)
                {
                    App.Post(new PlatformEvent
                    {
                        Kind = e.Kind == IosEventKind.TouchDown ? PlatformEventKind.PointerButtonDown : PlatformEventKind.PointerButtonUp,
                        WindowId = window.Id,
                        Button = MouseButton.Left,
                        X = e.X,
                        Y = e.Y,
                        PointerType = PointerKind.Mouse,
                    });
                }

                break;
            case IosEventKind.TouchDown or IosEventKind.TouchMove or IosEventKind.TouchUp or IosEventKind.TouchCancel:
                App.Post(new PlatformEvent
                {
                    Kind = e.Kind switch
                    {
                        IosEventKind.TouchDown => PlatformEventKind.TouchDown,
                        IosEventKind.TouchMove => PlatformEventKind.TouchMove,
                        IosEventKind.TouchUp => PlatformEventKind.TouchUp,
                        _ => PlatformEventKind.TouchCancel,
                    },
                    WindowId = window.Id,
                    TouchId = e.Id,
                    X = e.X,
                    Y = e.Y,
                    Pressure = e.Pressure,
                    PointerType = e.Pointer,
                });
                break;
            case IosEventKind.Keyboard:
                window.SetKeyboard(e.Height);
                break;
            case IosEventKind.KeyDown or IosEventKind.KeyUp:
                App.Post(new PlatformEvent
                {
                    Kind = e.Kind == IosEventKind.KeyDown ? PlatformEventKind.KeyDown : PlatformEventKind.KeyUp,
                    WindowId = window.Id,
                    Key = e.Key,
                    Modifiers = e.Modifiers,
                    IsRepeat = e.Repeat,
                });
                break;
            case IosEventKind.Text:
                App.Post(new PlatformEvent { Kind = PlatformEventKind.TextInput, WindowId = window.Id, Text = e.Text, Modifiers = e.Modifiers });
                break;
            case IosEventKind.Autofill:
                if (e.Text is { Length: > 0 } filled && Window.HasAutofillField(window.AutofillFields, e.Id))
                {
                    App.Post(new PlatformEvent { Kind = PlatformEventKind.AutofillFill, WindowId = window.Id, FieldId = e.Id, Text = filled });
                }

                break;
            case IosEventKind.Composition:
                App.Post(new PlatformEvent { Kind = PlatformEventKind.TextComposition, WindowId = window.Id, Text = e.Text, CursorStart = e.CursorStart, CursorEnd = e.CursorEnd });
                break;
            case IosEventKind.Layout:
                window.ApplyLayout(e);
                break;
            case IosEventKind.Paused:
                // Nothing may be drawn once the app is in the background.
                window.SetMinimized(true);
                _pausedCount++;
                App.Post(new PlatformEvent { Kind = PlatformEventKind.AppLifecycle, Lifecycle = AppLifecycleState.Paused });
                break;
            case IosEventKind.Resumed:
                window.SetMinimized(false);
                _resumedCount++;
                App.Post(new PlatformEvent { Kind = PlatformEventKind.AppLifecycle, Lifecycle = AppLifecycleState.Resumed });
                break;
            case IosEventKind.Url:
                _ = App.PostUrl(e.Text ?? "");
                break;
            case IosEventKind.Document:
                App.PostDocument(Shell.OpenedDocument.FromPicked(IosMobileShell.ScopedDocument(e.Handle)));
                break;
            case IosEventKind.LowMemory:
                App.Post(new PlatformEvent { Kind = PlatformEventKind.AppLifecycle, Lifecycle = AppLifecycleState.LowMemory });
                break;
            case IosEventKind.Focus:
                window.SetFocus(e.Flag);
                break;
        }
    }

    // ---- clipboard ----

    public override string? ClipboardGet(ClipboardSelection selection)
    {
        string? text = null;
        IosObjc.OnMainWait(() =>
        {
            var board = IosObjc.Obj(IosObjc.Cls("UIPasteboard"), IosObjc.Sel("generalPasteboard"));
            var s = IosObjc.Obj(board, IosObjc.Sel("string"));
            text = s == 0 ? null : IosObjc.ToManaged(s);
        });
        return text;
    }

    public override bool ClipboardSet(ClipboardSelection selection, string text)
    {
        IosObjc.OnMainWait(() =>
        {
            var board = IosObjc.Obj(IosObjc.Cls("UIPasteboard"), IosObjc.Sel("generalPasteboard"));
            IosObjc.Void(board, IosObjc.Sel("setString:"), IosObjc.NSString(text));
        });
        return true;
    }

    // UIPasteboard holds any type by its UTI; HTML is "public.html" and custom formats keep their media type as the type name. Files are not
    // offered: an iOS app reaches other apps' files through document pickers, not the pasteboard.
    private static string TypeFor(string mime) =>
        mime.Equals(ClipboardFormats.Html, StringComparison.OrdinalIgnoreCase) ? "public.html"
        : mime.Equals(ClipboardFormats.Png, StringComparison.OrdinalIgnoreCase) ? "public.png"
        : mime.ToLowerInvariant();

    [System.Runtime.InteropServices.LibraryImport("/System/Library/Frameworks/UIKit.framework/UIKit")]
    private static partial nint UIImagePNGRepresentation(nint image);

    public override byte[]? ClipboardGetData(ClipboardSelection selection, string mime)
    {
        if (mime.Equals(ClipboardFormats.Text, StringComparison.OrdinalIgnoreCase))
        {
            return base.ClipboardGetData(selection, mime);
        }

        if (mime.Equals(ClipboardFormats.UriList, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        byte[]? result = null;
        IosObjc.OnMainWait(() =>
        {
            var board = IosObjc.Obj(IosObjc.Cls("UIPasteboard"), IosObjc.Sel("generalPasteboard"));
            var data = IosObjc.Obj(board, IosObjc.Sel("dataForPasteboardType:"), IosObjc.NSString(TypeFor(mime)));
            if (data == 0 && mime.Equals(ClipboardFormats.Png, StringComparison.OrdinalIgnoreCase))
            {
                // A photo copied from Photos or a browser is JPEG or HEIC; UIKit decodes whatever it holds and writes it back as PNG.
                var image = IosObjc.Obj(board, IosObjc.Sel("image"));
                data = image == 0 ? 0 : UIImagePNGRepresentation(image);
            }

            if (data == 0)
            {
                return;
            }

            var length = (nuint)IosObjc.Int(data, IosObjc.Sel("length"));
            if (length > (nuint)PlatformClipboard.MaxDataBytes)
            {
                return;
            }

            result = new byte[(int)length];
            if (length > 0)
            {
                new ReadOnlySpan<byte>((void*)IosObjc.Obj(data, IosObjc.Sel("bytes")), result.Length).CopyTo(result);
            }
        });
        return result;
    }

    public override bool ClipboardSetFormats(ClipboardSelection selection, IReadOnlyList<ClipboardFormat> formats)
    {
        var any = false;
        IosObjc.OnMainWait(() =>
        {
            // One item carries every format, so a paste sees them together.
            var dict = IosObjc.Obj(IosObjc.Cls("NSMutableDictionary"), IosObjc.Sel("dictionary"));
            foreach (var f in formats)
            {
                if (f.Mime.Equals(ClipboardFormats.UriList, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var isString = f.Mime.Equals(ClipboardFormats.Text, StringComparison.OrdinalIgnoreCase) || f.Mime.Equals(ClipboardFormats.Html, StringComparison.OrdinalIgnoreCase);
                var type = f.Mime.Equals(ClipboardFormats.Text, StringComparison.OrdinalIgnoreCase) ? "public.utf8-plain-text" : TypeFor(f.Mime);
                nint value;
                if (isString)
                {
                    value = IosObjc.NSString(System.Text.Encoding.UTF8.GetString(f.Data));
                }
                else
                {
                    fixed (byte* p = f.Data)
                    {
                        value = IosObjc.Obj(IosObjc.Cls("NSData"), IosObjc.Sel("dataWithBytes:length:"), (nint)p, (nuint)f.Data.Length);
                    }
                }

                IosObjc.Void(dict, IosObjc.Sel("setObject:forKey:"), value, IosObjc.NSString(type));
                any = true;
            }

            if (any)
            {
                var board = IosObjc.Obj(IosObjc.Cls("UIPasteboard"), IosObjc.Sel("generalPasteboard"));
                var items = IosObjc.Obj(IosObjc.Cls("NSArray"), IosObjc.Sel("arrayWithObject:"), dict);
                IosObjc.Void(board, IosObjc.Sel("setItems:"), items);
            }
        });
        return any;
    }

    // ---- control surface ----

    public override string NativeCommand(string action, string? argument)
    {
        switch (action)
        {
            case "describe":
                var w = _window;
                if (w is null)
                {
                    return "{\"backend\":\"ios\",\"window\":false}";
                }

                var s = w.SafeArea;
                return string.Create(CultureInfo.InvariantCulture,
                    $"{{\"backend\":\"ios\",\"width\":{w.Width},\"height\":{w.Height},\"scale\":{w.Scale},\"safeArea\":{{\"left\":{s.Left},\"top\":{s.Top},\"right\":{s.Right},\"bottom\":{s.Bottom}}},\"orientation\":\"{OrientationName(IosUi.Orientation())}\",\"applicationState\":\"{(IosUi.ApplicationState() switch { 0 => "active", 1 => "inactive", _ => "background" })}\",\"textInputActive\":{(IosText.IsActive() ? "true" : "false")},\"pads\":{_pads.Count}}}");
            case "orientation":
                return IosUi.RequestOrientation(argument switch
                {
                    "portrait" => 2,
                    "portrait-upside-down" => 4,
                    "landscape-right" => 8,
                    "landscape-left" => 16,
                    "landscape" => 24,
                    "all" => 30,
                    _ => throw new PlatformException("orientation is portrait, portrait-upside-down, landscape-left, landscape-right, landscape or all."),
                });
            case "edit_menu":
                return IosEditMenu.Drive(argument ?? "state");
            case "text_insert" or "text_mark":
                return IosText.Drive(action, argument ?? throw new PlatformException(action + " needs a text argument."));
            case "text_unmark" or "text_delete" or "text_probe":
                return IosText.Drive(action, "");
            default:
                return base.NativeCommand(action, argument);
        }
    }

    // UIInterfaceOrientation: portrait 1, upside down 2, landscape right 3, landscape left 4.
    private static string OrientationName(int value) => value switch
    {
        1 => "portrait",
        2 => "portrait-upside-down",
        3 => "landscape-right",
        4 => "landscape-left",
        _ => "unknown",
    };

    // ---- gamepads (GameController) ----

    private sealed class IosPad
    {
        public int Id;
        public readonly bool[] Buttons = new bool[19];
        public readonly float[] Axes = new float[6];
    }

    private static readonly (string Selector, GamepadButton Button)[] ButtonMap =
    [
        ("buttonA", GamepadButton.South),
        ("buttonB", GamepadButton.East),
        ("buttonX", GamepadButton.West),
        ("buttonY", GamepadButton.North),
        ("leftShoulder", GamepadButton.LeftShoulder),
        ("rightShoulder", GamepadButton.RightShoulder),
        ("buttonOptions", GamepadButton.Back),
        ("buttonMenu", GamepadButton.Start),
        ("buttonHome", GamepadButton.Guide),
        ("leftThumbstickButton", GamepadButton.LeftStick),
        ("rightThumbstickButton", GamepadButton.RightStick),
    ];

    private void PollPads()
    {
        var controllerClass = IosObjc.Cls("GCController");
        if (controllerClass == 0)
        {
            return;
        }

        var list = IosObjc.Items(IosObjc.Obj(controllerClass, IosObjc.Sel("controllers")));
        _seen.Clear();
        foreach (var controller in list)
        {
            var pad = IosObjc.Obj(controller, IosObjc.Sel("extendedGamepad"));
            if (pad == 0)
            {
                continue;
            }

            _seen.Add(controller);
            if (!_pads.TryGetValue(controller, out var state))
            {
                state = new IosPad { Id = _nextPadId++ };
                _pads[controller] = state;
                var name = IosObjc.ToManaged(IosObjc.Obj(controller, IosObjc.Sel("vendorName")));
                App.Gamepads.RegisterSynthetic(state.Id, name.Length > 0 ? name : "iOS gamepad " + state.Id.ToString(CultureInfo.InvariantCulture));
            }

            foreach (var (selector, button) in ButtonMap)
            {
                var b = IosObjc.Obj(pad, IosObjc.Sel(selector));
                SetButton(state, button, b != 0 && IosObjc.Flag(b, IosObjc.Sel("isPressed")));
            }

            var dpad = IosObjc.Obj(pad, IosObjc.Sel("dpad"));
            SetButton(state, GamepadButton.DPadUp, Pressed(dpad, "up"));
            SetButton(state, GamepadButton.DPadDown, Pressed(dpad, "down"));
            SetButton(state, GamepadButton.DPadLeft, Pressed(dpad, "left"));
            SetButton(state, GamepadButton.DPadRight, Pressed(dpad, "right"));

            var dead = App.Options.StickDeadZone;
            var left = IosObjc.Obj(pad, IosObjc.Sel("leftThumbstick"));
            var right = IosObjc.Obj(pad, IosObjc.Sel("rightThumbstick"));
            // GameController reports up as positive; the platform layer's standard has down positive.
            SetAxis(state, GamepadAxis.LeftX, Stick(AxisValue(left, "xAxis"), dead));
            SetAxis(state, GamepadAxis.LeftY, Stick(-AxisValue(left, "yAxis"), dead));
            SetAxis(state, GamepadAxis.RightX, Stick(AxisValue(right, "xAxis"), dead));
            SetAxis(state, GamepadAxis.RightY, Stick(-AxisValue(right, "yAxis"), dead));
            var tdead = App.Options.TriggerDeadZone;
            SetAxis(state, GamepadAxis.LeftTrigger, Trigger(IosObjc.Float(IosObjc.Obj(pad, IosObjc.Sel("leftTrigger")), IosObjc.Sel("value")), tdead));
            SetAxis(state, GamepadAxis.RightTrigger, Trigger(IosObjc.Float(IosObjc.Obj(pad, IosObjc.Sel("rightTrigger")), IosObjc.Sel("value")), tdead));
        }

        if (_pads.Count != _seen.Count)
        {
            var gone = new List<nint>();
            foreach (var key in _pads.Keys)
            {
                if (!_seen.Contains(key))
                {
                    gone.Add(key);
                }
            }

            foreach (var key in gone)
            {
                App.Post(new PlatformEvent { Kind = PlatformEventKind.GamepadDisconnected, GamepadId = _pads[key].Id });
                _pads.Remove(key);
            }
        }
    }

    private static bool Pressed(nint dpad, string direction)
    {
        if (dpad == 0)
        {
            return false;
        }

        var b = IosObjc.Obj(dpad, IosObjc.Sel(direction));
        return b != 0 && IosObjc.Flag(b, IosObjc.Sel("isPressed"));
    }

    private static float AxisValue(nint stick, string axis) =>
        stick == 0 ? 0f : IosObjc.Float(IosObjc.Obj(stick, IosObjc.Sel(axis)), IosObjc.Sel("value"));

    private static float Stick(float v, float dead) => Math.Abs(v) < dead ? 0f : v;

    private static float Trigger(float v, float dead) => v < dead ? 0f : v;

    private void SetButton(IosPad pad, GamepadButton button, bool down)
    {
        if (pad.Buttons[(int)button] == down)
        {
            return;
        }

        pad.Buttons[(int)button] = down;
        App.Post(new PlatformEvent { Kind = down ? PlatformEventKind.GamepadButtonDown : PlatformEventKind.GamepadButtonUp, GamepadId = pad.Id, GamepadButton = button });
    }

    private void SetAxis(IosPad pad, GamepadAxis axis, float value)
    {
        if (pad.Axes[(int)axis] == value)
        {
            return;
        }

        pad.Axes[(int)axis] = value;
        App.Post(new PlatformEvent { Kind = PlatformEventKind.GamepadAxisMoved, GamepadId = pad.Id, GamepadAxis = axis, Value = value });
    }

    public override void Dispose()
    {
        _window = null;
        base.Dispose();
    }
}

/// <summary>The app's scene as a platform window.</summary>
internal sealed class IosWindow : Window
{
    private readonly IosAppHost _host;

    private static AutofillCapabilities? s_autofill;

    // The password AutoFill bar over the keyboard is told what the focused field is through its text content type (see TextInputOptions.Autofill). Its
    // choice is typed into the field like keyboard input, so it arrives as TextInput events. iOS offers to save a password only for system text fields.
    public override AutofillCapabilities Autofill => s_autofill ??= new AutofillCapabilities(
        AutofillSupport.Hints | AutofillSupport.Fill,
        AppleContentTypes.Mask(IosText.UIKitPath, "UITextContentType"),
        "iOS fills the focused field by typing into it and the other fields of the form through stand-in text fields; it does not offer to save passwords for an app's own text input.");

    public IosWindow(PlatformApp app, int id, WindowOptions options, IosAppHost host)
        : base(app, id)
    {
        _host = host;
        Width = options.Width;
        Height = options.Height;
        Title = options.Title;
        IsFocused = true;
        SetSystemBars(options.SystemBars);
        SetSystemBarStyle(options.SystemBarStyle);
    }

    // iOS has an icon badge and no taskbar progress. The badge needs the user's permission to show badges (see PlatformApp.RequestPermissionAsync with Notifications).
    public override bool CanShowTaskbarStatus => true;

    private protected override void ApplyTaskbarStatus(TaskbarStatus status)
    {
        if (status.State != TaskbarProgressState.None)
        {
            throw new Shell.ShellUnavailableException("Taskbar status", "iOS has no progress display on the app icon (only a badge count)");
        }

        IosObjc.OnMainWait(() =>
        {
            var app = IosObjc.Obj(IosObjc.Cls("UIApplication"), IosObjc.Sel("sharedApplication"));
            IosObjc.Void(app, IosObjc.Sel("setApplicationIconBadgeNumber:"), (nint)status.BadgeCount);
        });
    }

    private protected override void ApplySystemBarStyle(SystemBarStyle style) => IosUi.SetStatusBarStyle(style);

    // The focused field is the text input view; the other fields the page describes get a stand-in UIKit text field each, so the credential sheet
    // and the suggestions find the whole form and fill the password along with the user name (see IosAutofill).
    private protected override void ApplyAutofill() => IosAutofill.Describe(AutofillFields, AutofillFocusedId);

    private protected override void ApplyAutofillEnd(bool commit) => IosAutofill.Clear();

    private protected override OnePlatform.Accessibility.IAccessibilityPlatform? CreateAccessibilityPlatform(OnePlatform.Accessibility.WindowAccessibility owner) =>
        new IosAccessibility(owner, _host);

    private protected override void ApplySystemBars(SystemBars bars)
    {
        IsFullscreen = bars == SystemBars.Hidden;
        IosUi.SetSystemBars(bars == SystemBars.Hidden);
    }

    /// <summary>The <c>CAMetalLayer</c> the GPU layer presents to; it lives as long as the app.</summary>
    public override NativeWindowHandle NativeHandle => _host.Layer == 0 ? default : new NativeWindowHandle(NativeWindowKind.MetalLayer, 0, _host.Layer);

    // One logical unit is one point (1/163 inch on iPhones, 1/132 on iPads), the unit UIKit lays out in: scale is the points-to-pixels factor.
    public void ApplyLayout(in IosEvent e)
    {
        if (e.Width <= 0 || e.Height <= 0)
        {
            return;
        }

        ApplyScale(e.Scale);
        _dpi = e.Dpi;
        ApplySize(e.Width, e.Height);
        ApplySafeArea(e.Insets);
        ApplyOrientation(e.Orientation);
    }

    private float _dpi;

    public override float DensityDpi => _dpi > 0 ? _dpi : base.DensityDpi;

    public void SetKeyboard(int height) => ApplyKeyboard(height);

    private readonly PixelLayerState _pixels = new();

    public override bool CanPresentPixels => true;

    public override void PresentPixels(ReadOnlySpan<byte> bgra, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfLessThan(bgra.Length, checked(width * height * 4));
        IosShell.PresentPixels(_pixels, bgra, width, height);
    }

    public void SetFocus(bool focused) => ApplyFocus(focused);

    // ---- floating text menu: UIEditMenuInteraction (see IosEditMenu) ----

    public override bool IsTextEditMenuSupported => IosEditMenu.IsSupported;

    private protected override void ShowTextEditMenuCore(in TextEditMenu menu, ScreenRect anchor)
    {
        var standard = 0;
        var flags = menu.Standard;
        void Take(TextEditActions flag, int id)
        {
            if (flags.HasFlag(flag))
            {
                standard |= 1 << id;
            }
        }

        Take(TextEditActions.Cut, IosEditMenu.Cut);
        Take(TextEditActions.Copy, IosEditMenu.Copy);
        Take(TextEditActions.Paste, IosEditMenu.Paste);
        Take(TextEditActions.SelectAll, IosEditMenu.SelectAll);
        Take(TextEditActions.Share, IosEditMenu.Share);
        Take(TextEditActions.LookUp, IosEditMenu.LookUp);
        var extras = new (int Id, string Label)[menu.Extra?.Count ?? 0];
        for (var i = 0; i < extras.Length; i++)
        {
            extras[i] = (menu.Extra![i].Id, menu.Extra[i].Label);
        }


        // UIKit lays out in points; the anchor is in pixels.
        var scale = Scale <= 0 ? 1 : Scale;
        var rect = new CGRect
        {
            Origin = new CGPoint { X = anchor.X / scale, Y = anchor.Y / scale },
            Size = new CGSize { Width = anchor.Width / scale, Height = anchor.Height / scale },
        };
        IosObjc.OnMain(() => IosEditMenu.Show(_host, standard, extras, rect, ChooseTextMenuItem, ReportTextEditDismissed));
    }

    private protected override void HideTextEditMenuCore() => IosObjc.OnMain(IosEditMenu.Hide);

    private void ChooseTextMenuItem(int id)
    {
        var action = id switch
        {
            IosEditMenu.Cut => TextEditAction.Cut,
            IosEditMenu.Copy => TextEditAction.Copy,
            IosEditMenu.Paste => TextEditAction.Paste,
            IosEditMenu.SelectAll => TextEditAction.SelectAll,
            IosEditMenu.Share => TextEditAction.Share,
            IosEditMenu.LookUp => TextEditAction.LookUp,
            _ => TextEditAction.Custom,
        };
        ReportTextEditChoice(new TextEditChoice(action, action == TextEditAction.Custom ? id : 0));
    }

    public void SetMinimized(bool minimized) => IsMinimized = minimized;

    public override void SetTitle(string title) => Title = title;

    public override void RequestSize(int width, int height)
    {
        // The system decides the size of an app window.
    }

    public override void SetFullscreen(bool fullscreen)
    {
        SetSystemBars(fullscreen ? SystemBars.Hidden : SystemBars.Visible);
        // An iOS app window always covers the screen; SafeArea says what to keep clear.
    }

    public override void Minimize()
    {
        // The user sends an app to the background, not the app.
    }

    public override void SetCursorHidden(bool hidden) => CursorHidden = hidden;

    public override void SetCursorLocked(bool locked)
    {
        // A touch screen has no cursor to lock.
    }

    private protected override void ApplyTextInput()
    {
        var (x, y, w, h) = TextInputArea;
        IosUi.SetTextInput(TextInputActive, x, y, w, h, TextInputOptions);
    }

    private protected override void DestroyNative()
    {
        // The scene outlives the app; the process ends when the app does.
    }
}
