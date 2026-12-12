using System.Linq;
using System.Runtime.InteropServices;

namespace OnePlatform.Cocoa;

/// <summary>
/// The macOS backend: <c>NSApplication</c> and <c>NSWindow</c> built without a nib, driven by a hand-pumped event loop so the app
/// keeps its own frame loop. AppKit classes the engine needs (the content view and the delegates) are created at run time with the
/// Objective-C runtime, whose method implementations are function pointers into this assembly.
/// </summary>
internal sealed unsafe class CocoaBackend : PlatformBackend
{
    // Cocoa delegates and views call back with only a pointer to themselves, so the windows are found by their object pointers.
    // The backend runs on the thread that owns AppKit, so plain dictionaries suffice.
    internal static readonly Dictionary<nint, CocoaWindow> ByView = [];
    internal static readonly Dictionary<nint, CocoaWindow> ByWindow = [];
    internal static CocoaBackend? Current;

    private readonly nint _nsApp;
    private nint _delegate;
    private readonly nint _runLoopMode;
    private bool _disposed;

    public CocoaBackend(PlatformApp app)
        : base(app)
    {
        if (!ObjC.IsSupported)
        {
            throw new PlatformException("The Cocoa backend needs macOS on Apple silicon.");
        }

        if (Current is not null)
        {
            throw new PlatformException("Only one Cocoa application can exist in a process.");
        }

        // AppKit refuses to create windows or set the menu bar anywhere but the process's main thread, so an app's frame loop runs there.
        if (ObjC.pthread_main_np() == 0)
        {
            throw new PlatformException("The Cocoa backend must be created, and used, on the process's main thread.");
        }

        ObjC.LoadFrameworks();
        using var pool = new Pool();
        _runLoopMode = ObjC.FoundationString("NSDefaultRunLoopMode");

        _nsApp = ObjC.Send(ObjC.Class("NSApplication"), "sharedApplication");
        Current = this;
        var delegateClass = CocoaClasses.Delegate;
        _delegate = ObjC.Send(ObjC.Send(delegateClass, "alloc"), "init");
        Msg.Void(_nsApp, ObjC.Sel("setDelegate:"), _delegate);

        // Links for the app's URL schemes arrive as the 'GURL' Apple Event (kInternetEventClass, kAEGetURL), at launch and while running.
        // Registering before the run loop starts is what lets a link that launched the app be seen. Log-out and shutdown are announced by the workspace.
        var events = ObjC.Send(ObjC.Class("NSAppleEventManager"), "sharedAppleEventManager");
        const uint GurlCode = 0x4755524C;
        Msg.Void(events, ObjC.Sel("setEventHandler:andSelector:forEventClass:andEventID:"), _delegate, ObjC.Sel("handleGetURLEvent:withReplyEvent:"), GurlCode, GurlCode);
        var workspaceCenter = ObjC.Send(ObjC.Send(ObjC.Class("NSWorkspace"), "sharedWorkspace"), "notificationCenter");
        Msg.Void(workspaceCenter, ObjC.Sel("addObserver:selector:name:object:"), _delegate, ObjC.Sel("workspaceWillPowerOff:"), ObjC.NSString("NSWorkspaceWillPowerOffNotification"), (nint)0);

        // NSApplicationActivationPolicyRegular (0): a dock icon and a menu bar, so an app started from a terminal gets keyboard focus.
        // Accessory (1): no dock icon and no menu bar of its own; windows can still become key.
        Msg.Void(_nsApp, ObjC.Sel("setActivationPolicy:"), (nint)(app.Options.AccessoryApp ? 1 : 0));
        BuildMenu();
        ObjC.Send(_nsApp, "finishLaunching");
        Activate();
    }

    public override PlatformBackendKind Kind => PlatformBackendKind.Cocoa;

    public override string? TransparencyUnavailable() => null;

    /// <summary>The first exception thrown inside a callback from AppKit; rethrown from <see cref="Pump"/> because it cannot cross the native frame.</summary>
    internal Exception? Failure { get; set; }

    internal PlatformApp Owner => App;

    // Asks to become the frontmost application, which key focus and fullscreen need. The system may decline for a process that was not
    // started from the Finder, the Dock or `open`; the window then simply is not focused.
    private void Activate()
    {
        Msg.Void(_nsApp, ObjC.Sel("activateIgnoringOtherApps:"), (byte)1);
        var me = ObjC.Send(ObjC.Class("NSRunningApplication"), "currentApplication");

        // NSApplicationActivateAllWindows | NSApplicationActivateIgnoringOtherApps.
        Msg.Flag(me, ObjC.Sel("activateWithOptions:"), (nuint)3);
    }

    internal nint NSApp => _nsApp;

    internal nint DelegateObject => _delegate;

    // Sizes are given to the window in pixels of the main screen and become points there, so a size in points is that many pixels times the scale.
    public override float? LogicalSizeScale(WindowOptions options) => (float)CocoaWindow.MainScaleFactor();

    public override Window CreateWindow(WindowOptions options, int id)
    {
        using var pool = new Pool();
        var window = new CocoaWindow(this, App, id, options);
        Activate();
        return window;
    }

    public override Window CreatePopup(Window parent, PopupOptions options, int id)
    {
        if (parent is not CocoaWindow p)
        {
            throw new ArgumentException("The parent is not a window of this application.", nameof(parent));
        }

        using var pool = new Pool();
        return new CocoaWindow(this, App, id, p, options);
    }

    // AppKit has no pointer grab. While a popup with a grab is open the loop looks at the global button state: a press that lands outside
    // every window of this application dismisses the popup, as on the other backends. A press in one of our own windows is the app's input.
    private readonly List<CocoaWindow> _grabs = [];
    private nuint _buttons;

    internal void Grab(CocoaWindow popup)
    {
        _buttons = Msg.UL(ObjC.Class("NSEvent"), ObjC.Sel("pressedMouseButtons"));
        _grabs.Add(popup);
    }

    internal void Release(CocoaWindow popup) => _grabs.Remove(popup);

    /// <summary>One look at the global mouse buttons for the open grabs; true when a press dismissed them.</summary>
    internal bool CheckGrabs()
    {
        if (_grabs.Count == 0)
        {
            return false;
        }

        var now = Msg.UL(ObjC.Class("NSEvent"), ObjC.Sel("pressedMouseButtons"));
        return CheckGrabs(now, (now & ~_buttons) != 0 ? Msg.Ret<CGPoint>(ObjC.Class("NSEvent"), ObjC.Sel("mouseLocation")) : default);
    }

    /// <summary>The same decision from given state: the buttons down now, and where the pointer is (read only when a button went down).</summary>
    internal bool CheckGrabs(nuint now, CGPoint at)
    {
        var pressed = (now & ~_buttons) != 0;
        _buttons = now;
        if (_grabs.Count == 0 || !pressed)
        {
            return false;
        }

        foreach (var w in ByWindow.Values)
        {
            var f = w.Frame;
            if (Msg.Flag(w.WindowObject, ObjC.Sel("isVisible")) != 0 && at.X >= f.Origin.X && at.X < f.Origin.X + f.Size.Width && at.Y >= f.Origin.Y && at.Y < f.Origin.Y + f.Size.Height)
            {
                return false;
            }
        }

        foreach (var popup in _grabs.ToArray())
        {
            App.Post(new PlatformEvent { Kind = PlatformEventKind.PopupDismissed, WindowId = popup.Id });
            popup.Close();
        }

        return true;
    }

    private readonly System.Collections.Concurrent.ConcurrentQueue<Action> _deferred = new();

    /// <summary>Runs an action on the app thread at the end of the next <see cref="Pump"/>, outside any event dispatch, and wakes the loop. Any thread.</summary>
    internal void Defer(Action action)
    {
        _deferred.Enqueue(action);
        Wake();
    }

    // NSApplication's postEvent:atStart: may be called from any thread. An application-defined event makes the blocked
    // nextEventMatchingMask:untilDate: return; sendEvent: of it does nothing. Every wake posts its own event: a flag that coalesced a burst
    // to one event and was cleared when a pump started lost a wake that came between a pump's last event and the next pump's wait, and the
    // loop then slept with work queued. A pump drains all queued events in one turn, so a burst costs one turn, not many.
    public override void Wake()
    {
        if (_disposed)
        {
            return;
        }

        using var pool = new Pool();
        const nuint ApplicationDefined = 15; // NSEventTypeApplicationDefined
        var e = Msg.Obj(ObjC.Class("NSEvent"), ObjC.Sel("otherEventWithType:location:modifierFlags:timestamp:windowNumber:context:subtype:data1:data2:"),
            ApplicationDefined, new CGPoint(), (nuint)0, 0.0, (nint)0, (nint)0, (short)0, (nint)0, (nint)0);
        if (e != 0)
        {
            Msg.Void(_nsApp, ObjC.Sel("postEvent:atStart:"), e, (byte)0);
        }
    }

    public override void Pump(int timeoutMilliseconds)
    {
        using var pool = new Pool();

        // Nothing wakes the loop when a button goes down in another application, so a grab polls at about 60 Hz.
        if (_grabs.Count > 0 && (timeoutMilliseconds <= 0 || timeoutMilliseconds > 16))
        {
            timeoutMilliseconds = timeoutMilliseconds <= 0 ? 0 : 16;
        }

        var date = ObjC.Class("NSDate");
        var until = timeoutMilliseconds > 0
            ? Msg.Obj(date, ObjC.Sel("dateWithTimeIntervalSinceNow:"), timeoutMilliseconds / 1000.0)
            : ObjC.Send(date, "distantPast");
        var next = ObjC.Sel("nextEventMatchingMask:untilDate:inMode:dequeue:");
        var send = ObjC.Sel("sendEvent:");
        while (true)
        {
            // NSEventMaskAny is NSUIntegerMax.
            var e = Msg.Obj(_nsApp, next, nuint.MaxValue, until, _runLoopMode, (byte)1);
            if (e == 0)
            {
                break;
            }

            Msg.Void(_nsApp, send, e);
            until = ObjC.Send(date, "distantPast");
        }

        ObjC.Send(_nsApp, "updateWindows");
        CheckGrabs();
        while (_deferred.TryDequeue(out var action))
        {
            try
            {
                action();
            }
            catch (Exception e)
            {
                Failure ??= e;
            }
        }

        if (Failure is { } failure)
        {
            Failure = null;
            throw new PlatformException("A Cocoa callback failed: " + failure.Message, failure);
        }
    }

    public override bool ClipboardAvailable => true;

    public override IReadOnlyList<PlatformDisplay> Displays()
    {
        using var pool = new Pool();
        return CocoaDisplays.Read();
    }

    public override string? ClipboardGet(ClipboardSelection selection) => CocoaPasteboard.GetText();

    internal override PowerProvider CreatePower(PlatformApp app) => new MacPower(app);

    public override bool ClipboardHas(ClipboardSelection selection, string mime) => CocoaPasteboard.Has(mime);

    public override byte[]? ClipboardGetData(ClipboardSelection selection, string mime) => CocoaPasteboard.GetData(mime);

    public override bool ClipboardSet(ClipboardSelection selection, string text) => CocoaPasteboard.SetText(text);

    public override bool ClipboardSetFormats(ClipboardSelection selection, IReadOnlyList<ClipboardFormat> formats) => CocoaPasteboard.SetFormats(formats);

    public override System.Threading.Tasks.Task<PermissionStatus> Permission(PermissionKind permission, bool request, System.Threading.CancellationToken cancellation) =>
        ApplePermissions.Run(permission, request, work => work(), cancellation);

    public override System.Threading.Tasks.Task<ShareResult> ShareAsync(ShareRequest request, Window? owner, System.Threading.CancellationToken cancellation)
    {
        var window = owner as CocoaWindow ?? ByWindow.Values.FirstOrDefault();
        return CocoaShare.ShareAsync(window, request, cancellation);
    }

    public override void OpenUrl(string url)
    {
        using var pool = new Pool();
        var target = Msg.Obj(ObjC.Class("NSURL"), ObjC.Sel("URLWithString:"), ObjC.NSString(url));
        var workspace = ObjC.Send(ObjC.Class("NSWorkspace"), "sharedWorkspace");
        if (target == 0 || Msg.Flag(workspace, ObjC.Sel("openURL:"), target) == 0)
        {
            throw new OnePlatform.Shell.ShellUnavailableException("Opening a web address", "an application that handles the address (NSWorkspace refused it)");
        }
    }

    public override void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        using var pool = new Pool();
        Msg.Void(_nsApp, ObjC.Sel("setDelegate:"), (nint)0);
        ObjC.Release(ref _delegate);
        Current = null;
        base.Dispose();
    }

    private void BuildMenu()
    {
        // The menu bar has one menu, named by the system after the application. Copy and Paste are left out on purpose: a menu key
        // equivalent would swallow Command+C and Command+V before the app's text field sees them.
        var menuClass = ObjC.Class("NSMenu");
        var itemClass = ObjC.Class("NSMenuItem");
        var bar = ObjC.Send(ObjC.Send(menuClass, "alloc"), "init");
        var appItem = ObjC.Send(ObjC.Send(itemClass, "alloc"), "init");
        Msg.Void(bar, ObjC.Sel("addItem:"), appItem);
        var appMenu = ObjC.Send(ObjC.Send(menuClass, "alloc"), "init");

        var name = ObjC.ToManaged(ObjC.Send(ObjC.Send(ObjC.Class("NSProcessInfo"), "processInfo"), "processName"));
        AddItem(appMenu, "Hide " + name, "hide:", "h", 0, target: 0);
        AddItem(appMenu, "Enter Full Screen", "toggleFullScreen:", "f", (1UL << 18) | (1UL << 20), target: 0);
        Msg.Void(appMenu, ObjC.Sel("addItem:"), ObjC.Send(itemClass, "separatorItem"));
        AddItem(appMenu, "Quit " + name, "oneplatformQuit:", "q", 0, target: _delegate);

        Msg.Void(appItem, ObjC.Sel("setSubmenu:"), appMenu);
        Msg.Void(_nsApp, ObjC.Sel("setMainMenu:"), bar);
        RemoveDuplicateFullScreenItems(appMenu);
    }

    // AppKit puts an Enter Full Screen item of its own into a menu that already has one the moment the menu bar is installed, so the menu
    // lists it twice. The first item (ours, which the toggle title and Control+Command+F belong to) stays.
    private static void RemoveDuplicateFullScreenItems(nint menu)
    {
        var toggle = ObjC.Sel("toggleFullScreen:");
        var seen = false;
        var count = (int)Msg.UL(menu, ObjC.Sel("numberOfItems"));
        for (var i = 0; i < count; i++)
        {
            var item = Msg.Obj(menu, ObjC.Sel("itemAtIndex:"), (nint)i);
            if (Msg.Obj(item, ObjC.Sel("action")) != toggle)
            {
                continue;
            }

            if (seen)
            {
                Msg.Void(menu, ObjC.Sel("removeItemAtIndex:"), (nint)i);
                i--;
                count--;
            }

            seen = true;
        }
    }

    private static void AddItem(nint menu, string title, string action, string key, ulong modifiers, nint target)
    {
        var item = Msg.Obj(ObjC.Send(ObjC.Class("NSMenuItem"), "alloc"), ObjC.Sel("initWithTitle:action:keyEquivalent:"), ObjC.NSString(title), ObjC.Sel(action), ObjC.NSString(key));
        if (target != 0)
        {
            Msg.Void(item, ObjC.Sel("setTarget:"), target);
        }

        if (modifiers != 0)
        {
            Msg.Void(item, ObjC.Sel("setKeyEquivalentModifierMask:"), (nuint)modifiers);
        }

        Msg.Void(menu, ObjC.Sel("addItem:"), item);
    }

    /// <summary>Remembers a failure from a callback so the next pump can throw it.</summary>
    internal static void Fail(Exception e) => Current?.Failure ??= e;
}

/// <summary>The Objective-C classes created at run time: the content view and the delegate for the application and its windows.</summary>
internal static unsafe class CocoaClasses
{
    private static nint s_view;
    private static nint s_delegate;
    private static nint s_window;
    private static nint s_overlayWindow;

    /// <summary>An <c>NSWindow</c> that lets the platform layer say whether it may take the keyboard: borderless windows refuse by default.</summary>
    public static nint Window => s_window != 0 ? s_window : s_window = ObjC.DefineClass(
        "OnePlatformWindow",
        "NSWindow",
        [
            ("canBecomeKeyWindow", (nint)(delegate* unmanaged<nint, nint, byte>)&CanBecomeKey, "B@:"),
            ("canBecomeMainWindow", (nint)(delegate* unmanaged<nint, nint, byte>)&CanBecomeKey, "B@:"),
        ]);

    public static nint View => s_view != 0 ? s_view : s_view = CreateView();

    public static nint Delegate => s_delegate != 0 ? s_delegate : s_delegate = CreateDelegate();

    /// <summary>
    /// The window class for overlays: AppKit pushes a window out from under the menu bar and the Dock, and an overlay is placed exactly
    /// where its anchors and margins say, as a layer-shell surface is.
    /// </summary>
    public static nint OverlayWindow => s_overlayWindow != 0 ? s_overlayWindow : s_overlayWindow = DefineOverlayWindow();

    private static nint DefineOverlayWindow()
    {
        // The base class is defined first: an overlay can be the first window an app opens, and a class made on a base
        // that does not exist yet has no superclass at all.
        _ = Window;
        return ObjC.DefineClass(
        "OnePlatformOverlayWindow",
        "OnePlatformWindow",
        [("constrainFrameRect:toScreen:", (nint)(delegate* unmanaged<nint, nint, CGRect, nint, CGRect>)&KeepFrame, "{CGRect={CGPoint=dd}{CGSize=dd}}@:{CGRect={CGPoint=dd}{CGSize=dd}}@")]);
    }

    [UnmanagedCallersOnly]
    private static CGRect KeepFrame(nint self, nint cmd, CGRect frame, nint screen) => frame;

    private static nint CreateView()
    {
        ReadOnlySpan<(string, nint, string)> methods =
        [
            ("acceptsFirstResponder", (nint)(delegate* unmanaged<nint, nint, byte>)&Yes, "B@:"),
            ("acceptsFirstMouse:", (nint)(delegate* unmanaged<nint, nint, nint, byte>)&YesWithArg, "B@:@"),
            ("isFlipped", (nint)(delegate* unmanaged<nint, nint, byte>)&Yes, "B@:"),
            ("wantsUpdateLayer", (nint)(delegate* unmanaged<nint, nint, byte>)&Yes, "B@:"),
            ("makeBackingLayer", (nint)(delegate* unmanaged<nint, nint, nint>)&MakeBackingLayer, "@@:"),
            ("keyDown:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&KeyDown, "v@:@"),
            ("keyUp:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&KeyUp, "v@:@"),
            ("flagsChanged:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&FlagsChanged, "v@:@"),
            ("mouseDown:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&ButtonDown, "v@:@"),
            ("rightMouseDown:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&ButtonDown, "v@:@"),
            ("otherMouseDown:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&ButtonDown, "v@:@"),
            ("mouseUp:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&ButtonUp, "v@:@"),
            ("rightMouseUp:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&ButtonUp, "v@:@"),
            ("otherMouseUp:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&ButtonUp, "v@:@"),
            ("mouseMoved:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&Moved, "v@:@"),
            ("mouseDragged:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&Moved, "v@:@"),
            ("rightMouseDragged:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&Moved, "v@:@"),
            ("otherMouseDragged:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&Moved, "v@:@"),
            ("mouseEntered:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&Entered, "v@:@"),
            ("mouseExited:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&Exited, "v@:@"),
            ("resetCursorRects", (nint)(delegate* unmanaged<nint, nint, void>)&ResetCursorRects, "v@:"),
            ("scrollWheel:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&Scroll, "v@:@"),
            ("magnifyWithEvent:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&Magnify, "v@:@"),
            ("rotateWithEvent:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&Rotate, "v@:@"),
            ("swipeWithEvent:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&Swipe, "v@:@"),
            ("smartMagnifyWithEvent:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&SmartMagnify, "v@:@"),

            // NSDraggingDestination: drops from other programs, for windows that set AcceptDrops.
            ("draggingEntered:", (nint)(delegate* unmanaged<nint, nint, nint, nuint>)&CocoaWindow.DraggingEntered, "Q@:@"),
            ("draggingUpdated:", (nint)(delegate* unmanaged<nint, nint, nint, nuint>)&CocoaWindow.DraggingUpdated, "Q@:@"),
            ("draggingExited:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&CocoaWindow.DraggingExited, "v@:@"),
            ("prepareForDragOperation:", (nint)(delegate* unmanaged<nint, nint, nint, byte>)&CocoaWindow.PrepareForDrag, "B@:@"),
            ("performDragOperation:", (nint)(delegate* unmanaged<nint, nint, nint, byte>)&CocoaWindow.PerformDrag, "B@:@"),
            ("concludeDragOperation:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&CocoaWindow.ConcludeDrag, "v@:@"),

            // NSAccessibility: the content view stands for the root of the window's accessibility tree when the app gave the window a provider.
            ("isAccessibilityElement", (nint)(delegate* unmanaged<nint, nint, byte>)&CocoaAccessibility.ViewIsElement, "B@:"),
            ("accessibilityRole", (nint)(delegate* unmanaged<nint, nint, nint>)&CocoaAccessibility.ViewRole, "@@:"),
            ("accessibilitySubrole", (nint)(delegate* unmanaged<nint, nint, nint>)&CocoaAccessibility.ViewSubrole, "@@:"),
            ("accessibilityLabel", (nint)(delegate* unmanaged<nint, nint, nint>)&CocoaAccessibility.ViewLabel, "@@:"),
            ("accessibilityHelp", (nint)(delegate* unmanaged<nint, nint, nint>)&CocoaAccessibility.ViewHelp, "@@:"),
            ("accessibilityChildren", (nint)(delegate* unmanaged<nint, nint, nint>)&CocoaAccessibility.ViewChildren, "@@:"),
            ("accessibilityFocusedUIElement", (nint)(delegate* unmanaged<nint, nint, nint>)&CocoaAccessibility.ViewFocused, "@@:"),
            ("accessibilityHitTest:", (nint)(delegate* unmanaged<nint, nint, CGPoint, nint>)&CocoaAccessibility.ViewHitTest, "@@:{CGPoint=dd}"),

            // NSTextInputClient: how the system's input methods hand over typed and composed text.
            ("insertText:replacementRange:", (nint)(delegate* unmanaged<nint, nint, nint, nuint, nuint, void>)&InsertText, "v@:@{_NSRange=QQ}"),
            ("setMarkedText:selectedRange:replacementRange:", (nint)(delegate* unmanaged<nint, nint, nint, nuint, nuint, nuint, nuint, void>)&SetMarkedText, "v@:@{_NSRange=QQ}{_NSRange=QQ}"),
            ("unmarkText", (nint)(delegate* unmanaged<nint, nint, void>)&UnmarkText, "v@:"),
            ("hasMarkedText", (nint)(delegate* unmanaged<nint, nint, byte>)&HasMarkedText, "B@:"),
            ("selectedRange", (nint)(delegate* unmanaged<nint, nint, NSRange>)&SelectedRange, "{_NSRange=QQ}@:"),
            ("markedRange", (nint)(delegate* unmanaged<nint, nint, NSRange>)&MarkedRange, "{_NSRange=QQ}@:"),
            ("attributedSubstringForProposedRange:actualRange:", (nint)(delegate* unmanaged<nint, nint, nuint, nuint, nint, nint>)&NoSubstring, "@@:{_NSRange=QQ}^{_NSRange=QQ}"),
            ("contentType", (nint)(delegate* unmanaged<nint, nint, nint>)&ContentType, "@@:"),
            ("validAttributesForMarkedText", (nint)(delegate* unmanaged<nint, nint, nint>)&NoAttributes, "@@:"),
            ("firstRectForCharacterRange:actualRange:", (nint)(delegate* unmanaged<nint, nint, nuint, nuint, nint, CGRect>)&CaretRect, "{CGRect={CGPoint=dd}{CGSize=dd}}@:{_NSRange=QQ}^{_NSRange=QQ}"),
            ("characterIndexForPoint:", (nint)(delegate* unmanaged<nint, nint, CGPoint, nuint>)&IndexForPoint, "Q@:{CGPoint=dd}"),
            ("doCommandBySelector:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&DoCommand, "v@::"),
        ];
        return ObjC.DefineClass("OnePlatformView", "NSView", methods, "NSTextInputClient");
    }

    private static nint CreateDelegate()
    {
        ReadOnlySpan<(string, nint, string)> methods =
        [
            ("applicationShouldTerminate:", (nint)(delegate* unmanaged<nint, nint, nint, nuint>)&ShouldTerminate, "Q@:@"),
            ("applicationShouldTerminateAfterLastWindowClosed:", (nint)(delegate* unmanaged<nint, nint, nint, byte>)&NoWithArg, "B@:@"),
            ("handleGetURLEvent:withReplyEvent:", (nint)(delegate* unmanaged<nint, nint, nint, nint, void>)&GetUrlEvent, "v@:@@"),
            ("application:openURLs:", (nint)(delegate* unmanaged<nint, nint, nint, nint, void>)&OpenUrls, "v@:@@"),
            ("workspaceWillPowerOff:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&WillPowerOff, "v@:@"),
            ("applicationDidChangeScreenParameters:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&ScreenParametersChanged, "v@:@"),
            ("applicationShouldHandleReopen:hasVisibleWindows:", (nint)(delegate* unmanaged<nint, nint, nint, byte, byte>)&ShouldHandleReopen, "B@:@B"),
            ("oneplatformQuit:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&QuitItem, "v@:@"),
            ("windowShouldClose:", (nint)(delegate* unmanaged<nint, nint, nint, byte>)&WindowShouldClose, "B@:@"),
            ("windowDidResize:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&WindowDidResize, "v@:@"),
            ("windowDidChangeBackingProperties:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&WindowDidResize, "v@:@"),
            ("windowDidChangeScreen:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&WindowDidResize, "v@:@"),
            ("windowDidBecomeKey:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&WindowDidBecomeKey, "v@:@"),
            ("windowDidResignKey:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&WindowDidResignKey, "v@:@"),
            ("windowDidMiniaturize:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&WindowDidMiniaturize, "v@:@"),
            ("windowDidDeminiaturize:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&WindowDidDeminiaturize, "v@:@"),
            ("windowDidEnterFullScreen:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&WindowDidEnterFullScreen, "v@:@"),
            ("windowWillEnterFullScreen:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&WindowWillEnterFullScreen, "v@:@"),
            ("windowShouldZoom:toFrame:", (nint)(delegate* unmanaged<nint, nint, nint, CGRect, byte>)&WindowShouldZoom, "B@:@{CGRect={CGPoint=dd}{CGSize=dd}}"),
            ("windowDidExitFullScreen:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&WindowDidExitFullScreen, "v@:@"),
        ];
        return ObjC.DefineClass("OnePlatformDelegate", "NSObject", methods, "NSApplicationDelegate", "NSWindowDelegate");
    }

    [UnmanagedCallersOnly]
    private static byte CanBecomeKey(nint self, nint cmd) => CocoaBackend.ByWindow.GetValueOrDefault(self)?.CanBecomeKey != false ? (byte)1 : (byte)0;

    private static CocoaWindow? OfView(nint view) => CocoaBackend.ByView.GetValueOrDefault(view);

    // The window an NSNotification is about is its object.
    private static CocoaWindow? OfNotification(nint note) => CocoaBackend.ByWindow.GetValueOrDefault(ObjC.Send(note, "object"));

    // ----- view: layer, keyboard, pointer -----

    [UnmanagedCallersOnly]
    private static byte Yes(nint self, nint cmd) => 1;

    [UnmanagedCallersOnly]
    private static byte YesWithArg(nint self, nint cmd, nint arg) => 1;

    [UnmanagedCallersOnly]
    private static byte NoWithArg(nint self, nint cmd, nint arg) => 0;

    [UnmanagedCallersOnly]
    private static nint MakeBackingLayer(nint self, nint cmd) => ObjC.Send(ObjC.Class("CAMetalLayer"), "layer");

    [UnmanagedCallersOnly]
    private static void KeyDown(nint self, nint cmd, nint e) => Run(() => OfView(self)?.KeyEvent(e, down: true));

    [UnmanagedCallersOnly]
    private static void KeyUp(nint self, nint cmd, nint e) => Run(() => OfView(self)?.KeyEvent(e, down: false));

    [UnmanagedCallersOnly]
    private static void FlagsChanged(nint self, nint cmd, nint e) => Run(() => OfView(self)?.FlagsEvent(e));

    [UnmanagedCallersOnly]
    private static void ButtonDown(nint self, nint cmd, nint e) => Run(() => OfView(self)?.ButtonEvent(e, down: true));

    [UnmanagedCallersOnly]
    private static void ButtonUp(nint self, nint cmd, nint e) => Run(() => OfView(self)?.ButtonEvent(e, down: false));

    [UnmanagedCallersOnly]
    private static void Moved(nint self, nint cmd, nint e) => Run(() => OfView(self)?.MoveEvent(e));

    [UnmanagedCallersOnly]
    private static void Entered(nint self, nint cmd, nint e) => Run(() => OfView(self)?.Inside(true));

    /// <summary>
    /// The window's pointer shape as a cursor rect over the whole view. AppKit evaluates cursor rects whenever the pointer moves and
    /// when the window becomes key or main again, and replaces the cursor with the arrow where there are none; a bare
    /// <c>[NSCursor set]</c> only lasts until the next of those evaluations.
    /// </summary>
    [UnmanagedCallersOnly]
    private static void ResetCursorRects(nint self, nint cmd) => Run(() =>
    {
        if (OfView(self) is { } w && w.CursorRectShape is { } shape)
        {
            var bounds = Msg.Ret<CGRect>(self, ObjC.Sel("bounds"));
            Msg.Void(self, ObjC.Sel("addCursorRect:cursor:"), bounds, CocoaCursors.Resolve(shape));
        }
    });

    [UnmanagedCallersOnly]
    private static void Exited(nint self, nint cmd, nint e) => Run(() => OfView(self)?.Inside(false));

    [UnmanagedCallersOnly]
    private static void Scroll(nint self, nint cmd, nint e) => Run(() => OfView(self)?.ScrollEvent(e));

    // Touchpad gestures: NSResponder's magnifyWithEvent:, rotateWithEvent:, swipeWithEvent: and smartMagnifyWithEvent:.
    [UnmanagedCallersOnly]
    private static void Magnify(nint self, nint cmd, nint e) => Run(() => OfView(self)?.MagnifyEvent(e));

    [UnmanagedCallersOnly]
    private static void Rotate(nint self, nint cmd, nint e) => Run(() => OfView(self)?.RotateEvent(e));

    [UnmanagedCallersOnly]
    private static void Swipe(nint self, nint cmd, nint e) => Run(() => OfView(self)?.SwipeEvent(e));

    [UnmanagedCallersOnly]
    private static void SmartMagnify(nint self, nint cmd, nint e) => Run(() => OfView(self)?.SmartMagnifyEvent(e));

    // ----- view: text input -----

    [UnmanagedCallersOnly]
    private static void InsertText(nint self, nint cmd, nint text, nuint location, nuint length) => Run(() => OfView(self)?.Insert(ObjC.TextOf(text)));

    [UnmanagedCallersOnly]
    private static void SetMarkedText(nint self, nint cmd, nint text, nuint selLocation, nuint selLength, nuint replLocation, nuint replLength) =>
        Run(() => OfView(self)?.Mark(ObjC.TextOf(text), selLocation, selLength));

    [UnmanagedCallersOnly]
    private static void UnmarkText(nint self, nint cmd) => Run(() => OfView(self)?.Unmark());

    [UnmanagedCallersOnly]
    private static byte HasMarkedText(nint self, nint cmd) => OfView(self)?.HasMarked == true ? (byte)1 : (byte)0;

    [UnmanagedCallersOnly]
    private static NSRange SelectedRange(nint self, nint cmd) => OfView(self)?.SelectedRange ?? default;

    [UnmanagedCallersOnly]
    private static NSRange MarkedRange(nint self, nint cmd) => OfView(self)?.MarkedRange ?? new NSRange { Location = NSRange.NotFound };

    [UnmanagedCallersOnly]
    private static nint NoSubstring(nint self, nint cmd, nuint location, nuint length, nint actual) => 0;

    // The text content type of the focused field (NSTextContentType), which the system's password AutoFill reads; nil when no field is active.
    [UnmanagedCallersOnly]
    private static nint ContentType(nint self, nint cmd) => OfView(self)?.ContentType ?? 0;

    [UnmanagedCallersOnly]
    private static nint NoAttributes(nint self, nint cmd) => ObjC.Send(ObjC.Class("NSArray"), "array");

    [UnmanagedCallersOnly]
    private static CGRect CaretRect(nint self, nint cmd, nuint location, nuint length, nint actual) => OfView(self)?.CaretScreenRect() ?? default;

    [UnmanagedCallersOnly]
    private static nuint IndexForPoint(nint self, nint cmd, CGPoint point) => NSRange.NotFound;

    [UnmanagedCallersOnly]
    private static void DoCommand(nint self, nint cmd, nint selector)
    {
        // Editing commands (arrows, delete, return) reach the app as key events; nothing here needs the text system's reading of them.
    }

    // ----- delegate: application and window -----

    [UnmanagedCallersOnly]
    private static nuint ShouldTerminate(nint self, nint cmd, nint sender)
    {
        // The app decides when to leave; the system's quit becomes a QuitRequested event. NSTerminateCancel is 0.
        Run(() => CocoaBackend.Current?.Owner.RequestQuit());
        return 0;
    }

    // The event's direct object ('----') is the link as text.
    [UnmanagedCallersOnly]
    private static void GetUrlEvent(nint self, nint cmd, nint appleEvent, nint reply)
    {
        const uint KeyDirectObject = 0x2D2D2D2D;
        var descriptor = Msg.Obj(appleEvent, ObjC.Sel("paramDescriptorForKeyword:"), KeyDirectObject);
        var text = descriptor == 0 ? 0 : ObjC.Send(descriptor, "stringValue");
        if (text != 0)
        {
            var url = ObjC.ToManaged(text);
            Run(() => CocoaBackend.Current?.Owner.PostUrl(url));
        }
    }

    // Files the user opened with the app (double click, Open With, a drop on the Dock icon, `open -a`) arrive as an array of NSURL, at launch and
    // while running; AppKit sends links here as well when no Apple Event handler takes them. A file URL is a document, anything else a link.
    [UnmanagedCallersOnly]
    private static void OpenUrls(nint self, nint cmd, nint app, nint urls)
    {
        if (urls == 0)
        {
            return;
        }

        var count = (int)Math.Min((nint)Msg.Obj(urls, ObjC.Sel("count")), PlatformApp.MaxUrlLength);
        for (var i = 0; i < count && i < Shell.Documents.MaxPerLaunch; i++)
        {
            var url = Msg.Obj(urls, ObjC.Sel("objectAtIndex:"), (nint)i);
            if (url == 0)
            {
                continue;
            }

            if (Msg.Flag(url, ObjC.Sel("isFileURL")) != 0)
            {
                var path = ObjC.ToManaged(ObjC.Send(url, "path"));
                Run(() => CocoaBackend.Current?.Owner.PostDocument(path));
            }
            else
            {
                var link = ObjC.ToManaged(ObjC.Send(url, "absoluteString"));
                Run(() => CocoaBackend.Current?.Owner.PostUrl(link));
            }
        }
    }

    // Posted when the user logs out or the machine restarts or shuts down; the quit request follows through applicationShouldTerminate.
    [UnmanagedCallersOnly]
    private static void WillPowerOff(nint self, nint cmd, nint note) =>
        Run(() => CocoaBackend.Current?.Owner.Post(new PlatformEvent { Kind = PlatformEventKind.AppLifecycle, Lifecycle = AppLifecycleState.SessionEnding }));

    // Screens were added, removed, moved or rescaled (NSApplicationDelegate applicationDidChangeScreenParameters:).
    [UnmanagedCallersOnly]
    private static void ScreenParametersChanged(nint self, nint cmd, nint note) =>
        Run(() => CocoaBackend.Current?.Owner.Post(new PlatformEvent { Kind = PlatformEventKind.DisplaysChanged }));

    // A Dock click on a running app. The event tells the app; AppKit's own reopen (un-minimizing, ordering windows front) still runs.
    [UnmanagedCallersOnly]
    private static byte ShouldHandleReopen(nint self, nint cmd, nint app, byte hasVisible)
    {
        Run(() => CocoaBackend.Current?.Owner.Post(new PlatformEvent { Kind = PlatformEventKind.AppReopened, Focused = hasVisible != 0 }));
        return 1;
    }

    [UnmanagedCallersOnly]
    private static void QuitItem(nint self, nint cmd, nint sender) => Run(() => CocoaBackend.Current?.Owner.RequestQuit());

    [UnmanagedCallersOnly]
    private static byte WindowShouldClose(nint self, nint cmd, nint window)
    {
        // The app closes the window itself when it has handled the request.
        Run(() => CocoaBackend.ByWindow.GetValueOrDefault(window)?.CloseRequested());
        return 0;
    }

    [UnmanagedCallersOnly]
    private static void WindowDidResize(nint self, nint cmd, nint note) => Run(() => OfNotification(note)?.Refresh());

    [UnmanagedCallersOnly]
    private static void WindowDidBecomeKey(nint self, nint cmd, nint note) => Run(() => OfNotification(note)?.KeyChanged(true));

    [UnmanagedCallersOnly]
    private static void WindowDidResignKey(nint self, nint cmd, nint note) => Run(() => OfNotification(note)?.KeyChanged(false));

    [UnmanagedCallersOnly]
    private static void WindowDidMiniaturize(nint self, nint cmd, nint note) => Run(() => OfNotification(note)?.Miniaturized(true));

    [UnmanagedCallersOnly]
    private static void WindowDidDeminiaturize(nint self, nint cmd, nint note) => Run(() => OfNotification(note)?.Miniaturized(false));

    [UnmanagedCallersOnly]
    private static void WindowDidEnterFullScreen(nint self, nint cmd, nint note) => Run(() => OfNotification(note)?.FullscreenChanged(true));

    [UnmanagedCallersOnly]
    private static void WindowWillEnterFullScreen(nint self, nint cmd, nint note) => Run(() => OfNotification(note)?.WillEnterFullscreen());

    // Asked before every zoom, from the green button, a title-bar double click and zoom:. Yes always: the answer only lets the window note
    // that the sizes about to arrive belong to the animation.
    [UnmanagedCallersOnly]
    private static byte WindowShouldZoom(nint self, nint cmd, nint window, CGRect frame)
    {
        Run(() => CocoaBackend.ByWindow.GetValueOrDefault(window)?.WillZoom());
        return 1;
    }

    [UnmanagedCallersOnly]
    private static void WindowDidExitFullScreen(nint self, nint cmd, nint note) => Run(() => OfNotification(note)?.FullscreenChanged(false));

    // An exception cannot unwind through the Objective-C frames above, so it is parked for the next pump to throw.
    private static void Run(Action action)
    {
        try
        {
            action();
        }
        catch (Exception e)
        {
            CocoaBackend.Fail(e);
        }
    }
}
