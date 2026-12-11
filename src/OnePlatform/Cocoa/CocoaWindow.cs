namespace OnePlatform.Cocoa;

/// <summary>An <c>NSWindow</c> whose content view owns a <c>CAMetalLayer</c> for the GPU layer to present to.</summary>
internal sealed unsafe partial class CocoaWindow : Window
{
    // Trackpads and smooth-scroll mice report points, wheels report lines; a notch is one wheel line or this many points.
    private const double PointsPerNotch = 20;

    // NSWindowStyleMask: titled, closable, miniaturizable, resizable.
    private const nuint StyleTitled = 1, StyleClosable = 2, StyleMiniaturizable = 4, StyleResizable = 8;

    private const nuint CollectionFullScreenPrimary = 1 << 7;

    private readonly CocoaBackend _backend;
    private nint _window;
    private nint _view;
    private nint _layer;
    private KeyModifiers _eventModifiers;
    private bool _inside = true;
    private bool _cursorHideApplied;
    private nint _lastLeftDown;
    private bool _marked;
    private int _markedLength;
    private nuint _selectionStart, _selectionLength;

    public CocoaWindow(CocoaBackend backend, PlatformApp app, int id, WindowOptions options)
        : base(app, id)
    {
        _backend = backend;
        var mainScale = MainScale();
        var overlay = options.Overlay;
        var width = options.Width;
        var height = options.Height;
        CGRect rect;
        if (overlay is not null)
        {
            // AppKit has no layer shell: a borderless window at a window level above the others does the same job, placed by hand from
            // the anchors and margins on the main screen (sizes and margins are pixels, as on the other backends).
            var screen = Msg.Ret<CGRect>(ObjC.Send(ObjC.Class("NSScreen"), "mainScreen"), ObjC.Sel("frame"));
            var screenW = screen.Size.Width * mainScale;
            var screenH = screen.Size.Height * mainScale;
            var a = overlay.Anchors;
            if (a.HasFlag(OverlayAnchors.Left) && a.HasFlag(OverlayAnchors.Right))
            {
                width = Math.Max(1, (int)(screenW - overlay.MarginLeft - overlay.MarginRight));
            }

            if (a.HasFlag(OverlayAnchors.Top) && a.HasFlag(OverlayAnchors.Bottom))
            {
                height = Math.Max(1, (int)(screenH - overlay.MarginTop - overlay.MarginBottom));
            }

            var x = a.HasFlag(OverlayAnchors.Left) ? overlay.MarginLeft : a.HasFlag(OverlayAnchors.Right) ? screenW - width - overlay.MarginRight : (screenW - width) / 2;
            var y = a.HasFlag(OverlayAnchors.Top) ? overlay.MarginTop : a.HasFlag(OverlayAnchors.Bottom) ? screenH - height - overlay.MarginBottom : (screenH - height) / 2;
            rect = new CGRect
            {
                Origin = new CGPoint { X = screen.Origin.X + x / mainScale, Y = screen.Origin.Y + screen.Size.Height - (y + height) / mainScale },
                Size = new CGSize { Width = width / mainScale, Height = height / mainScale },
            };
            _canKey = overlay.Keyboard != OverlayKeyboard.None;
            Role = WindowRole.Overlay;
        }
        else
        {
            // Window sizes are pixels everywhere else in the platform layer; AppKit sizes windows in points.
            rect = new CGRect { Size = new CGSize { Width = width / mainScale, Height = height / mainScale } };
            Role = options.Parent is not null ? WindowRole.Dialog : WindowRole.Toplevel;
        }

        // The system draws the frame; there is no client-side frame on macOS, so Auto and ClientSide are the same here.
        var framed = overlay is null && options.Decorations != DecorationPreference.None;
        // A borderless window without the resizable bit is not a window AppKit will size: isZoomed reads true after any resize, zoom: has
        // nothing to do and a full-screen Space leaves it at its old size. Resizable and borderless is what a frameless window needs; the
        // overlay and popup windows are placed by hand and stay plain.
        var style = framed
            ? StyleTitled | StyleClosable | StyleMiniaturizable | (options.Resizable ? StyleResizable : 0)
            : overlay is null && options.Resizable ? StyleResizable : 0;
        Decoration = framed ? DecorationKind.ServerSide : DecorationKind.None;
        Create(rect, style);
        if (options.Transparent)
        {
            // A non-opaque window with a clear background, whose Metal layer is not opaque either, lets the desktop show through wherever alpha is below 1.
            Msg.Void(_window, ObjC.Sel("setOpaque:"), (byte)0);
            Msg.Void(_window, ObjC.Sel("setBackgroundColor:"), ObjC.Send(ObjC.Class("NSColor"), "clearColor"));
            Msg.Void(_layer, ObjC.Sel("setOpaque:"), (byte)0);
            Msg.Void(_window, ObjC.Sel("setHasShadow:"), (byte)(framed ? 1 : 0));
            IsTransparent = true;
        }

        Parent = options.Parent;
        if (overlay is null)
        {
            Msg.Void(_window, ObjC.Sel("setCollectionBehavior:"), options.Parent is null ? CollectionFullScreenPrimary : 0);
            SetTitle(options.Title);
            if (options.Resizable && (options.MinWidth > 0 || options.MinHeight > 0 || options.MaxWidth > 0 || options.MaxHeight > 0))
            {
                SetSizeLimits(options.MinWidth, options.MinHeight, options.MaxWidth, options.MaxHeight);
            }

            if (options.Parent is CocoaWindow parentWindow)
            {
                // A child window stays above its parent, moves with it and is minimized with it: AppKit's dialog.
                _parentWindow = parentWindow;
                Msg.Void(parentWindow._window, ObjC.Sel("addChildWindow:ordered:"), _window, (nint)1);
            }

            if (options.Placement?.HasPosition != true || options.Parent is not null)
            {
                ObjC.Send(_window, "center");
            }
        }
        else
        {
            // NSStatusWindowLevel (25) is above full-screen app windows; NSFloatingWindowLevel (3) is above ordinary ones only.
            Msg.Void(_window, ObjC.Sel("setLevel:"), (nint)(overlay.Layer == OverlayLayer.Overlay ? 25 : 3));

            // CanJoinAllSpaces | Stationary | IgnoresCycle | FullScreenAuxiliary: on every Space, beside full-screen windows, out of Cmd-`.
            Msg.Void(_window, ObjC.Sel("setCollectionBehavior:"), (nuint)((1 << 0) | (1 << 4) | (1 << 6) | (1 << 8)));
            Msg.Void(_window, ObjC.Sel("setMovable:"), (byte)0);
            Msg.Void(_window, ObjC.Sel("setHidesOnDeactivate:"), (byte)0);
            if (overlay.ClickThrough)
            {
                // NSWindow.ignoresMouseEvents: mouse events pass to the windows behind.
                Msg.Void(_window, ObjC.Sel("setIgnoresMouseEvents:"), (byte)1);
                ClickThrough = true;
            }
        }

        Finish(takeKey: _canKey);
        if (options.Placement?.State == WindowState.Maximized && overlay is null)
        {
            Maximize();
        }

        if (options.Fullscreen && overlay is null)
        {
            SetFullscreen(true);
        }
    }

    /// <summary>A popup: a borderless window above the parent's, placed against an anchor rectangle of the parent.</summary>
    public CocoaWindow(CocoaBackend backend, PlatformApp app, int id, CocoaWindow parent, PopupOptions o)
        : base(app, id)
    {
        _backend = backend;
        _canKey = false;
        _parentWindow = parent;
        Parent = parent;
        Role = WindowRole.Popup;
        Decoration = DecorationKind.None;
        var scale = parent.Scale > 0 ? parent.Scale : 1;
        var primaryHeight = PrimaryHeight();

        // Placement works in points with the origin at the screen's top left, as the other backends do in pixels.
        var content = parent.ContentRectTop(primaryHeight);
        var screen = Msg.Ret<CGRect>(ObjC.Send(parent._window, "screen"), ObjC.Sel("visibleFrame"));
        var bounds = ((int)Math.Round(screen.Origin.X), (int)Math.Round(primaryHeight - screen.Origin.Y - screen.Size.Height), (int)Math.Round(screen.Size.Width), (int)Math.Round(screen.Size.Height));
        var (px, py) = ((int)Math.Round(content.X), (int)Math.Round(content.Y));
        int Pt(int pixels) => (int)Math.Round(pixels / scale);
        var placed = PopupPlacement.Place(
            (px + Pt(o.AnchorX), py + Pt(o.AnchorY), Math.Max(1, Pt(o.AnchorWidth)), Math.Max(1, Pt(o.AnchorHeight))),
            o.Anchor, o.Gravity, Pt(o.OffsetX), Pt(o.OffsetY), Math.Max(1, Pt(o.Width)), Math.Max(1, Pt(o.Height)), o.Adjustments, bounds);
        var rect = new CGRect
        {
            Origin = new CGPoint { X = placed.X, Y = primaryHeight - placed.Y - placed.Height },
            Size = new CGSize { Width = placed.Width, Height = placed.Height },
        };
        Create(rect, 0);

        // Transient | IgnoresCycle | FullScreenAuxiliary so it shows over a full-screen parent.
        Msg.Void(_window, ObjC.Sel("setCollectionBehavior:"), (nuint)((1 << 3) | (1 << 6) | (1 << 8)));
        Msg.Void(parent._window, ObjC.Sel("addChildWindow:ordered:"), _window, (nint)1);

        // NSPopUpMenuWindowLevel (101). Attaching a child resets its level to the parent's, so the level is set afterwards.
        Msg.Void(_window, ObjC.Sel("setLevel:"), (nint)101);
        Finish(takeKey: false);
        PositionInParent = ((int)Math.Round((placed.X - px) * scale), (int)Math.Round((placed.Y - py) * scale));
        if (o.Grab)
        {
            _grabbed = true;
            backend.Grab(this);
        }
    }

    internal static double MainScaleFactor() => MainScale();

    private static double MainScale()
    {
        var s = Msg.Dbl(ObjC.Send(ObjC.Class("NSScreen"), "mainScreen"), ObjC.Sel("backingScaleFactor"));
        return s < 1 ? 1 : s;
    }

    // AppKit measures y up from the bottom of the primary screen; placement arithmetic measures down from the top.
    private static double PrimaryHeight()
    {
        var screens = ObjC.Send(ObjC.Class("NSScreen"), "screens");
        return Msg.Ret<CGRect>(Msg.Obj(screens, ObjC.Sel("objectAtIndex:"), (nuint)0), ObjC.Sel("frame")).Size.Height;
    }

    private (double X, double Y, double W, double H) ContentRectTop(double primaryHeight)
    {
        var frame = Msg.Ret<CGRect>(_window, ObjC.Sel("frame"));
        var c = Msg.Ret<CGRect, CGRect>(_window, ObjC.Sel("contentRectForFrameRect:"), frame);
        return (c.Origin.X, primaryHeight - c.Origin.Y - c.Size.Height, c.Size.Width, c.Size.Height);
    }

    // The window, its content view and the layer to draw into.
    private void Create(CGRect rect, nuint style)
    {
        // NSBackingStoreBuffered is 2.
        _window = Msg.Obj(ObjC.Send(Role == WindowRole.Overlay ? CocoaClasses.OverlayWindow : CocoaClasses.Window, "alloc"), ObjC.Sel("initWithContentRect:styleMask:backing:defer:"), rect, style, (nuint)2, (byte)0);
        if (_window == 0)
        {
            throw new PlatformException("NSWindow could not be created.");
        }

        CocoaBackend.ByWindow[_window] = this;
        Msg.Void(_window, ObjC.Sel("setReleasedWhenClosed:"), (byte)0);
        var viewRect = new CGRect { Size = rect.Size };
        _view = Msg.Obj(ObjC.Send(CocoaClasses.View, "alloc"), ObjC.Sel("initWithFrame:"), viewRect);

        // A layer-backed view asks makeBackingLayer for its layer, which is a CAMetalLayer; AppKit keeps its size and scale current.
        Msg.Void(_view, ObjC.Sel("setWantsLayer:"), (byte)1);
        Msg.Void(_view, ObjC.Sel("setLayerContentsRedrawPolicy:"), (nint)0);
        _layer = ObjC.objc_retain(ObjC.Send(_view, "layer"));

        // Enter and leave need a tracking area; mouseMoved needs the window to ask for it.
        // Options: mouseEnteredAndExited | mouseMoved | activeAlways | inVisibleRect.
        var area = Msg.Obj(ObjC.Send(ObjC.Class("NSTrackingArea"), "alloc"), ObjC.Sel("initWithRect:options:owner:userInfo:"), default(CGRect), (nuint)0x283, _view, (nint)0);
        Msg.Void(_view, ObjC.Sel("addTrackingArea:"), area);
        ObjC.objc_release(area);

        Msg.Void(_window, ObjC.Sel("setContentView:"), _view);
        Msg.Void(_window, ObjC.Sel("setDelegate:"), _backend.DelegateObject);
        Msg.Void(_window, ObjC.Sel("setAcceptsMouseMovedEvents:"), (byte)1);
    }

    // Registers the window, reads its geometry and shows it. A window that cannot take the keyboard is ordered in front without asking for it.
    private void Finish(bool takeKey)
    {
        CocoaBackend.ByView[_view] = this;
        ReadGeometry(silent: true);
        InitNormalRect(0, 0, Width, Height);
        Msg.Void(_window, ObjC.Sel("makeFirstResponder:"), _view);
        if (takeKey)
        {
            Msg.Void(_window, ObjC.Sel("makeKeyAndOrderFront:"), (nint)0);
            IsFocused = Msg.Flag(_window, ObjC.Sel("isKeyWindow")) != 0;
        }
        else
        {
            ObjC.Send(_window, "orderFrontRegardless");
        }
    }

    // The size limits in pixels as last set; setContentSize: does not apply them, so RequestSize does.
    private (int MinW, int MinH, int MaxW, int MaxH) _limits;

    private bool _canKey = true;
    private bool _grabbed;
    private CocoaWindow? _parentWindow;

    /// <summary>Whether AppKit may make this window the key window; popups and keyboard-less overlays never take the keyboard.</summary>
    internal bool CanBecomeKey => _canKey;

    /// <summary>The popup's grab is on: a press outside the application's windows dismisses it.</summary>
    internal bool IsGrabbed => _grabbed;

    /// <inheritdoc />
    public override void SetSizeLimits(int minWidth, int minHeight, int maxWidth, int maxHeight)
    {
        _limits = (Math.Max(0, minWidth), Math.Max(0, minHeight), Math.Max(0, maxWidth), Math.Max(0, maxHeight));
        var scale = Scale > 0 ? Scale : 1;
        const double None = 1e9;
        Msg.Void(_window, ObjC.Sel("setContentMinSize:"), new CGSize { Width = Math.Max(0, minWidth) / scale, Height = Math.Max(0, minHeight) / scale });
        Msg.Void(_window, ObjC.Sel("setContentMaxSize:"), new CGSize { Width = maxWidth > 0 ? maxWidth / scale : None, Height = maxHeight > 0 ? maxHeight / scale : None });
    }

    /// <inheritdoc />
    public override void FillSolid(uint argb)
    {
        // The layer's background shows wherever nothing has been presented, so a window without a GPU surface still has content.
        using var pool = new Pool();
        var color = Msg.Obj(
            ObjC.Class("NSColor"),
            ObjC.Sel("colorWithSRGBRed:green:blue:alpha:"),
            ((argb >> 16) & 0xFF) / 255.0,
            ((argb >> 8) & 0xFF) / 255.0,
            (argb & 0xFF) / 255.0,
            ((argb >> 24) & 0xFF) / 255.0);
        Msg.Void(_layer, ObjC.Sel("setBackgroundColor:"), ObjC.Send(color, "CGColor"));
    }

    /// <summary>The window's number, which <c>screencapture -l</c> and the window list use to name it.</summary>
    internal long WindowNumber => (long)Msg.UL(_window, ObjC.Sel("windowNumber"));

    /// <summary>The window's frame in screen points, origin at the bottom left of the primary screen.</summary>
    internal CGRect Frame => Msg.Ret<CGRect>(_window, ObjC.Sel("frame"));

    // AppKit places windows itself and zooming is its "maximize": the size and state are placed, the position is not (see platform.md).
    // A window with a title bar zooms through AppKit. A frameless one has no zoom button and zoom: does nothing useful for it, so it is
    // maximized here: the frame is kept, the window takes the screen's visible frame, and any resize or move by hand ends the state.
    private bool IsZoomed => Decoration == DecorationKind.None ? _manualZoom : Msg.Flag(_window, ObjC.Sel("isZoomed")) != 0;

    private bool _manualZoom;
    private bool _unzoomAfterFullscreen;
    private bool _zoomedBeforeFullscreen;
    private CGRect _beforeZoom;

    private CGRect VisibleFrame()
    {
        var screen = ObjC.Send(_window, "screen");
        if (screen == 0)
        {
            screen = ObjC.Send(ObjC.Class("NSScreen"), "mainScreen");
        }

        return Msg.Ret<CGRect>(screen, ObjC.Sel("visibleFrame"));
    }

    /// <inheritdoc />
    public override void Maximize()
    {
        if (IsFullscreen || IsZoomed)
        {
            return;
        }

        if (Decoration == DecorationKind.None && Role != WindowRole.Popup)
        {
            _beforeZoom = Frame;
            NormalRectLocked = true;
            _manualZoom = true;
            Msg.Void(_window, ObjC.Sel("setFrame:display:"), VisibleFrame(), (byte)1);
        }
        else
        {
            Msg.Void(_window, ObjC.Sel("zoom:"), (nint)0);
        }

        ReadGeometry(silent: false);
    }

    /// <inheritdoc />
    public override void Restore()
    {
        if (IsFullscreen)
        {
            // AppKit leaves full screen for the state the window was in before, which may be zoomed; Restore asked for the normal rectangle,
            // so the zoom is undone once the exit has finished (FullscreenChanged).
            _unzoomAfterFullscreen = _zoomedBeforeFullscreen;
            SetFullscreen(false);
        }
        else if (IsZoomed)
        {
            if (Decoration == DecorationKind.None)
            {
                _manualZoom = false;
                NormalRectLocked = false;
                Msg.Void(_window, ObjC.Sel("setFrame:display:"), _beforeZoom, (byte)1);
            }
            else
            {
                Msg.Void(_window, ObjC.Sel("zoom:"), (nint)0);
            }

            ReadGeometry(silent: false);
        }
    }

    /// <summary>The <c>NSWindow</c>. Tests use it to inject events the way the system would.</summary>
    internal nint WindowObject => _window;

    /// <summary>The content view that receives key, mouse and text input events.</summary>
    internal nint ViewObject => _view;

    /// <inheritdoc />
    public override NativeWindowHandle NativeHandle => new(NativeWindowKind.Cocoa, _window, _layer);

    internal bool HasMarked => _marked;

    internal NSRange SelectedRange => _marked ? new NSRange { Location = _selectionStart, Length = _selectionLength } : default;

    internal NSRange MarkedRange => _marked ? new NSRange { Location = 0, Length = (nuint)_markedLength } : new NSRange { Location = NSRange.NotFound };

    /// <inheritdoc />
    public override void SetTitle(string title)
    {
        using var pool = new Pool();
        Title = title;
        Msg.Void(_window, ObjC.Sel("setTitle:"), ObjC.NSString(title));
    }

    /// <inheritdoc />
    public override void RequestSize(int width, int height)
    {
        if (IsFullscreen || width <= 0 || height <= 0)
        {
            return;
        }

        var scale = Scale > 0 ? Scale : 1;
        var (minW, minH, maxW, maxH) = _limits;
        width = ClampAxis(width, minW, maxW);
        height = ClampAxis(height, minH, maxH);
        Msg.Void(_window, ObjC.Sel("setContentSize:"), new CGSize { Width = width / scale, Height = height / scale });
        Refresh();
    }

    private static int ClampAxis(int value, int min, int max)
    {
        if (max > 0 && value > max)
        {
            value = max;
        }

        return min > 0 && value < min ? min : value;
    }

    /// <inheritdoc />
    public override void SetFullscreen(bool fullscreen)
    {
        // The change is animated; IsFullscreen follows when AppKit says it is done.
        if (fullscreen != IsFullscreen)
        {
            if (fullscreen)
            {
                _zoomedBeforeFullscreen = IsZoomed;
                NormalRectLocked = true; // the animation's sizes are not the window's normal size
            }

            Msg.Void(_window, ObjC.Sel("toggleFullScreen:"), (nint)0);
        }
    }

    /// <summary>AppKit is about to enter fullscreen (the green button, the menu or <see cref="SetFullscreen"/>): from here on the sizes it reports are not the normal rectangle.</summary>
    internal void WillEnterFullscreen()
    {
        if (!IsFullscreen)
        {
            _zoomedBeforeFullscreen = IsZoomed;
        }

        NormalRectLocked = true;
    }

    /// <summary>AppKit is about to zoom the window (the green button's option-click, the title bar's double click or <see cref="Maximize"/>) or return it from zoom.</summary>
    internal void WillZoom()
    {
        // Zooming in freezes the normal rectangle; zooming out releases it so the animation ends on the restored size.
        NormalRectLocked = !IsZoomed;
    }

    // ----- hide and show -----

    /// <inheritdoc />
    public override bool CanHide => Role is WindowRole.Toplevel or WindowRole.Dialog;

    private protected override void HideCore() => Msg.Void(_window, ObjC.Sel("orderOut:"), (nint)0);

    // orderFront: brings the window back without making it key or activating the app.
    private protected override void ShowCore() => Msg.Void(_window, ObjC.Sel("orderFront:"), (nint)0);

    // ----- StartResize -----

    // AppKit resizes only through a window's frame controls and a frameless window has none, so the edge drag is followed here: from the
    // mouse-down that started it until the left button goes up, the frame follows the pointer's screen position.
    private ResizeEdge _resizeEdge;
    private CGRect _resizeFrame;
    private CGPoint _resizeStart;

    /// <inheritdoc />
    public override void StartResize(ResizeEdge edge)
    {
        if (_window == 0 || _lastLeftDown == 0 || edge == ResizeEdge.None)
        {
            return;
        }

        _resizeEdge = edge;
        _resizeFrame = Frame;
        _resizeStart = Msg.Ret<CGPoint>(ObjC.Class("NSEvent"), ObjC.Sel("mouseLocation"));
    }

    private bool ResizeStep()
    {
        if (_resizeEdge == ResizeEdge.None)
        {
            return false;
        }

        var now = Msg.Ret<CGPoint>(ObjC.Class("NSEvent"), ObjC.Sel("mouseLocation"));
        var dx = now.X - _resizeStart.X;
        var dy = now.Y - _resizeStart.Y; // screen y grows upward
        var f = _resizeFrame;
        var scale = Scale > 0 ? Scale : 1;
        var (minW, minH, maxW, maxH) = _limits;
        double lo(int v, double fallback) => v > 0 ? v / scale : fallback;
        double hi(int v) => v > 0 ? v / scale : double.MaxValue;
        var minWidth = lo(minW, 1);
        var minHeight = lo(minH, 1);
        var left = f.Origin.X;
        var bottom = f.Origin.Y;
        var right = f.Origin.X + f.Size.Width;
        var top = f.Origin.Y + f.Size.Height;
        if ((_resizeEdge & ResizeEdge.Left) != 0)
        {
            left = Math.Clamp(left + dx, right - hi(maxW), right - minWidth);
        }

        if ((_resizeEdge & ResizeEdge.Right) != 0)
        {
            right = Math.Clamp(right + dx, left + minWidth, left + hi(maxW));
        }

        if ((_resizeEdge & ResizeEdge.Top) != 0)
        {
            top = Math.Clamp(top + dy, bottom + minHeight, bottom + hi(maxH));
        }

        if ((_resizeEdge & ResizeEdge.Bottom) != 0)
        {
            bottom = Math.Clamp(bottom + dy, top - hi(maxH), top - minHeight);
        }

        var next = new CGRect { Origin = new CGPoint { X = left, Y = bottom }, Size = new CGSize { Width = right - left, Height = top - bottom } };
        _manualZoom = false;
        Msg.Void(_window, ObjC.Sel("setFrame:display:"), next, (byte)1);
        Refresh();
        return true;
    }

    /// <inheritdoc />
    public override void Minimize() => Msg.Void(_window, ObjC.Sel("miniaturize:"), (nint)0);

    /// <inheritdoc />
    private protected override void ActivateCore(string? activationToken)
    {
        // AppKit has no tokens: the app activates itself, and a minimized window is brought back from the Dock first.
        if (Role == WindowRole.Popup)
        {
            throw new ActivationUnavailableException("A popup cannot be activated.", "window activation");
        }

        if (IsMinimized || Msg.Flag(_window, ObjC.Sel("isMiniaturized")) != 0)
        {
            Msg.Void(_window, ObjC.Sel("deminiaturize:"), (nint)0);
        }

        Msg.Void(ObjC.Send(ObjC.Class("NSApplication"), "sharedApplication"), ObjC.Sel("activateIgnoringOtherApps:"), (byte)1);
        Msg.Void(_window, ObjC.Sel("makeKeyAndOrderFront:"), (nint)0);
    }

    /// <inheritdoc />
    public override bool CanKeepAbove => Role is WindowRole.Toplevel or WindowRole.Dialog;

    // NSFloatingWindowLevel (3) keeps the window above normal windows; NSNormalWindowLevel (0) puts it back. A child window takes its parent's level.
    private protected override void KeepAboveCore(bool keepAbove)
    {
        if (!CanKeepAbove)
        {
            throw new KeepAboveUnavailableException("Only an ordinary window can be kept above others.", "NSFloatingWindowLevel");
        }

        Msg.Void(_window, ObjC.Sel("setLevel:"), (nint)(keepAbove ? 3 : 0));
        SetKeepAboveState(Msg.Obj(_window, ObjC.Sel("level")) == 3);
    }

    /// <inheritdoc />
    public override void SetCursorHidden(bool hidden)
    {
        CursorHidden = hidden;
        ApplyCursor();
    }

    /// <inheritdoc />
    public override void SetCursorLocked(bool locked)
    {
        if (locked == CursorLocked)
        {
            return;
        }

        // Detaching the pointer from the cursor leaves the cursor still and keeps the mouse deltas coming.
        if (ObjC.CGAssociateMouseAndMouseCursorPosition(!locked) != 0)
        {
            return;
        }

        CursorLocked = locked;
        ApplyCursor();
    }

    private protected override void ApplyTextInput()
    {
        var context = ObjC.Send(_view, "inputContext");
        if (!TextInputActive)
        {
            if (_marked)
            {
                _marked = false;
                _markedLength = 0;
                Post(new PlatformEvent { Kind = PlatformEventKind.TextComposition, WindowId = Id, Text = "", CursorStart = -1, CursorEnd = -1 });
            }

            if (context != 0)
            {
                ObjC.Send(context, "discardMarkedText");
            }
        }
        else if (context != 0)
        {
            ObjC.Send(context, "invalidateCharacterCoordinates");
        }
    }

    /// <summary>The NSAccessibility bridge, once the window's <see cref="Window.Accessibility"/> has been used.</summary>
    internal CocoaAccessibility? AccessibilityBridge { get; private set; }

    private protected override OnePlatform.Accessibility.IAccessibilityPlatform? CreateAccessibilityPlatform(OnePlatform.Accessibility.WindowAccessibility owner) =>
        AccessibilityBridge = new CocoaAccessibility(owner, this);

    private protected override void DestroyNative()
    {
        AccessibilityBridge = null;
        if (CursorLocked)
        {
            ObjC.CGAssociateMouseAndMouseCursorPosition(true);
            CursorLocked = false;
        }

        CursorHidden = false;
        ApplyCursor();
        ObjC.Release(ref _lastLeftDown);
        CocoaBackend.ByView.Remove(_view);
        CocoaBackend.ByWindow.Remove(_window);
        using var pool = new Pool();
        _backend.Release(this);
        _grabbed = false;
        if (_parentWindow is { IsClosed: false, _window: not 0 } p)
        {
            Msg.Void(p._window, ObjC.Sel("removeChildWindow:"), _window);
        }

        Msg.Void(_window, ObjC.Sel("setDelegate:"), (nint)0);
        ObjC.Send(_window, "close");
        ObjC.Release(ref _layer);
        ObjC.Release(ref _view);
        ObjC.Release(ref _window);
    }

    // ----- called from the Objective-C side -----

    /// <summary>Reads the window's size and scale from AppKit and reports changes.</summary>
    internal void Refresh() => ReadGeometry(silent: false);

    internal void CloseRequested() => Post(new PlatformEvent { Kind = PlatformEventKind.WindowCloseRequested, WindowId = Id });

    internal void KeyChanged(bool focused)
    {
        ApplyFocus(focused);

        // A window that comes back to the front under a pointer that does not move gets no cursor update from AppKit, so the shape is
        // applied here when the pointer is over the view.
        if (focused && PointerOverView())
        {
            _inside = true;
            ApplyCursor();

            // A window ordered front again has AppKit put the arrow back after this notification returns, so the shape is applied once
            // more on the loop's next turn.
            _backend.Defer(() =>
            {
                if (IsFocused && PointerOverView())
                {
                    ApplyCursor();
                }
            });
        }
    }

    private bool PointerOverView()
    {
        var inWindow = Msg.Ret<CGPoint>(_window, ObjC.Sel("mouseLocationOutsideOfEventStream"));
        var p = Msg.Ret<CGPoint, CGPoint, nint>(_view, ObjC.Sel("convertPoint:fromView:"), inWindow, 0);
        var b = Msg.Ret<CGRect>(_view, ObjC.Sel("bounds"));
        return p.X >= 0 && p.Y >= 0 && p.X < b.Size.Width && p.Y < b.Size.Height;
    }

    internal void Miniaturized(bool minimized) => IsMinimized = minimized;

    internal void FullscreenChanged(bool fullscreen)
    {
        IsFullscreen = fullscreen;
        if (!fullscreen && _unzoomAfterFullscreen)
        {
            // The notification arrives inside AppKit's exit transition, which ignores a zoom request; the zoom is undone once it has returned.
            _unzoomAfterFullscreen = false;
            _backend.Defer(() =>
            {
                if (!IsFullscreen && IsZoomed)
                {
                    Restore();
                }
            });
        }

        if (!fullscreen && !IsZoomed)
        {
            NormalRectLocked = false; // back in the normal state: the size it settled on is the normal rectangle again
        }

        Refresh();
    }

    internal void KeyEvent(nint e, bool down)
    {
        var key = CocoaKeys.FromVirtualKey(Msg.Ret<ushort>(e, ObjC.Sel("keyCode")));
        var mods = CocoaKeys.ModifiersFromFlags(Msg.UL(e, ObjC.Sel("modifierFlags")));
        _eventModifiers = mods;
        try
        {
            if (!down)
            {
                if (key != Key.Unknown)
                {
                    Post(new PlatformEvent { Kind = PlatformEventKind.KeyUp, WindowId = Id, Key = key, Modifiers = mods });
                }

                return;
            }

            // While an input method is composing, its keys (Enter to confirm, arrows to pick) belong to it.
            if (key != Key.Unknown && !_marked)
            {
                Post(new PlatformEvent
                {
                    Kind = PlatformEventKind.KeyDown,
                    WindowId = Id,
                    Key = key,
                    Modifiers = mods,
                    IsRepeat = Msg.Flag(e, ObjC.Sel("isARepeat")) != 0,
                });
            }

            if ((mods & (KeyModifiers.Control | KeyModifiers.Meta)) == 0)
            {
                if (TextInputActive)
                {
                    // Dead keys and input methods: the text system turns the key into insertText / setMarkedText calls.
                    var keys = Msg.Obj(ObjC.Class("NSArray"), ObjC.Sel("arrayWithObject:"), e);
                    Msg.Void(_view, ObjC.Sel("interpretKeyEvents:"), keys);
                }
                else if (CocoaKeys.TypedText(ObjC.ToManaged(ObjC.Send(e, "characters")), mods) is { } text)
                {
                    Post(new PlatformEvent { Kind = PlatformEventKind.TextInput, WindowId = Id, Text = text, Modifiers = mods });
                }
            }

            if ((mods & KeyModifiers.Meta) != 0 && key != Key.Unknown && !CocoaKeys.IsModifier(key))
            {
                // AppKit sends no key-up for a key pressed while Command is held, so a Command chord is a tap.
                Post(new PlatformEvent { Kind = PlatformEventKind.KeyUp, WindowId = Id, Key = key, Modifiers = mods });
            }
        }
        finally
        {
            _eventModifiers = KeyModifiers.None;
        }
    }

    internal void FlagsEvent(nint e)
    {
        var key = CocoaKeys.FromVirtualKey(Msg.Ret<ushort>(e, ObjC.Sel("keyCode")));
        if (!CocoaKeys.IsModifier(key))
        {
            return;
        }

        var flags = Msg.UL(e, ObjC.Sel("modifierFlags"));
        var down = CocoaKeys.IsDown(key, flags);
        if (down == App.Input.IsKeyDown(key))
        {
            return;
        }

        Post(new PlatformEvent
        {
            Kind = down ? PlatformEventKind.KeyDown : PlatformEventKind.KeyUp,
            WindowId = Id,
            Key = key,
            Modifiers = CocoaKeys.ModifiersFromFlags(flags),
        });
    }

    internal void ButtonEvent(nint e, bool down)
    {
        if (down)
        {
            RememberMouseDown(e);
        }

        // The event type names the left and right buttons; any other button is an "other" event that carries its number.
        var button = (long)Msg.UL(e, ObjC.Sel("type")) switch
        {
            1 or 2 => MouseButton.Left,
            3 or 4 => MouseButton.Right,
            _ => (long)Msg.UL(e, ObjC.Sel("buttonNumber")) switch
            {
                2 => MouseButton.Middle,
                3 => MouseButton.Back,
                4 => MouseButton.Forward,
                _ => (MouseButton?)null,
            },
        };
        if (button is null)
        {
            return;
        }

        if (down && button.Value == MouseButton.Left)
        {
            // StartMove needs this event: AppKit starts a window drag from the mouse-down that is being handled.
            var previous = _lastLeftDown;
            _lastLeftDown = ObjC.objc_retain(e);
            ObjC.Release(ref previous);
        }

        if (!down && button.Value == MouseButton.Left)
        {
            _resizeEdge = ResizeEdge.None;
        }

        var (x, y) = PointerPosition(e);
        Post(new PlatformEvent
        {
            Kind = down ? PlatformEventKind.PointerButtonDown : PlatformEventKind.PointerButtonUp,
            WindowId = Id,
            Button = button.Value,
            X = x,
            Y = y,
            Modifiers = CocoaKeys.ModifiersFromFlags(Msg.UL(e, ObjC.Sel("modifierFlags"))),
        });

        // Mac convention: a context menu opens when the secondary button goes down. A control-click that AppKit did not turn into a
        // right-click asks the same way.
        var modifiers = CocoaKeys.ModifiersFromFlags(Msg.UL(e, ObjC.Sel("modifierFlags")));
        if (down && (button == MouseButton.Right || (button == MouseButton.Left && (modifiers & KeyModifiers.Control) != 0)))
        {
            Post(new PlatformEvent { Kind = PlatformEventKind.ContextMenuRequested, WindowId = Id, X = x, Y = y, Modifiers = modifiers });
        }
    }

    internal void MoveEvent(nint e)
    {
        if (ResizeStep())
        {
            return;
        }

        if (CursorLocked)
        {
            var dx = (float)(Msg.Dbl(e, ObjC.Sel("deltaX")) * Scale);
            var dy = (float)(Msg.Dbl(e, ObjC.Sel("deltaY")) * Scale);
            if (dx != 0 || dy != 0)
            {
                Post(new PlatformEvent { Kind = PlatformEventKind.PointerRelativeMotion, WindowId = Id, DeltaX = dx, DeltaY = dy });
            }

            return;
        }

        var (x, y) = PointerPosition(e);
        Post(new PlatformEvent { Kind = PlatformEventKind.PointerMoved, WindowId = Id, X = x, Y = y });
    }

    internal void Inside(bool entered)
    {
        _inside = entered;
        ApplyCursor();
        Post(new PlatformEvent { Kind = PlatformEventKind.PointerInside, WindowId = Id, Focused = entered });
    }

    internal void ScrollEvent(nint e)
    {
        var dx = Msg.Dbl(e, ObjC.Sel("scrollingDeltaX"));
        var dy = Msg.Dbl(e, ObjC.Sel("scrollingDeltaY"));
        if (Msg.Flag(e, ObjC.Sel("hasPreciseScrollingDeltas")) != 0)
        {
            dx /= PointsPerNotch;
            dy /= PointsPerNotch;
        }

        if (dx == 0 && dy == 0)
        {
            return;
        }

        // scrollingDeltaY is positive when the content moves down, which is the wheel turning away from the user.
        Post(new PlatformEvent
        {
            Kind = PlatformEventKind.PointerWheel,
            WindowId = Id,
            DeltaX = (float)dx,
            DeltaY = (float)dy,
            Modifiers = CocoaKeys.ModifiersFromFlags(Msg.UL(e, ObjC.Sel("modifierFlags"))),
        });
    }

    // NSTextInputClient.insertText:replacementRange:
    internal void Insert(string text)
    {
        EndComposition();
        if (CocoaKeys.TypedText(text, _eventModifiers) is { } typed)
        {
            Post(new PlatformEvent { Kind = PlatformEventKind.TextInput, WindowId = Id, Text = typed, Modifiers = _eventModifiers });
        }
    }

    // NSTextInputClient.setMarkedText:selectedRange:replacementRange:
    internal void Mark(string text, nuint selectionStart, nuint selectionLength)
    {
        if (text.Length == 0)
        {
            EndComposition();
            return;
        }

        _marked = true;
        _markedLength = text.Length;
        _selectionStart = Math.Min(selectionStart, (nuint)text.Length);
        _selectionLength = Math.Min(selectionLength, (nuint)text.Length - _selectionStart);
        Post(new PlatformEvent
        {
            Kind = PlatformEventKind.TextComposition,
            WindowId = Id,
            Text = text,
            CursorStart = (int)_selectionStart,
            CursorEnd = (int)(_selectionStart + _selectionLength),
        });
    }

    // NSTextInputClient.unmarkText
    internal void Unmark() => EndComposition();

    /// <summary>Where the caret is, in screen coordinates, for the input method's candidate window.</summary>
    internal CGRect CaretScreenRect()
    {
        var (x, y, w, h) = TextInputArea;
        var s = Scale > 0 ? Scale : 1;
        var local = new CGRect { Origin = new CGPoint { X = x / s, Y = y / s }, Size = new CGSize { Width = w / s, Height = h / s } };

        // The view is flipped, so (x, y) is already measured from the top left, as the text input area is.
        var inWindow = Msg.Ret<CGRect, CGRect, nint>(_view, ObjC.Sel("convertRect:toView:"), local, 0);
        return Msg.Ret<CGRect, CGRect>(_window, ObjC.Sel("convertRectToScreen:"), inWindow);
    }

    // ----- helpers -----

    private void Post(in PlatformEvent e) => App.Post(e);

    private void EndComposition()
    {
        if (!_marked)
        {
            return;
        }

        _marked = false;
        _markedLength = 0;
        Post(new PlatformEvent { Kind = PlatformEventKind.TextComposition, WindowId = Id, Text = "", CursorStart = -1, CursorEnd = -1 });
    }

    private (float X, float Y) PointerPosition(nint e)
    {
        var inWindow = Msg.Ret<CGPoint>(e, ObjC.Sel("locationInWindow"));

        // The view is flipped, so the converted point is measured from the top left, in points.
        var p = Msg.Ret<CGPoint, CGPoint, nint>(_view, ObjC.Sel("convertPoint:fromView:"), inWindow, 0);
        return ((float)(p.X * Scale), (float)(p.Y * Scale));
    }

    private void ReadGeometry(bool silent)
    {
        var scale = (float)Msg.Dbl(_window, ObjC.Sel("backingScaleFactor"));
        var bounds = Msg.Ret<CGRect>(_view, ObjC.Sel("bounds"));
        var w = Math.Max(1, (int)Math.Round(bounds.Size.Width * scale));
        var h = Math.Max(1, (int)Math.Round(bounds.Size.Height * scale));
        if (silent)
        {
            Scale = scale > 0 ? scale : 1;
            Width = w;
            Height = h;
            return;
        }

        ApplyScale(scale);
        if (_manualZoom && !IsFullscreen)
        {
            // A resize that did not come through Restore (the app's RequestSize, a screen change) ends the maximized state.
            var f = Frame;
            var v = VisibleFrame();
            _manualZoom = Math.Abs(f.Size.Width - v.Size.Width) < 1.5 && Math.Abs(f.Size.Height - v.Size.Height) < 1.5;
            NormalRectLocked = _manualZoom;
        }

        IsMaximized = !IsFullscreen && IsZoomed;
        ApplySize(w, h);
    }

    /// <inheritdoc/>
    public override void StartMove()
    {
        // performWindowDragWithEvent: (NSWindow) hands the drag to the window server, as a click on a title bar does, and returns at
        // once; the window then follows the pointer until the button is released. It takes the mouse-down that began the drag, so
        // this works from a pointer-button-down handler and does nothing when no left button has been pressed in the window.
        if (_window != 0 && _lastLeftDown != 0)
        {
            Msg.Void(_window, ObjC.Sel("performWindowDragWithEvent:"), _lastLeftDown);
        }
    }

    public override bool CursorShapesSupported => true;

    private protected override void ApplyCursorShape() => ApplyCursor();

    /// <summary>The shape the view's cursor rect shows, or null when the cursor is hidden or locked (no rect, so nothing overrides it).</summary>
    internal SystemCursor? CursorRectShape => CursorHidden || CursorLocked ? null : Cursor;

    private void ApplyCursor()
    {
        // The cursor rect is what AppKit re-applies on pointer moves and when the window becomes key again.
        if (_window != 0 && _view != 0)
        {
            Msg.Void(_window, ObjC.Sel("invalidateCursorRectsForView:"), _view);
        }

        // AppKit keeps the cursor that was last set until something sets another, so the shape is set when it changes and whenever the
        // pointer comes back into the view.
        if (_inside && !CursorHidden && !CursorLocked)
        {
            ObjC.Send(CocoaCursors.Resolve(Cursor), "set");
        }

        // [NSCursor hide] and [NSCursor unhide] nest, so the window applies one hide at a time.
        var want = (CursorHidden && _inside) || CursorLocked;
        if (want == _cursorHideApplied)
        {
            return;
        }

        _cursorHideApplied = want;
        ObjC.Send(ObjC.Class("NSCursor"), want ? "hide" : "unhide");
    }
}
