using System.Threading.Tasks;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using System.Text.Json;

namespace OnePlatform;

/// <summary>The functions of <c>oneplatform.js</c>; the page registers the script (published by the package at <c>_content/RecursiveAI.OnePlatform/oneplatform.js</c>) as the module "oneplatform".</summary>
[SupportedOSPlatform("browser")]
internal static partial class PlatformJs
{
    private const string Module = "oneplatform";

    [JSImport("init", Module)]
    public static partial string Init(string canvasId);

    [JSImport("size", Module)]
    public static partial string Size();

    [JSImport("drain", Module)]
    public static partial string Drain();

    [JSImport("pageTitle", Module)]
    public static partial string PageTitle();

    [JSImport("setTitle", Module)]
    public static partial void SetTitle(string title);

    [JSImport("setCursorHidden", Module)]
    public static partial void SetCursorHidden(bool hidden);

    [JSImport("setCursorShape", Module)]
    public static partial void SetCursorShape(string css);

    [JSImport("setCursorLocked", Module)]
    public static partial void SetCursorLocked(bool locked);

    [JSImport("setAcceptDrops", Module)]
    public static partial void SetAcceptDrops(bool on);

    [JSImport("setDropEffect", Module)]
    public static partial void SetDropEffect(string effect);

    [JSImport("setFullscreen", Module)]
    public static partial void SetFullscreen(bool fullscreen);

    [JSImport("setTextInput", Module)]
    public static partial void SetTextInput(bool active, int x, int y, int width, int height, int keyboard, int returnKey, bool autocorrect);

    [JSImport("appearance", Module)]
    public static partial string Appearance();

    [JSImport("watchAppearance", Module)]
    public static partial void WatchAppearance([JSMarshalAs<JSType.Function>] Action callback);

    [JSImport("unwatchAppearance", Module)]
    public static partial void UnwatchAppearance();

    [JSImport("clipboardWrite", Module)]
    public static partial void ClipboardWrite(string text);

    [JSImport("clipboardWriteImage", Module)]
    public static partial bool ClipboardWriteImage(string pngBase64);

    [JSImport("startFrames", Module)]
    public static partial void StartFrames([JSMarshalAs<JSType.Function<JSType.Number>>] Action<double> callback);

    [JSImport("stopFrames", Module)]
    public static partial void StopFrames();
}

/// <summary>
/// The web page as a platform: the window is a canvas, input arrives as DOM events queued by the script and read once per pump,
/// and app controllers come from the browser's Gamepad API.
/// </summary>
[SupportedOSPlatform("browser")]
internal sealed class BrowserBackend : PlatformBackend
{
    private BrowserWindow? _window;
    private string? _clipboard;
    private byte[]? _clipboardImage;

    public BrowserBackend(PlatformApp app)
        : base(app)
    {
    }

    public override PlatformBackendKind Kind => PlatformBackendKind.Browser;

    public override Window CreateWindow(WindowOptions options, int id)
    {
        if (_window is not null)
        {
            throw new PlatformException("A web page has one window: the canvas.");
        }

        _window = new BrowserWindow(App, id, options, App.Options.DisplayName ?? "oneplatform-canvas");
        return _window;
    }

    public override bool ClipboardAvailable => true;

    internal override IAppearanceSource? CreateAppearanceSource() => new BrowserAppearanceSource();

    public override string? ClipboardGet(ClipboardSelection selection) => selection == ClipboardSelection.Clipboard ? _clipboard : null;

    public override bool ClipboardSet(ClipboardSelection selection, string text)
    {
        if (selection != ClipboardSelection.Clipboard)
        {
            return false;
        }

        _clipboard = text;
        PlatformJs.ClipboardWrite(text);
        return true;
    }

    // A page can read the clipboard only inside a paste (the script hands over the image the user pasted) and can write it only inside a user
    // gesture (the Clipboard API refuses otherwise, which the script reports asynchronously and this call cannot see).
    public override byte[]? ClipboardGetData(ClipboardSelection selection, string mime) =>
        mime.Equals(ClipboardFormats.Png, StringComparison.OrdinalIgnoreCase) ? (selection == ClipboardSelection.Clipboard ? _clipboardImage : null) : base.ClipboardGetData(selection, mime);

    public override bool ClipboardSetFormats(ClipboardSelection selection, IReadOnlyList<ClipboardFormat> formats)
    {
        foreach (var f in formats)
        {
            if (f.Mime.Equals(ClipboardFormats.Png, StringComparison.OrdinalIgnoreCase))
            {
                if (selection != ClipboardSelection.Clipboard || !PlatformJs.ClipboardWriteImage(Convert.ToBase64String(f.Data)))
                {
                    return false;
                }

                _clipboardImage = f.Data;
                return true;
            }
        }

        return base.ClipboardSetFormats(selection, formats);
    }

    public override void Pump(int timeoutMilliseconds)
    {
        var text = PlatformJs.Drain();
        if (text.Length == 0 || _window is null)
        {
            return;
        }

        using var doc = JsonDocument.Parse(text);
        foreach (var e in doc.RootElement.EnumerateArray())
        {
            Dispatch(_window, e);
        }
    }

    private void Dispatch(BrowserWindow w, JsonElement e)
    {
        var kind = e.GetProperty("t").GetString();
        var mods = e.TryGetProperty("m", out var m) ? (KeyModifiers)m.GetInt32() : KeyModifiers.None;
        switch (kind)
        {
            case "rs":
                w.OnResized(e.GetProperty("w").GetInt32(), e.GetProperty("h").GetInt32(), (float)e.GetProperty("s").GetDouble());
                break;
            case "sa":
                w.OnSafeArea(new EdgeInsets(e.GetProperty("l").GetInt32(), e.GetProperty("tp").GetInt32(), e.GetProperty("r").GetInt32(), e.GetProperty("b").GetInt32()));
                break;
            case "fc":
                w.OnFocus(e.GetProperty("f").GetBoolean());
                break;
            case "vis":
                w.OnVisibility(e.GetProperty("hidden").GetBoolean());
                break;
            case "close":
                App.Post(new PlatformEvent { Kind = PlatformEventKind.WindowCloseRequested, WindowId = w.Id });
                break;
            case "kd" or "ku":
                var key = BrowserKeys.FromCode(e.GetProperty("code").GetString());
                if (key != Key.Unknown)
                {
                    App.Post(new PlatformEvent
                    {
                        Kind = kind == "kd" ? PlatformEventKind.KeyDown : PlatformEventKind.KeyUp,
                        WindowId = w.Id,
                        Key = key,
                        Modifiers = mods,
                        IsRepeat = e.TryGetProperty("rep", out var rep) && rep.GetBoolean(),
                    });
                }

                break;
            case "ti":
                App.Post(new PlatformEvent { Kind = PlatformEventKind.TextInput, WindowId = w.Id, Text = e.GetProperty("text").GetString() });
                break;
            case "tc":
                App.Post(new PlatformEvent
                {
                    Kind = PlatformEventKind.TextComposition,
                    WindowId = w.Id,
                    Text = e.GetProperty("text").GetString(),
                    CursorStart = e.GetProperty("cs").GetInt32(),
                    CursorEnd = e.GetProperty("ce").GetInt32(),
                });
                break;
            case "pm":
                var x = (float)e.GetProperty("x").GetDouble();
                var y = (float)e.GetProperty("y").GetDouble();
                if (w.CursorLocked && e.TryGetProperty("lock", out var locked) && locked.GetBoolean())
                {
                    // A locked cursor reports motion instead of positions (Window.SetCursorLocked).
                    App.Post(new PlatformEvent
                    {
                        Kind = PlatformEventKind.PointerRelativeMotion,
                        WindowId = w.Id,
                        DeltaX = (float)e.GetProperty("dx").GetDouble(),
                        DeltaY = (float)e.GetProperty("dy").GetDouble(),
                    });
                }
                else
                {
                    App.Post(new PlatformEvent { Kind = PlatformEventKind.PointerMoved, WindowId = w.Id, X = x, Y = y, Modifiers = mods });
                }

                break;
            case "pd" or "pu":
                App.Post(new PlatformEvent
                {
                    Kind = kind == "pd" ? PlatformEventKind.PointerButtonDown : PlatformEventKind.PointerButtonUp,
                    WindowId = w.Id,
                    Button = e.GetProperty("b").GetInt32() switch { 1 => MouseButton.Middle, 2 => MouseButton.Right, 3 => MouseButton.Back, 4 => MouseButton.Forward, _ => MouseButton.Left },
                    X = (float)e.GetProperty("x").GetDouble(),
                    Y = (float)e.GetProperty("y").GetDouble(),
                    Modifiers = mods,
                });
                break;
            case "xd" or "xm" or "xu" or "xc":
                App.Post(new PlatformEvent
                {
                    Kind = kind switch { "xd" => PlatformEventKind.TouchDown, "xm" => PlatformEventKind.TouchMove, "xu" => PlatformEventKind.TouchUp, _ => PlatformEventKind.TouchCancel },
                    WindowId = w.Id,
                    TouchId = e.GetProperty("id").GetInt32(),
                    X = (float)e.GetProperty("x").GetDouble(),
                    Y = (float)e.GetProperty("y").GetDouble(),
                    Pressure = (float)e.GetProperty("p").GetDouble(),
                });
                break;
            case "wh":
                App.Post(new PlatformEvent
                {
                    Kind = PlatformEventKind.PointerWheel,
                    WindowId = w.Id,
                    X = (float)e.GetProperty("x").GetDouble(),
                    Y = (float)e.GetProperty("y").GetDouble(),
                    DeltaX = (float)e.GetProperty("dx").GetDouble(),
                    DeltaY = (float)e.GetProperty("dy").GetDouble(),
                    Modifiers = mods,
                });
                break;
            case "de" or "do" or "dl" or "dd":
                w.OnDragMessage(kind, e, mods);
                break;
            case "pi":
                App.Post(new PlatformEvent { Kind = PlatformEventKind.PointerInside, WindowId = w.Id, Focused = e.GetProperty("inside").GetBoolean() });
                break;
            case "lock":
                w.OnLockChanged(e.GetProperty("on").GetBoolean());
                break;
            case "fs":
                w.OnFullscreenChanged(e.GetProperty("on").GetBoolean());
                break;
            case "cb":
                _clipboard = e.GetProperty("text").GetString();
                break;
            case "cbi":
                try
                {
                    var png = Convert.FromBase64String(e.GetProperty("png").GetString() ?? "");
                    _clipboardImage = png.Length <= PlatformClipboard.MaxDataBytes && ImageFormats.LooksLikePng(png) ? png : null;
                }
                catch (FormatException)
                {
                    _clipboardImage = null;
                }

                break;
            case "gc":
                App.Gamepads.RegisterSynthetic(PadId(e), e.GetProperty("name").GetString() ?? "gamepad", !e.TryGetProperty("std", out var std) || std.GetBoolean());
                break;
            case "gd":
                App.Post(new PlatformEvent { Kind = PlatformEventKind.GamepadDisconnected, GamepadId = PadId(e) });
                break;
            case "gb":
                var down = e.GetProperty("down").GetBoolean();
                App.Post(new PlatformEvent
                {
                    Kind = down ? PlatformEventKind.GamepadButtonDown : PlatformEventKind.GamepadButtonUp,
                    GamepadId = PadId(e),
                    GamepadButton = (GamepadButton)e.GetProperty("b").GetInt32(),
                });
                break;
            case "ga":
                App.Post(new PlatformEvent
                {
                    Kind = PlatformEventKind.GamepadAxisMoved,
                    GamepadId = PadId(e),
                    GamepadAxis = (GamepadAxis)e.GetProperty("axis").GetInt32(),
                    Value = (float)ApplyDeadZone(e.GetProperty("axis").GetInt32(), e.GetProperty("v").GetDouble()),
                });
                break;
        }
    }

    // Browser pads get ids in their own range, apart from device-file ones.
    private static int PadId(JsonElement e) => 2000 + e.GetProperty("id").GetInt32();

    private double ApplyDeadZone(int axis, double v)
    {
        var zone = axis >= (int)GamepadAxis.LeftTrigger ? App.Options.TriggerDeadZone : App.Options.StickDeadZone;
        return Math.Abs(v) < zone ? 0 : v;
    }

    public override void Dispose()
    {
        PlatformJs.StopFrames();
        base.Dispose();
    }
}

[SupportedOSPlatform("browser")]
internal sealed class BrowserWindow : Window
{
    public BrowserWindow(PlatformApp app, int id, WindowOptions options, string canvasId)
        : base(app, id)
    {
        CanvasId = canvasId;
        Title = options.Title;
        using var doc = JsonDocument.Parse(PlatformJs.Init(canvasId));
        var r = doc.RootElement;
        Width = r.GetProperty("w").GetInt32();
        Height = r.GetProperty("h").GetInt32();
        Scale = (float)r.GetProperty("s").GetDouble();
        IsFocused = true;
        if (r.TryGetProperty("sa", out var sa))
        {
            SafeArea = new EdgeInsets(sa.GetProperty("l").GetInt32(), sa.GetProperty("t").GetInt32(), sa.GetProperty("r").GetInt32(), sa.GetProperty("b").GetInt32());
        }

        // A page that has its own title keeps it; the app's name is for a page without one.
        if (PlatformJs.PageTitle().Length == 0)
        {
            PlatformJs.SetTitle(options.Title);
        }
    }

    public string CanvasId { get; }

    public override bool IsDragTargetSupported => true;

    private protected override string DragDropUnavailableReason =>
        "a browser page cannot start a drag from the canvas this way (the page's own dragstart does), and it never learns the path of a dropped file";

    private protected override void ApplyAcceptDrops(bool accept) => PlatformJs.SetAcceptDrops(accept);

    // The page's drag events as platform drag events. The data is only readable inside the drop event, so it travels with it.
    internal void OnDragMessage(string kind, JsonElement e, KeyModifiers mods)
    {
        float X() => (float)e.GetProperty("x").GetDouble();
        float Y() => (float)e.GetProperty("y").GetDouble();
        switch (kind)
        {
            case "de":
                var formats = new List<string>();
                foreach (var t in e.GetProperty("types").EnumerateArray())
                {
                    if (t.GetString() is { } type && type is "text/uri-list" or "text/plain" or "text/html")
                    {
                        formats.Add(type);
                    }
                }

                var allowed = e.GetProperty("ea").GetString() switch
                {
                    "copy" => DragActions.Copy,
                    "move" => DragActions.Move,
                    "link" => DragActions.Link,
                    "copyMove" => DragActions.Copy | DragActions.Move,
                    "copyLink" => DragActions.Copy | DragActions.Link,
                    "linkMove" => DragActions.Link | DragActions.Move,
                    "none" => DragActions.None,
                    _ => DragActions.Copy | DragActions.Move | DragActions.Link,
                };
                _browserOffer = new BrowserOfferSource();
                RaiseDragEnter(new DragOffer(Id, formats, allowed, _browserOffer), X(), Y(), mods);
                break;
            case "do":
                RaiseDragOver(X(), Y(), mods);
                break;
            case "dl":
                RaiseDragLeave();
                break;
            case "dd":
                _browserOffer?.Fill(e);
                RaiseDrop(X(), Y(), mods);
                break;
        }
    }

    private BrowserOfferSource? _browserOffer;

    private sealed class BrowserOfferSource : DragOfferSource
    {
        private readonly Dictionary<string, byte[]> _data = new(StringComparer.OrdinalIgnoreCase);

        public void Fill(JsonElement e)
        {
            foreach (var (key, mime) in (ReadOnlySpan<(string, string)>)[("uri", DragFormats.UriList), ("text", DragFormats.Text), ("html", DragFormats.Html)])
            {
                if (e.TryGetProperty(key, out var v) && v.GetString() is { Length: > 0 } s)
                {
                    _data[mime] = System.Text.Encoding.UTF8.GetBytes(s);
                }
            }
        }

        public override Task<byte[]> Read(string format, CancellationToken cancel) =>
            _data.TryGetValue(DragUri.BaseType(format), out var b)
                ? Task.FromResult(b)
                : Task.FromException<byte[]>(new IOException("The page hands over the data only with the drop event; read after PlatformEventKind.Drop."));

        public override void Accepted(DragActions action) =>
            PlatformJs.SetDropEffect(action switch { DragActions.Copy => "copy", DragActions.Move => "move", DragActions.Link => "link", _ => "none" });
    }

    public override NativeWindowHandle NativeHandle => new(NativeWindowKind.Browser, 0, 0);

    public override void SetTitle(string title)
    {
        Title = title;
        PlatformJs.SetTitle(title);
    }

    // The page decides its size; a request resizes the drawing surface the app sees.
    public override void RequestSize(int width, int height) => ApplySize(width, height);

    public override void SetFullscreen(bool fullscreen)
    {
        IsFullscreen = fullscreen;
        PlatformJs.SetFullscreen(fullscreen);
    }

    public override void Minimize()
    {
    }

    public override void SetCursorHidden(bool hidden)
    {
        CursorHidden = hidden;
        PlatformJs.SetCursorHidden(hidden);
    }

    public override bool CursorShapesSupported => true;

    // The CSS keywords are the shapes' names, so the page's own cursor property does the work (CSS UI 4 section 5.1).
    private protected override void ApplyCursorShape() => PlatformJs.SetCursorShape(CursorMaps.Css(Cursor));

    public override void SetCursorLocked(bool locked)
    {
        CursorLocked = locked;
        if (locked)
        {
            CursorHidden = true;
        }

        PlatformJs.SetCursorLocked(locked);
    }

    internal void OnResized(int width, int height, float scale)
    {
        ApplyScale(scale);
        ApplySize(width, height);
    }

    internal void OnSafeArea(EdgeInsets insets) => ApplySafeArea(insets);

    internal void OnFocus(bool focused) => ApplyFocus(focused);

    internal void OnVisibility(bool hidden) => IsMinimized = hidden;

    internal void OnFullscreenChanged(bool fullscreen) => IsFullscreen = fullscreen;

    internal void OnLockChanged(bool locked)
    {
        CursorLocked = locked;
        if (!locked)
        {
            CursorHidden = false;
        }
    }

    private protected override void ApplyTextInput() => PlatformJs.SetTextInput(TextInputActive, TextInputArea.X, TextInputArea.Y, TextInputArea.Width, TextInputArea.Height, (int)TextInputOptions.Keyboard, (int)TextInputOptions.ReturnKey, TextInputOptions.Autocorrect);

    private protected override void DestroyNative()
    {
    }
}

/// <summary>Translates DOM <c>KeyboardEvent.code</c> values (the physical key) to <see cref="Key"/>.</summary>
internal static class BrowserKeys
{
    private static readonly Dictionary<string, Key> Map = Build();

    public static Key FromCode(string? code) => code is not null && Map.TryGetValue(code, out var k) ? k : Key.Unknown;

    private static Dictionary<string, Key> Build()
    {
        var map = new Dictionary<string, Key>(StringComparer.Ordinal);
        foreach (var key in Enum.GetValues<Key>())
        {
            var name = key.ToString();
            if (key == Key.Unknown)
            {
                continue;
            }

            var code = name switch
            {
                _ when name.Length == 1 => "Key" + name,
                _ when name.StartsWith("Keypad", StringComparison.Ordinal) => "Numpad" + name["Keypad".Length..],
                "LeftShift" => "ShiftLeft",
                "RightShift" => "ShiftRight",
                "LeftControl" => "ControlLeft",
                "RightControl" => "ControlRight",
                "LeftAlt" => "AltLeft",
                "RightAlt" => "AltRight",
                "LeftMeta" => "MetaLeft",
                "RightMeta" => "MetaRight",
                "Menu" => "ContextMenu",
                _ => name,
            };
            map[code] = key;
        }

        map["OSLeft"] = Key.LeftMeta;
        map["OSRight"] = Key.RightMeta;
        return map;
    }
}
