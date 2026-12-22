using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace OnePlatform;

/// <summary>X11 through Xlib. Pointer and window events come from the X server; text comes from the server's keyboard layout via xkbcommon.</summary>
internal sealed unsafe partial class X11Backend : PlatformBackend
{
    private static bool s_errorHandlerInstalled;

    private readonly nint _display;
    private readonly int _screen;
    private readonly nuint _root;
    private readonly XkbKeyboard _keyboard;
    private readonly Dictionary<nuint, X11Window> _windows = [];
    private readonly nuint _wmProtocols, _wmDeleteWindow, _netWmName, _utf8String, _netWmState, _netWmStateFullscreen,
        _netWmStateMaxHorz, _netWmStateMaxVert, _netWorkArea, _netSupportingWmCheck, _netWmWindowType, _typeDialog, _typeDock, _netWmStateAbove,
        _netWmStateSkipTaskbar, _netWmStateSkipPager, _netWmStrutPartial, _motifWmHints, _netWmMoveresize, _netWmIcon;
    private int _lastRootX, _lastRootY;
    private uint _lastButton = 1;
    private float _scale;
    private nint _visual;
    private int _depth;
    private bool _canPutImage;
    private readonly nuint _resourceManager;
    private readonly nuint _netActiveWindow, _netStartupId;
    private nuint _lastInputTime; // The server time of the latest key or button press: EWMH wants it with an activation request.

    public X11Backend(PlatformApp app)
        : base(app)
    {
        try
        {
            // Extensions are set up below, on a new connection: see Xlib.Connections.
            using var connections = Xlib.Connections.EnterScope();
            _display = OpenDisplay(app.Options.DisplayName);
            if (_display == 0)
            {
                throw new PlatformException($"Could not open the X11 display '{app.Options.DisplayName ?? Environment.GetEnvironmentVariable("DISPLAY")}'.");
            }

            if (app.Options.DisplayName is { Length: > 0 } named && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
            {
                // A program that names its display has no DISPLAY, but libraries loaded into it still open "the default display" by
                // that variable: a graphics driver that finds none can crash while it enumerates devices. Name the one connected to.
                NativeEnvironment.Set("DISPLAY", named);
            }

            if (!s_errorHandlerInstalled)
            {
                // The default handler terminates the process on any protocol error, such as acting on a window that was just destroyed.
                Xlib.SetErrorHandler(&OnXError);
                s_errorHandlerInstalled = true;
            }

            _screen = Xlib.DefaultScreen(_display);
            _root = Xlib.RootWindow(_display, _screen);
            int supported;
            Xlib.XkbSetDetectableAutoRepeat(_display, 1, &supported);
            _keyboard = XkbKeyboard.FromX11(_display);
            _keyboard.EnableCompose();
            _wmProtocols = Atom("WM_PROTOCOLS");
            _wmDeleteWindow = Atom("WM_DELETE_WINDOW");
            _netWmName = Atom("_NET_WM_NAME");
            _utf8String = Atom("UTF8_STRING");
            _netWmState = Atom("_NET_WM_STATE");
            _netWmStateFullscreen = Atom("_NET_WM_STATE_FULLSCREEN");
            _netWmStateMaxHorz = Atom("_NET_WM_STATE_MAXIMIZED_HORZ");
            _netWmStateMaxVert = Atom("_NET_WM_STATE_MAXIMIZED_VERT");
            _netWorkArea = Atom("_NET_WORKAREA");
            _netSupportingWmCheck = Atom("_NET_SUPPORTING_WM_CHECK");
            _netWmWindowType = Atom("_NET_WM_WINDOW_TYPE");
            _typeDialog = Atom("_NET_WM_WINDOW_TYPE_DIALOG");
            _typeDock = Atom("_NET_WM_WINDOW_TYPE_DOCK");
            _netWmStateAbove = Atom("_NET_WM_STATE_ABOVE");
            _netWmStateSkipTaskbar = Atom("_NET_WM_STATE_SKIP_TASKBAR");
            _netWmStateSkipPager = Atom("_NET_WM_STATE_SKIP_PAGER");
            _netWmStrutPartial = Atom("_NET_WM_STRUT_PARTIAL");
            _motifWmHints = Atom("_MOTIF_WM_HINTS");
            _netWmIcon = Atom("_NET_WM_ICON");
            _netWmMoveresize = Atom("_NET_WM_MOVERESIZE");
            _resourceManager = Atom("RESOURCE_MANAGER");
            _netActiveWindow = Atom("_NET_ACTIVE_WINDOW");
            _netStartupId = Atom("_NET_STARTUP_ID");
            InternDndAtoms();
            _scale = ReadScale();
            ReadVisual();

            // The desktop's scale setting lives in the root window's RESOURCE_MANAGER property; watch it so a change reaches the windows.
            Xlib.SelectInput(_display, _root, (nint)Xlib.PropertyChangeMask);
            InitClipboard();
            InitDisplays();
            InitGestures();
        }
        catch (DllNotFoundException e)
        {
            throw new PlatformException("The X11 backend needs libX11 and libxkbcommon: " + e.Message, e);
        }
    }

    /// <summary>Whether windows (made on the default visual) take CPU pictures through PutImage as they are: little-endian, 24- or 32-bit TrueColor, red, green, blue in the usual masks.</summary>
    private bool CanPutImage => _canPutImage;

    // Layout of the Xlib Visual struct on 64-bit Linux: ext_data (8), visualid (8), class (4 + 4 padding), then the three masks.
    private void ReadVisual()
    {
        _visual = Xlib.DefaultVisual(_display, _screen);
        _depth = Xlib.DefaultDepth(_display, _screen);
        if (_visual == 0)
        {
            return;
        }

        var cls = *(int*)(_visual + 16);
        var red = *(nuint*)(_visual + 24);
        var green = *(nuint*)(_visual + 32);
        var blue = *(nuint*)(_visual + 40);
        _canPutImage = cls == 4 /* TrueColor */ && _depth is 24 or 32 && red == 0xFF0000 && green == 0xFF00 && blue == 0xFF
            && Xlib.ImageByteOrder(_display) == Xlib.LsbFirst;
    }

    public override PlatformBackendKind Kind => PlatformBackendKind.X11;

    [UnmanagedCallersOnly]
    private static int OnXError(nint display, void* errorEvent) => 0;

    public override float? LogicalSizeScale(WindowOptions options) => _scale;

    // EWMH and ICCCM 2.8: a compositing manager owns the selection _NET_WM_CM_S<screen>. Without one an alpha window shows black where it should be clear.
    public override string? TransparencyUnavailable()
    {
        if (!_canPutImage || Xlib.GetSelectionOwner(_display, Atom("_NET_WM_CM_S" + _screen.ToString(CultureInfo.InvariantCulture))) == 0)
        {
            return "no compositing manager is running on the X display (nothing owns _NET_WM_CM_S" + _screen.ToString(CultureInfo.InvariantCulture) + ")";
        }

        return null;
    }

    public override Window CreateWindow(WindowOptions options, int id)
    {
        var window = new X11Window(this, App, id, options);
        _windows[window.Handle] = window;
        return window;
    }

    public override Window CreatePopup(Window parent, PopupOptions options, int id)
    {
        if (parent is not X11Window p)
        {
            throw new ArgumentException("The parent is not a window of this application.", nameof(parent));
        }

        var window = new X11Window(this, App, id, p, options);
        _windows[window.Handle] = window;
        return window;
    }

    public override void Pump(int timeoutMilliseconds)
    {
        Xlib.Flush(_display);
        if (timeoutMilliseconds > 0 && Xlib.Pending(_display) == 0)
        {
            var fds = stackalloc Libc.PollFd[2];
            fds[0] = new Libc.PollFd { Fd = Xlib.ConnectionNumber(_display), Events = Libc.POLLIN };
            fds[1] = new Libc.PollFd { Fd = _wake.ReadFd, Events = Libc.POLLIN };
            Libc.Poll(fds, 2, timeoutMilliseconds);
        }

        _wake.Drain();
        CheckDndTimeout();

        Xlib.XEvent e;
        while (Xlib.Pending(_display) > 0)
        {
            Xlib.NextEvent(_display, &e);
            Handle(&e);
        }
    }

    private readonly WakePipe _wake = new();

    public override void OpenUrl(string url) => OnePlatform.Shell.OpenUrlShell.OpenWithPortal(url);

    public override void Wake() => _wake.Signal();

    public override void Dispose()
    {
        foreach (var w in new List<X11Window>(_windows.Values))
        {
            w.Close();
        }

        _keyboard.Dispose();
        _wake.Dispose();
        if (_display != 0)
        {
            Xlib.CloseDisplay(_display);
        }

        base.Dispose();
    }

    private void Forget(X11Window w) => _windows.Remove(w.Handle);

    private readonly nuint[] _shapeCursors = new nuint[Enum.GetValues<SystemCursor>().Length];
    private bool _noXcursor;

    /// <summary>
    /// The server-side cursor for a shape, made once and kept until the display closes. It is the user's cursor theme picture where the
    /// Xcursor library finds one (it reads <c>XCURSOR_THEME</c> and <c>XCURSOR_SIZE</c>), else a glyph of the core cursor font. Zero for
    /// <see cref="SystemCursor.Default"/>, which leaves the window on whatever cursor its parent shows.
    /// </summary>
    internal nuint ShapeCursor(SystemCursor shape)
    {
        if (shape == SystemCursor.Default)
        {
            return 0;
        }

        var i = (int)shape;
        if (_shapeCursors[i] != 0)
        {
            return _shapeCursors[i];
        }

        nuint cursor = 0;
        if (!_noXcursor)
        {
            try
            {
                foreach (var name in CursorMaps.ThemeNames(shape))
                {
                    cursor = Xlib.XcursorLibraryLoadCursor(_display, name);
                    if (cursor != 0)
                    {
                        break;
                    }
                }
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
            {
                // No libXcursor on this system: the core font below is all there is.
                _noXcursor = true;
            }
        }

        if (cursor == 0)
        {
            cursor = Xlib.CreateFontCursor(_display, CursorMaps.X11FontGlyph(shape));
        }

        _shapeCursors[i] = cursor;
        return cursor;
    }

    private static nint OpenDisplay(string? name)
    {
        if (name is null)
        {
            return Xlib.OpenDisplay(null);
        }

        var bytes = Encoding.UTF8.GetBytes(name + "\0");
        fixed (byte* p = bytes)
        {
            return Xlib.OpenDisplay(p);
        }
    }

    private nuint Atom(string name)
    {
        Span<byte> bytes = stackalloc byte[64];
        var n = Encoding.ASCII.GetBytes(name, bytes);
        bytes[n] = 0;
        fixed (byte* p = bytes)
        {
            return Xlib.InternAtom(_display, p, 0);
        }
    }

    // Xft.dpi in the X resource database is the desktop's scale setting (96 is 1.0); it may be fractional. The database is the root window's
    // RESOURCE_MANAGER property, read fresh each time (XResourceManagerString would return the copy taken when the display was opened).
    private float ReadScale()
    {
        nuint type, after, count;
        int format;
        byte* raw;
        if (Xlib.GetWindowProperty(_display, _root, _resourceManager, 0, 16384, 0, 0, &type, &format, &count, &after, &raw) != 0)
        {
            return 1f;
        }

        try
        {
            if (raw == null || format != 8)
            {
                return 1f;
            }

            var text = Encoding.UTF8.GetString(raw, (int)count);
            foreach (var line in text.Split('\n'))
            {
                if (line.StartsWith("Xft.dpi:", StringComparison.Ordinal)
                    && float.TryParse(line.AsSpan(8).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var dpi)
                    && dpi >= 48f)
                {
                    return dpi / 96f;
                }
            }

            return 1f;
        }
        finally
        {
            if (raw != null)
            {
                Xlib.Free(raw);
            }
        }
    }

    private static KeyModifiers ModifiersFromState(uint state)
    {
        var m = KeyModifiers.None;
        if ((state & 1) != 0)
        {
            m |= KeyModifiers.Shift;
        }

        if ((state & 2) != 0)
        {
            m |= KeyModifiers.CapsLock;
        }

        if ((state & 4) != 0)
        {
            m |= KeyModifiers.Control;
        }

        if ((state & 8) != 0)
        {
            m |= KeyModifiers.Alt;
        }

        if ((state & 16) != 0)
        {
            m |= KeyModifiers.NumLock;
        }

        if ((state & 64) != 0)
        {
            m |= KeyModifiers.Meta;
        }

        return m;
    }

    // Field offsets follow the Xlib event structs on 64-bit Linux: the common header is 40 bytes (type, serial, send_event, display, window).
    private void Handle(Xlib.XEvent* e)
    {
        if (HandleGenericEvent(e) || HandleDnd(e) || HandleSelectionEvent(e) || HandleRandrEvent(e))
        {
            return;
        }

        if (e->Type == Xlib.PropertyNotify && Xlib.At<nuint>(e, 32) == _root && Xlib.At<nuint>(e, 40) == _resourceManager)
        {
            var scale = ReadScale();
            if (scale != _scale)
            {
                _scale = scale;
                foreach (var each in _windows.Values)
                {
                    each.OnScale(scale);
                }
            }

            return;
        }

        var window = Xlib.At<nuint>(e, 32);
        if (!_windows.TryGetValue(window, out var w))
        {
            if (e->Type == Xlib.ConfigureNotify)
            {
                _windows.TryGetValue(Xlib.At<nuint>(e, 40), out w);
            }

            if (w is null)
            {
                return;
            }
        }

        switch (e->Type)
        {
            case Xlib.KeyPress:
            case Xlib.KeyRelease:
                if (e->Type == Xlib.KeyPress)
                {
                    _lastInputTime = Xlib.At<nuint>(e, 56);
                }

                HandleKey(e, w);
                break;
            case Xlib.ButtonPress:
            case Xlib.ButtonRelease:
                if (e->Type == Xlib.ButtonPress)
                {
                    _lastInputTime = Xlib.At<nuint>(e, 56);
                }

                HandleButton(e, w);
                break;
            case Xlib.MotionNotify:
                _lastRootX = Xlib.At<int>(e, 72);
                _lastRootY = Xlib.At<int>(e, 76);
                w.OnMotion(Xlib.At<int>(e, 64), Xlib.At<int>(e, 68), ModifiersFromState(Xlib.At<uint>(e, 80)));
                break;
            case Xlib.EnterNotify:
            case Xlib.LeaveNotify:
                // Grab and ungrab crossings happen when the cursor is locked or released; they are not the user moving the pointer.
                if (Xlib.At<int>(e, 80) == 0)
                {
                    App.Post(new PlatformEvent { Kind = PlatformEventKind.PointerInside, WindowId = w.Id, Focused = e->Type == Xlib.EnterNotify, X = Xlib.At<int>(e, 64), Y = Xlib.At<int>(e, 68) });
                }

                break;
            case Xlib.FocusIn:
            case Xlib.FocusOut:
                var detail = Xlib.At<int>(e, 44);
                if (detail is not (5 or 6 or 7))
                {
                    w.OnFocus(e->Type == Xlib.FocusIn);
                }

                break;
            case Xlib.Expose:
                // The last of a run of Expose events (count 0) redraws the picture over the area the run uncovered; the window keeps nothing else.
                w.OnExpose(Xlib.At<int>(e, 40), Xlib.At<int>(e, 44), Xlib.At<int>(e, 48), Xlib.At<int>(e, 52), Xlib.At<int>(e, 56));
                break;
            case Xlib.ConfigureNotify:
                w.OnConfigure(Xlib.At<int>(e, 56), Xlib.At<int>(e, 60));
                break;
            case Xlib.PropertyNotify:
                if (Xlib.At<nuint>(e, 40) == _netWmState)
                {
                    w.RefreshState(stateChanged: true);
                }

                break;
            case Xlib.MapNotify:
                w.OnMapped();
                break;
            case Xlib.UnmapNotify:
                w.OnUnmapped();
                break;
            case Xlib.ClientMessage:
                if (Xlib.At<nuint>(e, 40) == _wmProtocols && Xlib.At<nuint>(e, 56) == _wmDeleteWindow)
                {
                    App.Post(new PlatformEvent { Kind = PlatformEventKind.WindowCloseRequested, WindowId = w.Id });
                }

                break;
        }
    }

    private void HandleKey(Xlib.XEvent* e, X11Window w)
    {
        var code = Xlib.At<uint>(e, 84);
        var mods = ModifiersFromState(Xlib.At<uint>(e, 80));
        var key = XkbKeyboard.KeyFor(code);
        if (e->Type == Xlib.KeyRelease)
        {
            _keyboard.UpdateKey(code, false);
            App.Post(new PlatformEvent { Kind = PlatformEventKind.KeyUp, WindowId = w.Id, Key = key, Modifiers = mods });
            return;
        }

        // Ask for the text before the key changes the state, so Shift+A types "A" and Shift itself types nothing.
        var text = _keyboard.Compose(code, _keyboard.TextFor(code));
        _keyboard.UpdateKey(code, true);
        App.Post(new PlatformEvent
        {
            Kind = PlatformEventKind.KeyDown,
            WindowId = w.Id,
            Key = key,
            Modifiers = mods,
            IsRepeat = App.Input.IsKeyDown(key),
        });

        if (text is not null && (mods & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) == 0)
        {
            App.Post(new PlatformEvent { Kind = PlatformEventKind.TextInput, WindowId = w.Id, Text = text, Modifiers = mods });
        }
    }

    private void HandleButton(Xlib.XEvent* e, X11Window w)
    {
        var button = Xlib.At<uint>(e, 84);
        var down = e->Type == Xlib.ButtonPress;
        if (down)
        {
            _lastRootX = Xlib.At<int>(e, 72);
            _lastRootY = Xlib.At<int>(e, 76);
            _lastButton = button;
        }

        // A popup holds a pointer grab. A press outside it that no window of ours received lands on the grab window with coordinates
        // beyond its bounds: that is the dismissing click. A press in one of our other windows is the application's own input.
        if (down && w.DismissesOnPress(Xlib.At<int>(e, 64), Xlib.At<int>(e, 68)))
        {
            App.Post(new PlatformEvent { Kind = PlatformEventKind.PopupDismissed, WindowId = w.Id });
            w.Close();
            return;
        }

        var mods = ModifiersFromState(Xlib.At<uint>(e, 80));
        var x = Xlib.At<int>(e, 64);
        var y = Xlib.At<int>(e, 68);

        // Buttons 4-7 are wheel notches, reported as presses.
        if (button is >= 4 and <= 7)
        {
            if (down)
            {
                var (dx, dy) = button switch { 4 => (0f, 1f), 5 => (0f, -1f), 6 => (-1f, 0f), _ => (1f, 0f) };
                App.Post(new PlatformEvent { Kind = PlatformEventKind.PointerWheel, WindowId = w.Id, DeltaX = dx, DeltaY = dy, X = x, Y = y, Modifiers = mods });
            }

            return;
        }

        MouseButton? mapped = button switch
        {
            1 => MouseButton.Left,
            2 => MouseButton.Middle,
            3 => MouseButton.Right,
            8 => MouseButton.Back,
            9 => MouseButton.Forward,
            _ => null,
        };
        if (mapped is { } b)
        {
            App.Post(new PlatformEvent
            {
                Kind = down ? PlatformEventKind.PointerButtonDown : PlatformEventKind.PointerButtonUp,
                WindowId = w.Id,
                Button = b,
                X = x,
                Y = y,
                Modifiers = mods,
            });
        }
    }

    // EWMH _NET_WORKAREA: the screen minus panels, one rectangle per desktop; the first desktop is the one that matters here.
    // There is no RandR use, so the screen counts as a single monitor.
    public override IReadOnlyList<ScreenRect> WorkAreas()
    {
        nuint type;
        int format;
        nuint count, after;
        byte* data;
        if (Xlib.GetWindowProperty(_display, _root, _netWorkArea, 0, 4, 0, 6 /* XA_CARDINAL */, &type, &format, &count, &after, &data) == 0 && data != null)
        {
            try
            {
                if (format == 32 && count >= 4)
                {
                    var v = (nint*)data;
                    if (v[2] > 0 && v[3] > 0 && v[2] < 1_000_000 && v[3] < 1_000_000)
                    {
                        return [new ScreenRect((int)v[0], (int)v[1], (int)v[2], (int)v[3])];
                    }
                }
            }
            finally
            {
                Xlib.Free(data);
            }
        }

        return [new ScreenRect(0, 0, Xlib.DisplayWidth(_display, _screen), Xlib.DisplayHeight(_display, _screen))];
    }

    // EWMH: a running window manager announces itself with _NET_SUPPORTING_WM_CHECK on the root window.
    private bool HasWindowManager()
    {
        nuint type, count, after;
        int format;
        byte* data;
        var found = Xlib.GetWindowProperty(_display, _root, _netSupportingWmCheck, 0, 1, 0, 33 /* XA_WINDOW */, &type, &format, &count, &after, &data) == 0 && data != null && count > 0;
        if (data != null)
        {
            Xlib.Free(data);
        }

        return found;
    }

    private sealed class X11Window : Window
    {
        public override bool CanShowTaskbarStatus => OnePlatform.Shell.LauncherEntry.IsReachable;

        private protected override void ApplyTaskbarStatus(TaskbarStatus status) => OnePlatform.Shell.LauncherEntry.Send(AppId, status);

        // The visual and depth the window's pixels go out in: the screen's default, or the 32-bit one of a transparent window.
        private nint _visual;
        private int _depth;
        private nuint _colormap;

        private readonly X11Backend _b;
        private nuint _blankCursor;
        private bool _gotFocus;
        private int _lockCenterX, _lockCenterY;
        private bool _hiddenBeforeLock;

        private bool _grabbed;

        public X11Window(X11Backend backend, PlatformApp app, int id, WindowOptions o)
            : base(app, id)
        {
            _b = backend;
            var d = backend._display;
            var at = o.Placement is { HasPosition: true } saved ? saved : (WindowPlacement?)null;
            var (x, y, width, height) = (at?.X ?? 0, at?.Y ?? 0, o.Width, o.Height);
            var overlay = o.Overlay;
            if (overlay is { ClickThrough: true } && !SystemDesktop.XSystemNative.HasShape(d))
            {
                throw new OverlayUnavailableException("The X server or libXext has no Shape extension, so a click-through overlay cannot be made.");
            }

            if (overlay is not null)
            {
                // X has no layer-shell: the overlay is placed by hand from its anchors and margins on the screen.
                var screenW = Xlib.DisplayWidth(d, backend._screen);
                var screenH = Xlib.DisplayHeight(d, backend._screen);
                var a = overlay.Anchors;
                if (a.HasFlag(OverlayAnchors.Left) && a.HasFlag(OverlayAnchors.Right))
                {
                    width = Math.Max(1, screenW - overlay.MarginLeft - overlay.MarginRight);
                }

                if (a.HasFlag(OverlayAnchors.Top) && a.HasFlag(OverlayAnchors.Bottom))
                {
                    height = Math.Max(1, screenH - overlay.MarginTop - overlay.MarginBottom);
                }

                x = a.HasFlag(OverlayAnchors.Left) ? overlay.MarginLeft : a.HasFlag(OverlayAnchors.Right) ? screenW - width - overlay.MarginRight : (screenW - width) / 2;
                y = a.HasFlag(OverlayAnchors.Top) ? overlay.MarginTop : a.HasFlag(OverlayAnchors.Bottom) ? screenH - height - overlay.MarginBottom : (screenH - height) / 2;
            }

            _visual = backend._visual;
            _depth = backend._depth;
            if (o.Transparent)
            {
                // A 32-bit TrueColor visual has an alpha channel; the compositing manager blends it with what is behind. The window needs
                // a colormap of that visual and a border pixel, or the server refuses a window whose depth differs from its parent's.
                var info = default(Xlib.XVisualInfo);
                if (Xlib.MatchVisualInfo(d, backend._screen, 32, 4 /* TrueColor */, &info) == 0)
                {
                    throw new PlatformException("The X server has no 32-bit TrueColor visual, so a transparent window cannot be made.");
                }

                _visual = info.Visual;
                _depth = 32;
                _colormap = Xlib.CreateColormap(d, backend._root, info.Visual, 0 /* AllocNone */);
                var attributes = new Xlib.XSetWindowAttributes { BorderPixel = 0, Colormap = _colormap };
                Handle = Xlib.CreateWindow(d, backend._root, x, y, (uint)width, (uint)height, 0, 32, 1 /* InputOutput */, info.Visual, (1 << 3) | (1 << 13), &attributes);
                IsTransparent = Handle != 0;
            }
            else
            {
                Handle = Xlib.CreateSimpleWindow(d, backend._root, x, y, (uint)width, (uint)height, 0, 0, 0);
            }

            if (Handle == 0)
            {
                throw new PlatformException("The X server refused to create a window.");
            }

            Width = width;
            Height = height;
            Scale = backend._scale;
            Xlib.SelectInput(
                d,
                Handle,
                (nint)(Xlib.KeyPressMask | Xlib.KeyReleaseMask | Xlib.ButtonPressMask | Xlib.ButtonReleaseMask | Xlib.EnterWindowMask | Xlib.LeaveWindowMask
                    | Xlib.PointerMotionMask | Xlib.ExposureMask | Xlib.StructureNotifyMask | Xlib.FocusChangeMask | Xlib.PropertyChangeMask));
            backend.SelectGestures(Handle);
            var del = backend._wmDeleteWindow;
            Xlib.SetWMProtocols(d, Handle, &del, 1);
            SetTitle(o.Title);
            SetClass(o.AppId);

            // ICCCM size hints: a saved or computed position (USPosition/PPosition, with StaticGravity so the position is the client
            // area's corner), and the size limits.
            var hints = new Xlib.XSizeHints();
            if (at is { } place)
            {
                hints.Flags |= (1 << 0) | (1 << 9);
                hints.X = place.X;
                hints.Y = place.Y;
                hints.WinGravity = 10;
            }

            if (overlay is not null)
            {
                hints.Flags |= (1 << 0) | (1 << 2);
                hints.X = x;
                hints.Y = y;
            }

            if (!o.Resizable || overlay is not null)
            {
                SetLimits(ref hints, width, height, width, height);
            }
            else if (o.MinWidth > 0 || o.MinHeight > 0 || o.MaxWidth > 0 || o.MaxHeight > 0)
            {
                SetLimits(ref hints, o.MinWidth, o.MinHeight, o.MaxWidth, o.MaxHeight);
            }

            if (hints.Flags != 0)
            {
                Xlib.SetWMNormalHints(d, Handle, &hints);
            }

            Parent = o.Parent;
            Role = overlay is not null ? WindowRole.Overlay : o.Parent is not null ? WindowRole.Dialog : WindowRole.Toplevel;
            Decoration = o.Decorations == DecorationPreference.None || overlay is not null ? DecorationKind.None : DecorationKind.ServerSide;
            if (o.Parent is X11Window parentWindow)
            {
                // ICCCM 4.1.2.6: WM_TRANSIENT_FOR makes this a dialog of its parent.
                var parentId = parentWindow.Handle;
                Xlib.ChangeProperty(d, Handle, 68 /* XA_WM_TRANSIENT_FOR */, 33 /* XA_WINDOW */, 32, Xlib.PropModeReplace, (byte*)&parentId, 1);
                SetAtoms(backend._netWmWindowType, backend._typeDialog);
            }

            if (Decoration == DecorationKind.None && overlay is null)
            {
                // Motif hints: flags = MWM_HINTS_DECORATIONS, decorations = none. Window managers read this to leave the frame off.
                var motif = stackalloc nint[5] { 2, 0, 0, 0, 0 };
                Xlib.ChangeProperty(d, Handle, backend._motifWmHints, backend._motifWmHints, 32, Xlib.PropModeReplace, (byte*)motif, 5);
            }

            if (overlay is not null)
            {
                // EWMH: a dock-type window kept above others and out of the task bar. The initial state is a property because the window
                // is not mapped yet.
                SetAtoms(backend._netWmWindowType, backend._typeDock);
                SetAtoms(backend._netWmState, backend._netWmStateAbove, backend._netWmStateSkipTaskbar, backend._netWmStateSkipPager);
                SetStrut(overlay, x, y, width, height);
                if (overlay.ClickThrough)
                {
                    // An empty input shape (Shape extension, ShapeInput set to no rectangles): the window takes no pointer events, so the server gives them to the window below.
                    SystemDesktop.XSystemNative.ShapeCombineRectangles(d, Handle, 2 /* ShapeInput */, 0, 0, null, 0, 0 /* ShapeSet */, 0);
                    ClickThrough = true;
                }
            }

            InitNormalRect(x, y, width, height);
            if (o.Placement?.State == WindowState.Maximized && backend.HasWindowManager())
            {
                // A window that is not mapped yet takes its initial state from the property itself (EWMH, _NET_WM_STATE).
                var initial = stackalloc nuint[2] { backend._netWmStateMaxHorz, backend._netWmStateMaxVert };
                Xlib.ChangeProperty(d, Handle, backend._netWmState, 4 /* XA_ATOM */, 32, Xlib.PropModeReplace, (byte*)initial, 2);
                IsMaximized = true;
            }

            Xlib.MapWindow(d, Handle);
            if (o.Fullscreen)
            {
                SetFullscreen(true);
            }

            Xlib.Flush(d);
        }

        /// <summary>A popup: an override-redirect window, which the window manager neither frames nor moves, placed against its parent.</summary>
        public X11Window(X11Backend backend, PlatformApp app, int id, X11Window parent, PopupOptions o)
            : base(app, id)
        {
            _b = backend;
            var d = backend._display;
            Parent = parent;
            Role = WindowRole.Popup;
            Scale = backend._scale;
            int px, py;
            nuint child;
            _ = Xlib.TranslateCoordinates(d, parent.Handle, backend._root, 0, 0, &px, &py, &child);
            var screen = (0, 0, Xlib.DisplayWidth(d, backend._screen), Xlib.DisplayHeight(d, backend._screen));
            var placed = PopupPlacement.Place(
                (px + o.AnchorX, py + o.AnchorY, o.AnchorWidth, o.AnchorHeight), o.Anchor, o.Gravity, o.OffsetX, o.OffsetY, o.Width, o.Height, o.Adjustments, screen);
            Handle = Xlib.CreateSimpleWindow(d, backend._root, placed.X, placed.Y, (uint)placed.Width, (uint)placed.Height, 0, 0, 0);
            if (Handle == 0)
            {
                throw new PlatformException("The X server refused to create a popup window.");
            }

            var attributes = new Xlib.XSetWindowAttributes { OverrideRedirect = 1 };
            Xlib.ChangeWindowAttributes(d, Handle, Xlib.CWOverrideRedirect, &attributes);
            Width = placed.Width;
            Height = placed.Height;
            PositionInParent = (placed.X - px, placed.Y - py);
            Xlib.SelectInput(
                d,
                Handle,
                (nint)(Xlib.KeyPressMask | Xlib.KeyReleaseMask | Xlib.ButtonPressMask | Xlib.ButtonReleaseMask | Xlib.EnterWindowMask | Xlib.LeaveWindowMask
                    | Xlib.PointerMotionMask | Xlib.StructureNotifyMask | Xlib.PropertyChangeMask));
            InitNormalRect(placed.X, placed.Y, placed.Width, placed.Height);
            Xlib.MapWindow(d, Handle);
            if (o.Grab)
            {
                // Owner-events grab: our own windows still get their input, and a press anywhere else comes to the popup, which ends it.
                _grabbed = Xlib.GrabPointer(
                    d, Handle, 1, (uint)(Xlib.ButtonPressMask | Xlib.ButtonReleaseMask | Xlib.PointerMotionMask), Xlib.GrabModeAsync, Xlib.GrabModeAsync, 0, 0, 0) == 0;
            }

            Xlib.Flush(d);
        }

        /// <summary>True when a button press reported to this popup at (x, y) lies outside it, which only a press beyond all of the app's windows does.</summary>
        public bool DismissesOnPress(int x, int y) => _grabbed && (x < 0 || y < 0 || x >= Width || y >= Height);

        private static void SetLimits(ref Xlib.XSizeHints hints, int minWidth, int minHeight, int maxWidth, int maxHeight)
        {
            hints.Flags |= (1 << 4) | (1 << 5);
            hints.MinWidth = Math.Max(1, minWidth);
            hints.MinHeight = Math.Max(1, minHeight);
            hints.MaxWidth = maxWidth > 0 ? maxWidth : 32767;
            hints.MaxHeight = maxHeight > 0 ? maxHeight : 32767;
        }

        public override void SetSizeLimits(int minWidth, int minHeight, int maxWidth, int maxHeight)
        {
            var hints = new Xlib.XSizeHints();
            SetLimits(ref hints, minWidth, minHeight, maxWidth, maxHeight);
            Xlib.SetWMNormalHints(_b._display, Handle, &hints);
            Xlib.Flush(_b._display);
        }

        // ICCCM 4.1.2.5: WM_CLASS holds the instance name and the class name, each NUL-terminated, so a window manager can match the
        // window to the application's desktop entry and rules.
        // The convention a desktop with a global menu reads: two string properties naming the bus name and the object that serves the menu.
        public override bool CanSetAppMenuAddress => Role is WindowRole.Toplevel or WindowRole.Dialog;

        private protected override void AppMenuCore(string? serviceName, string? objectPath)
        {
            var service = _b.Atom("_KDE_NET_WM_APPMENU_SERVICE_NAME");
            var path = _b.Atom("_KDE_NET_WM_APPMENU_OBJECT_PATH");
            if (serviceName is null || objectPath is null)
            {
                Xlib.DeleteProperty(_b._display, Handle, service);
                Xlib.DeleteProperty(_b._display, Handle, path);
            }
            else
            {
                SetStringProperty(service, serviceName);
                SetStringProperty(path, objectPath);
            }

            Xlib.Flush(_b._display);
        }

        private void SetStringProperty(nuint property, string value)
        {
            var bytes = Encoding.ASCII.GetBytes(value);
            fixed (byte* p = bytes)
            {
                Xlib.ChangeProperty(_b._display, Handle, property, 31 /* XA_STRING */, 8, Xlib.PropModeReplace, p, bytes.Length);
            }
        }

        private void SetClass(string appId)
        {
            var bytes = Encoding.UTF8.GetBytes(appId + "\0" + appId + "\0");
            fixed (byte* p = bytes)
            {
                Xlib.ChangeProperty(_b._display, Handle, 67 /* XA_WM_CLASS */, 31 /* XA_STRING */, 8, Xlib.PropModeReplace, p, bytes.Length);
            }
        }

        private void SetAtoms(nuint property, params nuint[] atoms)
        {
            fixed (nuint* p = atoms)
            {
                Xlib.ChangeProperty(_b._display, Handle, property, 4 /* XA_ATOM */, 32, Xlib.PropModeReplace, (byte*)p, atoms.Length);
            }
        }

        // EWMH _NET_WM_STRUT_PARTIAL: space reserved along one screen edge, so maximized windows stay clear of a panel-like overlay.
        private void SetStrut(OverlayOptions overlay, int x, int y, int width, int height)
        {
            if (overlay.ExclusiveZone <= 0)
            {
                return;
            }

            var a = overlay.Anchors;
            var strut = stackalloc nint[12];
            for (var i = 0; i < 12; i++)
            {
                strut[i] = 0;
            }

            if (a == OverlayAnchors.Top || a == (OverlayAnchors.Top | OverlayAnchors.Left | OverlayAnchors.Right))
            {
                (strut[2], strut[8], strut[9]) = (overlay.ExclusiveZone + overlay.MarginTop, x, x + width - 1);
            }
            else if (a == OverlayAnchors.Bottom || a == (OverlayAnchors.Bottom | OverlayAnchors.Left | OverlayAnchors.Right))
            {
                (strut[3], strut[10], strut[11]) = (overlay.ExclusiveZone + overlay.MarginBottom, x, x + width - 1);
            }
            else if (a == OverlayAnchors.Left || a == (OverlayAnchors.Left | OverlayAnchors.Top | OverlayAnchors.Bottom))
            {
                (strut[0], strut[4], strut[5]) = (overlay.ExclusiveZone + overlay.MarginLeft, y, y + height - 1);
            }
            else if (a == OverlayAnchors.Right || a == (OverlayAnchors.Right | OverlayAnchors.Top | OverlayAnchors.Bottom))
            {
                (strut[1], strut[6], strut[7]) = (overlay.ExclusiveZone + overlay.MarginRight, y, y + height - 1);
            }
            else
            {
                return;
            }

            Xlib.ChangeProperty(_b._display, Handle, _b._netWmStrutPartial, 6 /* XA_CARDINAL */, 32, Xlib.PropModeReplace, (byte*)strut, 12);
        }

        // EWMH _NET_WM_MOVERESIZE: hands the drag that is in progress to the window manager. The client's own pointer grab from the button
        // press is released first, so the window manager can take it.
        private void MoveResize(int direction)
        {
            var d = _b._display;
            Xlib.UngrabPointer(d, 0);
            Xlib.XEvent ev = default;
            ev.Type = Xlib.ClientMessage;
            *(int*)((byte*)&ev + 16) = 1; // send_event
            *(nint*)((byte*)&ev + 24) = d;
            *(nuint*)((byte*)&ev + 32) = Handle;
            *(nuint*)((byte*)&ev + 40) = _b._netWmMoveresize;
            *(int*)((byte*)&ev + 48) = 32;
            *(nint*)((byte*)&ev + 56) = _b._lastRootX;
            *(nint*)((byte*)&ev + 64) = _b._lastRootY;
            *(nint*)((byte*)&ev + 72) = direction;
            *(nint*)((byte*)&ev + 80) = (nint)_b._lastButton;
            *(nint*)((byte*)&ev + 88) = 1; // source indication: a normal application
            Xlib.SendEvent(d, _b._root, 0, (nint)(Xlib.SubstructureNotifyMask | Xlib.SubstructureRedirectMask), &ev);
            Xlib.Flush(d);
        }

        public override void StartMove() => MoveResize(8);

        public override void StartResize(ResizeEdge edge)
        {
            var top = edge.HasFlag(ResizeEdge.Top);
            var bottom = edge.HasFlag(ResizeEdge.Bottom);
            var left = edge.HasFlag(ResizeEdge.Left);
            var right = edge.HasFlag(ResizeEdge.Right);

            // The _NET_WM_MOVERESIZE direction codes: 0 top-left, 1 top, 2 top-right, 3 right, 4 bottom-right, 5 bottom, 6 bottom-left, 7 left.
            int? direction = top && left ? 0 : top && right ? 2 : bottom && right ? 4 : bottom && left ? 6 : top ? 1 : right ? 3 : bottom ? 5 : left ? 7 : null;
            if (direction is { } dir)
            {
                MoveResize(dir);
            }
        }

        public nuint Handle { get; }

        public override NativeWindowHandle NativeHandle => new(NativeWindowKind.X11, _b._display, (nint)Handle);

        // The portal convention for X11 parents is "x11:" and the window id in hex.
        public override string GetPortalParent() => "x11:" + Handle.ToString("x", System.Globalization.CultureInfo.InvariantCulture);

        // EWMH _NET_WM_ICON: every size as width, height and ARGB words in one CARDINAL list (format 32 means C longs, 8 bytes each here).
        public override bool SetIcon(IReadOnlyList<IconImage> images, string? name = null)
        {
            var words = new List<nuint>();
            foreach (var image in IconImage.Expand(images))
            {
                foreach (var w in image.ToNetWmIcon())
                {
                    words.Add(w);
                }
            }

            var data = words.ToArray();
            fixed (nuint* p = data)
            {
                Xlib.ChangeProperty(_b._display, Handle, _b._netWmIcon, 6 /* XA_CARDINAL */, 32, Xlib.PropModeReplace, (byte*)p, data.Length);
            }

            return true;
        }

        public override void SetTitle(string title)
        {
            Title = title;
            var bytes = Encoding.UTF8.GetBytes(title);
            fixed (byte* p = bytes)
            {
                Xlib.ChangeProperty(_b._display, Handle, _b._netWmName, _b._utf8String, 8, Xlib.PropModeReplace, p, bytes.Length);
                Xlib.ChangeProperty(_b._display, Handle, 39 /* XA_WM_NAME */, 31 /* XA_STRING */, 8, Xlib.PropModeReplace, p, bytes.Length);
            }

            Xlib.Flush(_b._display);
        }

        public override void RequestSize(int width, int height)
        {
            Xlib.ResizeWindow(_b._display, Handle, (uint)Math.Max(1, width), (uint)Math.Max(1, height));
            Xlib.Flush(_b._display);
        }

        public override bool CanPlace => true;

        public override bool IsDragTargetSupported => true;

        public override bool IsDragSourceSupported => true;

        private protected override void ApplyAcceptDrops(bool accept) => _b.SetDropTarget(Handle, accept);

        private protected override void BeginDrag(PendingDrag drag, CancellationToken cancel) => _b.StartDragCore(this, drag);

        private protected override void CancelNativeDrag() => _b.CancelDragX11();

        // EWMH _NET_WM_STATE client message (action 0 remove, 1 add) to the root window; the window manager acts on it and updates the
        // property, which RefreshState reads back. Without a window manager nothing changes.
        private void SendState(int action, nuint first, nuint second)
        {
            Xlib.XEvent ev = default;
            ev.Type = Xlib.ClientMessage;
            *(int*)((byte*)&ev + 16) = 1; // send_event
            *(nint*)((byte*)&ev + 24) = _b._display;
            *(nuint*)((byte*)&ev + 32) = Handle;
            *(nuint*)((byte*)&ev + 40) = _b._netWmState;
            *(int*)((byte*)&ev + 48) = 32;
            *(nint*)((byte*)&ev + 56) = action;
            *(nuint*)((byte*)&ev + 64) = first;
            *(nuint*)((byte*)&ev + 72) = second;
            *(nint*)((byte*)&ev + 80) = 1; // source indication: a normal application
            Xlib.SendEvent(_b._display, _b._root, 0, (nint)(Xlib.SubstructureNotifyMask | Xlib.SubstructureRedirectMask), &ev);
            Xlib.Flush(_b._display);
        }

        // EWMH: _NET_WM_STATE_ABOVE through the same client message. Without a window manager nobody would act on it.
        public override bool CanKeepAbove => Role is WindowRole.Toplevel or WindowRole.Dialog && _b.HasWindowManager();

        private protected override void KeepAboveCore(bool keepAbove)
        {
            if (!CanKeepAbove)
            {
                throw new KeepAboveUnavailableException(
                    "Keeping a window above others needs an EWMH window manager (_NET_WM_STATE_ABOVE) and an ordinary window.", "_NET_WM_STATE_ABOVE");
            }

            SendState(keepAbove ? 1 : 0, _b._netWmStateAbove, 0);
            SetKeepAboveState(keepAbove);
        }

        public override void Maximize()
        {
            if (IsFullscreen)
            {
                SetFullscreen(false);
            }

            SendState(1, _b._netWmStateMaxHorz, _b._netWmStateMaxVert);
        }

        public override void Restore()
        {
            if (IsFullscreen)
            {
                SetFullscreen(false);
            }

            SendState(0, _b._netWmStateMaxHorz, _b._netWmStateMaxVert);
        }

        // _NET_FRAME_EXTENTS (EWMH): left, right, top, bottom of the frame the manager put around the window; zero without one.
        private void FrameExtents(out int left, out int top)
        {
            left = top = 0;
            var name = "_NET_FRAME_EXTENTS\0"u8;
            nuint atom;
            fixed (byte* n = name)
            {
                atom = Xlib.InternAtom(_b._display, n, 1);
            }

            if (atom == 0)
            {
                return;
            }

            nuint type, count, after;
            int format;
            byte* data;
            if (Xlib.GetWindowProperty(_b._display, Handle, atom, 0, 4, 0, 6 /* XA_CARDINAL */, &type, &format, &count, &after, &data) == 0 && data != null)
            {
                if (format == 32 && count >= 4)
                {
                    var v = (nint*)data;
                    left = (int)v[0];
                    top = (int)v[2];
                }

                Xlib.Free(data);
            }
        }

        public override void MoveTo(int x, int y)
        {
            Xlib.MoveWindow(_b._display, Handle, x, y);
            Xlib.Flush(_b._display);
        }

        private protected override void PlaceNormal(WindowPlacement placement)
        {
            var w = (uint)Math.Max(1, placement.Width);
            var h = (uint)Math.Max(1, placement.Height);
            if (placement.HasPosition)
            {
                // A placement names the client area's corner, while XMoveWindow positions the frame a reparenting window manager adds
                // (the window's gravity is the default; MoveTo keeps that meaning), so the frame's extents are taken off.
                FrameExtents(out var left, out var top);
                Xlib.MoveResizeWindow(_b._display, Handle, placement.X - left, placement.Y - top, w, h);
            }
            else
            {
                Xlib.ResizeWindow(_b._display, Handle, w, h);
            }

            Xlib.Flush(_b._display);
        }

        // Reads the window manager's view of this window: maximized when both directions are set.
        public void RefreshState(bool stateChanged = false)
        {
            nuint type, count, after;
            int format;
            byte* data;
            var horz = false;
            var vert = false;
            var above = false;
            var fullscreen = false;
            if (Xlib.GetWindowProperty(_b._display, Handle, _b._netWmState, 0, 32, 0, 4 /* XA_ATOM */, &type, &format, &count, &after, &data) == 0 && data != null)
            {
                if (format == 32)
                {
                    var atoms = (nuint*)data;
                    for (nuint i = 0; i < count && i < 32; i++)
                    {
                        horz |= atoms[i] == _b._netWmStateMaxHorz;
                        vert |= atoms[i] == _b._netWmStateMaxVert;
                        above |= atoms[i] == _b._netWmStateAbove;
                        fullscreen |= atoms[i] == _b._netWmStateFullscreen;
                    }
                }

                Xlib.Free(data);
            }

            IsMaximized = horz && vert;
            if (stateChanged)
            {
                // Only the window manager's own announcement counts: SetFullscreen has already said what was asked for, and a
                // configure event that arrives before the manager answers must not take that back.
                IsFullscreen = fullscreen;
            }

            SetKeepAboveState(above);
        }

        public override GestureSupport TouchpadGestures => _b.TouchpadGestures;

        public override void SetFullscreen(bool fullscreen)
        {
            // EWMH: ask the window manager through a client message to the root window. Without a window manager nothing changes.
            Xlib.XEvent ev = default;
            ev.Type = Xlib.ClientMessage;
            *(int*)((byte*)&ev + 16) = 1; // send_event
            *(nint*)((byte*)&ev + 24) = _b._display;
            *(nuint*)((byte*)&ev + 32) = Handle;
            *(nuint*)((byte*)&ev + 40) = _b._netWmState;
            *(int*)((byte*)&ev + 48) = 32;
            *(nint*)((byte*)&ev + 56) = fullscreen ? 1 : 0;
            *(nuint*)((byte*)&ev + 64) = _b._netWmStateFullscreen;
            *(nint*)((byte*)&ev + 88) = 1;
            Xlib.SendEvent(_b._display, _b._root, 0, (nint)(Xlib.SubstructureNotifyMask | Xlib.SubstructureRedirectMask), &ev);
            Xlib.Flush(_b._display);
            IsFullscreen = fullscreen;
            if (fullscreen)
            {
                IsMaximized = false;
            }
        }

        public override bool CanHide => Role is WindowRole.Toplevel or WindowRole.Dialog;

        // ICCCM 4.1.4: a client withdraws a window by unmapping it and sending the window manager a synthetic UnmapNotify (XWithdrawWindow
        // does both); mapping it again asks for the Normal state.
        private protected override void HideCore()
        {
            _ = Xlib.WithdrawWindow(_b._display, Handle, _b._screen);
            Xlib.Flush(_b._display);
        }

        private protected override void ShowCore()
        {
            Xlib.MapWindow(_b._display, Handle);
            Xlib.Flush(_b._display);
        }

        public override void Minimize()
        {
            Xlib.IconifyWindow(_b._display, Handle, _b._screen);
            Xlib.Flush(_b._display);
        }

        // EWMH: un-minimize by mapping the window again (ICCCM 4.1.4: the client asks for the Normal state by mapping), then send the window
        // manager _NET_ACTIVE_WINDOW with source 1 (a normal application) and the time of the user's latest input. A startup id from the
        // launcher goes in _NET_STARTUP_ID first so the window manager can tell the request is backed by a launch (startup-notification
        // specification). With no window manager nothing else would give the window focus, so it takes the focus itself.
        private protected override void ActivateCore(string? activationToken)
        {
            var d = _b._display;
            if (activationToken is not null)
            {
                var bytes = Encoding.UTF8.GetBytes(activationToken);
                fixed (byte* p = bytes)
                {
                    Xlib.ChangeProperty(d, Handle, _b._netStartupId, _b._utf8String, 8, Xlib.PropModeReplace, p, bytes.Length);
                }
            }

            if (IsMinimized)
            {
                Xlib.MapWindow(d, Handle);
            }

            if (!_b.HasWindowManager())
            {
                Xlib.RaiseWindow(d, Handle);
                Xlib.SetInputFocus(d, Handle, 2 /* RevertToParent */, 0);
                Xlib.Flush(d);
                return;
            }

            Xlib.XEvent ev = default;
            ev.Type = Xlib.ClientMessage;
            *(int*)((byte*)&ev + 16) = 1; // send_event
            *(nint*)((byte*)&ev + 24) = d;
            *(nuint*)((byte*)&ev + 32) = Handle;
            *(nuint*)((byte*)&ev + 40) = _b._netActiveWindow;
            *(int*)((byte*)&ev + 48) = 32;
            *(nint*)((byte*)&ev + 56) = 1; // source indication
            *(nuint*)((byte*)&ev + 64) = _b._lastInputTime;
            *(nuint*)((byte*)&ev + 72) = 0; // the window that is active now: none claimed
            Xlib.SendEvent(d, _b._root, 0, (nint)(Xlib.SubstructureNotifyMask | Xlib.SubstructureRedirectMask), &ev);
            Xlib.Flush(d);
        }

        public override void SetCursorHidden(bool hidden)
        {
            if (hidden == CursorHidden)
            {
                return;
            }

            CursorHidden = hidden;
            ApplyCursor();
        }

        public override void SetCursorLocked(bool locked)
        {
            if (locked == CursorLocked)
            {
                return;
            }

            var d = _b._display;
            CursorLocked = locked;
            if (locked)
            {
                _hiddenBeforeLock = CursorHidden;
                CursorHidden = true;
                // X has no relative-pointer lock without extensions, so confine the pointer to the window, keep it at the centre and
                // report how far each motion moved it from there.
                _lockCenterX = Width / 2;
                _lockCenterY = Height / 2;
                EnsureBlankCursor();
                _ = Xlib.GrabPointer(d, Handle, 1, (uint)(Xlib.ButtonPressMask | Xlib.ButtonReleaseMask | Xlib.PointerMotionMask), Xlib.GrabModeAsync, Xlib.GrabModeAsync, Handle, _blankCursor, 0);
                Xlib.WarpPointer(d, 0, Handle, 0, 0, 0, 0, _lockCenterX, _lockCenterY);
            }
            else
            {
                Xlib.UngrabPointer(d, 0);
                CursorHidden = _hiddenBeforeLock;
            }

            ApplyCursor();
        }

        public void OnMotion(int x, int y, KeyModifiers mods)
        {
            if (CursorLocked)
            {
                var dx = x - _lockCenterX;
                var dy = y - _lockCenterY;
                if (dx != 0 || dy != 0)
                {
                    App.Post(new PlatformEvent { Kind = PlatformEventKind.PointerRelativeMotion, WindowId = Id, DeltaX = dx, DeltaY = dy });
                    Xlib.WarpPointer(_b._display, 0, Handle, 0, 0, 0, 0, _lockCenterX, _lockCenterY);
                    Xlib.Flush(_b._display);
                }

                return;
            }

            App.Post(new PlatformEvent { Kind = PlatformEventKind.PointerMoved, WindowId = Id, X = x, Y = y, Modifiers = mods });
        }

        public void OnFocus(bool focused) => ApplyFocus(focused);

        public void OnScale(float scale) => ApplyScale(scale);

        public void OnConfigure(int width, int height)
        {
            // The state and the position are asked of the server now, which can be ahead of this event: a move and a maximize sent close
            // together give two events, and by the first one the window is already maximized. An event whose size is no longer the
            // window's size is stale, and the one that follows describes the window, so a stale one never updates the normal rectangle.
            RefreshState();
            nuint root, child;
            int gx, gy, x, y;
            uint gw, gh, border, depth;
            var moved = Xlib.TranslateCoordinates(_b._display, Handle, _b._root, 0, 0, &x, &y, &child) != 0;

            // The size is read after the position, not before: the server answers requests in order, so a size that still matches the event
            // means the window had not been resized yet when the position was read. Read first, a maximize could land between the two
            // requests and leave the maximized position (0,0) paired with the old size, which became the rectangle to restore to.
            var stale = Xlib.GetGeometry(_b._display, Handle, &root, &gx, &gy, &gw, &gh, &border, &depth) != 0 && (gw != (uint)width || gh != (uint)height);
            if (moved)
            {
                SetPosition(x, y, !stale);
            }

            if (width > 0 && height > 0)
            {
                ApplySize(width, height, !stale);
                if (CursorLocked)
                {
                    _lockCenterX = width / 2;
                    _lockCenterY = height / 2;
                }
            }
        }

        // A window manager that frames windows puts a window of its own between the root and the client, and the server hands the
        // pointer to that frame, whose input shape is not the client's. A click-through overlay takes the frame's input away as well.
        private void ShapeFrame()
        {
            if (!ClickThrough)
            {
                return;
            }

            nuint root, parent;
            nuint* children = null;
            uint count;
            if (Xlib.QueryTree(_b._display, Handle, &root, &parent, &children, &count) == 0)
            {
                return;
            }

            if (children != null)
            {
                Xlib.Free(children);
            }

            if (parent != 0 && parent != root)
            {
                SystemDesktop.XSystemNative.ShapeCombineRectangles(_b._display, parent, 2 /* ShapeInput */, 0, 0, null, 0, 0 /* ShapeSet */, 0);
                Xlib.Flush(_b._display);
            }
        }

        public void OnMapped()
        {
            ShapeFrame();
            IsMinimized = false;
            if (!_gotFocus)
            {
                // With no window manager nobody hands out keyboard focus, so take it once the window is visible.
                _gotFocus = true;
                Xlib.SetInputFocus(_b._display, Handle, 2 /* RevertToParent */, 0);
            }
        }

        public void OnUnmapped() => IsMinimized = true;

        public override bool CursorShapesSupported => true;

        private protected override void ApplyCursorShape() => ApplyCursor();

        private void EnsureBlankCursor()
        {
            if (_blankCursor != 0)
            {
                return;
            }

            var d = _b._display;
            var pixmap = Xlib.CreatePixmap(d, _b._root, 1, 1, 1);
            var color = default(Xlib.XColor);
            _blankCursor = Xlib.CreatePixmapCursor(d, pixmap, pixmap, &color, &color, 0, 0);
            Xlib.FreePixmap(d, pixmap);
        }

        private void ApplyCursor()
        {
            if (CursorHidden || CursorLocked)
            {
                EnsureBlankCursor();
                Xlib.DefineCursor(_b._display, Handle, _blankCursor);
            }
            else
            {
                Xlib.DefineCursor(_b._display, Handle, _b.ShapeCursor(Cursor));
            }

            Xlib.Flush(_b._display);
        }

        // CPU pictures: the server keeps no contents for a plain window, so the window keeps the picture and draws it again on Expose. It goes
        // out with the core protocol's PutImage; no extension is needed. Only a little-endian server with a 24- or 32-bit TrueColor default
        // visual in the usual red/green/blue layout takes the app's blue, green, red byte order as it is.
        private byte[]? _pixels;
        private int _pixelsWidth, _pixelsHeight;
        private nint _gc;

        public override bool CanPresentPixels => _b.CanPutImage;

        public override void PresentPixels(ReadOnlySpan<byte> bgra, int width, int height) => PresentCore(bgra, width, height, false, default);

        public override void PresentPixels(ReadOnlySpan<byte> bgra, int width, int height, ReadOnlySpan<PixelRect> dirty) => PresentCore(bgra, width, height, true, dirty);

        // Only the rectangles named go into the window's copy and out to the server (PutImage per rectangle); the first image and a new size go whole.
        private void PresentCore(ReadOnlySpan<byte> bgra, int width, int height, bool partial, ReadOnlySpan<PixelRect> dirty)
        {
            if (width <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(width), "The image must have a positive size.");
            }

            if (height <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(height), "The image must have a positive size.");
            }

            var length = checked(width * height * 4);
            if (bgra.Length < length)
            {
                throw new ArgumentOutOfRangeException(nameof(bgra), "The pixel data is shorter than width x height x 4.");
            }

            if (!CanPresentPixels)
            {
                throw new NotSupportedException("This window cannot present CPU pixels: the X server's default visual is not 24- or 32-bit little-endian TrueColor.");
            }

            if (IsClosed)
            {
                return;
            }

            var whole = !partial || _pixels is null || _pixels.Length != length || _pixelsWidth != width || _pixelsHeight != height;
            if (_pixels is null || _pixels.Length != length)
            {
                _pixels = new byte[length];
            }

            _pixelsWidth = width;
            _pixelsHeight = height;
            if (whole)
            {
                bgra[..length].CopyTo(_pixels);
                PixelBytesCopied += length;
                DrawPixels(0, 0, width, height);
            }
            else
            {
                foreach (var r in dirty)
                {
                    var area = r.Clip(width, height);
                    PixelBytesCopied += PixelRect.CopyArea(bgra, _pixels, width, area);
                    DrawPixels(area.X, area.Y, area.Width, area.Height);
                }
            }

            Xlib.Flush(_b._display);
        }

        public void OnExpose(int x, int y, int width, int height, int count)
        {
            if (count == 0 && _pixels is not null && !IsClosed)
            {
                DrawPixels(x, y, width, height);
                Xlib.Flush(_b._display);
            }
        }

        // Draws the part of the picture inside (x, y, width, height), in window pixels from the top left.
        private void DrawPixels(int x, int y, int width, int height)
        {
            var x1 = Math.Max(x, 0);
            var y1 = Math.Max(y, 0);
            var x2 = Math.Min(x + width, _pixelsWidth);
            var y2 = Math.Min(y + height, _pixelsHeight);
            if (_pixels is null || x2 <= x1 || y2 <= y1)
            {
                return;
            }

            var d = _b._display;
            if (_gc == 0)
            {
                _gc = Xlib.CreateGC(d, Handle, 0, null);
            }

            fixed (byte* data = _pixels)
            {
                var image = Xlib.CreateImage(d, _visual, (uint)_depth, Xlib.ZPixmap, 0, data, (uint)_pixelsWidth, (uint)_pixelsHeight, 32, 0);
                if (image == 0)
                {
                    return;
                }

                Xlib.PutImage(d, Handle, _gc, image, x1, y1, x1, y1, (uint)(x2 - x1), (uint)(y2 - y1));

                // XDestroyImage would free the data, which is ours: detach it (XImage.data is the pointer after width, height, xoffset, format) and free the header.
                *(nint*)(image + 16) = 0;
                Xlib.Free((void*)image);
            }
        }

        private protected override void DestroyNative()
        {
            var d = _b._display;
            if (_gc != 0)
            {
                Xlib.FreeGC(d, _gc);
                _gc = 0;
            }

            if (CursorLocked || _grabbed)
            {
                Xlib.UngrabPointer(d, 0);
            }

            if (_blankCursor != 0)
            {
                Xlib.FreeCursor(d, _blankCursor);
            }

            if (_colormap != 0)
            {
                Xlib.FreeColormap(d, _colormap);
                _colormap = 0;
            }

            _b.WindowGoneX11(Handle);
            Xlib.DestroyWindow(d, Handle);
            Xlib.Flush(d);
            _b.Forget(this);
        }
    }
}
