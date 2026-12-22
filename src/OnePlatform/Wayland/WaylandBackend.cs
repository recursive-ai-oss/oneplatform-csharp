using System.Runtime.InteropServices;
using System.Text;

namespace OnePlatform;

/// <summary>
/// Wayland through libwayland-client with our own protocol tables (generated from the protocol XML): core, xdg-shell, and where the
/// compositor offers them fractional scale, viewporter, server-side decorations, relative pointer and pointer constraints.
/// </summary>
internal sealed unsafe partial class WaylandBackend : PlatformBackend
{
    private const long RepeatPollMilliseconds = 5;

    private readonly nint _display;
    private readonly WlObject _displayObject;
    private readonly WlObject _registry;
    private readonly Dictionary<nint, WaylandSurfaceWindow> _bySurface = [];
    private readonly List<WlObject> _outputs = [];
    private readonly Dictionary<nint, int> _outputScales = [];
    private readonly Dictionary<nint, (WaylandFrame Frame, int Piece)> _frameBySurface = [];
    private (WaylandFrame Frame, int Piece)? _pointerFrame;
    private WlObject? _subcompositor, _layerShell, _activation, _toplevelIcons, _exporter, _exporterV1, _appMenuManager;
    private WlObject? _compositor, _shm, _wmBase, _seat, _fractionalScaleManager, _decorationManager, _viewporter, _relativePointerManager, _pointerConstraints, _cursorShapeManager;
    private WlObject? _pointer, _keyboard, _cursorShapeDevice;
    private XkbKeyboard? _xkb;
    private WaylandSurfaceWindow? _pointerWindow, _keyboardWindow;
    private uint _pointerSerial;
    private uint _pressSerial; // The latest button or key press: compositors accept that one for move, resize and popup grabs.
    private double _frameX, _frameY;
    private uint _inputSerial; // The latest input event serial: the compositor wants one when a client sets the clipboard.

    // Key repeat is the client's job on Wayland: the compositor only says how fast.
    private int _repeatRate = 25, _repeatDelay = 400;
    private uint _repeatCode;
    private long _repeatNext;

    public WaylandBackend(PlatformApp app)
        : base(app)
    {
        try
        {
            _display = Connect(app.Options.DisplayName);
        }
        catch (DllNotFoundException e)
        {
            throw new PlatformException("The Wayland backend needs libwayland-client and libxkbcommon: " + e.Message, e);
        }

        if (_display == 0)
        {
            throw new PlatformException("Could not connect to a Wayland compositor (check WAYLAND_DISPLAY and XDG_RUNTIME_DIR).");
        }

        _displayObject = WlObject.Wrap(_display, WlDisplay.Info, listen: false);
        _registry = _displayObject.Create(WlDisplay.Request.GetRegistry, WlRegistry.Info, 1, [0]);
        _registry.Handler = OnRegistry;
        Roundtrip();
        Roundtrip(); // The second round trip collects what the bound globals announce: seat capabilities, outputs.
        CreateSeatExtras();
        Roundtrip(); // The clipboard's current content is announced right after the data device exists.
        if (_compositor is null || _wmBase is null)
        {
            throw new PlatformException("The compositor does not offer wl_compositor and xdg_wm_base.");
        }
    }

    public override PlatformBackendKind Kind => PlatformBackendKind.Wayland;

    internal WlObject Compositor => _compositor!;

    internal WlObject? Shm => _shm;

    /// <summary>xdg_toplevel_icon_manager_v1, when the compositor offers it.</summary>
    internal WlObject? ToplevelIconManager => _toplevelIcons;

    /// <summary>org_kde_kwin_appmenu_manager, when the compositor offers it.</summary>
    internal WlObject? AppMenuManager => _appMenuManager;

    internal WlObject WmBase => _wmBase!;

    internal WlObject? FractionalScaleManager => _fractionalScaleManager;

    internal WlObject? DecorationManager => _decorationManager;

    internal WlObject? Viewporter => _viewporter;

    internal nint DisplayHandle => _display;

    internal WlObject? Subcompositor => _subcompositor;

    internal WlObject? LayerShell => _layerShell;

    /// <summary>
    /// Asks the compositor to give <paramref name="window"/> the focus and bring it forward (xdg-activation-v1). With a <paramref name="token"/> that came from
    /// whoever launched the program it activates at once; otherwise it requests a token tied to the latest input serial and activates when the compositor
    /// answers, from the event loop.
    /// </summary>
    internal void Activate(WaylandSurfaceWindow window, string? token)
    {
        if (_activation is not { } activation)
        {
            throw new ActivationUnavailableException(
                "The compositor does not offer xdg_activation_v1, so a window cannot be brought to the front. Focus changes only when the user clicks it.", XdgActivationV1.Name);
        }

        if (token is not null)
        {
            ActivateWith(activation, token, window);
            return;
        }

        // xdg_activation_v1.set_surface names the surface the user is working in, the one with the keyboard focus, not the one being raised.
        // A compositor grants nothing for a minimized or buried target, so a program raising its second window asks as its focused window.
        var source = _keyboardWindow is { IsClosed: false } focused ? focused : window;
        RequestToken(source, made =>
        {
            if (made is not null && !window.IsClosed)
            {
                ActivateWith(activation, made, window);
            }
        });
    }

    /// <summary>Whether the compositor can name a window for another program (xdg-foreign).</summary>
    internal bool OffersXdgForeign => _exporter is not null || _exporterV1 is not null;

    /// <summary>
    /// Exports a toplevel through xdg-foreign (zxdg_exporter_v2) so a portal can name it as a dialog's parent. The compositor answers right after
    /// the request, so one round trip collects the handle. Returns null when the compositor has no exporter or does not answer; the export stays
    /// until <paramref name="exported"/> is destroyed.
    /// </summary>
    internal string? ExportToplevel(WaylandSurfaceWindow window, out WlObject? exported)
    {
        exported = null;
        // Handles of the two protocol versions are not interchangeable, and a dialog's host imports with one of them. Version 2 is what current
        // toolkits import; a compositor that only has version 1 gets a version 1 handle.
        WlObject made;
        var preferV1 = Environment.GetEnvironmentVariable("ONEPLATFORM_XDG_FOREIGN") == "1";
        if (_exporter is { } exporter && !(preferV1 && _exporterV1 is not null))
        {
            made = exporter.Create(ZxdgExporterV2.Request.ExportToplevel, ZxdgExportedV2.Info, exporter.Version, [0, WlObject.Arg(window.Surface)]);
        }
        else if (_exporterV1 is { } exporterV1)
        {
            made = exporterV1.Create(ZxdgExporterV1.Request.Export, ZxdgExportedV1.Info, exporterV1.Version, [0, WlObject.Arg(window.Surface)]);
        }
        else
        {
            return null;
        }

        string? handle = null;
        made.Handler = (_, opcode, a) =>
        {
            // The handle event is opcode 0 in both versions.
            if (opcode == ZxdgExportedV2.Event.Handle)
            {
                handle = a.String(0);
            }
        };
        _ = WlClient.DisplayFlush(_display);
        Roundtrip();
        if (string.IsNullOrEmpty(handle))
        {
            made.Destroy(ZxdgExportedV2.Request.Destroy);
            return null;
        }

        exported = made;
        return handle;
    }

    /// <summary>
    /// Asks the compositor for an activation token tied to the latest input serial and <paramref name="window"/>'s surface (the token a launcher passes to
    /// a program it starts). <paramref name="done"/> runs from the event loop with the token.
    /// </summary>
    internal void RequestToken(WaylandSurfaceWindow window, Action<string?> done)
    {
        if (_activation is not { } activation)
        {
            throw new ActivationUnavailableException("The compositor does not offer xdg_activation_v1, so no activation token can be made.", XdgActivationV1.Name);
        }

        var request = activation.Create(XdgActivationV1.Request.GetActivationToken, XdgActivationTokenV1.Info, activation.Version, [0]);
        request.Handler = (sender, opcode, a) =>
        {
            if (opcode != XdgActivationTokenV1.Event.Done)
            {
                return;
            }

            var made = a.String(0);
            sender.Destroy(XdgActivationTokenV1.Request.Destroy);
            done(made);
        };
        if (_seat is { } seat)
        {
            request.Send(XdgActivationTokenV1.Request.SetSerial, [InputSerial, WlObject.Arg(seat)]);
        }

        request.Send(XdgActivationTokenV1.Request.SetSurface, [WlObject.Arg(window.Surface)]);
        request.Send(XdgActivationTokenV1.Request.Commit);
        _ = WlClient.DisplayFlush(_display);
    }

    private void ActivateWith(WlObject activation, string token, WaylandSurfaceWindow window)
    {
        var bytes = Encoding.UTF8.GetBytes(token + "\0");
        fixed (byte* p = bytes)
        {
            activation.Send(XdgActivationV1.Request.Activate, [(ulong)p, WlObject.Arg(window.Surface)]);
        }

        _ = WlClient.DisplayFlush(_display);
    }

    internal WlObject? Seat => _seat;

    /// <summary>The serial of the latest pointer button press or key press, or failing that the latest input event: what a move, resize, menu or popup grab request must quote.</summary>
    internal uint InputSerial => _pressSerial != 0 ? _pressSerial : _inputSerial;

    internal bool HasPointer => _pointer is not null;

    internal bool HasKeyboard => _keyboard is not null;

    // The scale arrives from the compositor after the window is shown, so the window keeps the logical size itself.
    public override float? LogicalSizeScale(WindowOptions options) => null;

    // Wayland compositors always blend a buffer with an alpha format.
    public override string? TransparencyUnavailable() => null;

    public override Window CreateWindow(WindowOptions options, int id)
    {
        WaylandSurfaceWindow window;
        if (options.Overlay is { } overlay)
        {
            if (_layerShell is null)
            {
                if (!overlay.FallbackToToplevel)
                {
                    throw new OverlayUnavailableException("zwlr_layer_shell_v1 not offered by the compositor, so an overlay window cannot be made.");
                }

                window = new WaylandWindow(this, App, id, options with { Overlay = null });
            }
            else
            {
                window = new WaylandLayerWindow(this, App, id, options);
            }
        }
        else
        {
            window = new WaylandWindow(this, App, id, options);
        }

        return Map(window);
    }

    public override Window CreatePopup(Window parent, PopupOptions options, int id)
    {
        if (parent is not WaylandSurfaceWindow p)
        {
            throw new ArgumentException("The parent is not a window of this application.", nameof(parent));
        }

        return Map(new WaylandPopupWindow(this, App, id, p, options));
    }

    private WaylandSurfaceWindow Map(WaylandSurfaceWindow window)
    {
        _bySurface[window.Surface.Proxy] = window;
        window.CommitInitial();
        for (var i = 0; i < 100 && !window.Configured; i++)
        {
            Pump(20);
        }

        if (!window.Configured)
        {
            window.Close();
            throw new PlatformException("The compositor never configured the new window.");
        }

        window.Present();
        return window;
    }

    internal void RegisterFrameSurface(nint surface, WaylandFrame frame, int piece) => _frameBySurface[surface] = (frame, piece);

    internal void UnregisterFrameSurface(nint surface)
    {
        if (_pointerFrame is { } f && _frameBySurface.TryGetValue(surface, out var gone) && gone.Frame == f.Frame)
        {
            _pointerFrame = null;
        }

        _frameBySurface.Remove(surface);
    }

    /// <summary>Shows the resize or default cursor that suits a point on a client-side frame.</summary>
    internal void SetFrameCursor(FrameHit hit)
    {
        var e = hit.Edge;
        var top = e.HasFlag(ResizeEdge.Top);
        var bottom = e.HasFlag(ResizeEdge.Bottom);
        var left = e.HasFlag(ResizeEdge.Left);
        var right = e.HasFlag(ResizeEdge.Right);
        var shape = hit.Kind != FrameHitKind.Resize
            ? SystemCursor.Default
            : top && left ? SystemCursor.NwResize
            : top && right ? SystemCursor.NeResize
            : bottom && left ? SystemCursor.SwResize
            : bottom && right ? SystemCursor.SeResize
            : top ? SystemCursor.NResize
            : bottom ? SystemCursor.SResize
            : left ? SystemCursor.WResize
            : SystemCursor.EResize;
        ShowShape(shape, _cursorScale);
    }

    public override void Pump(int timeoutMilliseconds)
    {
        while (WlClient.DisplayPrepareRead(_display) != 0)
        {
            Dispatch();
        }

        if (WlClient.DisplayFlush(_display) < 0 && Marshal.GetLastPInvokeError() != Libc.EAGAIN)
        {
            WlClient.DisplayCancelRead(_display);
            throw new PlatformException("Lost the connection to the Wayland compositor.");
        }

        var wait = RepeatActive() ? Math.Min(Math.Max(timeoutMilliseconds, 0), (int)RepeatPollMilliseconds) : timeoutMilliseconds;
        var fds = stackalloc Libc.PollFd[2];
        fds[0] = new Libc.PollFd { Fd = WlClient.DisplayGetFd(_display), Events = Libc.POLLIN };
        fds[1] = new Libc.PollFd { Fd = _wake.ReadFd, Events = Libc.POLLIN };
        var ready = Libc.Poll(fds, 2, wait);
        _wake.Drain();
        if (ready > 0 && (fds[0].Revents & Libc.POLLIN) != 0)
        {
            if (WlClient.DisplayReadEvents(_display) < 0)
            {
                throw new PlatformException("Lost the connection to the Wayland compositor.");
            }
        }
        else
        {
            WlClient.DisplayCancelRead(_display);
        }

        Dispatch();
        TickRepeat();
    }

    private readonly WakePipe _wake = new();

    public override void Wake() => _wake.Signal();

    public override void OpenUrl(string url) => OnePlatform.Shell.OpenUrlShell.OpenWithPortal(url);

    public override void Dispose()
    {
        foreach (var w in new List<WaylandSurfaceWindow>(_bySurface.Values))
        {
            w.Close();
        }

        _xkb?.Dispose();
        _wake.Dispose();
        if (_display != 0)
        {
            _ = WlClient.DisplayFlush(_display);
            WlClient.DisplayDisconnect(_display);
        }

        base.Dispose();
    }

    /// <summary>The whole-number scale the output with this proxy announced, 1 until it says.</summary>
    internal int OutputScale(nint output) => _outputScales.TryGetValue(output, out var s) ? s : 1;

    internal void Forget(WaylandSurfaceWindow w)
    {
        ForgetTextInputWindow(w);
        WindowGone(w);
        _bySurface.Remove(w.Surface.Proxy);
        if (_pointerWindow == w)
        {
            _pointerWindow = null;
        }

        if (_keyboardWindow == w)
        {
            _keyboardWindow = null;
            _repeatCode = 0;
        }
    }

    /// <summary>The window that holds the pointer's focus, or null while it is over a frame or another client.</summary>
    internal WaylandSurfaceWindow? PointerWindow => _pointerWindow;

    /// <summary>True when the compositor offers cursor-shape-v1 and it is in use; false means shapes are drawn from the cursor theme.</summary>
    internal bool UsesCursorShapeProtocol => _cursorShapeDevice is not null;

    private int _cursorScale = 1;
    private WlObject? _cursorSurface;
    private XcursorTheme? _theme;
    private readonly Dictionary<(SystemCursor, int), (WlObject Buffer, int HotX, int HotY)> _themedBuffers = [];

    /// <summary>Sets the pointer's picture for the window that has the pointer: hidden, or the window's shape. Does nothing before the first enter.</summary>
    internal void ApplyPointerCursor(WaylandSurfaceWindow window)
    {
        if (_pointer is null || _pointerSerial == 0 || _pointerWindow != window)
        {
            return;
        }

        _cursorScale = Math.Max(1, (int)Math.Ceiling(window.Scale));
        if (window.CursorHidden || window.CursorLocked)
        {
            _pointer.Send(WlPointer.Request.SetCursor, [WlObject.Arg(_pointerSerial), 0, 0, 0]);
            return;
        }

        ShowShape(window.Cursor, _cursorScale);
    }

    // cursor-shape-v1 lets the compositor draw the shape from its own theme; without it the client attaches a picture from the cursor theme
    // (wl_pointer.set_cursor, Wayland core protocol).
    private void ShowShape(SystemCursor shape, int scale)
    {
        if (_pointer is null || _pointerSerial == 0)
        {
            return;
        }

        if (_cursorShapeDevice is not null)
        {
            _cursorShapeDevice.Send(WpCursorShapeDeviceV1.Request.SetShape, [WlObject.Arg(_pointerSerial), CursorMaps.WaylandShape(shape)]);
            return;
        }

        if (Shm is null || _compositor is null)
        {
            return;
        }

        if (!_themedBuffers.TryGetValue((shape, scale), out var entry))
        {
            _theme ??= XcursorTheme.FromEnvironment();
            var image = _theme.Load(shape, XcursorTheme.NominalSizeFromEnvironment() * scale) ?? BuiltInCursor.Arrow(scale);
            entry = (CreateCursorBuffer(image), image.HotX / scale, image.HotY / scale);
            _themedBuffers[(shape, scale)] = entry;
        }

        _cursorSurface ??= _compositor.Create(WlCompositor.Request.CreateSurface, WlSurface.Info, _compositor.Version, [0]);
        _cursorSurface.Send(WlSurface.Request.SetBufferScale, [WlObject.Arg(scale)]);
        _cursorSurface.Send(WlSurface.Request.Attach, [WlObject.Arg(entry.Buffer), 0, 0]);
        _cursorSurface.Send(
            _cursorSurface.Version >= 4 ? WlSurface.Request.DamageBuffer : WlSurface.Request.Damage,
            [0, 0, int.MaxValue, int.MaxValue]);
        _cursorSurface.Send(WlSurface.Request.Commit);
        _pointer.Send(WlPointer.Request.SetCursor, [WlObject.Arg(_pointerSerial), WlObject.Arg(_cursorSurface), WlObject.Arg(entry.HotX), WlObject.Arg(entry.HotY)]);
    }

    private unsafe WlObject CreateCursorBuffer(XcursorImage image)
    {
        var shm = Shm!;
        var stride = checked(image.Width * 4);
        var size = checked(stride * image.Height);
        int fd;
        fixed (byte* n = "oneplatform-cursor\0"u8)
        {
            fd = Libc.MemfdCreate(n, 1 /* MFD_CLOEXEC */);
        }

        if (fd < 0 || Libc.Ftruncate(fd, size) < 0)
        {
            throw new PlatformException("Could not allocate shared memory for the cursor.");
        }

        var map = Libc.Mmap(null, (nuint)size, Libc.PROT_READ | Libc.PROT_WRITE, Libc.MAP_SHARED, fd, 0);
        if (map == (void*)-1)
        {
            _ = Libc.Close(fd);
            throw new PlatformException("Could not map shared memory for the cursor.");
        }

        image.Pixels.CopyTo(new Span<uint>(map, size / 4));
        _ = Libc.Munmap(map, (nuint)size);
        var pool = shm.Create(WlShm.Request.CreatePool, WlShmPool.Info, shm.Version, [0, (ulong)fd, (ulong)size]);
        var buffer = pool.Create(
            WlShmPool.Request.CreateBuffer, WlBuffer.Info, pool.Version, [0, 0, WlObject.Arg(image.Width), WlObject.Arg(image.Height), WlObject.Arg(stride), 0 /* ARGB8888 */]);
        pool.Destroy(WlShmPool.Request.Destroy);
        _ = Libc.Close(fd);
        return buffer;
    }

    /// <summary>Locks the pointer to a surface; null when the compositor lacks the protocols. The callback gets unaccelerated motion.</summary>
    internal bool CanLockPointer => _pointerConstraints is not null && _relativePointerManager is not null;

    internal WaylandPointerLock? StartLock(WlObject surface, Action<double, double> onRelative)
    {
        if (_pointer is null || _pointerConstraints is null || _relativePointerManager is null)
        {
            return null;
        }

        var locked = _pointerConstraints.Create(
            ZwpPointerConstraintsV1.Request.LockPointer,
            ZwpLockedPointerV1.Info,
            _pointerConstraints.Version,
            [0, WlObject.Arg(surface), WlObject.Arg(_pointer), 0, ZwpPointerConstraintsV1.LifetimeEnum.Persistent]);
        var relative = _relativePointerManager.Create(
            ZwpRelativePointerManagerV1.Request.GetRelativePointer,
            ZwpRelativePointerV1.Info,
            _relativePointerManager.Version,
            [0, WlObject.Arg(_pointer)]);
        relative.Handler = (_, opcode, a) =>
        {
            if (opcode == ZwpRelativePointerV1.Event.RelativeMotion)
            {
                // Arguments 4 and 5 are the motion before pointer acceleration, which is what mouse look wants.
                onRelative(a.Fixed(4), a.Fixed(5));
            }
        };
        return new WaylandPointerLock(locked, relative);
    }

    private static nint Connect(string? name)
    {
        if (name is null)
        {
            return WlClient.DisplayConnect(null);
        }

        var bytes = Encoding.UTF8.GetBytes(name + "\0");
        fixed (byte* p = bytes)
        {
            return WlClient.DisplayConnect(p);
        }
    }

    private static void Rethrow()
    {
        if (WlObject.PendingException is { } e)
        {
            WlObject.PendingException = null;
            throw new PlatformException("A Wayland event handler failed: " + e.Message, e);
        }
    }

    private void Roundtrip()
    {
        if (WlClient.DisplayRoundtrip(_display) < 0)
        {
            throw new PlatformException("Wayland round trip failed: protocol error " + WlClient.DisplayGetError(_display));
        }

        Rethrow();
    }

    private bool RepeatActive() => _repeatCode != 0 && _repeatRate > 0;

    private void Dispatch()
    {
        if (WlClient.DisplayDispatchPending(_display) < 0)
        {
            throw new PlatformException("Wayland protocol error " + WlClient.DisplayGetError(_display));
        }

        Rethrow();
    }

    private WlObject Bind(uint name, WlInterfaceInfo info, uint serverVersion, uint cap)
    {
        var version = Math.Min(Math.Min(serverVersion, cap), (uint)info.Version);
        var interfaceName = *(nint*)WlInterfaces.Get(info.Name);
        return _registry.Create(WlRegistry.Request.Bind, info, version, [name, (ulong)interfaceName, version, 0]);
    }

    private void OnRegistry(WlObject sender, int opcode, WlArgs a)
    {
        if (opcode == WlRegistry.Event.GlobalRemove)
        {
            OutputRemoved(a.Uint(0));
            return;
        }

        if (opcode != WlRegistry.Event.Global)
        {
            return;
        }

        var name = a.Uint(0);
        var iface = a.String(1);
        var version = a.Uint(2);
        switch (iface)
        {
            case WlCompositor.Name:
                _compositor = Bind(name, WlCompositor.Info, version, 6);
                break;
            case WlShm.Name:
                _shm = Bind(name, WlShm.Info, version, 1);
                break;
            case WlOutput.Name when version >= 2:
                // wl_output.scale (since version 2) is the only scale a compositor older than wl_surface version 6 gives.
                var output = Bind(name, WlOutput.Info, version, 4);
                var outputProxy = output.Proxy;
                _outputs.Add(output);
                OutputAdded(name, output);
                output.Handler = (_, op, args) =>
                {
                    if (op == WlOutput.Event.Scale)
                    {
                        _outputScales[outputProxy] = Math.Max(1, args.Int(0));
                        foreach (var w in new List<WaylandSurfaceWindow>(_bySurface.Values))
                        {
                            w.OutputScaleChanged();
                        }
                    }

                    OutputEvent(outputProxy, op, args);
                };
                break;
            case ZxdgOutputManagerV1.Name:
                _xdgOutputManager = Bind(name, ZxdgOutputManagerV1.Info, version, 3);
                OutputManagerArrived();
                break;
            case XdgWmBase.Name:
                _wmBase = Bind(name, XdgWmBase.Info, version, 5);
                _wmBase.Handler = (o, op, args) =>
                {
                    if (op == XdgWmBase.Event.Ping)
                    {
                        o.Send(XdgWmBase.Request.Pong, [args.Uint(0)]);
                    }
                };
                break;
            case WlSeat.Name:
                _seat = Bind(name, WlSeat.Info, version, 8);
                _seat.Handler = OnSeat;
                break;
            case WpFractionalScaleManagerV1.Name:
                _fractionalScaleManager = Bind(name, WpFractionalScaleManagerV1.Info, version, 1);
                break;
            case WlSubcompositor.Name:
                _subcompositor = Bind(name, WlSubcompositor.Info, version, 1);
                break;
            case XdgActivationV1.Name:
                _activation = Bind(name, XdgActivationV1.Info, version, 1);
                break;
            case ExtIdleNotifierV1.Name:
                _idleNotifier = Bind(name, ExtIdleNotifierV1.Info, version, 1);
                break;
            case ZxdgExporterV1.Name:
                _exporterV1 = Bind(name, ZxdgExporterV1.Info, version, 1);
                break;
            case ZxdgExporterV2.Name:
                _exporter = Bind(name, ZxdgExporterV2.Info, version, 1);
                break;
            case OrgKdeKwinAppmenuManager.Name:
                _appMenuManager = Bind(name, OrgKdeKwinAppmenuManager.Info, version, 1);
                break;
            case XdgToplevelIconManagerV1.Name:
                _toplevelIcons = Bind(name, XdgToplevelIconManagerV1.Info, version, 1);
                break;
            case ZwlrLayerShellV1.Name:
                _layerShell = Bind(name, ZwlrLayerShellV1.Info, version, 4);
                break;
            case ZxdgDecorationManagerV1.Name when App.Options.UseServerDecorations:
                _decorationManager = Bind(name, ZxdgDecorationManagerV1.Info, version, 1);
                break;
            case WpViewporter.Name:
                _viewporter = Bind(name, WpViewporter.Info, version, 1);
                break;
            case ZwpRelativePointerManagerV1.Name:
                _relativePointerManager = Bind(name, ZwpRelativePointerManagerV1.Info, version, 1);
                break;
            case ZwpPointerGesturesV1.Name:
                _gestures = Bind(name, ZwpPointerGesturesV1.Info, version, 3);
                CreateGestures();
                break;
            case ZwpPointerConstraintsV1.Name:
                _pointerConstraints = Bind(name, ZwpPointerConstraintsV1.Info, version, 1);
                break;
            case WlDataDeviceManager.Name:
                _dataDeviceManager = Bind(name, WlDataDeviceManager.Info, version, 3);
                break;
            case ZwpTextInputManagerV3.Name:
                _textInputManager = Bind(name, ZwpTextInputManagerV3.Info, version, 1);
                break;
            case WpCursorShapeManagerV1.Name when Environment.GetEnvironmentVariable("ONEPLATFORM_CURSOR_SHAPE") != "off":
                // ONEPLATFORM_CURSOR_SHAPE=off keeps the protocol unused, so the themed-picture path can be exercised on a compositor that has it.
                _cursorShapeManager = Bind(name, WpCursorShapeManagerV1.Info, version, 1);
                break;
        }
    }

    private void OnSeat(WlObject seat, int opcode, WlArgs a)
    {
        if (opcode != WlSeat.Event.Capabilities)
        {
            return;
        }

        var caps = a.Uint(0);
        var hasPointer = (caps & WlSeat.CapabilityEnum.Pointer) != 0;
        if (hasPointer && _pointer is null)
        {
            _pointer = seat.Create(WlSeat.Request.GetPointer, WlPointer.Info, seat.Version, [0]);
            _pointer.Handler = OnPointer;
            if (_cursorShapeManager is not null)
            {
                _cursorShapeDevice = _cursorShapeManager.Create(
                    WpCursorShapeManagerV1.Request.GetPointer, WpCursorShapeDeviceV1.Info, _cursorShapeManager.Version, [0, WlObject.Arg(_pointer)]);
            }

            CreateGestures();
            foreach (var w in new List<WaylandSurfaceWindow>(_bySurface.Values))
            {
                w.PointerAppeared();
            }
        }
        else if (!hasPointer && _pointer is not null)
        {
            DestroyGestures();
            _pointer.Release();
            _pointer = null;
        }

        var hasTouch = (caps & WlSeat.CapabilityEnum.Touch) != 0;
        if (hasTouch && _touch is null)
        {
            _touch = seat.Create(WlSeat.Request.GetTouch, WlTouch.Info, seat.Version, [0]);
            _touch.Handler = OnTouch;
        }
        else if (!hasTouch && _touch is not null)
        {
            CancelTouches();
            _touch.Release();
            _touch = null;
        }

        var hasKeyboard = (caps & WlSeat.CapabilityEnum.Keyboard) != 0;
        if (hasKeyboard && _keyboard is null)
        {
            _keyboard = seat.Create(WlSeat.Request.GetKeyboard, WlKeyboard.Info, seat.Version, [0]);
            _keyboard.Handler = OnKeyboard;
        }
        else if (!hasKeyboard && _keyboard is not null)
        {
            _keyboard.Release();
            _keyboard = null;
        }
    }

    private WlObject? _touch;

    // Open contacts: the compositor's id for a finger, the window it landed on and the small number the app sees (reused after the finger
    // lifts, as PlatformEvent.TouchId says). wl_touch events only count as a frame once wl_touch.frame arrives, but each is posted as it
    // comes: the app reads them in order either way.
    private readonly Dictionary<int, (WaylandSurfaceWindow Window, int Slot, float X, float Y)> _contacts = [];

    private void OnTouch(WlObject touch, int opcode, WlArgs a)
    {
        switch (opcode)
        {
            case WlTouch.Event.Down:
                if (_bySurface.GetValueOrDefault(a.Object(2)) is { } w)
                {
                    _inputSerial = a.Uint(0);
                    var slot = 0;
                    while (SlotInUse(slot))
                    {
                        slot++;
                    }

                    var (dx, dy) = (w.ToPixels(a.Fixed(4)), w.ToPixels(a.Fixed(5)));
                    _contacts[a.Int(3)] = (w, slot, dx, dy);
                    PostTouch(PlatformEventKind.TouchDown, w, slot, dx, dy);
                }

                break;
            case WlTouch.Event.Motion when _contacts.TryGetValue(a.Int(1), out var moving):
                var (mx, my) = (moving.Window.ToPixels(a.Fixed(2)), moving.Window.ToPixels(a.Fixed(3)));
                _contacts[a.Int(1)] = moving with { X = mx, Y = my };
                PostTouch(PlatformEventKind.TouchMove, moving.Window, moving.Slot, mx, my);
                break;
            case WlTouch.Event.Up when _contacts.Remove(a.Int(2), out var lifted):
                _inputSerial = a.Uint(0);
                PostTouch(PlatformEventKind.TouchUp, lifted.Window, lifted.Slot, lifted.X, lifted.Y);
                break;
            case WlTouch.Event.Cancel:
                CancelTouches();
                break;
        }
    }

    private bool SlotInUse(int slot)
    {
        foreach (var c in _contacts.Values)
        {
            if (c.Slot == slot)
            {
                return true;
            }
        }

        return false;
    }

    private void CancelTouches()
    {
        foreach (var (window, slot, x, y) in _contacts.Values)
        {
            PostTouch(PlatformEventKind.TouchCancel, window, slot, x, y);
        }

        _contacts.Clear();
    }

    private void PostTouch(PlatformEventKind kind, WaylandSurfaceWindow w, int slot, float x, float y) =>
        App.Post(new PlatformEvent
        {
            Kind = kind,
            WindowId = w.Id,
            TouchId = slot,
            X = x,
            Y = y,
            Pressure = kind is PlatformEventKind.TouchUp or PlatformEventKind.TouchCancel ? 0f : 1f,
            PointerType = PointerKind.Touch,
        });

    // A compositor does not have to send wl_pointer.leave when a surface is unmapped by a null-buffer commit, and may keep delivering
    // motion and buttons to it. The pointer is therefore taken as having left a window the moment it hides itself, and input for a
    // hidden window is dropped, so a hidden window never sees events for a surface the user cannot see.
    private WaylandSurfaceWindow? _pointerLeftByHide;

    internal void WindowHidden(WaylandSurfaceWindow w)
    {
        if (_pointerWindow == w && _pointerLeftByHide != w)
        {
            _pointerLeftByHide = w;
            App.Post(new PlatformEvent { Kind = PlatformEventKind.PointerInside, WindowId = w.Id, Focused = false });
        }
    }

    private void OnPointer(WlObject pointer, int opcode, WlArgs a)
    {
        if (_pointerWindow is { IsVisible: false } && opcode is WlPointer.Event.Motion or WlPointer.Event.Button or WlPointer.Event.Axis
            or WlPointer.Event.AxisValue120 or WlPointer.Event.AxisDiscrete)
        {
            return;
        }

        switch (opcode)
        {
            case WlPointer.Event.Enter:
                _pointerSerial = a.Uint(0);
                _inputSerial = _pointerSerial;
                _pointerLeftByHide = null;
                _pointerWindow = _bySurface.GetValueOrDefault(a.Object(1));
                _pointerFrame = _frameBySurface.TryGetValue(a.Object(1), out var onFrame) ? onFrame : null;
                if (_pointerFrame is { } entered)
                {
                    _frameX = a.Fixed(2);
                    _frameY = a.Fixed(3);
                    entered.Frame.OnEnter(entered.Piece, a.Fixed(2), a.Fixed(3));
                }

                if (_pointerWindow is { } w)
                {
                    w.OnShown();
                    ApplyPointerCursor(w);
                    App.Post(new PlatformEvent { Kind = PlatformEventKind.PointerInside, WindowId = w.Id, Focused = true });
                    w.OnPointerMove(a.Fixed(2), a.Fixed(3));
                }

                break;
            case WlPointer.Event.Leave:
                if (_pointerWindow is { } left && _pointerLeftByHide != left)
                {
                    App.Post(new PlatformEvent { Kind = PlatformEventKind.PointerInside, WindowId = left.Id, Focused = false });
                }

                _pointerWindow = null;
                _pointerLeftByHide = null;
                _pointerFrame?.Frame.OnLeave();
                _pointerFrame = null;
                break;
            case WlPointer.Event.Motion:
                if (_pointerLeftByHide is { } back && back == _pointerWindow)
                {
                    // Shown again with the pointer still over it: the compositor goes on with motion and sends no new enter.
                    _pointerLeftByHide = null;
                    App.Post(new PlatformEvent { Kind = PlatformEventKind.PointerInside, WindowId = back.Id, Focused = true });
                }

                _pointerWindow?.OnPointerMove(a.Fixed(1), a.Fixed(2));
                _pointerFrame?.Frame.OnMotion(_pointerFrame.Value.Piece, a.Fixed(1), a.Fixed(2));
                if (_pointerFrame is not null)
                {
                    _frameX = a.Fixed(1);
                    _frameY = a.Fixed(2);
                }

                break;
            case WlPointer.Event.Button:
                _inputSerial = a.Uint(0);
                _pointerButtonDown = a.Uint(3) == WlPointer.ButtonStateEnum.Pressed;
                if (_pointerButtonDown)
                {
                    _pressSerial = a.Uint(0);
                }

                if (_pointerFrame is { } hit)
                {
                    hit.Frame.OnButton(hit.Piece, _frameX, _frameY, a.Uint(0), a.Uint(2), a.Uint(3) == WlPointer.ButtonStateEnum.Pressed);
                    break;
                }

                if (_pointerWindow is { } bw)
                {
                    // Button codes are the kernel's BTN_* values.
                    MouseButton? button = a.Uint(2) switch
                    {
                        0x110 => MouseButton.Left,
                        0x111 => MouseButton.Right,
                        0x112 => MouseButton.Middle,
                        0x113 => MouseButton.Back,
                        0x114 => MouseButton.Forward,
                        _ => null,
                    };
                    if (button is { } b)
                    {
                        App.Post(new PlatformEvent
                        {
                            Kind = a.Uint(3) == WlPointer.ButtonStateEnum.Pressed ? PlatformEventKind.PointerButtonDown : PlatformEventKind.PointerButtonUp,
                            WindowId = bw.Id,
                            Button = b,
                            X = App.Input.PointerX,
                            Y = App.Input.PointerY,
                            Modifiers = _xkb?.Modifiers ?? KeyModifiers.None,
                        });
                    }
                }

                break;
            case WlPointer.Event.AxisValue120 when _pointerWindow is not null:
                _axisSteps[a.Uint(0) & 1] = true;
                PostWheel(a.Uint(0), a.Int(1) / 120f);
                break;
            case WlPointer.Event.AxisDiscrete when _pointerWindow is not null && pointer.Version is >= 5 and < 8:
                _axisSteps[a.Uint(0) & 1] = true;
                PostWheel(a.Uint(0), a.Int(1));
                break;
            case WlPointer.Event.Axis when _pointerWindow is not null && pointer.Version < 5:
                PostWheel(a.Uint(1), (float)(a.Fixed(2) / 10.0));
                break;
            case WlPointer.Event.Axis when _pointerWindow is not null:
                // Version 5 and later: whole steps arrive as axis_discrete or axis_value120 and this event carries the same motion in
                // surface units. A source that sends only the axis (continuous scrolling, injected input) is read at the frame's end,
                // ten units to a step as before version 5.
                _axisUnits[a.Uint(1) & 1] += (float)a.Fixed(2);
                break;
            case WlPointer.Event.AxisSource:
                _axisSource = a.Uint(0);
                break;
            case WlPointer.Event.Frame:
                // Finger and continuous sources report surface units, ten to a step as before version 5. A frame with no source, or
                // a wheel's, that carries no step event is a virtual device sending the step count itself (a unit is a notch).
                var perStep = _axisSource is WlPointer.AxisSourceEnum.Finger or WlPointer.AxisSourceEnum.Continuous or WlPointer.AxisSourceEnum.WheelTilt ? 10f : 1f;
                for (uint axis = 0; axis < 2; axis++)
                {
                    if (!_axisSteps[axis] && _axisUnits[axis] != 0f && _pointerWindow is not null)
                    {
                        PostWheel(axis, _axisUnits[axis] / perStep);
                    }

                    _axisSteps[axis] = false;
                    _axisUnits[axis] = 0f;
                }

                _axisSource = uint.MaxValue;

                break;
        }
    }

    private uint _axisSource = uint.MaxValue;
    private readonly bool[] _axisSteps = new bool[2];
    private readonly float[] _axisUnits = new float[2];

    // Axis 0 is vertical (positive scrolls down), axis 1 horizontal (positive scrolls right). Ours: positive Y is away from the user.
    private void PostWheel(uint axis, float notches)
    {
        var w = _pointerWindow!;
        App.Post(new PlatformEvent
        {
            Kind = PlatformEventKind.PointerWheel,
            WindowId = w.Id,
            DeltaX = axis == WlPointer.AxisEnum.HorizontalScroll ? notches : 0f,
            DeltaY = axis == WlPointer.AxisEnum.VerticalScroll ? -notches : 0f,
            X = App.Input.PointerX,
            Y = App.Input.PointerY,
            Modifiers = _xkb?.Modifiers ?? KeyModifiers.None,
        });
    }

    private void OnKeyboard(WlObject keyboard, int opcode, WlArgs a)
    {
        switch (opcode)
        {
            case WlKeyboard.Event.Keymap:
                LoadKeymap(a.Fd(1), a.Uint(2));
                break;
            case WlKeyboard.Event.Enter:
                _inputSerial = a.Uint(0);
                _keyboardWindow = _bySurface.GetValueOrDefault(a.Object(1));
                _keyboardWindow?.OnFocus(true);
                break;
            case WlKeyboard.Event.Leave:
                _keyboardWindow?.OnFocus(false);
                _keyboardWindow = null;
                _repeatCode = 0;
                break;
            case WlKeyboard.Event.Key:
                _inputSerial = a.Uint(0);
                if (a.Uint(3) == WlKeyboard.KeyStateEnum.Pressed)
                {
                    _pressSerial = a.Uint(0);
                }

                OnKey(a.Uint(2) + 8, a.Uint(3) == WlKeyboard.KeyStateEnum.Pressed);
                break;
            case WlKeyboard.Event.Modifiers:
                _xkb?.UpdateMask(a.Uint(1), a.Uint(2), a.Uint(3), a.Uint(4));
                break;
            case WlKeyboard.Event.RepeatInfo:
                _repeatRate = a.Int(0);
                _repeatDelay = a.Int(1);
                break;
        }
    }

    private void LoadKeymap(int fd, uint size)
    {
        try
        {
            var map = Libc.Mmap(null, size, Libc.PROT_READ, Libc.MAP_PRIVATE, fd, 0);
            if (map == (void*)-1)
            {
                return;
            }

            var text = Encoding.UTF8.GetString((byte*)map, (int)size).TrimEnd('\0');
            _ = Libc.Munmap(map, size);
            _xkb?.Dispose();
            _xkb = XkbKeyboard.FromText(text);
        }
        finally
        {
            _ = Libc.Close(fd);
        }
    }

    private void OnKey(uint code, bool down)
    {
        if (_keyboardWindow is not { } w || _xkb is null)
        {
            return;
        }

        var key = XkbKeyboard.KeyFor(code);
        var mods = _xkb.Modifiers;
        if (!down)
        {
            if (_repeatCode == code)
            {
                _repeatCode = 0;
            }

            App.Post(new PlatformEvent { Kind = PlatformEventKind.KeyUp, WindowId = w.Id, Key = key, Modifiers = mods });
            return;
        }

        PostKeyDown(w, code, key, mods, repeat: false);
        _repeatCode = code;
        _repeatNext = Environment.TickCount64 + _repeatDelay;
    }

    private void PostKeyDown(WaylandSurfaceWindow w, uint code, Key key, KeyModifiers mods, bool repeat)
    {
        App.Post(new PlatformEvent { Kind = PlatformEventKind.KeyDown, WindowId = w.Id, Key = key, Modifiers = mods, IsRepeat = repeat });
        var text = _xkb!.TextFor(code);
        if (text is not null && (mods & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) == 0)
        {
            App.Post(new PlatformEvent { Kind = PlatformEventKind.TextInput, WindowId = w.Id, Text = text, Modifiers = mods });
        }
    }

    private void TickRepeat()
    {
        if (!RepeatActive() || _keyboardWindow is not { } w || _xkb is null)
        {
            return;
        }

        var now = Environment.TickCount64;
        var interval = Math.Max(1, 1000 / _repeatRate);
        while (now >= _repeatNext && _repeatCode != 0)
        {
            PostKeyDown(w, _repeatCode, XkbKeyboard.KeyFor(_repeatCode), _xkb.Modifiers, repeat: true);
            _repeatNext += interval;
        }
    }
}

/// <summary>The two Wayland objects that make up a pointer lock; destroy them to unlock.</summary>
internal sealed class WaylandPointerLock
{
    private readonly WlObject _locked;
    private readonly WlObject _relative;

    public WaylandPointerLock(WlObject locked, WlObject relative)
    {
        _locked = locked;
        _relative = relative;
    }

    public void Release()
    {
        _locked.Destroy(ZwpLockedPointerV1.Request.Destroy);
        _relative.Destroy(ZwpRelativePointerV1.Request.Destroy);
    }
}
