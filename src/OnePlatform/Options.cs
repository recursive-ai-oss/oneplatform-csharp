namespace OnePlatform;

/// <summary>Which windowing system a <see cref="PlatformApp"/> talks to.</summary>
public enum PlatformBackendKind : byte
{
    /// <summary>Pick the best one available: Android on a phone, otherwise Wayland, then X11, then headless.</summary>
    Auto,

    /// <summary>Windows are plain in-memory objects with no operating-system window. Events come only from injection.</summary>
    Headless,

    /// <summary>Wayland through libwayland-client.</summary>
    Wayland,

    /// <summary>X11 through Xlib.</summary>
    X11,

    /// <summary>Win32.</summary>
    Win32,

    /// <summary>A web page: the window is a canvas element and the platform is the browser.</summary>
    Browser,
    /// <summary>Cocoa (AppKit) on macOS.</summary>
    Cocoa,
    /// <summary>Android through the NDK: a native activity with touch, lifecycle and a Vulkan surface.</summary>
    Android,

    /// <summary>iOS through UIKit: a scene with touch, lifecycle, a soft keyboard and a Metal layer.</summary>
    Ios,
}

/// <summary>The kind of native window system handles in a <see cref="NativeWindowHandle"/>.</summary>
public enum NativeWindowKind : byte
{
    /// <summary>No native window (headless).</summary>
    None,

    /// <summary>Wayland: <see cref="NativeWindowHandle.Display"/> is the wl_display*, <see cref="NativeWindowHandle.Window"/> the wl_surface*.</summary>
    Wayland,

    /// <summary>X11: <see cref="NativeWindowHandle.Display"/> is the Display*, <see cref="NativeWindowHandle.Window"/> the X Window id.</summary>
    X11,

    /// <summary>Win32: <see cref="NativeWindowHandle.Display"/> is the HINSTANCE, <see cref="NativeWindowHandle.Window"/> the HWND.</summary>
    Win32,

    /// <summary>A canvas element of a web page; the swapchain finds it by id.</summary>
    Browser,
    /// <summary>Cocoa: <see cref="NativeWindowHandle.Display"/> is the NSWindow*, <see cref="NativeWindowHandle.Window"/> the CAMetalLayer* of its content view.</summary>
    Cocoa,
    /// <summary>Android: <see cref="NativeWindowHandle.Display"/> is 0, <see cref="NativeWindowHandle.Window"/> the ANativeWindow*. The pointer is valid until a <see cref="PlatformEventKind.SurfaceLost"/> event has been handled.</summary>
    Android,

    /// <summary>Metal (macOS and iOS): <see cref="NativeWindowHandle.Display"/> is 0, <see cref="NativeWindowHandle.Window"/> the <c>CAMetalLayer*</c> of the window's view. It lives as long as the window.</summary>
    MetalLayer,
}

/// <summary>The raw handles a graphics API needs to create a presentable surface for a window.</summary>
/// <param name="Kind">Which window system the handles belong to.</param>
/// <param name="Display">The display or instance handle; see <see cref="NativeWindowKind"/>.</param>
/// <param name="Window">The window or surface handle; see <see cref="NativeWindowKind"/>.</param>
public readonly record struct NativeWindowHandle(NativeWindowKind Kind, nint Display, nint Window);

/// <summary>Options for <see cref="PlatformApp.Create"/>.</summary>
public sealed record PlatformOptions
{
    /// <summary>The backend to use. <see cref="PlatformBackendKind.Auto"/> falls back to headless when no display is reachable.</summary>
    public PlatformBackendKind Backend { get; init; } = PlatformBackendKind.Auto;

    /// <summary>
    /// The display to connect to: an X display name such as <c>:1</c>, or a Wayland socket name such as <c>wayland-1</c>. When null the
    /// DISPLAY and WAYLAND_DISPLAY environment variables of the process decide. With <see cref="PlatformBackendKind.Auto"/> a name with a
    /// colon and no slash selects X11, any other name selects Wayland. An X11 connection made by name with no DISPLAY set sets DISPLAY
    /// for the process to that name, for the native libraries that read it (graphics drivers).
    /// </summary>
    public string? DisplayName { get; init; }

    /// <summary>Radial dead zone applied to gamepad sticks, as a fraction of full travel.</summary>
    public float StickDeadZone { get; init; } = 0.1f;

    /// <summary>Dead zone applied to gamepad triggers, as a fraction of full travel.</summary>
    public float TriggerDeadZone { get; init; } = 0.03f;

    /// <summary>Whether to look for real gamepad devices. Tests that only want injected pads turn this off.</summary>
    public bool EnableGamepadDevices { get; init; } = true;

    /// <summary>
    /// Whether the first finger on the screen also drives the pointer (move, left button down and up), so apps written for a mouse work
    /// with a finger. Touch events are posted either way. Turn it off for an app that handles touch itself.
    /// </summary>
    public bool TouchEmulatesPointer { get; init; } = true;

    /// <summary>
    /// Wayland: use the compositor's server-side decorations (xdg-decoration) when it offers them. False never binds the protocol, so every
    /// decorated window gets the client-side frame; tests and compositors with poor server-side frames use it.
    /// </summary>
    public bool UseServerDecorations { get; init; } = true;

    /// <summary>
    /// macOS: run as a menu-bar-only app (<c>NSApplicationActivationPolicyAccessory</c>): no Dock icon and no app menu in the menu bar,
    /// and the app is not in the Cmd-Tab switcher, though its windows can still take focus when shown. For tray-icon tools and overlays.
    /// The keyboard shortcuts of the standard Edit menu still work in focused windows. Ignored on other systems.
    /// </summary>
    public bool AccessoryApp { get; init; }

    /// <summary>
    /// The URL schemes the app handles (<c>myapp</c> for <c>myapp:open</c>). Arguments of this process that start with one of them are posted as
    /// <see cref="PlatformEventKind.UrlOpened"/> events when the app is created, which is how a link reaches an app the system had to start.
    /// </summary>
    public IReadOnlyList<string> UrlSchemes { get; init; } = [];

    /// <summary>
    /// Whether the app opens documents. When set, arguments of this process that are existing files (paths or <c>file:</c> URIs, which is how a
    /// desktop entry's <c>%F</c>/<c>%U</c> or a Windows association passes them) are posted as <see cref="PlatformEventKind.DocumentOpened"/>
    /// events when the app is created, and files in a later launch's hand-over (<see cref="PlatformApp.PostActivation"/>) are documents instead
    /// of links. The system's own delivery on macOS and the phones needs no option. Off by default so an ordinary argument that names a file is not taken for one.
    /// </summary>
    public bool OpenDocuments { get; init; }
}

/// <summary>Options for <see cref="PlatformApp.CreateWindow"/>.</summary>
public sealed record WindowOptions
{
    /// <summary>The window title.</summary>
    public string Title { get; init; } = "oneplatform";

    /// <summary>
    /// Initial client width in physical pixels, the unit of <see cref="Window.Width"/>, on every system: a window made 400 pixels wide on a
    /// screen with <see cref="Window.Scale"/> 2 is 200 logical units wide and reports 400. Where the scale is known only after the window
    /// is shown (Wayland), the window keeps this many pixels once it learns it. A size the window system chooses (maximized, tiled, restored
    /// from <see cref="Placement"/>) replaces it.
    /// </summary>
    public int Width { get; init; } = 1280;

    /// <summary>Initial client height in physical pixels; see <see cref="Width"/>.</summary>
    public int Height { get; init; } = 720;

    /// <summary>Whether the user can resize the window.</summary>
    public bool Resizable { get; init; } = true;

    /// <summary>Start in fullscreen.</summary>
    public bool Fullscreen { get; init; }

    /// <summary>
    /// Give the window a CPU-drawn surface (see <see cref="Window.FillSolid"/>). Wayland only shows a window once it has content,
    /// so tests and tools with no GPU surface set this. Leave it off when a GPU swapchain presents to the window.
    /// </summary>
    public bool SoftwareSurface { get; init; }

    /// <summary>
    /// Reads <see cref="Width"/>, <see cref="Height"/> and the four size limits as logical units (96 to the inch, like CSS pixels) instead
    /// of physical pixels. Each is multiplied by the window's <see cref="Window.Scale"/>: on Windows the scale of the monitor the window
    /// opens on (the parent's, for a dialog), on X11 the desktop's scale, on macOS points as they are (the system's own unit), and on
    /// Wayland the logical size is kept when the compositor announces the scale after the window is shown. A window made 400 wide on a
    /// scale-2 screen is 800 pixels wide and reports <see cref="Window.Width"/> 800. Off by default, which is the physical-pixel rule
    /// above. Ignored when <see cref="Placement"/> is set, whose size is in pixels; fractional results round to the nearest pixel.
    /// </summary>
    public bool SizeInLogicalUnits { get; init; }

    /// <summary>
    /// Where to put the window and how to show it, usually read from an earlier window's <see cref="Window.Placement"/>. When set it
    /// replaces <see cref="Width"/>, <see cref="Height"/> and <see cref="Fullscreen"/>; a position the connected screens would not show is
    /// moved onto one. Where the window system places windows itself (Wayland, phones, browsers) only size and state apply.
    /// </summary>
    public WindowPlacement? Placement { get; init; }

    /// <summary>The application id: on Wayland the <c>app_id</c> the compositor matches to the app's <c>.desktop</c> file, on X11 the class of <c>WM_CLASS</c>.</summary>
    public string AppId { get; init; } = "oneplatform";

    /// <summary>Who draws the frame. Applies to ordinary and dialog windows; overlays and popups never have one.</summary>
    public DecorationPreference Decorations { get; init; } = DecorationPreference.Auto;

    /// <summary>Smallest client size in pixels (logical units with <see cref="SizeInLogicalUnits"/>) the user may resize to; 0 for no limit.</summary>
    public int MinWidth { get; init; }

    /// <summary>Smallest client size in pixels (logical units with <see cref="SizeInLogicalUnits"/>) the user may resize to; 0 for no limit.</summary>
    public int MinHeight { get; init; }

    /// <summary>Largest client size in pixels (logical units with <see cref="SizeInLogicalUnits"/>) the user may resize to; 0 for no limit.</summary>
    public int MaxWidth { get; init; }

    /// <summary>Largest client size in pixels (logical units with <see cref="SizeInLogicalUnits"/>) the user may resize to; 0 for no limit.</summary>
    public int MaxHeight { get; init; }

    /// <summary>Makes this window a dialog of another one (<c>xdg_toplevel.set_parent</c>, <c>WM_TRANSIENT_FOR</c>). It stays above its parent and follows it.</summary>
    public Window? Parent { get; init; }

    /// <summary>
    /// Asks for a window whose background can be see-through: pixels with alpha below 1 show what is behind the window. Drawn pixels are
    /// <b>premultiplied</b> (<see cref="Window.PresentPixels(ReadOnlySpan{byte}, int, int)"/> and <see cref="Window.FillSolid"/> take color channels already scaled by alpha).
    /// Use it with <see cref="DecorationPreference.None"/> for a frameless window that draws its own rounded or shaped outline. Wayland and macOS
    /// composite alpha always; X11 needs a compositing manager and a 32-bit visual; Windows needs <see cref="DecorationPreference.None"/> (the
    /// window is layered, so the system frame would be lost) and shows CPU pixels (<see cref="Window.CanPresentPixels"/>), while a GPU swapchain
    /// on a layered window needs the graphics layer's own composition support. Backends that cannot (Android, iOS, the browser) make
    /// <see cref="PlatformApp.CreateWindow"/> throw. Check <see cref="Window.IsTransparent"/> afterwards.
    /// </summary>
    public bool Transparent { get; init; }

    /// <summary>Phones and tablets: whether the status bar, navigation bar and home indicator are shown. The default is <see cref="SystemBars.Visible"/>; desktop windows ignore it.</summary>
    public SystemBars SystemBars { get; init; }

    /// <summary>Phones and tablets: the colour of the status bar's icons and text; see <see cref="SystemBarStyle"/>. Desktop windows ignore it.</summary>
    public SystemBarStyle SystemBarStyle { get; init; }

    /// <summary>Makes this a keep-on-top overlay window instead of an ordinary one; see <see cref="OverlayOptions"/>.</summary>
    public OverlayOptions? Overlay { get; init; }
}
