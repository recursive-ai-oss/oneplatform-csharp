using System.Text;

namespace OnePlatform;

/// <summary>
/// A window made of one <c>wl_surface</c>: scale handling (fractional or integer), an optional CPU-drawn buffer, frame pacing and the
/// pointer lock. The role the surface plays (toplevel, layer-shell overlay, popup) belongs to the subclasses.
/// </summary>
internal abstract unsafe class WaylandSurfaceWindow : Window
{
    public override bool CanShowTaskbarStatus => OnePlatform.Shell.LauncherEntry.IsReachable;

    private protected override void ApplyTaskbarStatus(TaskbarStatus status) => OnePlatform.Shell.LauncherEntry.Send(AppId, status);

    private const uint Argb8888 = 0;

    private readonly bool _software;
    private readonly bool _scaleFromFractional;
    private readonly List<nint> _entered = [];
    private bool _hasPreferredScale;
    private readonly WlObject? _fractionalScale;
    private readonly WlObject? _viewport;
    private WlObject? _buffer;

    // True once a GPU swapchain has presented: its driver owns the surface's buffers from then on, so no placeholder is attached.
    private bool _gpuPresented;

    // CPU pixels from PresentPixels: a few reusable shared-memory buffers, the one waiting for the next commit and the one on screen.
    private ShmBufferBook<ShmPixelBuffer>? _pixelBuffers;
    private ShmPixelBuffer? _staged;
    private ShmPixelBuffer? _shown;
    private WaylandPointerLock? _lock;
    private bool _hiddenBeforeLock;
    private uint _color = 0xFF1E1E1E;

    // Wayland has no "occluded" event. A compositor that is not drawing a window stops answering its frame requests, and the driver's
    // FIFO present then waits for that answer without a time limit. So each present is preceded by a frame request of our own, and
    // while one is unanswered the host does not call the driver at all.
    private WlObject? _frame;
    private long _frameAsked;

    // Long enough for several refreshes of the slowest ordinary display, short enough that hiding shows within a few frames.
    private static readonly long s_stallTicks = System.Diagnostics.Stopwatch.Frequency / 10;

    private protected WaylandSurfaceWindow(WaylandBackend backend, PlatformApp app, int id, int width, int height, string title, bool software)
        : base(app, id)
    {
        B = backend;
        _software = software;
        Width = width;
        Height = height;
        LogicalWidth = width;
        LogicalHeight = height;
        Title = title;
        Surface = backend.Compositor.Create(WlCompositor.Request.CreateSurface, WlSurface.Info, backend.Compositor.Version, [0]);
        Surface.Handler = OnSurface;
        if (backend.FractionalScaleManager is { } fractional && backend.Viewporter is { } viewporter)
        {
            _viewport = viewporter.Create(WpViewporter.Request.GetViewport, WpViewport.Info, viewporter.Version, [0, WlObject.Arg(Surface)]);
            _fractionalScale = fractional.Create(
                WpFractionalScaleManagerV1.Request.GetFractionalScale, WpFractionalScaleV1.Info, fractional.Version, [0, WlObject.Arg(Surface)]);
            _fractionalScale.Handler = OnFractionalScale;
            _scaleFromFractional = true;
        }
    }

    private protected WaylandBackend B { get; }

    public override GestureSupport TouchpadGestures => B.TouchpadGestures;

    /// <summary>The window's size in logical (surface) units; physical pixels divided by the scale.</summary>
    private protected int LogicalWidth { get; set; }

    private protected int LogicalHeight { get; set; }

    public WlObject Surface { get; }

    /// <summary>
    /// Draws the CPU surface of a <see cref="WindowOptions.SoftwareSurface"/> window after the solid fill: pixels (premultiplied
    /// 0xAARRGGBB), width, height. Lets tests and tools show something recognisable without a GPU swapchain.
    /// </summary>
    internal Action<uint[], int, int>? Painter { get; set; }

    /// <summary>True while a buffer of ours (the blank placeholder, the CPU surface or a presented picture) is attached to the surface.</summary>
    internal bool HasBuffer => _buffer is not null || _shown is not null;

    /// <summary>True once the compositor has sent the first configure and it was acknowledged.</summary>
    public bool Configured { get; private protected set; }

    public override NativeWindowHandle NativeHandle => new(NativeWindowKind.Wayland, B.DisplayHandle, Surface.Proxy);

    /// <summary>The initial empty commit that asks the compositor for the first configure.</summary>
    public void CommitInitial() => Surface.Send(WlSurface.Request.Commit);

    public float ToPixels(double logical) => (float)(logical * Scale);

    public virtual void OnFocus(bool focused) => ApplyFocus(focused);

    /// <summary>The compositor delivered input to this surface, so it is on screen.</summary>
    internal virtual void OnShown()
    {
    }

    /// <summary>Height in logical pixels of a client-side title bar above the content, which popups must allow for when they anchor to the content.</summary>
    internal virtual int FrameTop => 0;

    public void OnPointerMove(double surfaceX, double surfaceY) =>
        App.Post(new PlatformEvent
        {
            Kind = PlatformEventKind.PointerMoved,
            WindowId = Id,
            X = ToPixels(surfaceX),
            Y = ToPixels(surfaceY),
        });

    /// <summary>Called after the scale changed and the size followed, so a subclass can redraw what depends on it.</summary>
    private protected virtual void OnScaleApplied()
    {
    }

    private protected override void ApplyTextInput() => B.SetTextInput(this);

    public override bool IsDragTargetSupported => B.DragTargetAvailable;

    public override bool IsDragSourceSupported => B.DragSourceAvailable;

    private protected override string DragDropUnavailableReason => "the compositor offers no wl_data_device_manager, so there is no drag and drop";

    private protected override void BeginDrag(PendingDrag drag, CancellationToken cancel) => B.StartDrag(this, drag);

    private protected override void CancelNativeDrag() => B.CancelDrag();

    public override bool PresentWouldBlock(bool strict) =>
        _frame is not null && (strict || System.Diagnostics.Stopwatch.GetTimestamp() - _frameAsked > s_stallTicks);

    public override void OnPresenting()
    {
        if (IsClosed)
        {
            return;
        }

        if (!_software)
        {
            if (!_gpuPresented)
            {
                // The blank placeholder (see Present) is no longer needed once the driver brings its own buffers. Its commit may still be
                // the one on screen; the compositor has copied a shared-memory buffer by then, so destroying the handle is safe.
                _gpuPresented = true;
                _buffer?.Destroy(WlBuffer.Request.Destroy);
                _buffer = null;
            }

            // A GPU swapchain's driver commits the surface from inside its present and never says how large its buffer is in logical units, so
            // the compositor would take the pixel size as the logical size (wl_surface: without buffer scale or viewport a buffer unit is a
            // surface unit) and configure the window to it, scaling twice. The state declared here is applied by that commit.
            DeclareBufferSize(LogicalWidth, LogicalHeight);
        }

        if (_frame is not null)
        {
            return;
        }

        // The request belongs to the next commit, which the driver makes inside its present.
        var frame = Surface.Create(WlSurface.Request.Frame, WlCallback.Info, 1, [0]);
        frame.Handler = (sender, _, _) =>
        {
            sender.Release();
            if (ReferenceEquals(_frame, sender))
            {
                _frame = null;
            }
        };
        _frame = frame;
        _frameAsked = System.Diagnostics.Stopwatch.GetTimestamp();
    }

    public override void SetCursorHidden(bool hidden)
    {
        CursorHidden = hidden;
        B.ApplyPointerCursor(this);
    }

    public override bool CursorShapesSupported => true;

    private protected override void ApplyCursorShape() => B.ApplyPointerCursor(this);

    public override void SetCursorLocked(bool locked)
    {
        if (locked == CursorLocked)
        {
            return;
        }

        if (locked)
        {
            _lock = StartLock();
            if (_lock is null)
            {
                if (!B.CanLockPointer)
                {
                    return; // The compositor offers no pointer constraints; the lock is refused.
                }

                // The seat's pointer is announced asynchronously (a compositor with no pointer device yet says so with its first
                // input), so the lock is asked for once it exists; meanwhile the window counts as locked.
                _lockPending = true;
            }

            CursorLocked = true;
            _hiddenBeforeLock = CursorHidden;
            CursorHidden = true;
        }
        else
        {
            _lock?.Release();
            _lock = null;
            _lockPending = false;
            CursorLocked = false;
            CursorHidden = _hiddenBeforeLock;
        }

        B.ApplyPointerCursor(this);
    }

    private WaylandPointerLock? StartLock() => B.StartLock(Surface, (dx, dy) =>
        App.Post(new PlatformEvent { Kind = PlatformEventKind.PointerRelativeMotion, WindowId = Id, DeltaX = (float)(dx * Scale), DeltaY = (float)(dy * Scale) }));

    /// <summary>The seat gained a pointer: a lock asked for before that is made now.</summary>
    internal void PointerAppeared()
    {
        if (_lockPending && CursorLocked && (_lock = StartLock()) is not null)
        {
            _lockPending = false;
        }
    }

    private bool _lockPending;

    public override void FillSolid(uint argb)
    {
        _color = argb;
        Present();
    }

    // The picture is drawn into shared memory the compositor reads, so a window needs wl_shm. Every role takes it: a popup's first configure comes before its first commit, as for a window.
    public override bool CanPresentPixels => B.Shm is not null;

    // The compositor keeps showing the last committed buffer, so a picture is committed only when the app gives a new one (and when a
    // configure or scale change needs a commit); nothing runs on a timer.
    public override void PresentPixels(ReadOnlySpan<byte> bgra, int width, int height) => PresentCore(bgra, width, height, false, default);

    public override void PresentPixels(ReadOnlySpan<byte> bgra, int width, int height, ReadOnlySpan<PixelRect> dirty) => PresentCore(bgra, width, height, true, dirty);

    // A partial picture copies into the reused buffer only what that buffer lacks (see ShmBufferBook.PlanCopy) and tells the compositor
    // only what changed since the last commit, with wl_surface.damage_buffer in buffer pixels, which are the image's pixels whatever the scale.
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
            throw new NotSupportedException("This window cannot present CPU pixels.");
        }

        if (IsClosed)
        {
            return;
        }

        var shm = B.Shm!;
        _pixelBuffers ??= new ShmBufferBook<ShmPixelBuffer>(
            (w, h) => ShmPixelBuffer.Create(shm, w, h, b => _pixelBuffers?.Released(b), IsTransparent),
            b => b.Destroy());

        // Nothing has been shown yet at this size, or the last picture was another size: the whole picture goes.
        var whole = !partial || (_shown is null && _staged is null) || (_staged ?? _shown) is { } last && (last.Width != width || last.Height != height);
        var changed = whole ? PixelRect.Full(width, height) : PixelRect.Bounds(dirty, width, height);
        if (changed.IsEmpty)
        {
            return;
        }

        // A picture that was never committed is replaced; its buffer is simply free again. What it changed still counts for the compositor.
        _staged = null;
        var buffer = _pixelBuffers.Acquire(width, height);
        var area = _pixelBuffers.PlanCopy(buffer, changed);
        PixelBytesCopied += PixelRect.CopyArea(bgra, buffer.Pixels, width, area);
        _pendingDamage = whole ? changed : _pendingDamage.Union(changed);
        _staged = buffer;
        if (Configured)
        {
            CommitPixels();
        }
    }

    // What the compositor has not been told about yet: the union of what changed since the last buffer was attached.
    private PixelRect _pendingDamage;

    // fitToWindow: the commit answers a configure with the picture the program last gave, which may be the old size. The surface then takes
    // the configured size (the picture is stretched until the program draws again), because a compositor resizing from the left or top edge
    // places the window by the size the surface has at the first commit after the acknowledged configure (xdg_toplevel.resize); a smaller
    // surface there leaves the window short of where the pointer took it.
    private void CommitPixels(bool fitToWindow = false)
    {
        var buffer = _staged ?? _shown;
        if (buffer is null || IsClosed)
        {
            return;
        }

        // The surface is the picture's size in logical units; the pixels are never resampled by us (except as above).
        var logicalWidth = Math.Max(1, (int)Math.Round(buffer.Width / Scale));
        var logicalHeight = Math.Max(1, (int)Math.Round(buffer.Height / Scale));
        if (fitToWindow && _staged is null && _viewport is not null)
        {
            (logicalWidth, logicalHeight) = (LogicalWidth, LogicalHeight);
        }

        if (_viewport is not null)
        {
            _viewport.Send(WpViewport.Request.SetDestination, [WlObject.Arg(logicalWidth), WlObject.Arg(logicalHeight)]);
        }
        else
        {
            Surface.Send(WlSurface.Request.SetBufferScale, [WlObject.Arg(Math.Max(1, (int)Math.Round(Scale)))]);
        }

        if (_staged is { } next)
        {
            Surface.Send(WlSurface.Request.Attach, [WlObject.Arg(next.Buffer), 0, 0]);
            // The first buffer after a placeholder or another size has nothing to build on, so it is damaged whole.
            var damage = _shown is null || _shown.Width != next.Width || _shown.Height != next.Height || _pendingDamage.IsEmpty
                ? PixelRect.Full(next.Width, next.Height)
                : _pendingDamage.Clip(next.Width, next.Height);
            if (Surface.Version >= 4)
            {
                Surface.Send(WlSurface.Request.DamageBuffer, [WlObject.Arg(damage.X), WlObject.Arg(damage.Y), WlObject.Arg(damage.Width), WlObject.Arg(damage.Height)]);
            }
            else
            {
                // wl_surface.damage takes surface units: map the buffer rectangle outwards onto the logical size.
                var x1 = (int)((long)damage.X * logicalWidth / next.Width);
                var y1 = (int)((long)damage.Y * logicalHeight / next.Height);
                var x2 = (int)(((long)damage.Right * logicalWidth + next.Width - 1) / next.Width);
                var y2 = (int)(((long)damage.Bottom * logicalHeight + next.Height - 1) / next.Height);
                Surface.Send(WlSurface.Request.Damage, [WlObject.Arg(x1), WlObject.Arg(y1), WlObject.Arg(x2 - x1), WlObject.Arg(y2 - y1)]);
            }

            _pendingDamage = default;
            _pixelBuffers!.Attached(next);
            _shown = next;
            _staged = null;
        }

        Surface.Send(WlSurface.Request.Commit);
    }

    // The surface is logicalWidth x logicalHeight units whatever the buffer holds: a viewport destination where the compositor has wp_viewporter
    // (fractional scales too), otherwise the whole-number buffer scale.
    private void DeclareBufferSize(int logicalWidth, int logicalHeight)
    {
        if (_viewport is not null)
        {
            _viewport.Send(WpViewport.Request.SetDestination, [WlObject.Arg(logicalWidth), WlObject.Arg(logicalHeight)]);
        }
        else
        {
            Surface.Send(WlSurface.Request.SetBufferScale, [WlObject.Arg(Math.Max(1, (int)Math.Round(Scale)))]);
        }
    }

    /// <summary>
    /// Attaches a buffer of the current size when the window has a CPU surface. A window with neither a CPU surface nor a GPU swapchain
    /// yet gets a blank buffer in its background colour, because xdg-shell maps a toplevel only once its surface has committed a buffer;
    /// without one the window would never appear. Once a swapchain presents, it provides the content.
    /// </summary>
    public void Present()
    {
        if (_shown is not null || _staged is not null)
        {
            if (Configured)
            {
                CommitPixels(fitToWindow: true);
            }

            return;
        }

        if (_gpuPresented || B.Shm is not { } shm || IsClosed || !Configured)
        {
            return;
        }

        DeclareBufferSize(LogicalWidth, LogicalHeight);

        int w = Width, h = Height, stride = Width * 4;
        var size = checked(stride * h);
        int fd;
        fixed (byte* n = "oneplatform-shm\0"u8)
        {
            fd = Libc.CreateSharedMemory(n, size);
        }

        if (fd < 0)
        {
            throw new PlatformException("Could not allocate shared memory for the window surface.");
        }

        var map = Libc.Mmap(null, (nuint)size, Libc.PROT_READ | Libc.PROT_WRITE, Libc.MAP_SHARED, fd, 0);
        if (map == (void*)-1)
        {
            _ = Libc.Close(fd);
            throw new PlatformException("Could not map shared memory for the window surface.");
        }

        try
        {
            var pixels = new Span<uint>(map, size / 4);
            pixels.Fill(_color);
            if (Painter is { } paint)
            {
                var scratch = new uint[size / 4];
                Array.Fill(scratch, _color);
                paint(scratch, w, h);
                scratch.CopyTo(pixels);
            }
        }
        catch
        {
            // The painter is a caller's code: the memory file goes with the frame it failed to paint.
            _ = Libc.Close(fd);
            throw;
        }
        finally
        {
            _ = Libc.Munmap(map, (nuint)size);
        }

        var pool = shm.Create(WlShm.Request.CreatePool, WlShmPool.Info, shm.Version, [0, (ulong)fd, (ulong)size]);
        var buffer = pool.Create(
            WlShmPool.Request.CreateBuffer, WlBuffer.Info, pool.Version, [0, 0, WlObject.Arg(w), WlObject.Arg(h), WlObject.Arg(stride), Argb8888]);
        pool.Destroy(WlShmPool.Request.Destroy);
        _ = Libc.Close(fd);

        Surface.Send(WlSurface.Request.Attach, [WlObject.Arg(buffer), 0, 0]);
        Surface.Send(
            Surface.Version >= 4 ? WlSurface.Request.DamageBuffer : WlSurface.Request.Damage,
            [0, 0, WlObject.Arg(w), WlObject.Arg(h)]);
        Surface.Send(WlSurface.Request.Commit);
        _buffer?.Destroy(WlBuffer.Request.Destroy);
        _buffer = buffer;
    }

    /// <summary>Releases what the base owns, after the subclass destroyed its role objects.</summary>
    private protected void DestroySurface()
    {
        _appMenu?.Destroy(OrgKdeKwinAppmenu.Request.Release);
        _appMenu = null;
        _frame?.Release();
        _frame = null;
        _lock?.Release();
        _lock = null;
        _fractionalScale?.Destroy(WpFractionalScaleV1.Request.Destroy);
        _viewport?.Destroy(WpViewport.Request.Destroy);
        _buffer?.Destroy(WlBuffer.Request.Destroy);
        _pixelBuffers?.Clear();
        _pixelBuffers = null;
        _staged = null;
        _shown = null;
    }

    /// <summary>Destroys the wl_surface itself and forgets the window; the last step of destroying a window.</summary>
    private protected void DestroySurfaceObject()
    {
        Surface.Destroy(WlSurface.Request.Destroy);
        B.Forget(this);
        _ = WlClient.DisplayFlush(B.DisplayHandle);
    }

    private protected override void ActivateCore(string? activationToken) => B.Activate(this, activationToken);

    /// <summary>Asks the compositor for a token that lets a program this one starts take the focus (xdg-activation-v1); <paramref name="done"/> runs from the event loop.</summary>
    internal void RequestActivationToken(Action<string?> done) => B.RequestToken(this, done);

    private WlObject? _appMenu;

    // org_kde_kwin_appmenu: one object per surface, created on the first address and released when the address is taken back.
    public override bool CanSetAppMenuAddress => B.AppMenuManager is not null && Role is WindowRole.Toplevel or WindowRole.Dialog;

    private protected override void AppMenuCore(string? serviceName, string? objectPath)
    {
        if (serviceName is null || objectPath is null)
        {
            _appMenu?.Destroy(OrgKdeKwinAppmenu.Request.Release);
            _appMenu = null;
        }
        else
        {
            var manager = B.AppMenuManager!;
            _appMenu ??= manager.Create(OrgKdeKwinAppmenuManager.Request.Create, OrgKdeKwinAppmenu.Info, manager.Version, [0, WlObject.Arg(Surface)]);
            var service = Encoding.UTF8.GetBytes(serviceName + "\0");
            var path = Encoding.UTF8.GetBytes(objectPath + "\0");
            fixed (byte* s = service)
            fixed (byte* o = path)
            {
                _appMenu.Send(OrgKdeKwinAppmenu.Request.SetAddress, [(ulong)s, (ulong)o]);
            }
        }

        _ = WlClient.DisplayFlush(B.DisplayHandle);
    }

    private protected static void SendString(WlObject target, int opcode, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text + "\0");
        fixed (byte* p = bytes)
        {
            target.Send(opcode, [(ulong)p]);
        }
    }

    private void OnSurface(WlObject sender, int opcode, WlArgs a)
    {
        // Without fractional scale the compositor's whole-number preference decides the scale.
        if (opcode == WlSurface.Event.PreferredBufferScale && !_scaleFromFractional)
        {
            _hasPreferredScale = true;
            ApplyScaleAndResize(a.Int(0));
        }
        else if (opcode == WlSurface.Event.Enter)
        {
            _entered.Add(a.Object(0));
            OutputScaleChanged();
        }
        else if (opcode == WlSurface.Event.Leave)
        {
            _entered.Remove(a.Object(0));
            OutputScaleChanged();
        }
    }

    // wl_surface.enter and wl_output.scale: the largest scale among the outputs the window is on. A compositor that sends
    // preferred_buffer_scale (wl_surface version 6) or fractional scale has already said better, so this only fills the gap.
    internal void OutputScaleChanged()
    {
        if (_scaleFromFractional || _hasPreferredScale || _entered.Count == 0)
        {
            return;
        }

        var scale = 1;
        foreach (var output in _entered)
        {
            scale = Math.Max(scale, B.OutputScale(output));
        }

        ApplyScaleAndResize(scale);
    }

    private void OnFractionalScale(WlObject sender, int opcode, WlArgs a)
    {
        if (opcode == WpFractionalScaleV1.Event.PreferredScale)
        {
            // The scale arrives in 120ths.
            ApplyScaleAndResize(a.Uint(0) / 120f);
        }
    }

    private void ApplyScaleAndResize(float scale)
    {
        if (scale <= 0f || scale == Scale)
        {
            return;
        }

        ApplyScale(scale);
        if (_initialPixels is { } pixels)
        {
            // The size the program asked for is in pixels, as on the other systems; the compositor has not chosen a size, so the window
            // keeps that many pixels and the logical size follows the scale.
            LogicalWidth = Math.Max(1, (int)Math.Round(pixels.Width / scale));
            LogicalHeight = Math.Max(1, (int)Math.Round(pixels.Height / scale));
            ApplySize(pixels.Width, pixels.Height);
        }
        else
        {
            ApplySize(Math.Max(1, (int)Math.Round(LogicalWidth * scale)), Math.Max(1, (int)Math.Round(LogicalHeight * scale)));
        }

        OnScaleApplied();
        Present();
    }

    // The pixel size a toplevel was created with, until the compositor or the program sets another (the scale is known only after the
    // first commit, so the logical size is settled then).
    private (int Width, int Height)? _initialPixels;

    private protected void KeepInitialSizeInPixels() => _initialPixels = (Width, Height);

    private protected void DropInitialPixelSize() => _initialPixels = null;

    /// <summary>Sets the logical size and the matching pixel size, announcing it when it changed.</summary>
    private protected void SetLogicalSize(int width, int height)
    {
        _initialPixels = null;
        LogicalWidth = Math.Max(1, width);
        LogicalHeight = Math.Max(1, height);
        ApplySize(Math.Max(1, (int)Math.Round(LogicalWidth * Scale)), Math.Max(1, (int)Math.Round(LogicalHeight * Scale)));
    }
}
