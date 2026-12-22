using System.Linq;
namespace OnePlatform;

/// <summary>
/// The entry point of the platform layer: owns the connection to the windowing system, the windows, the gamepads and the single
/// event queue. Use it from one thread (normally the one that runs the app loop).
/// </summary>
public sealed partial class PlatformApp : IDisposable
{
    private const int MaxQueuedEvents = 16384;

    private readonly Queue<PlatformEvent> _queue = new();
    private readonly List<Window> _windows = [];
    private readonly PlatformBackend _backend;
    private int _nextWindowId = 1;
    private int _primaryTouch = -1;
    private AppearanceTracker? _appearance;

    private PlatformApp(PlatformOptions options, Func<PlatformApp, PlatformBackend> backendFactory)
    {
        Options = options;
        Input = new InputState();
        Injector = new InputInjector(this);
        _backend = backendFactory(this);
        Clipboard = new PlatformClipboard(_backend);
        Gamepads = new GamepadManager(this, options.EnableGamepadDevices);
        if (options.UrlSchemes.Count > 0)
        {
            foreach (var link in Shell.UrlSchemes.FromArguments(Environment.GetCommandLineArgs().Skip(1), [.. options.UrlSchemes]))
            {
                PostUrl(link);
            }
        }

        if (options.OpenDocuments)
        {
            foreach (var document in Shell.Documents.FromArguments(Environment.GetCommandLineArgs().Skip(1)))
            {
                PostDocument(document);
            }
        }

        StartSessionWatch();
    }

    /// <summary>The longest link <see cref="PostUrl"/> takes, in UTF-16 units. Longer ones are dropped.</summary>
    public const int MaxUrlLength = 8192;

    private readonly System.Collections.Concurrent.ConcurrentQueue<PlatformEvent> _external = new();
    private IDisposable? _sessionWatch;
    private PlatformPower? _power;

    /// <summary>
    /// Queues a <see cref="PlatformEventKind.UrlOpened"/> event for a link, from any thread. This is how a link that came by a path the library
    /// does not watch itself reaches the app: pass the links of a hand-over (<see cref="PostActivation"/>) or of a custom transport.
    /// </summary>
    /// <param name="url">An absolute link such as <c>myapp:open?id=1</c>.</param>
    /// <returns>False when the text was dropped: empty, over <see cref="MaxUrlLength"/>, holding a control character, or without a scheme.</returns>
    public bool PostUrl(string url)
    {
        if (url is null || url.Length is 0 or > MaxUrlLength || url.Any(char.IsControl) || url.IndexOf(':') < 1 || !char.IsAsciiLetter(url[0]))
        {
            return false;
        }

        PostFromAnyThread(new PlatformEvent { Kind = PlatformEventKind.UrlOpened, Text = url });
        return true;
    }

    /// <summary>
    /// Queues a <see cref="PlatformEventKind.UrlOpened"/> event for each link a later launch handed to this running copy: its
    /// <see cref="Shell.ActivationRequest.Uris"/> and any argument that starts with one of <see cref="PlatformOptions.UrlSchemes"/>. Call it from the
    /// callback given to <see cref="Shell.SingleInstance"/> or <see cref="Shell.LocalSingleInstance"/>; any thread.
    /// </summary>
    /// <param name="request">The hand-over.</param>
    /// <returns>How many links were queued.</returns>
    public int PostActivation(Shell.ActivationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var schemes = Options.UrlSchemes.ToArray();
        var count = 0;
        var uris = request.Uris;
        if (Options.OpenDocuments)
        {
            // Files the second launch was asked to open are documents, not links.
            foreach (var d in Shell.Documents.FromArguments(request.Uris.Concat(request.Arguments)))
            {
                PostDocument(d);
                count++;
            }

            uris = [.. request.Uris.Where(u => !u.StartsWith("file:", StringComparison.OrdinalIgnoreCase))];
        }

        var links = uris.Concat(Shell.UrlSchemes.FromArguments(request.Arguments, schemes)).Distinct(StringComparer.Ordinal);
        var n = count;
        foreach (var l in links)
        {
            if (Shell.UrlSchemes.IsLink(l, schemes) || uris.Contains(l))
            {
                n += PostUrl(l) ? 1 : 0;
            }
        }

        return n;
    }

    /// <summary>
    /// Queues a <see cref="PlatformEventKind.DocumentOpened"/> event for a document, from any thread. The system's own delivery (an Apple Event, an
    /// intent, <c>openURL</c>) calls this itself; use it for a path of your own, such as a custom hand-over.
    /// </summary>
    /// <param name="document">The document; the event's reader disposes it.</param>
    /// <exception cref="ArgumentNullException"><paramref name="document"/> is null.</exception>
    public void PostDocument(Shell.OpenedDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        PostFromAnyThread(new PlatformEvent { Kind = PlatformEventKind.DocumentOpened, Document = document });
    }

    /// <summary>Queues a <see cref="PlatformEventKind.DocumentOpened"/> event for a file named by a path or a <c>file:</c> URI.</summary>
    /// <param name="pathOrUri">An existing file's path or <c>file:</c> URI.</param>
    /// <returns>False when the text was dropped: not a file that exists, over <see cref="MaxUrlLength"/>, or holding a control character.</returns>
    public bool PostDocument(string pathOrUri)
    {
        if (Shell.OpenedDocument.FromLocation(pathOrUri, mustExist: true) is not { } d)
        {
            return false;
        }

        PostDocument(d);
        return true;
    }

    // Events from threads other than the one that pumps (a D-Bus callback, the logind watcher) wait here until PumpEvents moves them.
    internal void PostFromAnyThread(in PlatformEvent e)
    {
        _external.Enqueue(e);
        Wake();
    }

    private void StartSessionWatch()
    {
        if (_backend.Kind is PlatformBackendKind.Wayland or PlatformBackendKind.X11)
        {
            _sessionWatch = Shell.LogindWatcher.Start(this);
        }
    }

    /// <summary>The options this application was created with.</summary>
    public PlatformOptions Options { get; }

    internal PlatformBackend NativeBackend => _backend;

    /// <summary>Which backend was chosen.</summary>
    public PlatformBackendKind Backend => _backend.Kind;

    /// <summary>What is currently held.</summary>
    public InputState Input { get; }

    /// <summary>Synthetic input. Events it makes are queued exactly like real ones.</summary>
    public InputInjector Injector { get; }

    /// <summary>Text on the system clipboard.</summary>
    public PlatformClipboard Clipboard { get; }

    /// <summary>
    /// Sleep and wake, screen lock, user idle, mains or battery, and a hold that keeps the machine awake. The first read starts watching the
    /// system; <see cref="PlatformEventKind.Power"/> events follow. See <see cref="PlatformPower.Capabilities"/> for what this system reports.
    /// </summary>
    /// <exception cref="PlatformException">Thrown from the first read when the system's power service could not be set up at all (rare; a missing service only clears capabilities).</exception>
    public PlatformPower Power => _power ??= new PlatformPower(this, _backend.CreatePower(this));

    /// <summary>Gamepad devices and rumble.</summary>
    public GamepadManager Gamepads { get; }

    /// <summary>The open windows.</summary>
    public IReadOnlyList<Window> Windows => _windows;

    /// <summary>True once a quit was requested.</summary>
    public bool QuitRequested { get; private set; }

    /// <summary>How many events were dropped because the queue was full (the app stopped polling).</summary>
    public int DroppedEvents { get; private set; }

    /// <summary>
    /// Connects to the windowing system. When <see cref="PlatformOptions.Backend"/> is <see cref="PlatformBackendKind.Auto"/>, the
    /// <c>ONEPLATFORM_BACKEND</c> environment variable can name the backend instead (a <see cref="PlatformBackendKind"/> name, any case;
    /// <c>headless</c> keeps a program off the desktop). A backend named in the options always wins over the variable.
    /// </summary>
    /// <exception cref="PlatformException">The requested backend is not available here, or <c>ONEPLATFORM_BACKEND</c> names no backend.</exception>
    public static PlatformApp Create(PlatformOptions? options = null)
    {
        options ??= new PlatformOptions();
        var kind = options.Backend;
        if (kind == PlatformBackendKind.Auto)
        {
            kind = PlatformBackendFactory.FromEnvironment(Environment.GetEnvironmentVariable("ONEPLATFORM_BACKEND"));
        }

        if (kind == PlatformBackendKind.Auto)
        {
            kind = PlatformBackendFactory.Detect(options.DisplayName);
        }

        return new PlatformApp(options, app => PlatformBackendFactory.Open(kind, app));
    }

    /// <summary>Creates a window.</summary>
    /// <exception cref="PlatformException">The window system refused.</exception>
    /// <exception cref="ObjectDisposedException">The app is disposed.</exception>
    public Window CreateWindow(WindowOptions? options = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        options ??= new WindowOptions();
        if (options.Width <= 0 || options.Height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Window size must be positive.");
        }

        if (options.Placement is { } saved)
        {
            // A saved placement wins over Width, Height and Fullscreen, after it has been moved onto a screen that exists now.
            var placement = saved.ClampTo(GetWorkAreas());
            options = options with { Width = placement.Width, Height = placement.Height, Fullscreen = placement.State == WindowState.Fullscreen, Placement = placement };
        }

        if (options.Parent is { } parent && (parent.App != this || parent.IsClosed))
        {
            throw new ArgumentException("The parent window belongs to another application or is closed.", nameof(options));
        }

        if (options.SizeInLogicalUnits)
        {
            options = ToPixels(options);
        }

        if (options.Transparent && _backend.TransparencyUnavailable() is { } why)
        {
            throw new PlatformException("A transparent window is not available: " + why + ".");
        }

        var window = _backend.CreateWindow(options, _nextWindowId++);
        window.AppId = options.AppId;
        _windows.Add(window);
        return window;
    }

    /// <summary>
    /// Creates a popup (menu, drop-down, tooltip) attached to a rectangle of a parent window. The window system places it by
    /// <paramref name="options"/>; <see cref="Window.PositionInParent"/> says where it ended up. A popup with a grab is dismissed by the
    /// system (a <see cref="PlatformEventKind.PopupDismissed"/> event, and the popup is closed). Call from the UI thread.
    /// </summary>
    /// <param name="parent">The window, overlay or popup it belongs to.</param>
    /// <param name="options">Size, anchoring and grab.</param>
    /// <returns>The popup window; close it with <see cref="Window.Close"/> when the menu is done.</returns>
    /// <exception cref="PlatformException">The window system refused, or this backend has no popups.</exception>
    /// <exception cref="ObjectDisposedException">The app is disposed.</exception>
    public Window CreatePopup(Window parent, PopupOptions? options = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(parent);
        options ??= new PopupOptions();
        if (options.Width <= 0 || options.Height <= 0 || options.AnchorWidth <= 0 || options.AnchorHeight <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Popup and anchor sizes must be positive.");
        }

        if (parent.App != this || parent.IsClosed)
        {
            throw new ArgumentException("The parent window belongs to another application or is closed.", nameof(parent));
        }

        var window = _backend.CreatePopup(parent, options, _nextWindowId++);
        _windows.Add(window);
        return window;
    }

    // A saved placement is in pixels. Otherwise the backend names the factor to the pixels the system works in, or (Wayland, where the scale
    // arrives after the window is shown) keeps the flag and the window follows the scale itself.
    private WindowOptions ToPixels(WindowOptions o)
    {
        if (o.Placement is not null)
        {
            return o with { SizeInLogicalUnits = false };
        }

        if (_backend.LogicalSizeScale(o) is not { } f)
        {
            return o;
        }

        int Px(int v) => v <= 0 ? v : (int)Math.Clamp(Math.Round(v * (double)f), 1, short.MaxValue * 4);
        return o with
        {
            Width = Px(o.Width), Height = Px(o.Height), MinWidth = Px(o.MinWidth), MinHeight = Px(o.MinHeight), MaxWidth = Px(o.MaxWidth), MaxHeight = Px(o.MaxHeight),
            SizeInLogicalUnits = false,
        };
    }

    /// <summary>
    /// The usable rectangle (screen minus taskbars and docks) of each connected screen in virtual-screen pixels, the primary screen first.
    /// Empty where a program cannot know (Wayland, phones, browsers, headless). <see cref="WindowPlacement.ClampTo"/> takes this list.
    /// </summary>
    /// <returns>One rectangle per screen.</returns>
    public IReadOnlyList<ScreenRect> GetWorkAreas() => _backend.WorkAreas();

    /// <summary>
    /// The connected screens with their position and size, scale and, where the system says, work area. Wayland fills it from
    /// <c>wl_output</c> and xdg-output (the first output reported primary; no work area, the protocols have none), X11 from RandR monitors
    /// (the work area is the desktop's <c>_NET_WORKAREA</c> cut to each monitor), Windows from <c>EnumDisplayMonitors</c> (pixels, with the
    /// monitor's DPI as scale) and macOS from <c>NSScreen</c> (points). Headless and the mobile backends return an empty list; a program
    /// uses <see cref="GetWorkAreas"/> and the screen-capture display list there. The primary screen is first. A change in the set or
    /// geometry queues <see cref="PlatformEventKind.DisplaysChanged"/> from <see cref="PumpEvents"/>. Use it from the thread that pumps events.
    /// </summary>
    /// <returns>One entry per screen, empty where the backend does not know.</returns>
    public IReadOnlyList<PlatformDisplay> GetDisplays() => _backend.Displays();

    /// <summary>
    /// Reads everything the operating system and the gamepads have to say and queues it. Call it once per frame.
    /// </summary>
    /// <param name="timeoutMilliseconds">0 returns at once; a positive value waits up to that long for the first event or a call to <see cref="Wake"/>.</param>
    public void PumpEvents(int timeoutMilliseconds = 0)
    {
        _backend.Pump(timeoutMilliseconds);
        DrainOutside();
    }

    /// <summary>
    /// Runs while the system holds the program in a loop of its own: dragging a window by its title bar or edge, or an open system menu on
    /// Windows. The system does not return to the program's loop until the user lets go, so without this nothing would run for the whole
    /// time: no timers, no drawing, no answers to a test harness. Called on the UI thread about every 15 ms, and after each size change
    /// while an edge is dragged. Run one turn of the program's loop in it: take the queued events and draw what changed. Do not call
    /// <see cref="PumpEvents"/> from it. Not called on other systems, where the loop never stops. An exception it throws surfaces from
    /// <see cref="PumpEvents"/> as a <see cref="PlatformException"/>.
    /// </summary>
    public Action? ModalLoopTick { get; set; }

    // Called by a backend from inside a system modal loop (see ModalLoopTick); the events the loop's messages queued are already in the queue.
    internal void RunModalTick()
    {
        DrainOutside();
        ModalLoopTick?.Invoke();
    }

    private void DrainOutside()
    {
        while (_external.TryDequeue(out var outside))
        {
            Post(outside);
        }

        Gamepads.Poll();
        if (_appearance?.Drain() == true)
        {
            Post(new PlatformEvent { Kind = PlatformEventKind.AppearanceChanged });
        }
    }

    /// <summary>
    /// How the user set up the system: color scheme, reduced motion and transparency, contrast, forced colors, accent color, text size and
    /// pointing devices. The first read starts watching the system, after which a change queues <see cref="PlatformEventKind.AppearanceChanged"/>
    /// from <see cref="PumpEvents"/> and this property holds the new snapshot. Use it from the thread that pumps events. A system that cannot
    /// say (see <see cref="AppearanceAvailability"/>) gives <see cref="SystemAppearance.Default"/>; the headless backend never reads the
    /// machine it runs on, so tests see the defaults until <see cref="OverrideAppearance"/> sets something.
    /// </summary>
    /// <exception cref="PlatformException">Reading the system's settings failed in a way that is not a missing service.</exception>
    public SystemAppearance Appearance => AppearanceTracker.Current;

    /// <summary>Where <see cref="Appearance"/> comes from here and whether it follows the system; when it does not, the reason is in words that name the fix.</summary>
    public AppearanceAvailability AppearanceSource => AppearanceTracker.Availability;

    /// <summary>
    /// Replaces what the system says with <paramref name="appearance"/> until called again with null, which returns to the system's values.
    /// For tests and tools that want to see an app in dark mode, with reduced motion or on a touch screen without changing the machine's
    /// settings. A change queues <see cref="PlatformEventKind.AppearanceChanged"/> like a real one. Use it from the thread that pumps events.
    /// </summary>
    /// <param name="appearance">The values to report, or null to follow the system again.</param>
    public void OverrideAppearance(SystemAppearance? appearance)
    {
        if (AppearanceTracker.SetOverride(appearance))
        {
            Post(new PlatformEvent { Kind = PlatformEventKind.AppearanceChanged });
        }
    }

    // Tests give a stand-in source before the first read.
    internal void UseAppearanceSource(IAppearanceSource source)
    {
        _appearance?.Dispose();
        _appearance = new AppearanceTracker(source, Wake);
    }

    // Started on first use so an app that never looks pays for no connection to the desktop's settings service.
    private AppearanceTracker AppearanceTracker => _appearance ??= new AppearanceTracker(
        _backend.CreateAppearanceSource() ?? new FixedAppearanceSource(),
        Wake);

    /// <summary>
    /// Makes the blocking wait in <see cref="PumpEvents"/> return promptly, so work that arrived on another thread (a request from a
    /// control listener, a D-Bus callback, a timer, a task continuation) runs without polling. Safe to call from any thread, any number of
    /// times, also while the application is being disposed. If no wait is in progress, the next call that would block returns at once instead.
    /// Wakes that arrive before the loop looks coalesce into one early return. A woken <see cref="PumpEvents"/> queues no event: check your
    /// own work queue after every return. Does nothing in the browser, whose loop is the page's own, and on iOS, whose loop the system drives.
    /// </summary>
    public void Wake() => _backend.Wake();

    /// <summary>Takes the next queued event, oldest first.</summary>
    /// <param name="platformEvent">The event when one was waiting.</param>
    /// <returns>False when the queue is empty.</returns>
    public bool TryGetEvent(out PlatformEvent platformEvent) => _queue.TryDequeue(out platformEvent);

    /// <summary>
    /// Runs a command that only one backend understands, for tests and tools: on iOS <c>describe</c>, <c>orientation</c>,
    /// <c>text_insert</c>, <c>text_mark</c>, <c>text_unmark</c>, <c>text_delete</c> and <c>edit_menu</c> (state of the floating text menu, or choose one of its actions) (see docs/interfaces/ios.md). Returns the backend's answer.
    /// </summary>
    /// <exception cref="PlatformException">The backend has no such command.</exception>
    public string NativeCommand(string action, string? argument = null) => _backend.NativeCommand(action, argument);

    /// <summary>
    /// Opens a web address in the system's browser (Android: an <c>ACTION_VIEW</c> intent; iOS: <c>UIApplication.open</c>; Linux: the XDG
    /// Desktop Portal's OpenURI; Windows: <c>ShellExecute</c>; macOS: <c>NSWorkspace</c>). Call it on the app's thread, for example from a
    /// click handler.
    /// </summary>
    /// <param name="url">An absolute <c>http</c> or <c>https</c> address (or <c>mailto</c> and <c>tel</c>).</param>
    /// <exception cref="ArgumentException"><paramref name="url"/> is not an absolute address with one of those schemes.</exception>
    /// <exception cref="MobileCapabilityException">This backend has no system browser to hand the address to (headless, browser), or the phone refused.</exception>
    /// <exception cref="Shell.ShellUnavailableException">On a desktop, the portal, handler or application that opens addresses is missing.</exception>
    public void OpenUrl(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https" or "mailto" or "tel"))
        {
            throw new ArgumentException("The address must be an absolute http, https, mailto or tel URL.", nameof(url));
        }

        _backend.OpenUrl(uri.AbsoluteUri);
    }

    /// <summary>Shows the system's share sheet for some text (Android: <c>ACTION_SEND</c> through the chooser; iOS: the activity sheet). Desktops have no share sheet and throw.</summary>
    /// <param name="request">What to share.</param>
    /// <exception cref="ArgumentException">The text is empty.</exception>
    /// <exception cref="MobileCapabilityException">This backend has no share sheet.</exception>
    public void Share(ShareRequest request)
    {
        if (string.IsNullOrEmpty(request.Text))
        {
            throw new ArgumentException("There is nothing to share.", nameof(request));
        }

        _backend.Share(request);
    }

    /// <summary>
    /// Shows the system's share UI for text, a web address and files, and says how it ended. Android uses the chooser (<c>ACTION_SEND</c> and
    /// <c>ACTION_SEND_MULTIPLE</c> with content URIs the app's share provider serves), iOS <c>UIActivityViewController</c>, macOS
    /// <c>NSSharingServicePicker</c>, Windows the share UI of <c>DataTransferManager</c>. Linux has no standard share target, so the answer there is
    /// <see cref="ShareStatus.NotAvailable"/>, as it is on a headless backend. Call it on the thread that pumps events.
    /// </summary>
    /// <param name="request">What to share: at least one of text, <see cref="ShareRequest.Url"/> or <see cref="ShareRequest.Files"/>.</param>
    /// <param name="owner">The window the share UI belongs to and anchors to (desktop systems), or null for the app's first window.</param>
    /// <param name="cancellation">Cancels the wait; the task then ends with <see cref="OperationCanceledException"/>. The system's UI may stay open.</param>
    /// <returns>Completed, cancelled, or not available with the reason; never throws for a system that cannot share.</returns>
    /// <exception cref="ArgumentException">The request has nothing to share, the address is not absolute, or a file is unreadable or too large.</exception>
    public System.Threading.Tasks.Task<ShareResult> ShareAsync(ShareRequest request, Window? owner = null, System.Threading.CancellationToken cancellation = default)
    {
        if (string.IsNullOrEmpty(request.Text) && string.IsNullOrEmpty(request.Url) && (request.Files is null || request.Files.Count == 0))
        {
            throw new ArgumentException("There is nothing to share.", nameof(request));
        }

        if (request.Url is { } url && (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.IsFile))
        {
            throw new ArgumentException("The address to share must be an absolute web address.", nameof(request));
        }

        if (request.Files is { } files)
        {
            if (files.Count > 20)
            {
                throw new ArgumentException("A share carries at most 20 files.", nameof(request));
            }

            foreach (var f in files)
            {
                ArgumentNullException.ThrowIfNull(f, nameof(request));
            }
        }

        cancellation.ThrowIfCancellationRequested();
        return _backend.ShareAsync(request, owner, cancellation);
    }

    /// <summary>Asks the application to quit; the app sees <see cref="PlatformEventKind.QuitRequested"/>.</summary>
    public void RequestQuit() => Post(new PlatformEvent { Kind = PlatformEventKind.QuitRequested });

    /// <summary>
    /// Readies the application for a new app on its existing windows: reads what the system has queued, then forgets every queued event,
    /// a pending quit request, held keys and buttons and touches. Windows stay open. Call it between runs.
    /// </summary>
    public void ResetForNewRun()
    {
        _backend.Pump(0);
        _queue.Clear();
        QuitRequested = false;
        _primaryTouch = -1;
        Input.ReleaseAll();
    }

    private bool _disposed;

    /// <summary>Closes every window and disconnects. Calling it again does nothing; creating a window or popup afterwards throws.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var w in _windows.ToArray())
        {
            w.Close();
        }

        Gamepads.Dispose();
        _appearance?.Dispose();
        _sessionWatch?.Dispose();
        _power?.Dispose();
        _backend.Dispose();
    }

    internal bool HasQueuedEvents => _queue.Count > 0;

    // Every event, whatever its source, goes through here.
    internal void Post(in PlatformEvent posted)
    {
        var e = Stamp(posted);
        if (e.Kind == PlatformEventKind.QuitRequested)
        {
            QuitRequested = true;
        }

        Input.Apply(e);
        if (_queue.Count >= MaxQueuedEvents)
        {
            DroppedEvents++;
            return;
        }

        _queue.Enqueue(e);
        RequestContextMenuFrom(e);
        if (Options.TouchEmulatesPointer && e.Kind is PlatformEventKind.TouchDown or PlatformEventKind.TouchMove or PlatformEventKind.TouchUp or PlatformEventKind.TouchCancel)
        {
            Input.Emulating = true;
            try
            {
                EmulatePointer(e);
            }
            finally
            {
                Input.Emulating = false;
            }
        }
    }

    // The keyboard's Menu key and Shift+F10 ask for a context menu on every backend, and so does a right click where the backend has no
    // menu convention of its own (Windows and macOS post the request themselves, on the button's own timing).
    private void RequestContextMenuFrom(in PlatformEvent e)
    {
        var keyboard = e.Kind == PlatformEventKind.KeyDown && !e.IsRepeat && (e.Key == Key.Menu || (e.Key == Key.F10 && (e.Modifiers & KeyModifiers.Shift) != 0));
        var click = e.Kind == PlatformEventKind.PointerButtonDown && e.Button == MouseButton.Right && e.PointerType == PointerKind.Mouse
            && _backend.Kind is PlatformBackendKind.X11 or PlatformBackendKind.Wayland or PlatformBackendKind.Browser or PlatformBackendKind.Headless;
        if ((keyboard || click) && _queue.Count < MaxQueuedEvents)
        {
            var request = new PlatformEvent
            {
                Kind = PlatformEventKind.ContextMenuRequested,
                WindowId = e.WindowId,
                X = keyboard ? float.NaN : e.X,
                Y = keyboard ? float.NaN : e.Y,
                Modifiers = e.Modifiers,
            };
            Input.Apply(request);
            _queue.Enqueue(request);
        }
    }

    // Fills in what every source shares so no backend repeats it: the pointer type of touch events (touch unless the backend said pen) and
    // which finger is the primary pointer (the first one down while none is, until it lifts: Pointer Events, "primary pointer").
    private PlatformEvent Stamp(in PlatformEvent input)
    {
        var e = input;
        if (e.TimestampMs == 0 && e.Kind is PlatformEventKind.TouchDown or PlatformEventKind.TouchMove or PlatformEventKind.TouchUp or PlatformEventKind.TouchCancel
            or PlatformEventKind.PointerMoved or PlatformEventKind.PointerButtonDown or PlatformEventKind.PointerButtonUp)
        {
            e = e with { TimestampMs = Math.Max(1, System.Diagnostics.Stopwatch.GetTimestamp() * 1000 / System.Diagnostics.Stopwatch.Frequency) };
        }

        switch (e.Kind)
        {
            case PlatformEventKind.TouchDown:
                if (_primaryTouch < 0)
                {
                    _primaryTouch = e.TouchId;
                }

                return e with { PointerType = e.PointerType == PointerKind.Mouse ? PointerKind.Touch : e.PointerType, IsPrimary = e.TouchId == _primaryTouch };
            case PlatformEventKind.TouchMove:
                return e with { PointerType = e.PointerType == PointerKind.Mouse ? PointerKind.Touch : e.PointerType, IsPrimary = e.TouchId == _primaryTouch };
            case PlatformEventKind.TouchUp or PlatformEventKind.TouchCancel:
                var primary = e.TouchId == _primaryTouch;
                if (primary)
                {
                    _primaryTouch = -1;
                }

                return e with { PointerType = e.PointerType == PointerKind.Mouse ? PointerKind.Touch : e.PointerType, IsPrimary = primary };
            case PlatformEventKind.PointerMoved or PlatformEventKind.PointerButtonDown or PlatformEventKind.PointerButtonUp or PlatformEventKind.PointerWheel:
                return e with { IsPrimary = true };
            default:
                return e;
        }
    }

    // The first finger down is the pointer until it lifts; later fingers are only touch events. Its edges say which kind of pointer made them.
    private void EmulatePointer(in PlatformEvent e)
    {
        if (!e.IsPrimary)
        {
            return;
        }

        switch (e.Kind)
        {
            case PlatformEventKind.TouchDown:
                Post(new PlatformEvent { Kind = PlatformEventKind.PointerMoved, WindowId = e.WindowId, X = e.X, Y = e.Y, PointerType = e.PointerType });
                Post(new PlatformEvent { Kind = PlatformEventKind.PointerButtonDown, WindowId = e.WindowId, Button = MouseButton.Left, X = e.X, Y = e.Y, PointerType = e.PointerType });
                break;
            case PlatformEventKind.TouchMove:
                Post(new PlatformEvent { Kind = PlatformEventKind.PointerMoved, WindowId = e.WindowId, X = e.X, Y = e.Y, PointerType = e.PointerType });
                break;
            case PlatformEventKind.TouchUp or PlatformEventKind.TouchCancel:
                Post(new PlatformEvent { Kind = PlatformEventKind.PointerMoved, WindowId = e.WindowId, X = e.X, Y = e.Y, PointerType = e.PointerType });
                Post(new PlatformEvent { Kind = PlatformEventKind.PointerButtonUp, WindowId = e.WindowId, Button = MouseButton.Left, X = e.X, Y = e.Y, PointerType = e.PointerType });
                break;
        }
    }

    internal void OnWindowClosed(Window window) => _windows.Remove(window);

    internal Window? FindWindow(int id)
    {
        foreach (var w in _windows)
        {
            if (w.Id == id)
            {
                return w;
            }
        }

        return null;
    }
}

/// <summary>Thrown when the platform layer cannot do what was asked.</summary>
public class PlatformException : Exception
{
    /// <summary>Creates the exception.</summary>
    public PlatformException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception.</summary>
    public PlatformException(string message, Exception inner)
        : base(message, inner)
    {
    }

    /// <summary>Creates the exception.</summary>
    public PlatformException()
    {
    }
}

/// <summary>The per-OS half of <see cref="PlatformApp"/>.</summary>
internal abstract class PlatformBackend : IDisposable
{
    protected PlatformBackend(PlatformApp app) => App = app;

    protected PlatformApp App { get; }

    public abstract PlatformBackendKind Kind { get; }

    public abstract Window CreateWindow(WindowOptions options, int id);

    /// <summary>The factor from logical units to the pixels a new window with <see cref="WindowOptions.SizeInLogicalUnits"/> is created in; null when the backend reads the flag itself.</summary>
    public virtual float? LogicalSizeScale(WindowOptions options) => 1f;

    /// <summary>Why this backend cannot make a <see cref="WindowOptions.Transparent"/> window right now, or null when it can.</summary>
    public virtual string? TransparencyUnavailable() => "the " + Kind + " backend draws opaque windows only";

    public abstract void Pump(int timeoutMilliseconds);

    /// <summary>Ends the current or next blocking <see cref="Pump"/> wait; any thread. Backends without a blocking wait ignore it.</summary>
    public virtual void Wake()
    {
    }

    /// <summary>Where this backend's system settings are read; null for a backend that has none (headless), which reports the defaults.</summary>
    internal virtual IAppearanceSource? CreateAppearanceSource() => Kind switch
    {
        PlatformBackendKind.Wayland or PlatformBackendKind.X11 => new PortalAppearanceSource(),
        PlatformBackendKind.Win32 => new WindowsAppearanceSource(),
        PlatformBackendKind.Cocoa => new MacAppearanceSource(),
        _ => null,
    };

    /// <summary>The source of this backend's power events; the default reports nothing.</summary>
    internal virtual PowerProvider CreatePower(PlatformApp app) => new NoPower(app);

    public virtual IReadOnlyList<ScreenRect> WorkAreas() => [];

    public virtual IReadOnlyList<PlatformDisplay> Displays() => [];

    public virtual Window CreatePopup(Window parent, PopupOptions options, int id) =>
        throw new PlatformException($"The {Kind} backend has no popup windows.");

    /// <summary>A command only this backend understands; see <see cref="PlatformApp.NativeCommand"/>.</summary>
    public virtual string NativeCommand(string action, string? argument) =>
        throw new PlatformException($"The {Kind} backend has no native command '{action}'.");

    /// <summary>Whether a clipboard can be reached.</summary>
    public virtual bool ClipboardAvailable => false;

    public virtual bool ClipboardSupports(ClipboardSelection selection) => ClipboardAvailable && selection == ClipboardSelection.Clipboard;

    public virtual string? ClipboardGet(ClipboardSelection selection) => null;

    public virtual bool ClipboardSet(ClipboardSelection selection, string text) => false;

    /// <summary>
    /// The bytes of one format in the shared form (<see cref="ClipboardFormats"/>: UTF-8 HTML, a CRLF URI list, raw custom bytes), or null.
    /// The default knows plain text only.
    /// </summary>
    public virtual byte[]? ClipboardGetData(ClipboardSelection selection, string mime) =>
        mime.Equals(ClipboardFormats.Text, StringComparison.OrdinalIgnoreCase) && ClipboardGet(selection) is { } t ? System.Text.Encoding.UTF8.GetBytes(t) : null;

    /// <summary>Whether the clipboard carries a format. The default fetches it.</summary>
    public virtual bool ClipboardHas(ClipboardSelection selection, string mime) => ClipboardGetData(selection, mime) is not null;

    /// <summary>Replaces the clipboard with several formats at once. The default sets the text and drops the rest.</summary>
    public virtual bool ClipboardSetFormats(ClipboardSelection selection, IReadOnlyList<ClipboardFormat> formats)
    {
        foreach (var f in formats)
        {
            if (f.Mime.Equals(ClipboardFormats.Text, StringComparison.OrdinalIgnoreCase))
            {
                return ClipboardSet(selection, System.Text.Encoding.UTF8.GetString(f.Data));
            }
        }

        return false;
    }

    public virtual void OpenUrl(string url) =>
        throw new MobileCapabilityException("Opening a web address", "a backend with a system browser (Android, iOS, Windows, macOS or Linux with the OpenURI portal)");

    public virtual void Share(ShareRequest request) =>
        throw new MobileCapabilityException("The share sheet", "a phone or tablet backend (Android or iOS)");

    /// <summary>The share UI for text, an address and files. The default answers that this backend has none.</summary>
    public virtual System.Threading.Tasks.Task<ShareResult> ShareAsync(ShareRequest request, Window? owner, System.Threading.CancellationToken cancellation) =>
        System.Threading.Tasks.Task.FromResult(ShareResult.Unavailable("the " + Kind + " backend has no share UI (Linux has no standard share target)"));

    /// <summary>Reads or asks for a permission (<see cref="PlatformApp.GetPermissionStatusAsync"/>); the default is what the desktop systems can say.</summary>
    public virtual System.Threading.Tasks.Task<PermissionStatus> Permission(PermissionKind permission, bool request, System.Threading.CancellationToken cancellation) =>
        DesktopPermissions.Run(permission, request, cancellation);

    public virtual void Dispose()
    {
    }
}

internal static class PlatformBackendFactory
{
    private static bool IsXDisplayName(string name) => !name.Contains('/', StringComparison.Ordinal) && name.Contains(':', StringComparison.Ordinal);

    /// <summary>Reads the <c>ONEPLATFORM_BACKEND</c> value: unset or empty is <c>Auto</c>; anything that is not a backend name is an error.</summary>
    public static PlatformBackendKind FromEnvironment(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return PlatformBackendKind.Auto;
        }

        var name = value.Trim();
        foreach (var kind in Enum.GetValues<PlatformBackendKind>())
        {
            if (string.Equals(kind.ToString(), name, StringComparison.OrdinalIgnoreCase))
            {
                return kind;
            }
        }

        throw new PlatformException(
            $"ONEPLATFORM_BACKEND is '{name}', which is not a backend. Use one of: {string.Join(", ", Enum.GetNames<PlatformBackendKind>())} (any case), or leave it unset.");
    }

    public static PlatformBackendKind Detect(string? displayName = null)
    {
        if (OperatingSystem.IsBrowser())
        {
            return PlatformBackendKind.Browser;
        }

        if (RunningOn.Android || AndroidActivityHost.Current is not null)
        {
            return PlatformBackendKind.Android;
        }

        if (OperatingSystem.IsIOS())
        {
            return IosAppHost.Current is not null ? PlatformBackendKind.Ios : PlatformBackendKind.Headless;
        }

        if (OperatingSystem.IsWindows())
        {
            return PlatformBackendKind.Win32;
        }

        if (OperatingSystem.IsMacOS())
        {
            return PlatformBackendKind.Cocoa;
        }

        if (OperatingSystem.IsLinux())
        {
            if (!string.IsNullOrEmpty(displayName))
            {
                // A name the program gave beats the environment. An X display name has a colon before its number (":1", "host:0.0");
                // a Wayland one is a socket name or path ("wayland-1", "/run/user/1000/wayland-1").
                return IsXDisplayName(displayName) ? PlatformBackendKind.X11 : PlatformBackendKind.Wayland;
            }

            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"))
                || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_SOCKET")))
            {
                return PlatformBackendKind.Wayland;
            }

            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
            {
                return PlatformBackendKind.X11;
            }
        }

        return PlatformBackendKind.Headless;
    }

    public static PlatformBackend Open(PlatformBackendKind kind, PlatformApp app) => kind switch
    {
        PlatformBackendKind.Headless => new HeadlessBackend(app),
        PlatformBackendKind.X11 when OperatingSystem.IsLinux() => new X11Backend(app),
        PlatformBackendKind.Wayland when OperatingSystem.IsLinux() => new WaylandBackend(app),
        PlatformBackendKind.Win32 when OperatingSystem.IsWindows() => new Win32Backend(app),
        PlatformBackendKind.Browser when OperatingSystem.IsBrowser() => new BrowserBackend(app),
        PlatformBackendKind.Cocoa when OperatingSystem.IsMacOS() => new Cocoa.CocoaBackend(app),
        PlatformBackendKind.Android when AndroidActivityHost.Current is not null => new AndroidBackend(app, AndroidActivityHost.Current),
        PlatformBackendKind.Ios when IosAppHost.Current is not null => new IosBackend(app, IosAppHost.Current),
        _ => throw new PlatformException($"The {kind} backend is not available on this operating system."),
    };
}
