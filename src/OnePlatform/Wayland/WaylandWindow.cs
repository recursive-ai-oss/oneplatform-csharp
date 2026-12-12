namespace OnePlatform;

/// <summary>
/// A toplevel window on Wayland: a wl_surface given the xdg_toplevel role, with the frame negotiated through xdg-decoration (drawn by the
/// compositor) or drawn by the client as a <see cref="WaylandFrame"/> where the compositor offers nothing.
/// </summary>
internal sealed unsafe class WaylandWindow : WaylandSurfaceWindow
{
    private readonly WlObject _xdgSurface;
    private readonly WlObject _toplevel;
    private readonly WlObject? _decoration;
    private readonly DecorationPreference _preference;
    private readonly string _appId;
    private WaylandFrame? _frame;
    private uint? _announcedMode;
    private int _minW, _minH, _maxW, _maxH;
    private int _pendingWidth, _pendingHeight;
    private bool _pendingFullscreen, _pendingMaximized, _pendingActivated;

    public WaylandWindow(WaylandBackend backend, PlatformApp app, int id, WindowOptions o)
        : base(backend, app, id, o.Width, o.Height, o.Title, o.SoftwareSurface)
    {
        IsTransparent = o.Transparent;
        _limitsLogical = o.SizeInLogicalUnits;
        if (!o.SizeInLogicalUnits)
        {
            KeepInitialSizeInPixels();
        }

        _preference = o.Decorations;
        _appId = o.AppId;
        _xdgSurface = backend.WmBase.Create(XdgWmBase.Request.GetXdgSurface, XdgSurface.Info, backend.WmBase.Version, [0, WlObject.Arg(Surface)]);
        _xdgSurface.Handler = OnXdgSurface;
        _toplevel = _xdgSurface.Create(XdgSurface.Request.GetToplevel, XdgToplevel.Info, _xdgSurface.Version, [0]);
        _toplevel.Handler = OnToplevel;

        SendString(_toplevel, XdgToplevel.Request.SetTitle, o.Title);
        SendString(_toplevel, XdgToplevel.Request.SetAppId, o.AppId);
        if (o.Parent is { } parent)
        {
            if (parent is not WaylandWindow parentWindow)
            {
                throw new ArgumentException("A dialog's parent must be an ordinary window of the same application.", nameof(o));
            }

            _toplevel.Send(XdgToplevel.Request.SetParent, [WlObject.Arg(parentWindow._toplevel)]);
            Parent = parent;
            Role = WindowRole.Dialog;
        }

        _minW = o.Resizable ? o.MinWidth : o.Width;
        _minH = o.Resizable ? o.MinHeight : o.Height;
        _maxW = o.Resizable ? o.MaxWidth : o.Width;
        _maxH = o.Resizable ? o.MaxHeight : o.Height;
        ApplyLimits();

        if (backend.DecorationManager is { } decorations)
        {
            _decoration = decorations.Create(
                ZxdgDecorationManagerV1.Request.GetToplevelDecoration, ZxdgToplevelDecorationV1.Info, decorations.Version, [0, WlObject.Arg(_toplevel)]);
            _decoration.Handler = OnDecoration;
            _decoration.Send(
                ZxdgToplevelDecorationV1.Request.SetMode,
                [_preference == DecorationPreference.Auto ? ZxdgToplevelDecorationV1.ModeEnum.ServerSide : ZxdgToplevelDecorationV1.ModeEnum.ClientSide]);
        }

        // xdg-shell lets a client ask for a state and a size but never for a position, so only those are placed here.
        InitNormalRect(0, 0, o.Width, o.Height);
        if (o.Placement?.State == WindowState.Maximized)
        {
            _toplevel.Send(XdgToplevel.Request.SetMaximized);
        }

        if (o.Fullscreen)
        {
            _toplevel.Send(XdgToplevel.Request.SetFullscreen, [0]);
        }
    }

    // xdg-toplevel has no keep-above request; KWin's scripting interface is the one documented way (see KwinKeepAbove).
    public override bool CanKeepAbove => KwinKeepAbove.IsAvailable();

    private protected override void KeepAboveCore(bool keepAbove)
    {
        KwinKeepAbove.Apply(_appId, keepAbove);
        SetKeepAboveState(keepAbove);
    }

    // xdg-toplevel-icon-v1: an icon object with a name and one shm buffer per size, assigned to the toplevel and applied with its next commit.
    // The buffers have to outlive the icon object, so they are destroyed after it.
    public override bool SetIcon(IReadOnlyList<IconImage> images, string? name = null)
    {
        var expanded = IconImage.Expand(images);
        if (B.ToplevelIconManager is not { } manager || IsClosed)
        {
            return false;
        }

        var icon = manager.Create(XdgToplevelIconManagerV1.Request.CreateIcon, XdgToplevelIconV1.Info, manager.Version, [0]);
        if (!string.IsNullOrEmpty(name))
        {
            SendString(icon, XdgToplevelIconV1.Request.SetName, name);
        }

        var buffers = new List<WlObject>();
        foreach (var image in expanded)
        {
            // The protocol wants square buffers.
            if (image.Width == image.Height && B.Shm is not null)
            {
                var buffer = WaylandShm.CreateBuffer(B, image.Width, image.Height, image.ToPremultipliedArgb());
                buffers.Add(buffer);
                icon.Send(XdgToplevelIconV1.Request.AddBuffer, [WlObject.Arg(buffer), 1]);
            }
        }

        manager.Send(XdgToplevelIconManagerV1.Request.SetIcon, [WlObject.Arg(_toplevel), WlObject.Arg(icon)]);
        icon.Destroy(XdgToplevelIconV1.Request.Destroy);
        foreach (var buffer in buffers)
        {
            buffer.Destroy(WlBuffer.Request.Destroy);
        }

        if (Configured)
        {
            Surface.Send(WlSurface.Request.Commit);
        }

        return true;
    }

    public override bool CanHide => Role is WindowRole.Toplevel or WindowRole.Dialog;

    // xdg-shell: "Attaching a null buffer to a toplevel unmaps the surface", which discards the toplevel's attributes (title, app id, state,
    // limits). Configured goes false so no commit puts a buffer back until the compositor has configured the re-mapped window.
    private protected override void HideCore()
    {
        Surface.Send(WlSurface.Request.Attach, [0, 0, 0]);
        Surface.Send(WlSurface.Request.Commit);
        Configured = false;
        IsMaximized = false;
        IsFullscreen = false;
        B.WindowHidden(this);
    }

    // Re-mapping: set the attributes again, then commit without a buffer; the configure that answers is acknowledged by OnXdgSurface,
    // which presents again.
    private protected override void ShowCore()
    {
        SendString(_toplevel, XdgToplevel.Request.SetTitle, Title);
        SendString(_toplevel, XdgToplevel.Request.SetAppId, _appId);
        if (Parent is WaylandWindow parent)
        {
            _toplevel.Send(XdgToplevel.Request.SetParent, [WlObject.Arg(parent._toplevel)]);
        }

        _limitsSent = false;
        ApplyLimits();
        if (_decoration is not null)
        {
            _decoration.Send(
                ZxdgToplevelDecorationV1.Request.SetMode,
                [_preference == DecorationPreference.Auto ? ZxdgToplevelDecorationV1.ModeEnum.ServerSide : ZxdgToplevelDecorationV1.ModeEnum.ClientSide]);
        }

        Surface.Send(WlSurface.Request.Commit);
    }

    internal WlObject Toplevel => _toplevel;

    internal WlObject XdgSurfaceObject => _xdgSurface;

    public override void Maximize()
    {
        if (IsFullscreen)
        {
            SetFullscreen(false);
        }

        _toplevel.Send(XdgToplevel.Request.SetMaximized);
    }

    public override void Restore()
    {
        if (IsFullscreen)
        {
            SetFullscreen(false);
        }

        _toplevel.Send(XdgToplevel.Request.UnsetMaximized);
    }

    public override void SetTitle(string title)
    {
        Title = title;
        SendString(_toplevel, XdgToplevel.Request.SetTitle, title);
        UpdateFrame();
    }

    public override void RequestSize(int width, int height)
    {
        // Wayland clients decide their own size by the buffer they attach; the new size becomes real when the next frame is committed.
        DropInitialPixelSize();
        LogicalWidth = Math.Max(1, (int)Math.Round(width / Scale));
        LogicalHeight = Math.Max(1, (int)Math.Round(height / Scale));
        ApplySize(Math.Max(1, width), Math.Max(1, height));
        UpdateFrame();
        Present();
    }

    public override void SetFullscreen(bool fullscreen)
    {
        if (fullscreen)
        {
            _toplevel.Send(XdgToplevel.Request.SetFullscreen, [0]);
        }
        else
        {
            _toplevel.Send(XdgToplevel.Request.UnsetFullscreen);
        }

        IsFullscreen = fullscreen;
    }

    // xdg-shell has no minimized state. The window is taken as minimized from the request until the compositor shows it again, which it
    // does by handing over activation (a configure with the activated state, or keyboard focus) or by delivering the pointer to it, since
    // a hidden surface gets none of them. A compositor that lists its capabilities (xdg_toplevel.wm_capabilities) without minimize
    // would ignore the request, so the call throws instead of marking the window.
    private bool _canMinimize = true;

    public override bool CanMinimize => _canMinimize;

    public override void Minimize()
    {
        if (!_canMinimize)
        {
            throw new MinimizeUnavailableException("This compositor does not offer minimizing windows (it left minimize out of xdg_toplevel.wm_capabilities).",
                "xdg_toplevel.wm_capabilities: minimize");
        }

        _toplevel.Send(XdgToplevel.Request.SetMinimized);
        IsMinimized = true;
    }

    internal override void OnShown() => IsMinimized = false;

    public override void OnFocus(bool focused)
    {
        if (focused)
        {
            IsMinimized = false;
        }

        base.OnFocus(focused);
        UpdateFrame();
    }

    public override void SetSizeLimits(int minWidth, int minHeight, int maxWidth, int maxHeight)
    {
        _limitsLogical = false;
        (_minW, _minH, _maxW, _maxH) = (Math.Max(0, minWidth), Math.Max(0, minHeight), Math.Max(0, maxWidth), Math.Max(0, maxHeight));
        ApplyLimits();
    }

    public override void StartMove() => StartMoveAt(B.InputSerial);

    public override void StartResize(ResizeEdge edge) => StartResizeAt(B.InputSerial, edge);

    public override bool CanShowWindowMenu => true;

    public override void ShowWindowMenu(int x, int y) =>
        ShowWindowMenuAt(B.InputSerial, (int)Math.Round(x / Scale), (int)Math.Round(y / Scale));

    public void StartMoveAt(uint serial)
    {
        if (B.Seat is { } seat)
        {
            _toplevel.Send(XdgToplevel.Request.Move, [WlObject.Arg(seat), serial]);
        }
    }

    public void StartResizeAt(uint serial, ResizeEdge edge)
    {
        var e = (edge.HasFlag(ResizeEdge.Top) ? XdgToplevel.ResizeEdgeEnum.Top : 0u)
            | (edge.HasFlag(ResizeEdge.Bottom) ? XdgToplevel.ResizeEdgeEnum.Bottom : 0u)
            | (edge.HasFlag(ResizeEdge.Left) ? XdgToplevel.ResizeEdgeEnum.Left : 0u)
            | (edge.HasFlag(ResizeEdge.Right) ? XdgToplevel.ResizeEdgeEnum.Right : 0u);
        if (e != 0 && B.Seat is { } seat)
        {
            _toplevel.Send(XdgToplevel.Request.Resize, [WlObject.Arg(seat), serial, e]);
        }
    }

    public void ShowWindowMenuAt(uint serial, int logicalX, int logicalY)
    {
        if (B.Seat is { } seat)
        {
            _toplevel.Send(XdgToplevel.Request.ShowWindowMenu, [WlObject.Arg(seat), serial, WlObject.Arg(logicalX), WlObject.Arg(logicalY)]);
        }
    }

    public void ToggleMaximize()
    {
        if (IsMaximized)
        {
            Restore();
        }
        else
        {
            Maximize();
        }
    }

    public void RequestCloseFromFrame() =>
        App.Post(new PlatformEvent { Kind = PlatformEventKind.WindowCloseRequested, WindowId = Id });

    private protected override void OnScaleApplied() => UpdateFrame();

    internal override int FrameTop => BarHeight;

    private int BarHeight => Decoration == DecorationKind.ClientSide && !IsFullscreen ? WaylandFrame.Bar : 0;

    // xdg-shell sizes are window geometry, which includes a client-side title bar but not the content-only size the program asked for.
    private void ApplyLimits()
    {
        if (_minW == 0 && _minH == 0 && _maxW == 0 && _maxH == 0 && !_limitsSent)
        {
            return;
        }

        _limitsSent = true;
        var bar = BarHeight;
        _toplevel.Send(XdgToplevel.Request.SetMinSize, [WlObject.Arg(ToLogical(_minW)), WlObject.Arg(_minH == 0 ? 0 : ToLogical(_minH) + bar)]);
        _toplevel.Send(XdgToplevel.Request.SetMaxSize, [WlObject.Arg(ToLogical(_maxW)), WlObject.Arg(_maxH == 0 ? 0 : ToLogical(_maxH) + bar)]);
    }

    private bool _limitsSent;

    // Limits given in logical units are sent as they are; ones set later in pixels are divided by the scale.
    private bool _limitsLogical;

    private int ToLogical(int size) => size == 0 ? 0 : _limitsLogical ? size : Math.Max(1, (int)Math.Round(size / Scale));

    private void OnDecoration(WlObject sender, int opcode, WlArgs a)
    {
        if (opcode == ZxdgToplevelDecorationV1.Event.Configure)
        {
            _announcedMode = a.Uint(0);
        }
    }

    // The compositor's answer (or its silence, or no decoration manager at all) decides who draws the frame; applied with the next
    // xdg_surface.configure so the frame and the content size change in the same step.
    private void ResolveDecoration()
    {
        var kind = DecorationKind.None;
        if (_preference == DecorationPreference.None)
        {
            kind = DecorationKind.None;
        }
        else if (_decoration is not null && _preference == DecorationPreference.Auto)
        {
            kind = _announcedMode == ZxdgToplevelDecorationV1.ModeEnum.ClientSide ? DecorationKind.ClientSide : DecorationKind.ServerSide;
        }
        else
        {
            kind = DecorationKind.ClientSide;
        }

        if (kind == DecorationKind.ClientSide && B.Subcompositor is null)
        {
            kind = DecorationKind.None; // No way to draw a frame around the content.
        }

        if (kind == Decoration)
        {
            return;
        }

        Decoration = kind;
        if (kind == DecorationKind.ClientSide)
        {
            _frame = new WaylandFrame(B, this);
        }
        else if (_frame is not null)
        {
            _frame.Destroy();
            _frame = null;
            _xdgSurface.Send(XdgSurface.Request.SetWindowGeometry, [0, 0, WlObject.Arg(LogicalWidth), WlObject.Arg(LogicalHeight)]);
        }

        ApplyLimits();
    }

    private void UpdateFrame()
    {
        if (_frame is null)
        {
            return;
        }

        // Where the content surface is shown through a viewport (fractional scale), the frame is too, at the same scale.
        var viewport = B.Viewporter is not null && B.FractionalScaleManager is not null;
        var scale = viewport ? Scale : Math.Max(1, Math.Ceiling(Scale));
        _frame.Update(LogicalWidth, LogicalHeight, scale, viewport, IsMaximized, IsFullscreen, IsFocused, Title);
        if (IsFullscreen)
        {
            _xdgSurface.Send(XdgSurface.Request.SetWindowGeometry, [0, 0, WlObject.Arg(LogicalWidth), WlObject.Arg(LogicalHeight)]);
        }
        else
        {
            _xdgSurface.Send(
                XdgSurface.Request.SetWindowGeometry, [0, WlObject.Arg(-WaylandFrame.Bar), WlObject.Arg(LogicalWidth), WlObject.Arg(LogicalHeight + WaylandFrame.Bar)]);
        }

    }

    private string? _portalParent;
    private WlObject? _exported;

    public override string GetPortalParent()
    {
        // The handle stays valid while the export lives, so one export serves every dialog this window parents.
        _portalParent ??= B.ExportToplevel(this, out _exported) is { } handle ? "wayland:" + handle : "";
        return _portalParent;
    }

    private protected override void DestroyNative()
    {
        _exported?.Destroy(ZxdgExportedV2.Request.Destroy);
        _exported = null;
        _frame?.Destroy();
        _frame = null;
        _decoration?.Destroy(ZxdgToplevelDecorationV1.Request.Destroy);
        DestroySurface();
        _toplevel.Destroy(XdgToplevel.Request.Destroy);
        _xdgSurface.Destroy(XdgSurface.Request.Destroy);
        DestroySurfaceObject();
    }

    private void OnXdgSurface(WlObject sender, int opcode, WlArgs a)
    {
        if (opcode != XdgSurface.Event.Configure)
        {
            return;
        }

        sender.Send(XdgSurface.Request.AckConfigure, [a.Uint(0)]);
        var wasBig = IsMaximized || IsFullscreen;
        IsMaximized = _pendingMaximized && !_pendingFullscreen;
        IsFullscreen = _pendingFullscreen;
        ResolveDecoration();
        var bar = BarHeight;
        if (_pendingWidth <= 0 && _pendingHeight <= 0 && wasBig && !IsMaximized && !IsFullscreen)
        {
            // Leaving a big state with "any size you like": go back to the size the window had before.
            var normal = Placement;
            _pendingWidth = Math.Max(1, (int)Math.Round(normal.Width / Scale));
            _pendingHeight = Math.Max(1, (int)Math.Round(normal.Height / Scale)) + bar;
        }

        if (_pendingWidth > 0 && _pendingHeight > bar)
        {
            DropInitialPixelSize();
            LogicalWidth = _pendingWidth;
            LogicalHeight = _pendingHeight - bar;
            ApplySize(Math.Max(1, (int)Math.Round(LogicalWidth * Scale)), Math.Max(1, (int)Math.Round(LogicalHeight * Scale)));
        }

        Configured = true;
        if (_pendingActivated)
        {
            // A compositor does not announce minimizing; being handed the focus is how a restore shows.
            IsMinimized = false;
        }

        ApplyFocus(_pendingActivated);
        UpdateFrame();
        Present();
    }

    private void OnToplevel(WlObject sender, int opcode, WlArgs a)
    {
        switch (opcode)
        {
            case XdgToplevel.Event.Configure:
                _pendingWidth = a.Int(0);
                _pendingHeight = a.Int(1);
                _pendingFullscreen = false;
                _pendingMaximized = false;
                _pendingActivated = false;
                var states = a.Array(2);
                for (var i = 0; i + 4 <= states.Length; i += 4)
                {
                    var state = BitConverter.ToUInt32(states[i..]);
                    _pendingFullscreen |= state == XdgToplevel.StateEnum.Fullscreen;
                    _pendingMaximized |= state == XdgToplevel.StateEnum.Maximized;
                    _pendingActivated |= state == XdgToplevel.StateEnum.Activated;
                }

                break;
            case XdgToplevel.Event.WmCapabilities:
                var caps = a.Array(0);
                var minimize = false;
                for (var i = 0; i + 4 <= caps.Length; i += 4)
                {
                    minimize |= BitConverter.ToUInt32(caps[i..]) == XdgToplevel.WmCapabilitiesEnum.Minimize;
                }

                _canMinimize = minimize;
                break;
            case XdgToplevel.Event.Close:
                App.Post(new PlatformEvent { Kind = PlatformEventKind.WindowCloseRequested, WindowId = Id });
                break;
        }
    }
}
