namespace OnePlatform;

/// <summary>A menu, drop-down or tooltip: an xdg_popup placed by an xdg_positioner relative to its parent window.</summary>
internal sealed unsafe class WaylandPopupWindow : WaylandSurfaceWindow
{
    private readonly WlObject _xdgSurface;
    private readonly WlObject _popup;
    private readonly WaylandSurfaceWindow _parent;
    private int _popupX, _popupY;

    public WaylandPopupWindow(WaylandBackend backend, PlatformApp app, int id, WaylandSurfaceWindow parent, PopupOptions o)
        : base(
            backend,
            app,
            id,
            Math.Max(1, (int)Math.Round(o.Width / parent.Scale)),
            Math.Max(1, (int)Math.Round(o.Height / parent.Scale)),
            string.Empty,
            o.SoftwareSurface)
    {
        _parent = parent;
        Parent = parent;
        Role = WindowRole.Popup;
        _xdgSurface = backend.WmBase.Create(XdgWmBase.Request.GetXdgSurface, XdgSurface.Info, backend.WmBase.Version, [0, WlObject.Arg(Surface)]);
        _xdgSurface.Handler = OnXdgSurface;

        // Positions are given in the parent's pixels; the protocol wants logical units relative to the parent's window geometry, which
        // starts above the content when the parent has a client-side title bar.
        int L(int pixels) => (int)Math.Round(pixels / parent.Scale);
        var positioner = backend.WmBase.Create(XdgWmBase.Request.CreatePositioner, XdgPositioner.Info, backend.WmBase.Version, [0]);
        positioner.Send(XdgPositioner.Request.SetSize, [WlObject.Arg(LogicalWidth), WlObject.Arg(LogicalHeight)]);
        positioner.Send(
            XdgPositioner.Request.SetAnchorRect,
            [WlObject.Arg(L(o.AnchorX)), WlObject.Arg(L(o.AnchorY) + parent.FrameTop), WlObject.Arg(Math.Max(1, L(o.AnchorWidth))), WlObject.Arg(Math.Max(1, L(o.AnchorHeight)))]);
        positioner.Send(XdgPositioner.Request.SetAnchor, [Edge(o.Anchor)]);
        positioner.Send(XdgPositioner.Request.SetGravity, [Edge(o.Gravity)]);
        positioner.Send(XdgPositioner.Request.SetConstraintAdjustment, [(uint)o.Adjustments]);
        positioner.Send(XdgPositioner.Request.SetOffset, [WlObject.Arg(L(o.OffsetX)), WlObject.Arg(L(o.OffsetY))]);

        WlObject? parentXdg = parent switch
        {
            WaylandWindow w => w.XdgSurfaceObject,
            WaylandPopupWindow p => p._xdgSurface,
            WaylandLayerWindow => null,
            _ => throw new ArgumentException("This kind of window cannot be a popup's parent."),
        };
        _popup = _xdgSurface.Create(XdgSurface.Request.GetPopup, XdgPopup.Info, _xdgSurface.Version, [0, WlObject.Arg(parentXdg), WlObject.Arg(positioner)]);
        _popup.Handler = OnPopup;
        if (parent is WaylandLayerWindow layerParent)
        {
            // A popup of a layer surface has no xdg parent; the layer surface adopts it (wlr-layer-shell get_popup).
            layerParent.Layer.Send(ZwlrLayerSurfaceV1.Request.GetPopup, [WlObject.Arg(_popup)]);
        }

        positioner.Destroy(XdgPositioner.Request.Destroy);
        if (o.Grab && backend.Seat is { } seat)
        {
            _popup.Send(XdgPopup.Request.Grab, [WlObject.Arg(seat), backend.InputSerial]);
        }

        InitNormalRect(0, 0, Width, Height);
    }

    private static uint Edge(PopupEdge e) => e switch
    {
        PopupEdge.Top => XdgPositioner.AnchorEnum.Top,
        PopupEdge.Bottom => XdgPositioner.AnchorEnum.Bottom,
        PopupEdge.Left => XdgPositioner.AnchorEnum.Left,
        PopupEdge.Right => XdgPositioner.AnchorEnum.Right,
        PopupEdge.TopLeft => XdgPositioner.AnchorEnum.TopLeft,
        PopupEdge.BottomLeft => XdgPositioner.AnchorEnum.BottomLeft,
        PopupEdge.TopRight => XdgPositioner.AnchorEnum.TopRight,
        PopupEdge.BottomRight => XdgPositioner.AnchorEnum.BottomRight,
        _ => XdgPositioner.AnchorEnum.None,
    };

    public override void SetTitle(string title) => Title = title;

    public override void RequestSize(int width, int height)
    {
        // A popup's size is fixed by its positioner; the application re-creates the popup to change it.
    }

    public override void SetFullscreen(bool fullscreen)
    {
    }

    public override void Minimize()
    {
    }

    private protected override void ActivateCore(string? activationToken) =>
        throw new ActivationUnavailableException("A popup is shown and dismissed with its grab and cannot be activated.", "window activation");

    private protected override void DestroyNative()
    {
        DestroySurface();
        _popup.Destroy(XdgPopup.Request.Destroy);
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
        SetLogicalSize(_pendingWidth > 0 ? _pendingWidth : LogicalWidth, _pendingHeight > 0 ? _pendingHeight : LogicalHeight);
        var s = _parent.Scale;
        PositionInParent = ((int)Math.Round(_popupX * s), (int)Math.Round((_popupY - _parent.FrameTop) * s));
        Configured = true;
        Present();
    }

    private int _pendingWidth, _pendingHeight;

    private void OnPopup(WlObject sender, int opcode, WlArgs a)
    {
        switch (opcode)
        {
            case XdgPopup.Event.Configure:
                _popupX = a.Int(0);
                _popupY = a.Int(1);
                _pendingWidth = a.Int(2);
                _pendingHeight = a.Int(3);
                break;
            case XdgPopup.Event.PopupDone:
                App.Post(new PlatformEvent { Kind = PlatformEventKind.PopupDismissed, WindowId = Id });
                Close();
                break;
        }
    }
}
