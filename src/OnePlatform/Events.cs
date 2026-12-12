namespace OnePlatform;

/// <summary>A mouse or pointer button.</summary>
public enum MouseButton : byte
{
    /// <summary>The primary button (usually left).</summary>
    Left,

    /// <summary>The secondary button (usually right).</summary>
    Right,

    /// <summary>The wheel button.</summary>
    Middle,

    /// <summary>The first extra button (usually "back").</summary>
    Back,

    /// <summary>The second extra button (usually "forward").</summary>
    Forward,
}

/// <summary>Modifier keys held while an event happened.</summary>
[Flags]
public enum KeyModifiers : byte
{
    /// <summary>No modifier.</summary>
    None = 0,

    /// <summary>Either Shift key.</summary>
    Shift = 1,

    /// <summary>Either Control key.</summary>
    Control = 2,

    /// <summary>Either Alt key.</summary>
    Alt = 4,

    /// <summary>Either Meta (Windows, Command, Super) key.</summary>
    Meta = 8,

    /// <summary>Caps Lock is on.</summary>
    CapsLock = 16,

    /// <summary>Num Lock is on.</summary>
    NumLock = 32,
}

/// <summary>A button on the standard gamepad layout. Names follow the physical position, so South is A on an Xbox pad and Cross on a PlayStation pad.</summary>
public enum GamepadButton : byte
{
    /// <summary>Bottom face button (A, Cross).</summary>
    South,

    /// <summary>Right face button (B, Circle).</summary>
    East,

    /// <summary>Left face button (X, Square).</summary>
    West,

    /// <summary>Top face button (Y, Triangle).</summary>
    North,

    /// <summary>Left shoulder bumper.</summary>
    LeftShoulder,

    /// <summary>Right shoulder bumper.</summary>
    RightShoulder,

    /// <summary>Back, Select, Share or View.</summary>
    Back,

    /// <summary>Start, Options or Menu.</summary>
    Start,

    /// <summary>The central logo button (Guide, PS, Home).</summary>
    Guide,

    /// <summary>Left stick pressed in.</summary>
    LeftStick,

    /// <summary>Right stick pressed in.</summary>
    RightStick,

    /// <summary>Directional pad up.</summary>
    DPadUp,

    /// <summary>Directional pad down.</summary>
    DPadDown,

    /// <summary>Directional pad left.</summary>
    DPadLeft,

    /// <summary>Directional pad right.</summary>
    DPadRight,

    /// <summary>An extra button (Share on Xbox Series, Mute on DualSense, Capture on Switch).</summary>
    Misc1,

    /// <summary>The touchpad pressed in.</summary>
    Touchpad,

    /// <summary>First back paddle.</summary>
    Paddle1,

    /// <summary>Second back paddle.</summary>
    Paddle2,

    /// <summary>Third back paddle.</summary>
    Paddle3,

    /// <summary>Fourth back paddle.</summary>
    Paddle4,
}

/// <summary>An analog axis on the standard gamepad layout. Sticks run from -1 to 1 with up and left negative, as in screen coordinates; triggers run from 0 to 1.</summary>
public enum GamepadAxis : byte
{
    /// <summary>Left stick horizontal; right is positive.</summary>
    LeftX,

    /// <summary>Left stick vertical; down is positive.</summary>
    LeftY,

    /// <summary>Right stick horizontal; right is positive.</summary>
    RightX,

    /// <summary>Right stick vertical; down is positive.</summary>
    RightY,

    /// <summary>Left trigger, 0 released to 1 fully pressed.</summary>
    LeftTrigger,

    /// <summary>Right trigger, 0 released to 1 fully pressed.</summary>
    RightTrigger,
}

/// <summary>
/// What happened. Poll events with <see cref="PlatformApp.TryGetEvent"/>; an app reads them once per frame.
/// </summary>
public enum PlatformEventKind : byte
{
    /// <summary>No event.</summary>
    None,

    /// <summary>The application was asked to quit (session end, <see cref="PlatformApp.RequestQuit"/>).</summary>
    QuitRequested,

    /// <summary>The user asked to close a window. The window stays open until the app closes it.</summary>
    WindowCloseRequested,

    /// <summary>A window's size in pixels changed.</summary>
    WindowResized,

    /// <summary>A window's content scale changed.</summary>
    WindowScaleChanged,

    /// <summary>A window gained or lost input focus.</summary>
    WindowFocusChanged,

    /// <summary>A key went down (or auto-repeated, see <see cref="PlatformEvent.IsRepeat"/>).</summary>
    KeyDown,

    /// <summary>A key went up.</summary>
    KeyUp,

    /// <summary>Text was typed. <see cref="PlatformEvent.Text"/> holds it.</summary>
    TextInput,

    /// <summary>
    /// An input method is composing text that is not final yet. <see cref="PlatformEvent.Text"/> is the whole pre-edit string (empty when
    /// the composition ended or was cancelled) and <see cref="PlatformEvent.CursorStart"/>/<see cref="PlatformEvent.CursorEnd"/> mark the
    /// highlighted part. The finished text arrives as <see cref="TextInput"/>.
    /// </summary>
    TextComposition,

    /// <summary>The pointer moved to <see cref="PlatformEvent.X"/>, <see cref="PlatformEvent.Y"/>.</summary>
    PointerMoved,

    /// <summary>A pointer button went down.</summary>
    PointerButtonDown,

    /// <summary>A pointer button went up.</summary>
    PointerButtonUp,

    /// <summary>The wheel turned; <see cref="PlatformEvent.DeltaX"/> and <see cref="PlatformEvent.DeltaY"/> are in notches, positive Y away from the user.</summary>
    PointerWheel,

    /// <summary>Raw pointer motion in pixels, sent while the cursor is locked.</summary>
    PointerRelativeMotion,

    /// <summary>The pointer entered or left a window; see <see cref="PlatformEvent.Focused"/>.</summary>
    PointerInside,

    /// <summary>A gamepad was connected.</summary>
    GamepadConnected,

    /// <summary>A gamepad was removed.</summary>
    GamepadDisconnected,

    /// <summary>A gamepad button went down.</summary>
    GamepadButtonDown,

    /// <summary>A gamepad button went up.</summary>
    GamepadButtonUp,

    /// <summary>A gamepad axis changed.</summary>
    GamepadAxisMoved,

    /// <summary>A finger touched the window. <see cref="PlatformEvent.TouchId"/> names the finger until it lifts; <see cref="PlatformEvent.X"/>/<see cref="PlatformEvent.Y"/> are in window pixels.</summary>
    TouchDown,

    /// <summary>A finger that is down moved.</summary>
    TouchMove,

    /// <summary>A finger lifted.</summary>
    TouchUp,

    /// <summary>The system took a finger away (a gesture of its own, or the window lost the surface). Treat it as a lift that must not activate anything.</summary>
    TouchCancel,

    /// <summary>The app moved between foreground and background, or the system is short of memory; see <see cref="PlatformEvent.Lifecycle"/>.</summary>
    AppLifecycle,

    /// <summary>The area of the window that is free of cut-outs and system bars changed; see <see cref="PlatformEvent.Insets"/>.</summary>
    SafeAreaChanged,

    /// <summary>The window's drawing surface is gone (the app went to the background, or the system is rebuilding the window). Release every swapchain made on it before the next frame.</summary>
    SurfaceLost,

    /// <summary>The window has a drawing surface again; <see cref="Window.NativeHandle"/> names the new one. Make a new swapchain.</summary>
    SurfaceCreated,

    /// <summary>The user pressed the system's back gesture or button. An app that handles it should not also leave.</summary>
    BackRequested,

    /// <summary>The window system ended a popup that held a grab, usually because the user clicked outside it. The popup is closed; its <see cref="PlatformEvent.WindowId"/> says which.</summary>
    PopupDismissed,

    /// <summary>
    /// The soft keyboard appeared, moved or went away. <see cref="PlatformEvent.Height"/> is how far it covers the window from the bottom edge in
    /// pixels (0 when hidden); <see cref="Window.KeyboardHeight"/> holds the same value. Lay content out above it.
    /// </summary>
    KeyboardChanged,

    /// <summary>The device was turned; <see cref="PlatformEvent.Orientation"/> says how it is held now. A <see cref="WindowResized"/> event comes with it.</summary>
    OrientationChanged,

    /// <summary>
    /// The user asked for a context menu: a right click (or a control-click on macOS), the Menu key or Shift+F10, on every backend that has
    /// the input. <see cref="PlatformEvent.X"/> and <see cref="PlatformEvent.Y"/> are the pointer's place in window pixels, or NaN when the
    /// keyboard asked: open the menu at the caret or the focused item then. A click's <see cref="PointerButtonDown"/> and a key's
    /// <see cref="KeyDown"/> still arrive first, unchanged.
    /// </summary>
    ContextMenuRequested,

    /// <summary>The user changed a system setting that <see cref="PlatformApp.Appearance"/> reports (color scheme, motion, contrast, text size, accent color, pointing devices). Read the property for the new values.</summary>
    AppearanceChanged,

    /// <summary>
    /// A drag from another program entered a window that set <see cref="Window.AcceptDrops"/>. <see cref="PlatformEvent.Drag"/> describes it,
    /// <see cref="PlatformEvent.X"/> and <see cref="PlatformEvent.Y"/> are where it is. Answer with <see cref="DragOffer.Accept"/>.
    /// </summary>
    DragEnter,

    /// <summary>The drag moved over the window (also sent while it is held still on Windows and macOS); same fields as <see cref="DragEnter"/>. Answer again with <see cref="DragOffer.Accept"/> when the answer changed.</summary>
    DragOver,

    /// <summary>The drag left the window or was cancelled. <see cref="PlatformEvent.Drag"/> is the offer that ended.</summary>
    DragLeave,

    /// <summary>The user released the drag over the window. Read the data from <see cref="PlatformEvent.Drag"/> and call <see cref="DragOffer.Finish"/>.</summary>
    Drop,

    /// <summary>
    /// A link for one of the app's URL schemes was opened: <see cref="PlatformEvent.Text"/> holds it. It comes from a launch argument, a later
    /// launch handed over by single-instance, the system's own deep-link delivery (an Apple Event, an Android intent, <c>openURL</c> on iOS),
    /// or <see cref="PlatformApp.PostUrl"/>. Links given at launch arrive as the first events. Treat the text as untrusted input.
    /// </summary>
    UrlOpened,

    /// <summary>
    /// The system asked the app to open a file: <see cref="PlatformEvent.Document"/> holds it. It comes from a launch argument, a later launch
    /// handed over by single-instance, the system's own delivery (an Apple Event, an <c>ACTION_VIEW</c> or <c>ACTION_SEND</c> intent,
    /// <c>openURL</c> with a file on iOS) or <see cref="PlatformApp.PostDocument(string)"/>. Documents given at launch arrive as the first events.
    /// Desktop launch arguments are read only when <see cref="PlatformOptions.OpenDocuments"/> is set.
    /// </summary>
    DocumentOpened,

    /// <summary>A screen was connected, disconnected or changed its position, size or scale. Read <see cref="PlatformApp.GetDisplays"/> (and <see cref="PlatformApp.GetWorkAreas"/>) again. Posted on Wayland, X11 (RandR), Windows and macOS.</summary>
    DisplaysChanged,

    /// <summary>
    /// The user asked for the app again while it was already running: a click on its Dock icon on macOS (<c>applicationShouldHandleReopen:hasVisibleWindows:</c>).
    /// <see cref="PlatformEvent.Focused"/> is true when the app has a window on screen. An app whose windows are hidden shows one in answer; a menu-bar app
    /// may do nothing. Posted on macOS only.
    /// </summary>
    AppReopened,

    /// <summary>
    /// A touchpad gesture began, moved or ended; <see cref="PlatformEvent.Gesture"/> says which gesture and <see cref="PlatformEvent.GesturePhase"/> where
    /// it is. These are not touch-screen contacts (see <see cref="TouchDown"/>): a touchpad moves the pointer, so <see cref="PlatformEvent.X"/> and
    /// <see cref="PlatformEvent.Y"/> are where the pointer is. <see cref="Window.TouchpadGestures"/> says which gestures the window system can deliver.
    /// </summary>
    TouchpadGesture,

    /// <summary>
    /// The system wrote a value into one of the fields given to <see cref="Window.SetAutofillFields"/>: <see cref="PlatformEvent.FieldId"/> is the field
    /// and <see cref="PlatformEvent.Text"/> the value (for a toggle <c>"true"</c> or <c>"false"</c>). Set it as if the user typed it, and raise the
    /// field's input and change events. <see cref="Window.Autofill"/> says whether the system does this at all.
    /// </summary>
    AutofillFill,

    /// <summary>
    /// Sleep, wake, screen lock, user idle or active, or mains and battery changed; <see cref="PlatformEvent.PowerKind"/> says which. Sent only
    /// after the application first read <see cref="PlatformApp.Power"/>.
    /// </summary>
    Power,
}

/// <summary>Which touchpad gesture a <see cref="PlatformEventKind.TouchpadGesture"/> event reports.</summary>
public enum GestureKind : byte
{
    /// <summary>Not a gesture.</summary>
    None,

    /// <summary>
    /// Two (or more) fingers moving together or apart, and turning. <see cref="PlatformEvent.GestureScale"/> and <see cref="PlatformEvent.GestureRotation"/>
    /// are totals since the begin event; <see cref="PlatformEvent.DeltaX"/>/<see cref="PlatformEvent.DeltaY"/> is how far the centre moved since the previous event.
    /// </summary>
    Pinch,

    /// <summary>
    /// Several fingers sliding together. <see cref="PlatformEvent.DeltaX"/>/<see cref="PlatformEvent.DeltaY"/> is the movement since the previous
    /// event in pixels. macOS reports a swipe as one event (phase <see cref="GesturePhase.Update"/>) whose delta is a direction, -1, 0 or 1 on each axis.
    /// </summary>
    Swipe,

    /// <summary>Fingers resting on the touchpad without moving, as a press to stop a kinetic scroll. Begin and end only; <see cref="GesturePhase.Cancel"/> when they moved on to something else.</summary>
    Hold,

    /// <summary>A two-finger double tap (macOS "smart zoom"): the user asks to zoom to the content under the pointer or back. One event, phase <see cref="GesturePhase.Update"/>.</summary>
    SmartMagnify,
}

/// <summary>Where a touchpad gesture is.</summary>
public enum GesturePhase : byte
{
    /// <summary>The fingers landed and the system recognised the gesture.</summary>
    Begin,

    /// <summary>The gesture moved, or (for a one-shot gesture) happened.</summary>
    Update,

    /// <summary>The fingers lifted and the gesture is complete.</summary>
    End,

    /// <summary>The system took the gesture back (another program took over, the window lost the pointer). Undo or settle the change; do not treat it as a commit.</summary>
    Cancel,
}

/// <summary>The touchpad gestures a window can receive, from <see cref="Window.TouchpadGestures"/>.</summary>
[Flags]
public enum GestureSupport : byte
{
    /// <summary>The window system delivers none: a pinch arrives, if at all, as a wheel turn with Control held (Windows does this).</summary>
    None = 0,

    /// <summary><see cref="GestureKind.Pinch"/>, with scale and rotation.</summary>
    Pinch = 1,

    /// <summary><see cref="GestureKind.Swipe"/>.</summary>
    Swipe = 2,

    /// <summary><see cref="GestureKind.Hold"/>.</summary>
    Hold = 4,

    /// <summary><see cref="GestureKind.SmartMagnify"/>.</summary>
    SmartMagnify = 8,
}

/// <summary>What <see cref="PlatformEventKind.AppLifecycle"/> reports.</summary>
public enum AppLifecycleState : byte
{
    /// <summary>The app is in the foreground and interactive.</summary>
    Resumed,

    /// <summary>The app left the foreground. Stop simulating and playing sound; state stays in memory.</summary>
    Paused,

    /// <summary>The system wants memory back: drop caches that can be rebuilt.</summary>
    LowMemory,

    /// <summary>
    /// The user is logging out or the machine is shutting down (<c>WM_QUERYENDSESSION</c>, <c>applicationShouldTerminate</c>, logind's
    /// <c>PrepareForShutdown</c>). Save state now; a <see cref="PlatformEventKind.QuitRequested"/> event follows where the system also asks to quit.
    /// </summary>
    SessionEnding,
}

/// <summary>Distances in pixels from each edge of a window.</summary>
/// <param name="Left">From the left edge.</param>
/// <param name="Top">From the top edge.</param>
/// <param name="Right">From the right edge.</param>
/// <param name="Bottom">From the bottom edge.</param>
public readonly record struct EdgeInsets(int Left, int Top, int Right, int Bottom);

/// <summary>A rectangle in window pixels, with the origin at the window's top-left corner.</summary>
/// <param name="X">Left edge.</param>
/// <param name="Y">Top edge.</param>
/// <param name="Width">Width.</param>
/// <param name="Height">Height.</param>
public readonly record struct GestureRegion(int X, int Y, int Width, int Height)
{
    /// <summary>Whether the rectangle covers anything.</summary>
    public bool IsEmpty => Width <= 0 || Height <= 0;
}

/// <summary>Screen edges, for the system gestures that start from one.</summary>
[Flags]
public enum ScreenEdges : byte
{
    /// <summary>No edge.</summary>
    None = 0,

    /// <summary>The left edge.</summary>
    Left = 1,

    /// <summary>The top edge.</summary>
    Top = 2,

    /// <summary>The right edge.</summary>
    Right = 4,

    /// <summary>The bottom edge.</summary>
    Bottom = 8,
}

/// <summary>
/// One input or lifecycle event. Every source (OS, gamepad devices, synthetic injection) produces the same shape, and only the fields
/// listed for the event's kind are meaningful. Positions and sizes are in physical pixels.
/// </summary>
public readonly record struct PlatformEvent
{
    /// <summary>What happened. It decides which of the other properties mean anything; each is documented with the kinds it is read for.</summary>
    public PlatformEventKind Kind { get; init; }

    /// <summary>The window the event belongs to, or 0 for events that have none (gamepads, quit).</summary>
    public int WindowId { get; init; }

    /// <summary>The physical key for key events.</summary>
    public Key Key { get; init; }

    /// <summary>Modifiers held at the time, for key and pointer events.</summary>
    public KeyModifiers Modifiers { get; init; }

    /// <summary>True when a <see cref="PlatformEventKind.KeyDown"/> is auto-repeat of a key already held.</summary>
    public bool IsRepeat { get; init; }

    /// <summary>The typed text for <see cref="PlatformEventKind.TextInput"/>: one or more complete Unicode characters.</summary>
    public string? Text { get; init; }

    /// <summary>For <see cref="PlatformEventKind.TextComposition"/>: UTF-16 index in <see cref="Text"/> where the input method's cursor or highlight starts, or -1 when it asks for no cursor.</summary>
    public int CursorStart { get; init; }

    /// <summary>For <see cref="PlatformEventKind.TextComposition"/>: UTF-16 index where the cursor or highlight ends (equal to <see cref="CursorStart"/> for a plain caret), or -1.</summary>
    public int CursorEnd { get; init; }

    /// <summary>Pointer x in window pixels.</summary>
    public float X { get; init; }

    /// <summary>Pointer y in window pixels.</summary>
    public float Y { get; init; }

    /// <summary>Horizontal wheel or relative motion amount.</summary>
    public float DeltaX { get; init; }

    /// <summary>Vertical wheel or relative motion amount.</summary>
    public float DeltaY { get; init; }

    /// <summary>The button for pointer button events.</summary>
    public MouseButton Button { get; init; }

    /// <summary>Window width in pixels for <see cref="PlatformEventKind.WindowResized"/>.</summary>
    public int Width { get; init; }

    /// <summary>Window height in pixels for <see cref="PlatformEventKind.WindowResized"/>.</summary>
    public int Height { get; init; }

    /// <summary>Content scale for <see cref="PlatformEventKind.WindowScaleChanged"/>.</summary>
    public float Scale { get; init; }

    /// <summary>True for gained focus or pointer entered, false for lost or left.</summary>
    public bool Focused { get; init; }

    /// <summary>The gamepad for gamepad events. Ids are never reused within one run.</summary>
    public int GamepadId { get; init; }

    /// <summary>The button for gamepad button events.</summary>
    public GamepadButton GamepadButton { get; init; }

    /// <summary>The axis for <see cref="PlatformEventKind.GamepadAxisMoved"/>.</summary>
    public GamepadAxis GamepadAxis { get; init; }

    /// <summary>The new axis value for <see cref="PlatformEventKind.GamepadAxisMoved"/>.</summary>
    public float Value { get; init; }

    /// <summary>
    /// The finger for touch events. Ids are small integers, numbered by the library from 0 in the order fingers land and reused once a
    /// finger lifts; they are not the identifiers the operating system or compositor gives its contacts.
    /// </summary>
    public int TouchId { get; init; }

    /// <summary>How hard the finger presses, 0 to 1, for touch events; 1 where the screen cannot tell.</summary>
    public float Pressure { get; init; }

    /// <summary>What happened for <see cref="PlatformEventKind.Power"/>.</summary>
    public PowerEventKind PowerKind { get; init; }

    /// <summary>For <see cref="PowerEventKind.PowerSourceChanged"/>: the new source.</summary>
    public PowerSource PowerSource { get; init; }

    /// <summary>What happened for <see cref="PlatformEventKind.AppLifecycle"/>.</summary>
    public AppLifecycleState Lifecycle { get; init; }

    /// <summary>The safe area for <see cref="PlatformEventKind.SafeAreaChanged"/>: how far content must stay from each edge.</summary>
    public EdgeInsets Insets { get; init; }

    /// <summary>
    /// What made a pointer or touch event: <see cref="PointerKind.Touch"/> for the touch kinds unless the backend says it was a pen, and
    /// <see cref="PointerKind.Mouse"/> for the pointer kinds. A mouse edge made from the first finger (<see cref="PlatformOptions.TouchEmulatesPointer"/>)
    /// says <see cref="PointerKind.Touch"/> (or <see cref="PointerKind.Pen"/>), as the Pointer Events specification does.
    /// </summary>
    public PointerKind PointerType { get; init; }

    /// <summary>
    /// For touch events and for pointer events made from a finger: whether this is the primary pointer, the first finger down since no finger was
    /// down (the one whose events also drive the mouse pointer). A mouse is always primary.
    /// </summary>
    public bool IsPrimary { get; init; }

    /// <summary>
    /// When the library received a touch or pointer event, in milliseconds on a monotonic clock that starts at an arbitrary point (the same clock
    /// for every event, so differences are real durations: use them to tell a long press from a tap). 0 for other kinds.
    /// </summary>
    public long TimestampMs { get; init; }

    /// <summary>The field for <see cref="PlatformEventKind.AutofillFill"/>: the id given in <see cref="AutofillField.Id"/>.</summary>
    public int FieldId { get; init; }

    /// <summary>The gesture for <see cref="PlatformEventKind.TouchpadGesture"/>.</summary>
    public GestureKind Gesture { get; init; }

    /// <summary>Where the gesture is, for <see cref="PlatformEventKind.TouchpadGesture"/>.</summary>
    public GesturePhase GesturePhase { get; init; }

    /// <summary>How many fingers are on the touchpad, for <see cref="PlatformEventKind.TouchpadGesture"/>; 0 when the system does not say (macOS).</summary>
    public int Fingers { get; init; }

    /// <summary>For a <see cref="GestureKind.Pinch"/>: the size of the pinch relative to its start, 1 at <see cref="GesturePhase.Begin"/>, above 1 as the fingers spread. A product, so two events that each double it make 4.</summary>
    public float GestureScale { get; init; }

    /// <summary>For a <see cref="GestureKind.Pinch"/>: how far the fingers turned since the begin event, in degrees, positive clockwise.</summary>
    public float GestureRotation { get; init; }

    /// <summary>How the device is held, for <see cref="PlatformEventKind.OrientationChanged"/>.</summary>
    public ScreenOrientation Orientation { get; init; }

    /// <summary>The drag for <see cref="PlatformEventKind.DragEnter"/>, <see cref="PlatformEventKind.DragOver"/>, <see cref="PlatformEventKind.DragLeave"/> and <see cref="PlatformEventKind.Drop"/>: the same object for the whole drag.</summary>
    public DragOffer? Drag { get; init; }

    /// <summary>The document for <see cref="PlatformEventKind.DocumentOpened"/>. The reader owns it and disposes it when done.</summary>
    public Shell.OpenedDocument? Document { get; init; }
}
