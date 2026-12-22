namespace OnePlatform;

/// <summary>A backend with no operating-system windows: windows are in-memory records, and events come only from injection.</summary>
internal sealed class HeadlessBackend : PlatformBackend
{
    public override string? TransparencyUnavailable() => null;

    public HeadlessBackend(PlatformApp app)
        : base(app)
    {
    }

    public override PlatformBackendKind Kind => PlatformBackendKind.Headless;

    /// <summary>Whether headless windows act as if the system had popup and text menus; set by <c>ONEPLATFORM_HEADLESS_MENUS=1</c>, and by tests.</summary>
    internal static bool SimulatedMenus { get; set; } = Environment.GetEnvironmentVariable("ONEPLATFORM_HEADLESS_MENUS") == "1";

    public override Window CreateWindow(WindowOptions options, int id) => new HeadlessWindow(App, id, options);

    public override Window CreatePopup(Window parent, PopupOptions options, int id) => new HeadlessWindow(App, id, parent, options);

    // Headless has no operating system to wait on, so a timed pump sleeps on a semaphore that Wake releases. It sleeps only while
    // nothing is queued, so tests that inject input and then pump with a timeout never wait.
    private readonly SemaphoreSlim _wake = new(0, 1);

    public override void Pump(int timeoutMilliseconds)
    {
        // AVSpeechSynthesizer reports on the main run loop, which nothing else serves here; while an utterance is speaking or queued the wait is
        // spent running that loop, in short slices so a wake or a queued event is still noticed at once.
        if (OperatingSystem.IsMacOS() && Speech.AppleSpeechBackend.NeedsRunLoop)
        {
            var end = Environment.TickCount64 + Math.Max(0, timeoutMilliseconds);
            do
            {
                Speech.AppleSpeechBackend.RunMainLoop(0.01);
            }
            while (Environment.TickCount64 < end && !App.HasQueuedEvents && !_wake.Wait(0) && Speech.AppleSpeechBackend.NeedsRunLoop);
            return;
        }

        if (timeoutMilliseconds > 0 && !App.HasQueuedEvents)
        {
            _wake.Wait(timeoutMilliseconds);
        }
        else
        {
            _wake.Wait(0);
        }
    }

    public override void Wake()
    {
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already woken: wakes coalesce.
        }
    }

    // A private clipboard, so copy and paste work in headless runs and tests. Each selection holds its formats by media type.
    private readonly Dictionary<string, byte[]>[] _clipboard = [new(StringComparer.OrdinalIgnoreCase), new(StringComparer.OrdinalIgnoreCase)];

    public override bool ClipboardAvailable => true;

    public override bool ClipboardSupports(ClipboardSelection selection) => true;

    public override string? ClipboardGet(ClipboardSelection selection) =>
        _clipboard[(int)selection].TryGetValue(ClipboardFormats.Text, out var text) ? System.Text.Encoding.UTF8.GetString(text) : null;

    public override bool ClipboardSet(ClipboardSelection selection, string text) =>
        ClipboardSetFormats(selection, [new ClipboardFormat(ClipboardFormats.Text, System.Text.Encoding.UTF8.GetBytes(text))]);

    internal override PowerProvider CreatePower(PlatformApp app) => new HeadlessPower(app);

    public override byte[]? ClipboardGetData(ClipboardSelection selection, string mime) =>
        _clipboard[(int)selection].TryGetValue(mime, out var data) ? data : null;

    public override bool ClipboardSetFormats(ClipboardSelection selection, IReadOnlyList<ClipboardFormat> formats)
    {
        var board = _clipboard[(int)selection];
        board.Clear();
        foreach (var f in formats)
        {
            board[f.Mime] = f.Data;
        }

        return true;
    }

    private sealed class HeadlessWindow : Window
    {
        // A headless window shows nothing, so it accepts the status and the test reads it back from the window's properties.
        public override bool CanShowTaskbarStatus => true;

        private protected override void ApplyTaskbarStatus(TaskbarStatus status)
        {
        }

        public HeadlessWindow(PlatformApp app, int id, WindowOptions options)
            : base(app, id)
        {
            Width = options.Width;
            Height = options.Height;
            Title = options.Title;
            IsFullscreen = options.Fullscreen;
            IsMaximized = options.Placement?.State == WindowState.Maximized;
            IsFocused = true;
            var at = options.Placement is { HasPosition: true } p ? p : default;
            InitNormalRect(at.X, at.Y, options.Width, options.Height);
            Parent = options.Parent;
            Role = options.Overlay is not null ? WindowRole.Overlay : options.Parent is not null ? WindowRole.Dialog : WindowRole.Toplevel;
            Decoration = options.Decorations == DecorationPreference.None || Role == WindowRole.Overlay ? DecorationKind.None : DecorationKind.ServerSide;
            ClickThrough = options.Overlay?.ClickThrough ?? false;
            IsTransparent = options.Transparent;
        }

        // A popup has a size and a place in its parent, and no frame; with no screen to constrain it the placement is the plain anchor-and-gravity one.
        public HeadlessWindow(PlatformApp app, int id, Window parent, PopupOptions o)
            : base(app, id)
        {
            Width = o.Width;
            Height = o.Height;
            Parent = parent;
            Role = WindowRole.Popup;
            IsFocused = true;
            var placed = PopupPlacement.Place((o.AnchorX, o.AnchorY, o.AnchorWidth, o.AnchorHeight), o.Anchor, o.Gravity, o.OffsetX, o.OffsetY, o.Width, o.Height, PopupAdjustments.None, null);
            PositionInParent = (placed.X, placed.Y);
            InitNormalRect(0, 0, o.Width, o.Height);
        }

        // A headless window pretends to be placeable so scenarios and tests can exercise saved placements; there is no screen to fill,
        // so maximizing changes the state only.
        public override GestureSupport TouchpadGestures => GestureSupport.Pinch | GestureSupport.Swipe | GestureSupport.Hold | GestureSupport.SmartMagnify;

        // Headless windows record the fields (Window.AutofillFields) and take fills from InputInjector.Autofill, as a test double of Android's service.
        public override AutofillCapabilities Autofill { get; } = new(AutofillSupport.Hints | AutofillSupport.Fill | AutofillSupport.Save, AutofillCapabilities.MaskOf(_ => true), "");

        public override bool CanPlace => true;

        public override bool CanHide => true;

        // Headless windows take injected drags and record the drags the app starts, for tests (Window.TestHooks).
        public override bool IsDragTargetSupported => true;

        public override bool IsDragSourceSupported => true;

        private protected override void BeginDrag(PendingDrag drag, CancellationToken cancel)
        {
            // Nothing to show: the drag stays pending until a test completes it.
        }

        // With ONEPLATFORM_HEADLESS_MENUS=1 a headless window behaves as if the system had a popup menu and a floating text menu, which stay open
        // until a test picks from them through Window.TestHooks. Without it they are unavailable, as on a window system with no menu service.
        public override bool IsContextMenuSupported => SimulatedMenus;

        public override bool IsTextEditMenuSupported => SimulatedMenus;

        private protected override void ShowContextMenuCore(IReadOnlyList<NativeMenuItem> items, float x, float y)
        {
        }

        public override void Maximize()
        {
            IsFullscreen = false;
            IsMaximized = true;
        }

        public override void Restore()
        {
            IsFullscreen = false;
            IsMaximized = false;
        }

        public override void MoveTo(int x, int y) => SetPosition(x, y);

        private protected override void PlaceNormal(WindowPlacement placement)
        {
            ApplySize(placement.Width, placement.Height);
            if (placement.HasPosition)
            {
                SetPosition(placement.X, placement.Y);
            }
        }

        public override NativeWindowHandle NativeHandle => default;

        public override void SetTitle(string title) => Title = title;

        public override void RequestSize(int width, int height) => ApplySize(width, height);

        public override void SetFullscreen(bool fullscreen)
        {
            IsFullscreen = fullscreen;
            if (fullscreen)
            {
                IsMaximized = false;
            }
        }

        public override void Minimize() => IsMinimized = true;

        public override bool CanKeepAbove => true;

        public override bool CanSetAppMenuAddress => Role is WindowRole.Toplevel or WindowRole.Dialog;

        private protected override void KeepAboveCore(bool keepAbove) => SetKeepAboveState(keepAbove);

        private protected override void ActivateCore(string? activationToken)
        {
            IsMinimized = false;
            ApplyFocus(true);
        }

        public override void SetCursorHidden(bool hidden) => CursorHidden = hidden;

        public override void SetCursorLocked(bool locked)
        {
            CursorLocked = locked;
            if (locked)
            {
                CursorHidden = true;
            }
        }

        private protected override void DestroyNative()
        {
        }
    }
}
