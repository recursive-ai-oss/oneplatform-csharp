namespace OnePlatform;

/// <summary>
/// An application window. Sizes are physical pixels (the size of the framebuffer a GPU swapchain should have);
/// <see cref="Scale"/> converts to logical units: logical = pixels / scale.
/// </summary>
public abstract partial class Window : IDisposable
{
    private protected Window(PlatformApp app, int id)
    {
        App = app;
        Id = id;
    }

    /// <summary>True when the window was made with <see cref="WindowOptions.Transparent"/> and the system composites its alpha.</summary>
    public bool IsTransparent { get; private protected set; }

    /// <summary>The owning application.</summary>
    public PlatformApp App { get; }

    /// <summary>The id carried by this window's events. Ids start at 1 and are not reused.</summary>
    public int Id { get; }

    /// <summary>Client width in physical pixels: the width a swapchain should have. Divide by <see cref="Scale"/> for logical units.</summary>
    public int Width { get; private protected set; }

    /// <summary>Client height in physical pixels: the height a swapchain should have. Divide by <see cref="Scale"/> for logical units.</summary>
    public int Height { get; private protected set; }

    /// <summary>Content scale: 1.0 at 96 dpi, 2.0 on a typical HiDPI screen, fractional where the system offers it.</summary>
    public float Scale { get; private protected set; } = 1f;

    /// <summary>Whether the window has input focus.</summary>
    public bool IsFocused { get; private protected set; }

    /// <summary>Whether the window is fullscreen.</summary>
    public bool IsFullscreen { get; private protected set; }

    /// <summary>Whether the window is maximized (filling its screen's work area, with a frame). False while fullscreen.</summary>
    public bool IsMaximized { get; private protected set; }

    /// <summary>
    /// Whether a program can read and choose this window's position on the screen. True on Windows, X11 and a headless window; false on
    /// Wayland (the compositor places windows), macOS, phones and browsers, where <see cref="Placement"/> has no position.
    /// </summary>
    public virtual bool CanPlace => false;

    /// <summary>The client area's left edge on the virtual screen, or 0 when <see cref="CanPlace"/> is false.</summary>
    public int X { get; private protected set; }

    /// <summary>The client area's top edge on the virtual screen, or 0 when <see cref="CanPlace"/> is false.</summary>
    public int Y { get; private protected set; }

    /// <summary>Whether the window is minimized.</summary>
    public bool IsMinimized { get; private protected set; }

    /// <summary>Whether the window has been closed.</summary>
    public bool IsClosed { get; private protected set; }

    /// <summary>Whether the cursor is hidden while over the window.</summary>
    public bool CursorHidden { get; private protected set; }

    /// <summary>
    /// The pointer shape last passed to <see cref="SetCursor"/>; <see cref="SystemCursor.Default"/> for a new window. It is what the
    /// window shows while the pointer is over its client area and the cursor is neither hidden nor locked.
    /// </summary>
    public SystemCursor Cursor { get; private set; }

    /// <summary>
    /// Whether <see cref="SetCursor"/> changes what the user sees: true on Windows, macOS, X11, Wayland and in a browser. False on a
    /// headless window and on Android and iOS, which record <see cref="Cursor"/> and show nothing.
    /// </summary>
    public virtual bool CursorShapesSupported => false;

    /// <summary>Whether the cursor is locked: it stays put and <see cref="PlatformEventKind.PointerRelativeMotion"/> events report movement.</summary>
    public bool CursorLocked { get; private protected set; }

    /// <summary>
    /// The distances in pixels from each edge that content must keep clear of: display cut-outs, rounded corners, system bars and the
    /// gesture area. Zero on desktop. Changes arrive as <see cref="PlatformEventKind.SafeAreaChanged"/>.
    /// </summary>
    public EdgeInsets SafeArea { get; private protected set; }

    /// <summary>
    /// The regions last passed to <see cref="ClaimSystemGestures"/>, in window pixels. Empty when the app claims nothing.
    /// </summary>
    public IReadOnlyList<GestureRegion> ClaimedGestureRegions => _claims;

    /// <summary>
    /// The screen edges that <see cref="ClaimedGestureRegions"/> touch: a region whose outer side lies on the window's edge claims that edge.
    /// </summary>
    public ScreenEdges ClaimedEdges
    {
        get
        {
            var edges = ScreenEdges.None;
            foreach (var r in _claims)
            {
                edges |= (r.X <= 0 ? ScreenEdges.Left : 0) | (r.Y <= 0 ? ScreenEdges.Top : 0)
                    | (r.X + r.Width >= Width ? ScreenEdges.Right : 0) | (r.Y + r.Height >= Height ? ScreenEdges.Bottom : 0);
            }

            return edges;
        }
    }

    /// <summary>
    /// The most height, in window pixels, that the system lets an app claim along one edge (Android: 200 dp). Regions beyond it are ignored
    /// by the system, so an app that needs more should choose which stretch of the edge it claims. 0 where the system has no such limit.
    /// </summary>
    public virtual int GestureClaimLimit => 0;

    /// <summary>
    /// Asks the system to leave drags that start inside these regions to the app instead of using them for its own gestures (on Android
    /// the back swipe from the left or right edge, which otherwise closes the app in the middle of a drag). Regions are in window pixels
    /// and replace any earlier claim; an empty list releases everything. Calling it again with the same regions does nothing, so an app
    /// may call it every layout. Rotation and resizing change the window pixels, so call it again after <see cref="PlatformEventKind.WindowResized"/>
    /// (the backend re-applies the last claim as it was, which is right only while the layout is unchanged).
    /// Android applies <see cref="GestureClaimLimit"/>. iOS defers the system gestures on all four edges at all times, so a claim changes
    /// nothing there. Desktop and web have no such gestures and only record the claim.
    /// </summary>
    /// <param name="regions">The rectangles to keep, in window pixels. Empty ones are dropped.</param>
    public void ClaimSystemGestures(ReadOnlySpan<GestureRegion> regions)
    {
        var next = new List<GestureRegion>(regions.Length);
        foreach (var r in regions)
        {
            if (!r.IsEmpty)
            {
                next.Add(r);
            }
        }

        if (System.Linq.Enumerable.SequenceEqual(next, _claims) || IsClosed)
        {
            return;
        }

        _claims = next;
        ApplyGestureClaims();
    }

    /// <summary>Passes <see cref="ClaimedGestureRegions"/> to the system. Called when the claim changes and by backends that need to repeat it.</summary>
    private protected virtual void ApplyGestureClaims()
    {
    }

    private List<GestureRegion> _claims = [];

    /// <summary>What the window is: ordinary, dialog, overlay or popup.</summary>
    public WindowRole Role { get; private protected set; }

    /// <summary>Whether pointer input passes through this overlay to the windows below (<see cref="OverlayOptions.ClickThrough"/>).</summary>
    public bool ClickThrough { get; private protected set; }

    /// <summary>The window this one is a dialog or popup of, or null.</summary>
    public Window? Parent { get; private protected set; }

    /// <summary>Who draws the frame of this window now. It can change after creation, for instance when the compositor answers a decoration request.</summary>
    public DecorationKind Decoration { get; private protected set; }

    /// <summary>
    /// For a popup: where the window system placed its top-left corner relative to the parent's client area, in pixels. Valid once the
    /// popup was configured, which <see cref="PlatformApp.CreatePopup"/> waits for. (0, 0) for other windows.
    /// </summary>
    public (int X, int Y) PositionInParent { get; private protected set; }

    /// <summary>
    /// Starts a user-style move of the window, to be called from a pointer-button-down handler (it needs that click's serial on Wayland):
    /// the window then follows the pointer until the button is released. Does nothing where the system cannot do it.
    /// </summary>
    public virtual void StartMove()
    {
    }

    /// <summary>
    /// Whether <see cref="ShowWindowMenu"/> does anything: true on Wayland and Windows, false on X11 (the window manager draws its own menu), macOS (AppKit has no window menu for macOS (AppKit has no window menu for
    /// a program to ask for), phones and browsers.
    /// </summary>
    public virtual bool CanShowWindowMenu => false;

    /// <summary>Starts a user-style resize from an edge or corner, with the same conditions as <see cref="StartMove"/>. On macOS it resizes a frameless window by following the pointer until the button is released.</summary>
    /// <param name="edge">The edge or two adjacent edges for a corner.</param>
    public virtual void StartResize(ResizeEdge edge)
    {
    }

    /// <summary>Asks the window system to show its window menu (restore, move, resize, close) at a point, for a right click on a custom title bar.</summary>
    /// <param name="x">Pointer x in window pixels.</param>
    /// <param name="y">Pointer y in window pixels.</param>
    public virtual void ShowWindowMenu(int x, int y)
    {
    }

    /// <summary>Sets the smallest and largest client size in pixels the user may resize to. 0 means no limit on that axis.</summary>
    /// <param name="minWidth">Smallest width.</param>
    /// <param name="minHeight">Smallest height.</param>
    /// <param name="maxWidth">Largest width.</param>
    /// <param name="maxHeight">Largest height.</param>
    public virtual void SetSizeLimits(int minWidth, int minHeight, int maxWidth, int maxHeight)
    {
    }

    /// <summary>Whether the system bars are shown; see <see cref="SetSystemBars"/>. Always <see cref="SystemBars.Visible"/> on desktop.</summary>
    public SystemBars SystemBars { get; private protected set; }

    /// <summary>
    /// Shows or hides the status bar, navigation bar and home indicator of a phone or tablet. <see cref="IsFullscreen"/> follows it, and the new
    /// <see cref="SafeArea"/> arrives as <see cref="PlatformEventKind.SafeAreaChanged"/>. Does nothing on desktop windows. Call it on the app's thread.
    /// </summary>
    /// <param name="bars">The wanted state.</param>
    /// <exception cref="MobileCapabilityException">Android only: the app's activity is not <see cref="MobileHosting.AndroidActivityClass"/>, which carries the hook.</exception>
    public void SetSystemBars(SystemBars bars)
    {
        if (IsClosed || bars == SystemBars)
        {
            return;
        }

        ApplySystemBars(bars);
        SystemBars = bars;
    }

    /// <summary>The status-bar icon colour last asked for; <see cref="SystemBarStyle.Auto"/> until <see cref="SetSystemBarStyle"/> is called. Always Auto on desktop.</summary>
    public SystemBarStyle SystemBarStyle { get; private protected set; }

    /// <summary>
    /// Sets the colour of the status bar's icons and text (and on Android the navigation bar's) so they stay readable over the app's own
    /// background. <see cref="SystemBarStyle.Auto"/> leaves the system's choice. It is styling, not a capability: desktop windows ignore it
    /// without an error. Call it on the app's thread, again when the background behind the bars changes (a theme switch).
    /// </summary>
    /// <param name="style">The wanted style.</param>
    /// <exception cref="MobileCapabilityException">Android only: the activity is not <see cref="MobileHosting.AndroidActivityClass"/>, or is an older build without the hook.</exception>
    public void SetSystemBarStyle(SystemBarStyle style)
    {
        if (IsClosed || style == SystemBarStyle)
        {
            return;
        }

        ApplySystemBarStyle(style);
        SystemBarStyle = style;
    }

    /// <summary>Does the platform's part of <see cref="SetSystemBarStyle"/>.</summary>
    private protected virtual void ApplySystemBarStyle(SystemBarStyle style)
    {
    }

    /// <summary>Does the platform's part of <see cref="SetSystemBars"/>.</summary>
    private protected virtual void ApplySystemBars(SystemBars bars)
    {
    }

    /// <summary>The window title as last set by <see cref="SetTitle"/>.</summary>
    public string Title { get; private protected set; } = "";

    /// <summary>
    /// Whether presenting now could park the calling thread because the window system has stopped drawing this window (covered, minimized
    /// or on another desktop). A host that gets true skips drawing for that frame and keeps simulating; it asks again next frame. Always
    /// false where the system never withholds frames. With <paramref name="strict"/> any frame still unanswered counts (vsync presents
    /// wait for the previous one); otherwise only one that has been unanswered for a while does.
    /// </summary>
    public virtual bool PresentWouldBlock(bool strict) => false;

    /// <summary>Called right before a frame is presented, so a window system that reports when frames were shown can be asked about this one.</summary>
    public virtual void OnPresenting()
    {
    }

    /// <summary>Handles for creating a graphics surface.</summary>
    public abstract NativeWindowHandle NativeHandle { get; }

    /// <summary>
    /// The name a dialog service gives this window as its owner, in the form <c>FileChooserOptions.ParentWindow</c> and the portal
    /// <c>parent_window</c> argument take: <c>wayland:&lt;handle&gt;</c> (exported through xdg-foreign, which asks the compositor once and keeps the
    /// export until the window is destroyed), <c>x11:&lt;hex window id&gt;</c>, or <c>win32:&lt;hex handle&gt;</c>. Empty where there is no such name
    /// (macOS dialogs attach by other means, the headless and mobile backends have none, a compositor without xdg-foreign, a popup or overlay).
    /// Empty is always a valid parent: the dialog then has none. Call it from the thread that pumps events.
    /// </summary>
    /// <returns>The identifier, or an empty string.</returns>
    public virtual string GetPortalParent() => "";

    /// <summary>Sets the title shown in the title bar and task switcher, where the system has them.</summary>
    /// <param name="title">The new title.</param>
    public abstract void SetTitle(string title);

    /// <summary>Asks for a new client size in pixels. The size takes effect when the system confirms it, which is reported as a <see cref="PlatformEventKind.WindowResized"/> event.</summary>
    /// <param name="width">Wanted client width in pixels.</param>
    /// <param name="height">Wanted client height in pixels.</param>
    public abstract void RequestSize(int width, int height);

    /// <summary>
    /// Enters or leaves fullscreen. Like <see cref="RequestSize"/> it takes effect when the system agrees; the new size arrives as a
    /// <see cref="PlatformEventKind.WindowResized"/> event.
    /// </summary>
    /// <param name="fullscreen">True for fullscreen, false for a normal window.</param>
    public abstract void SetFullscreen(bool fullscreen);

    /// <summary>
    /// Whether <see cref="Minimize"/> can work for this window. False only where the window system said it cannot: a Wayland compositor
    /// whose <c>xdg_toplevel.wm_capabilities</c> list lacks minimize.
    /// </summary>
    public virtual bool CanMinimize => true;

    /// <summary>
    /// The touchpad gestures this window can receive as <see cref="PlatformEventKind.TouchpadGesture"/> events. Wayland reports pinch, swipe and hold when the
    /// compositor offers <c>zwp_pointer_gestures_v1</c> (hold needs its version 3); X11 reports pinch and swipe when the server has XInput 2.4; macOS reports pinch,
    /// swipe and smart magnify. <see cref="GestureSupport.None"/> on Windows, where a precision touchpad's pinch arrives as <see cref="PlatformEventKind.PointerWheel"/>
    /// with <see cref="KeyModifiers.Control"/> held, the same as Ctrl plus the wheel, and cannot be told apart from it. The headless backend reports all of them.
    /// Any thread.
    /// </summary>
    public virtual GestureSupport TouchpadGestures => GestureSupport.None;

    /// <summary>Minimizes the window. Call it on the UI thread.</summary>
    /// <exception cref="MinimizeUnavailableException">The window system cannot minimize this window; <see cref="CanMinimize"/> says so beforehand.</exception>
    public abstract void Minimize();

    /// <summary>
    /// Brings the window to the front, gives it the keyboard focus and un-minimizes it if needed. Call it on the UI thread.
    /// It is a request: the window system decides, and <see cref="IsFocused"/> and <see cref="IsMinimized"/> change when it agrees.
    /// </summary>
    /// <remarks>
    /// Window systems stop programs from taking the focus on their own, so the request must be backed by proof of a user action.
    /// On Wayland that is an <c>xdg_activation_v1</c> token (<c>XDG_ACTIVATION_TOKEN</c>, handed over by whoever launched the program, or
    /// <see cref="Shell.ActivationRequest.ActivationToken"/> when a second launch forwarded it); without one the platform layer asks the
    /// compositor for a token tied to the window's latest input, which may be refused and then shows only a taskbar hint.
    /// On X11 the token is a startup-notification id (<c>DESKTOP_STARTUP_ID</c>). Win32 and Cocoa ignore it; on Win32 the process that
    /// launched the second instance must have called <see cref="WindowActivation.AllowForeground"/> for this process.
    /// </remarks>
    /// <param name="activationToken">The token or startup id that came with the request, or null.</param>
    /// <exception cref="ActivationUnavailableException">The window system has no way to activate a window (no <c>xdg_activation_v1</c> on Wayland, a popup or phone window).</exception>
    /// <exception cref="ObjectDisposedException">The window is closed.</exception>
    public void Activate(string? activationToken = null)
    {
        ObjectDisposedException.ThrowIf(IsClosed, this);
        ActivateCore(string.IsNullOrEmpty(activationToken) ? null : activationToken);
    }

    /// <summary>Does the platform's activation. The base throws, so a backend with no such thing says so.</summary>
    private protected virtual void ActivateCore(string? activationToken) =>
        throw new ActivationUnavailableException("Window activation is not available for this window or platform.", "window activation");

    /// <summary>
    /// Whether the window is kept above ordinary windows, as last asked by <see cref="SetKeepAbove"/>. On X11 it also follows the window
    /// manager's own state, so a change the person makes in the window menu shows here. Read it on the UI thread.
    /// </summary>
    public bool KeepAbove { get; private protected set; }

    /// <summary>
    /// Whether <see cref="SetKeepAbove"/> can work for this window right now: true on Windows, macOS, X11 under a window manager that
    /// follows the EWMH <c>_NET_WM_STATE</c> convention, the headless backend, and Wayland under KWin; false on other Wayland compositors,
    /// for popups and overlay windows, and on phones and browsers. On Wayland under KWin it asks the session bus, so call it on the UI thread
    /// and not in a tight loop.
    /// </summary>
    public virtual bool CanKeepAbove => false;

    /// <summary>
    /// Keeps the window above ordinary windows (a "keep on top" toggle) or lets it stack normally again. It is for an app's ordinary
    /// decorated window; overlay windows are placed with <see cref="OverlayOptions"/> instead. Call it on the UI thread.
    /// </summary>
    /// <remarks>
    /// X11 sends the EWMH <c>_NET_WM_STATE_ABOVE</c> request to the window manager; Win32 uses <c>HWND_TOPMOST</c> and
    /// <c>HWND_NOTOPMOST</c>; Cocoa uses the floating window level. <c>xdg-toplevel</c> has no such request, so under KWin on Wayland (and only
    /// there) it runs a short KWin script that sets or clears <c>keepAbove</c> on the windows whose <c>resourceClass</c> or
    /// <c>desktopFileName</c> equals the app id given in <see cref="WindowOptions.AppId"/>, and nothing else; the script is loaded, run and
    /// unloaded within the call, and the call blocks for the compositor's answer (normally a few milliseconds, at most a few seconds).
    /// Because KWin gives a client no way to name one of its own windows, every window of this app id changes together there. Other Wayland
    /// compositors have no way at all.
    /// </remarks>
    /// <param name="keepAbove">True to keep the window on top, false to stack it normally.</param>
    /// <exception cref="KeepAboveUnavailableException">The window system cannot do it for this window; <see cref="CanKeepAbove"/> says so beforehand.</exception>
    /// <exception cref="ObjectDisposedException">The window is closed.</exception>
    public void SetKeepAbove(bool keepAbove)
    {
        ObjectDisposedException.ThrowIf(IsClosed, this);
        KeepAboveCore(keepAbove);
    }

    /// <summary>Does the platform's keep-above. The base throws, so a backend with no such thing says so.</summary>
    private protected virtual void KeepAboveCore(bool keepAbove) =>
        throw new KeepAboveUnavailableException("Keeping a window above others is not available for this window or platform.", "keep-above");

    /// <summary>Records the state without asking the system, for a backend that learned it from the system.</summary>
    private protected void SetKeepAboveState(bool keepAbove) => KeepAbove = keepAbove;

    /// <summary>
    /// Maximizes the window so it fills its screen's work area. It takes effect when the system agrees (a size event follows). Where the
    /// system has no such state (phones, browsers) or there is no window manager, nothing happens.
    /// </summary>
    public virtual void Maximize()
    {
    }

    /// <summary>Leaves maximized or fullscreen and returns to the normal rectangle. Does nothing for a normal window.</summary>
    public virtual void Restore()
    {
        if (IsFullscreen)
        {
            SetFullscreen(false);
        }
    }

    /// <summary>Moves the window's client area to a position on the virtual screen. Ignored where <see cref="CanPlace"/> is false.</summary>
    /// <param name="x">Left edge in pixels.</param>
    /// <param name="y">Top edge in pixels.</param>
    public virtual void MoveTo(int x, int y)
    {
    }

    /// <summary>
    /// Where the window is and how it is shown, as a value to save. The rectangle is the normal (restored) one even while the window is
    /// maximized or fullscreen. Reading it never changes the window.
    /// </summary>
    public WindowPlacement Placement => _normalWidth > 0
        ? new(_normalX, _normalY, _normalWidth, _normalHeight, State, CanPlace)
        : new(X, Y, Width, Height, State, CanPlace);

    /// <summary>Normal, maximized or fullscreen.</summary>
    public WindowState State => IsFullscreen ? WindowState.Fullscreen : IsMaximized ? WindowState.Maximized : WindowState.Normal;

    /// <summary>
    /// Applies a saved placement to this window: the normal rectangle first (where the system lets a program move windows), then the
    /// maximized or fullscreen state. A rectangle that no connected screen would show is moved onto one first (see
    /// <see cref="WindowPlacement.ClampTo"/>). Like <see cref="RequestSize"/> it is a request; the result is read back from
    /// <see cref="Placement"/> once the system has answered, and a size event follows.
    /// </summary>
    /// <param name="placement">The placement to apply, usually one read earlier with <see cref="Placement"/>.</param>
    public void ApplyPlacement(WindowPlacement placement)
    {
        if (IsClosed)
        {
            return;
        }

        var wanted = placement.ClampTo(App.GetWorkAreas());
        var current = Placement;
        if (wanted.State == current.State && wanted.Width == current.Width && wanted.Height == current.Height
            && (!wanted.HasPosition || !current.HasPosition || (wanted.X == current.X && wanted.Y == current.Y)))
        {
            return;
        }

        // Leave maximized or fullscreen first so the rectangle is applied to the normal window, then enter the wanted state.
        if (State != WindowState.Normal)
        {
            Restore();
        }

        PlaceNormal(wanted);
        _normalWidth = wanted.Width;
        _normalHeight = wanted.Height;
        if (wanted.HasPosition && CanPlace)
        {
            _normalX = wanted.X;
            _normalY = wanted.Y;
        }

        switch (wanted.State)
        {
            case WindowState.Maximized:
                Maximize();
                break;
            case WindowState.Fullscreen:
                SetFullscreen(true);
                break;
        }
    }

    /// <summary>Sets the normal rectangle of a window that is in the normal state. The default asks for the size only.</summary>
    private protected virtual void PlaceNormal(WindowPlacement placement) => RequestSize(placement.Width, placement.Height);

    private int _normalX, _normalY, _normalWidth, _normalHeight;

    /// <summary>
    /// While true the normal rectangle keeps its value whatever size the system reports. A backend whose system animates into fullscreen or
    /// zoom (Cocoa) sets it before the first intermediate size arrives, which the state flags do not yet cover.
    /// </summary>
    private protected bool NormalRectLocked { get; set; }

    // Backends call this with what the system reports. The normal rectangle follows only while the window is in the normal state, so
    // the size a maximized window has never replaces the one to restore to.
    private protected void TrackNormalRect(int x, int y, int width, int height)
    {
        if (IsMaximized || IsFullscreen || IsMinimized || NormalRectLocked || width <= 0 || height <= 0)
        {
            return;
        }

        _normalX = x;
        _normalY = y;
        _normalWidth = width;
        _normalHeight = height;
    }

    private protected void SetPosition(int x, int y, bool track = true)
    {
        X = x;
        Y = y;
        if (track)
        {
            TrackNormalRect(x, y, Width, Height);
        }
    }

    // A new window starts with its creation options as the normal rectangle.
    private protected void InitNormalRect(int x, int y, int width, int height)
    {
        _normalX = x;
        _normalY = y;
        _normalWidth = width;
        _normalHeight = height;
        X = x;
        Y = y;
    }

    /// <summary>Shows or hides the cursor over the window.</summary>
    /// <param name="hidden">True to hide the cursor while it is over the window.</param>
    public abstract void SetCursorHidden(bool hidden);

    /// <summary>
    /// Sets the pointer shape shown while the pointer is over the window's client area. Cheap to call on every pointer move: nothing is
    /// sent to the system when the shape is unchanged. A hidden or locked cursor stays hidden and the shape applies again when it is
    /// shown. Call on the thread that runs the app's event loop. On a platform whose theme has no picture for a shape, the nearest
    /// shape or the default arrow shows (see <c>docs/cursors.md</c>); the call never fails for that reason.
    /// </summary>
    /// <param name="cursor">The shape.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="cursor"/> is not a defined <see cref="SystemCursor"/>.</exception>
    public void SetCursor(SystemCursor cursor)
    {
        if (!Enum.IsDefined(cursor))
        {
            throw new ArgumentOutOfRangeException(nameof(cursor), cursor, "Not a defined SystemCursor.");
        }

        if (cursor == Cursor)
        {
            return;
        }

        Cursor = cursor;
        if (!IsClosed)
        {
            ApplyCursorShape();
        }
    }

    /// <summary>Shows <see cref="Cursor"/> if the pointer is over the window and the cursor is not hidden. Called only when it changed.</summary>
    private protected virtual void ApplyCursorShape()
    {
    }

    /// <summary>Locks or unlocks the cursor for relative motion (mouse look). Locking also hides the cursor.</summary>
    /// <param name="locked">True to lock the cursor and receive <see cref="PlatformEventKind.PointerRelativeMotion"/> instead of positions.</param>
    public abstract void SetCursorLocked(bool locked);

    /// <summary>
    /// Fills a window made with <see cref="WindowOptions.SoftwareSurface"/> with one colour (0xAARRGGBB). Backends without a CPU surface ignore the call.
    /// </summary>
    /// <param name="argb">The colour as <c>0xAARRGGBB</c>.</param>
    public virtual void FillSolid(uint argb)
    {
    }

    /// <summary>
    /// Whether <see cref="PresentPixels(ReadOnlySpan{byte}, int, int)"/> shows pixels in this window: the backend can draw a CPU image into it without a graphics device.
    /// False where only a GPU swapchain draws.
    /// </summary>
    public virtual bool CanPresentPixels => false;

    /// <summary>
    /// Shows an image in the window's client area, for a host that has no GPU device. The window keeps the image and draws it again whenever the
    /// system asks (uncovering, restoring), so the caller presents only when the picture changes. Call on the window's thread.
    /// </summary>
    /// <param name="bgra">Opaque pixels, 4 bytes each in blue, green, red, unused order, top row first, <paramref name="width"/> × <paramref name="height"/> of them.</param>
    /// <param name="width">The image's width in pixels.</param>
    /// <param name="height">The image's height in pixels.</param>
    /// <exception cref="ArgumentOutOfRangeException">A size is not positive, or <paramref name="bgra"/> is shorter than the image.</exception>
    /// <exception cref="NotSupportedException">The backend cannot present pixels (see <see cref="CanPresentPixels"/>).</exception>
    public virtual void PresentPixels(ReadOnlySpan<byte> bgra, int width, int height) =>
        throw new NotSupportedException("This window cannot present CPU pixels.");

    /// <summary>
    /// Shows an image like <see cref="PresentPixels(ReadOnlySpan{byte}, int, int)"/>, telling the window which parts changed since the last
    /// image it was given, so it can send the system only those. The image is still the whole picture: <paramref name="bgra"/> must be
    /// correct everywhere, because a window that cannot do better, or whose last image had another size, takes all of it.
    /// </summary>
    /// <remarks>
    /// Rectangles are in image pixels (see <see cref="PixelRect"/>), clipped to the image; they may overlap. The contract is that outside
    /// them the image is identical to the previous one passed to either overload with the same size; an empty list says nothing changed.
    /// X11, Wayland and Win32 copy and send only the rectangles' bounds (Wayland also reuses buffers it already filled, so a small change
    /// costs a small copy); Android asks the system for the same region. iOS takes the whole image. The first image of a window and the
    /// first after a size change are presented whole whatever the rectangles say. Call on the window's thread.
    /// </remarks>
    /// <param name="bgra">Opaque pixels, 4 bytes each in blue, green, red, unused order, top row first, <paramref name="width"/> × <paramref name="height"/> of them.</param>
    /// <param name="width">The image's width in pixels.</param>
    /// <param name="height">The image's height in pixels.</param>
    /// <param name="dirty">What changed since the previous image of the same size.</param>
    /// <exception cref="ArgumentOutOfRangeException">A size is not positive, or <paramref name="bgra"/> is shorter than the image.</exception>
    /// <exception cref="NotSupportedException">The backend cannot present pixels (see <see cref="CanPresentPixels"/>).</exception>
    public virtual void PresentPixels(ReadOnlySpan<byte> bgra, int width, int height, ReadOnlySpan<PixelRect> dirty) =>
        PresentPixels(bgra, width, height);

    /// <summary>Bytes of picture the window copied for presents so far, for tests; a partial present copies less than a whole image.</summary>
    internal long PixelBytesCopied { get; private protected set; }

    /// <summary>
    /// Gives this window its own icon for the taskbar, window switchers and title bar, from pictures and/or a themed icon name. Use it when
    /// the application has no installed launcher entry for the system to take the icon from. Call on the window's thread.
    /// </summary>
    /// <param name="images">One or more pictures; with a single square picture the smaller sizes are made from it.</param>
    /// <param name="name">A themed icon name the system may prefer when it can resolve it (Wayland only); null for none.</param>
    /// <returns>
    /// True when the icon was handed to the system: X11 windows (<c>_NET_WM_ICON</c>) and Wayland windows whose compositor offers
    /// <c>xdg_toplevel_icon_manager_v1</c>. False where the window system has no way to set a per-window icon (other Wayland compositors,
    /// popups and overlays, and currently Win32 and Cocoa); there the icon comes from the application's installed desktop entry.
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="images"/> is empty.</exception>
    public virtual bool SetIcon(IReadOnlyList<IconImage> images, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(images);
        return false;
    }

    /// <summary>Whether a text field has focus and the app asked for input-method (IME) support; see <see cref="SetTextInput(bool, int, int, int, int)"/>.</summary>
    public bool TextInputActive { get; private set; }

    /// <summary>
    /// Where the caret is, in window pixels, as last given to <see cref="SetTextInput(bool, int, int, int, int)"/>: left, top, width and height. Default (all
    /// zero) while no text field is active.
    /// </summary>
    public (int X, int Y, int Width, int Height) TextInputArea { get; private set; }

    /// <summary>
    /// Tells the system that a text field has (or no longer has) focus, and where its caret is, so an input method can show its candidate
    /// window beside it and send <see cref="PlatformEventKind.TextComposition"/> events. Call it again when the caret moves. Where the system
    /// has no input-method protocol this only records the state, and plain <see cref="PlatformEventKind.TextInput"/> keeps working.
    /// </summary>
    /// <param name="active">True while a text field has focus.</param>
    /// <param name="x">Left edge of the caret in window pixels.</param>
    /// <param name="y">Top edge of the caret in window pixels.</param>
    /// <param name="width">Caret width in pixels.</param>
    /// <param name="height">Caret height in pixels, which is the line height.</param>
    public void SetTextInput(bool active, int x = 0, int y = 0, int width = 0, int height = 0) =>
        SetTextInput(active, DefaultTextInput, x, y, width, height);

    /// <summary>
    /// Like <see cref="SetTextInput(bool, int, int, int, int)"/>, and also says what the field takes, so a soft keyboard shows the right layout and
    /// action key. Call it when a field gains focus, and again with <paramref name="active"/> false when focus leaves every field.
    /// Calling it again with the same options, for example to move the caret, does not show the keyboard again; if the user dismissed the keyboard
    /// (Android's Back), the next call with <paramref name="active"/> true shows it.
    /// </summary>
    /// <param name="active">True while a text field has focus.</param>
    /// <param name="options">Keyboard layout, action key label and autocorrect; ignored when <paramref name="active"/> is false.</param>
    /// <param name="x">Left edge of the caret in window pixels.</param>
    /// <param name="y">Top edge of the caret in window pixels.</param>
    /// <param name="width">Caret width in pixels.</param>
    /// <param name="height">Caret height in pixels, which is the line height.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="TextInputUnavailableException">The window system could not show the keyboard as asked (an Android app whose activity is not the platform's own cannot take keyboard types or composition; the message says what to add).</exception>
    public void SetTextInput(bool active, TextInputOptions options, int x = 0, int y = 0, int width = 0, int height = 0)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (IsClosed)
        {
            return;
        }

        TextInputActive = active;
        TextInputOptions = active ? options : DefaultTextInput;
        TextInputArea = active ? (x, y, width, height) : default;
        ApplyTextInput();
    }

    private static readonly TextInputOptions DefaultTextInput = new();

    /// <summary>What the focused field asked for in the last <see cref="SetTextInput(bool, TextInputOptions, int, int, int, int)"/>; the defaults while no field is active.</summary>
    public TextInputOptions TextInputOptions { get; private set; } = DefaultTextInput;

    /// <summary>
    /// How far the soft keyboard covers the window from its bottom edge, in pixels; 0 while it is hidden or the system has none (desktop, or a
    /// hardware keyboard on a phone). Changes arrive as <see cref="PlatformEventKind.KeyboardChanged"/>.
    /// </summary>
    public int KeyboardHeight { get; private protected set; }

    /// <summary>Whether a soft keyboard is showing (<see cref="KeyboardHeight"/> is above 0).</summary>
    public bool KeyboardVisible => KeyboardHeight > 0;

    /// <summary>The insets content has to stay clear of: <see cref="SafeArea"/>, and at the bottom the keyboard when it is taller than the bottom safe area.</summary>
    public EdgeInsets ContentInsets => WindowInsets.Combine(SafeArea, KeyboardHeight);

    /// <summary>The part of the window left for content after <see cref="ContentInsets"/>, in window pixels.</summary>
    public ScreenRect VisibleArea => WindowInsets.Remaining(Width, Height, ContentInsets);

    /// <summary>How the device is held. <see cref="ScreenOrientation.Unknown"/> on desktop windows. Changes arrive as <see cref="PlatformEventKind.OrientationChanged"/>.</summary>
    public ScreenOrientation Orientation { get; private protected set; }

    /// <summary>
    /// The screen's density in dots per inch as the system reports it where it does (Android's configuration density, iOS points scaled by
    /// <see cref="Scale"/>); on desktop 96 times <see cref="Scale"/>. <see cref="Scale"/> is the factor to use for layout; this is for apps that
    /// size things in physical units.
    /// </summary>
    public virtual float DensityDpi => 96f * Scale;

    /// <summary>Closes the window. Further calls do nothing.</summary>
    public void Close()
    {
        if (IsClosed)
        {
            return;
        }

        IsClosed = true;
        _accessibility?.Detach();
        EndMenus();
        ClearDragState();
        DestroyNative();
        App.OnWindowClosed(this);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Close();
        GC.SuppressFinalize(this);
    }

    private protected abstract void DestroyNative();

    private OnePlatform.Accessibility.WindowAccessibility? _accessibility;

    /// <summary>
    /// The window's accessibility: attach a provider so screen readers and other assistive technologies can read and operate the window, and
    /// report changes. Created on first use; costs nothing until a provider is set and a technology asks.
    /// </summary>
    public OnePlatform.Accessibility.WindowAccessibility Accessibility => _accessibility ??= new(this, CreateAccessibilityPlatform);

    /// <summary>The platform half of <see cref="Accessibility"/>; null where the window system has no bridge.</summary>
    private protected virtual OnePlatform.Accessibility.IAccessibilityPlatform? CreateAccessibilityPlatform(OnePlatform.Accessibility.WindowAccessibility owner) => null;

    /// <summary>Passes <see cref="TextInputActive"/> and <see cref="TextInputArea"/> to the input method, where the system has one.</summary>
    private protected virtual void ApplyTextInput()
    {
    }

    // Backends call these when the system reports a change; they post the matching event.
    private protected void ApplySize(int width, int height, bool track = true)
    {
        if (width == Width && height == Height)
        {
            return;
        }

        Width = width;
        Height = height;
        if (track)
        {
            TrackNormalRect(X, Y, width, height);
        }

        App.Post(new PlatformEvent { Kind = PlatformEventKind.WindowResized, WindowId = Id, Width = width, Height = height });
    }

    private protected void ApplySafeArea(EdgeInsets insets)
    {
        if (insets == SafeArea)
        {
            return;
        }

        SafeArea = insets;
        App.Post(new PlatformEvent { Kind = PlatformEventKind.SafeAreaChanged, WindowId = Id, Insets = insets });
    }

    private protected void ApplyKeyboard(int height)
    {
        height = Math.Max(0, height);
        if (height == KeyboardHeight)
        {
            return;
        }

        KeyboardHeight = height;
        App.Post(new PlatformEvent { Kind = PlatformEventKind.KeyboardChanged, WindowId = Id, Height = height });
    }

    private protected void ApplyOrientation(ScreenOrientation orientation)
    {
        if (orientation == Orientation)
        {
            return;
        }

        Orientation = orientation;
        App.Post(new PlatformEvent { Kind = PlatformEventKind.OrientationChanged, WindowId = Id, Orientation = orientation });
    }

    // For the injector: report what a backend would have, so an app's handling can be tested without a device.
    internal void InjectKeyboard(int height) => ApplyKeyboard(height);

    internal void InjectOrientation(ScreenOrientation orientation) => ApplyOrientation(orientation);

    internal void InjectSafeArea(EdgeInsets insets) => ApplySafeArea(insets);

    private protected void ApplyScale(float scale)
    {
        if (scale <= 0f || scale == Scale)
        {
            return;
        }

        Scale = scale;
        App.Post(new PlatformEvent { Kind = PlatformEventKind.WindowScaleChanged, WindowId = Id, Scale = scale });
    }

    private protected void ApplyFocus(bool focused)
    {
        if (focused == IsFocused)
        {
            return;
        }

        IsFocused = focused;
        App.Post(new PlatformEvent { Kind = PlatformEventKind.WindowFocusChanged, WindowId = Id, Focused = focused });
    }
}
