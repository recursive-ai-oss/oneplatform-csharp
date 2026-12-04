namespace OnePlatform;

/// <summary>How a window wants its frame (title bar and borders) drawn.</summary>
public enum DecorationPreference : byte
{
    /// <summary>The window system draws the frame when it can (server-side decorations on Wayland, the window manager on X11); where it cannot, the platform layer draws a simple one.</summary>
    Auto,

    /// <summary>The platform layer draws the frame itself even where the window system could: a title bar with minimize, maximize and close, and resize borders. Wayland only; X11 always uses the window manager.</summary>
    ClientSide,

    /// <summary>No frame at all. The window cannot be moved or resized by the user unless the program calls <see cref="Window.StartMove"/> and <see cref="Window.StartResize"/>.</summary>
    None,
}

/// <summary>Who draws a window's frame right now.</summary>
public enum DecorationKind : byte
{
    /// <summary>There is no frame.</summary>
    None,

    /// <summary>The window system draws it (xdg-decoration server-side mode, or the X11 window manager).</summary>
    ServerSide,

    /// <summary>The platform layer draws it (<see cref="DecorationPreference.ClientSide"/>, or the compositor offers nothing better).</summary>
    ClientSide,
}

/// <summary>What a window is for.</summary>
public enum WindowRole : byte
{
    /// <summary>An ordinary top-level window.</summary>
    Toplevel,

    /// <summary>A top-level window that belongs to a parent window (<see cref="WindowOptions.Parent"/>): kept above it and closed with it by most window systems.</summary>
    Dialog,

    /// <summary>A keep-on-top surface made from <see cref="WindowOptions.Overlay"/>.</summary>
    Overlay,

    /// <summary>A menu, drop-down or tooltip made by <see cref="PlatformApp.CreatePopup"/>.</summary>
    Popup,
}

/// <summary>Window edges and corners that a user-driven resize can start from.</summary>
[Flags]
public enum ResizeEdge : byte
{
    /// <summary>No edge.</summary>
    None = 0,

    /// <summary>The top edge.</summary>
    Top = 1,

    /// <summary>The bottom edge.</summary>
    Bottom = 2,

    /// <summary>The left edge.</summary>
    Left = 4,

    /// <summary>The right edge.</summary>
    Right = 8,
}

/// <summary>The stacking layer of an overlay window.</summary>
public enum OverlayLayer : byte
{
    /// <summary>Above normal windows, below full-screen content and lock screens.</summary>
    Top,

    /// <summary>Above everything, including full-screen windows.</summary>
    Overlay,
}

/// <summary>The screen edges an overlay window is attached to.</summary>
[Flags]
public enum OverlayAnchors : byte
{
    /// <summary>Centred on the screen.</summary>
    None = 0,

    /// <summary>The top edge.</summary>
    Top = 1,

    /// <summary>The bottom edge.</summary>
    Bottom = 2,

    /// <summary>The left edge.</summary>
    Left = 4,

    /// <summary>The right edge.</summary>
    Right = 8,
}

/// <summary>Whether an overlay window receives keyboard input.</summary>
public enum OverlayKeyboard : byte
{
    /// <summary>Never: the overlay is for the pointer only.</summary>
    None,

    /// <summary>The user can focus the overlay the way they focus any window (by clicking it).</summary>
    OnDemand,

    /// <summary>The overlay takes the keyboard while it is shown. Use for prompts that must not lose keystrokes.</summary>
    Exclusive,
}

/// <summary>
/// A keep-on-top window: a floating control bar, a notification card, a screen overlay. On Wayland it is a
/// <c>wlr-layer-shell</c> surface; on X11 a window with <c>_NET_WM_STATE_ABOVE</c> and the dock window type.
/// </summary>
public sealed record OverlayOptions
{
    /// <summary>The stacking layer.</summary>
    public OverlayLayer Layer { get; init; } = OverlayLayer.Overlay;

    /// <summary>The screen edges the window sticks to. Anchoring to two opposite edges stretches the window along them.</summary>
    public OverlayAnchors Anchors { get; init; }

    /// <summary>Distance in logical pixels from the top edge, when anchored there.</summary>
    public int MarginTop { get; init; }

    /// <summary>Distance in logical pixels from the right edge, when anchored there.</summary>
    public int MarginRight { get; init; }

    /// <summary>Distance in logical pixels from the bottom edge, when anchored there.</summary>
    public int MarginBottom { get; init; }

    /// <summary>Distance in logical pixels from the left edge, when anchored there.</summary>
    public int MarginLeft { get; init; }

    /// <summary>Space in logical pixels that other windows should leave free along the anchored edge (a panel); 0 to float over them, -1 to ignore other panels.</summary>
    public int ExclusiveZone { get; init; }

    /// <summary>Keyboard behaviour.</summary>
    public OverlayKeyboard Keyboard { get; init; }

    /// <summary>
    /// Pointer input passes through the window to whatever is below it: clicks, movement and the wheel never reach the overlay, so a
    /// highlight or annotation layer does not get in the way. Windows uses <c>WS_EX_TRANSPARENT</c> with <c>WS_EX_LAYERED</c>, macOS
    /// <c>ignoresMouseEvents</c>, Wayland an empty input region, X11 an empty input shape (needs the X Shape extension; without it
    /// creating the window throws <see cref="OverlayUnavailableException"/>). Pair it with <see cref="OverlayKeyboard.None"/>: a window that takes
    /// the keyboard but no pointer is confusing. Fixed for the window's lifetime.
    /// </summary>
    public bool ClickThrough { get; init; }

    /// <summary>A short name for what the overlay is, which the window system may show or use for rules.</summary>
    public string Namespace { get; init; } = "oneplatform";

    /// <summary>
    /// When the window system cannot make overlays (no layer-shell on Wayland), create an ordinary window instead of throwing
    /// <see cref="OverlayUnavailableException"/>. The result has <see cref="Window.Role"/> <see cref="WindowRole.Toplevel"/>.
    /// </summary>
    public bool FallbackToToplevel { get; init; }
}

/// <summary>Thrown by <see cref="PlatformApp.CreateWindow"/> when an overlay was asked for and the window system has no way to make one.</summary>
public sealed class OverlayUnavailableException : PlatformException
{
    /// <summary>Creates the exception.</summary>
    public OverlayUnavailableException(string message)
        : base(message)
    {
    }
}

/// <summary>A corner or edge of a rectangle, used to say where a popup attaches and which way it grows.</summary>
public enum PopupEdge : byte
{
    /// <summary>The centre.</summary>
    None,

    /// <summary>The middle of the top edge.</summary>
    Top,

    /// <summary>The middle of the bottom edge.</summary>
    Bottom,

    /// <summary>The middle of the left edge.</summary>
    Left,

    /// <summary>The middle of the right edge.</summary>
    Right,

    /// <summary>The top-left corner.</summary>
    TopLeft,

    /// <summary>The bottom-left corner.</summary>
    BottomLeft,

    /// <summary>The top-right corner.</summary>
    TopRight,

    /// <summary>The bottom-right corner.</summary>
    BottomRight,
}

/// <summary>What the window system may do to keep a popup on the screen.</summary>
[Flags]
public enum PopupAdjustments : byte
{
    /// <summary>Nothing: the popup may be cut off.</summary>
    None = 0,

    /// <summary>Slide along x.</summary>
    SlideX = 1,

    /// <summary>Slide along y.</summary>
    SlideY = 2,

    /// <summary>Flip to the other side of the anchor along x.</summary>
    FlipX = 4,

    /// <summary>Flip to the other side of the anchor along y.</summary>
    FlipY = 8,

    /// <summary>Shrink along x.</summary>
    ResizeX = 16,

    /// <summary>Shrink along y.</summary>
    ResizeY = 32,
}

/// <summary>Options for <see cref="PlatformApp.CreatePopup"/>. Positions are in the parent window's pixels.</summary>
public sealed record PopupOptions
{
    /// <summary>Popup width in pixels of the parent's scale.</summary>
    public int Width { get; init; } = 200;

    /// <summary>Popup height in pixels of the parent's scale.</summary>
    public int Height { get; init; } = 120;

    /// <summary>Left edge of the rectangle the popup attaches to (usually the button that opened it), in parent window pixels.</summary>
    public int AnchorX { get; init; }

    /// <summary>Top edge of the anchor rectangle.</summary>
    public int AnchorY { get; init; }

    /// <summary>Width of the anchor rectangle.</summary>
    public int AnchorWidth { get; init; } = 1;

    /// <summary>Height of the anchor rectangle.</summary>
    public int AnchorHeight { get; init; } = 1;

    /// <summary>The point of the anchor rectangle the popup attaches to. The default, with <see cref="Gravity"/> at its default, puts the popup just below the rectangle, left edges aligned.</summary>
    public PopupEdge Anchor { get; init; } = PopupEdge.BottomLeft;

    /// <summary>Which way the popup grows from the attachment point.</summary>
    public PopupEdge Gravity { get; init; } = PopupEdge.BottomRight;

    /// <summary>Extra shift in pixels after anchoring.</summary>
    public int OffsetX { get; init; }

    /// <summary>Extra shift in pixels after anchoring.</summary>
    public int OffsetY { get; init; }

    /// <summary>What the window system may do when the popup would not fit on screen.</summary>
    public PopupAdjustments Adjustments { get; init; } = PopupAdjustments.SlideX | PopupAdjustments.FlipY | PopupAdjustments.SlideY;

    /// <summary>
    /// Whether the popup takes a grab, as menus do: it gets keyboard input and the pointer events of the app's own windows keep working, and a click outside the app's
    /// windows (on the desktop or another program) dismisses it (<see cref="PlatformEventKind.PopupDismissed"/>). Clicks inside the app are the app's to handle. Needs a recent click or key press in the parent. Tooltips set this to false.
    /// </summary>
    public bool Grab { get; init; } = true;

    /// <summary>Give the popup a CPU-drawn surface, as <see cref="WindowOptions.SoftwareSurface"/> does.</summary>
    public bool SoftwareSurface { get; init; }
}
