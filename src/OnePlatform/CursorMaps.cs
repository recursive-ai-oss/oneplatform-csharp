namespace OnePlatform;

/// <summary>
/// How each <see cref="SystemCursor"/> maps onto what the platforms offer. The tables are plain data so they compile on every system
/// and a test can check that every shape has an entry on every backend.
/// </summary>
internal static class CursorMaps
{
    /// <summary>The CSS keyword, which is also the primary freedesktop cursor name (CSS UI 4 section 5.1; freedesktop Cursor Spec).</summary>
    public static string Css(SystemCursor c) => c switch
    {
        SystemCursor.Default => "default",
        SystemCursor.ContextMenu => "context-menu",
        SystemCursor.Help => "help",
        SystemCursor.PointingHand => "pointer",
        SystemCursor.Progress => "progress",
        SystemCursor.Wait => "wait",
        SystemCursor.Cell => "cell",
        SystemCursor.Crosshair => "crosshair",
        SystemCursor.Text => "text",
        SystemCursor.VerticalText => "vertical-text",
        SystemCursor.Alias => "alias",
        SystemCursor.Copy => "copy",
        SystemCursor.Move => "move",
        SystemCursor.NoDrop => "no-drop",
        SystemCursor.NotAllowed => "not-allowed",
        SystemCursor.Grab => "grab",
        SystemCursor.Grabbing => "grabbing",
        SystemCursor.AllScroll => "all-scroll",
        SystemCursor.ColResize => "col-resize",
        SystemCursor.RowResize => "row-resize",
        SystemCursor.NResize => "n-resize",
        SystemCursor.EResize => "e-resize",
        SystemCursor.SResize => "s-resize",
        SystemCursor.WResize => "w-resize",
        SystemCursor.NeResize => "ne-resize",
        SystemCursor.NwResize => "nw-resize",
        SystemCursor.SeResize => "se-resize",
        SystemCursor.SwResize => "sw-resize",
        SystemCursor.EwResize => "ew-resize",
        SystemCursor.NsResize => "ns-resize",
        SystemCursor.NeswResize => "nesw-resize",
        SystemCursor.NwseResize => "nwse-resize",
        SystemCursor.ZoomIn => "zoom-in",
        SystemCursor.ZoomOut => "zoom-out",
        _ => throw new ArgumentOutOfRangeException(nameof(c)),
    };

    /// <summary>
    /// The names a cursor theme file may carry for a shape, best first: the freedesktop name, then the older X11 and toolkit names
    /// that themes ship as files or symlinks.
    /// </summary>
    public static string[] ThemeNames(SystemCursor c) => c switch
    {
        SystemCursor.Default => ["default", "left_ptr", "arrow"],
        SystemCursor.ContextMenu => ["context-menu", "left_ptr"],
        SystemCursor.Help => ["help", "question_arrow", "whats_this", "left_ptr_help"],
        SystemCursor.PointingHand => ["pointer", "pointing_hand", "hand2", "hand1"],
        SystemCursor.Progress => ["progress", "left_ptr_watch", "half-busy", "watch"],
        SystemCursor.Wait => ["wait", "watch", "left_ptr_watch"],
        SystemCursor.Cell => ["cell", "plus", "crosshair"],
        SystemCursor.Crosshair => ["crosshair", "cross", "tcross"],
        SystemCursor.Text => ["text", "xterm", "ibeam"],
        SystemCursor.VerticalText => ["vertical-text", "text", "xterm"],
        SystemCursor.Alias => ["alias", "dnd-link", "link"],
        SystemCursor.Copy => ["copy", "dnd-copy"],
        SystemCursor.Move => ["move", "dnd-move", "fleur", "all-scroll"],
        SystemCursor.NoDrop => ["no-drop", "dnd-no-drop", "forbidden", "not-allowed"],
        SystemCursor.NotAllowed => ["not-allowed", "crossed_circle", "forbidden", "circle"],
        SystemCursor.Grab => ["grab", "openhand", "hand1", "pointer"],
        SystemCursor.Grabbing => ["grabbing", "closedhand", "dnd-none", "fleur"],
        SystemCursor.AllScroll => ["all-scroll", "fleur", "size_all"],
        SystemCursor.ColResize => ["col-resize", "sb_h_double_arrow", "split_h", "h_double_arrow", "ew-resize"],
        SystemCursor.RowResize => ["row-resize", "sb_v_double_arrow", "split_v", "v_double_arrow", "ns-resize"],
        SystemCursor.NResize => ["n-resize", "top_side", "ns-resize"],
        SystemCursor.EResize => ["e-resize", "right_side", "ew-resize"],
        SystemCursor.SResize => ["s-resize", "bottom_side", "ns-resize"],
        SystemCursor.WResize => ["w-resize", "left_side", "ew-resize"],
        SystemCursor.NeResize => ["ne-resize", "top_right_corner", "nesw-resize"],
        SystemCursor.NwResize => ["nw-resize", "top_left_corner", "nwse-resize"],
        SystemCursor.SeResize => ["se-resize", "bottom_right_corner", "nwse-resize"],
        SystemCursor.SwResize => ["sw-resize", "bottom_left_corner", "nesw-resize"],
        SystemCursor.EwResize => ["ew-resize", "sb_h_double_arrow", "h_double_arrow", "size_hor"],
        SystemCursor.NsResize => ["ns-resize", "sb_v_double_arrow", "v_double_arrow", "size_ver"],
        SystemCursor.NeswResize => ["nesw-resize", "size_bdiag", "fd_double_arrow"],
        SystemCursor.NwseResize => ["nwse-resize", "size_fdiag", "bd_double_arrow"],
        SystemCursor.ZoomIn => ["zoom-in", "zoom_in"],
        SystemCursor.ZoomOut => ["zoom-out", "zoom_out"],
        _ => throw new ArgumentOutOfRangeException(nameof(c)),
    };

    /// <summary>The <c>shape</c> value of <c>wp_cursor_shape_device_v1.set_shape</c> (cursor-shape-v1; its names equal the CSS keywords).</summary>
    public static uint WaylandShape(SystemCursor c)
    {
        return c switch
        {
            SystemCursor.Default => WpCursorShapeDeviceV1.ShapeEnum.Default,
            SystemCursor.ContextMenu => WpCursorShapeDeviceV1.ShapeEnum.ContextMenu,
            SystemCursor.Help => WpCursorShapeDeviceV1.ShapeEnum.Help,
            SystemCursor.PointingHand => WpCursorShapeDeviceV1.ShapeEnum.Pointer,
            SystemCursor.Progress => WpCursorShapeDeviceV1.ShapeEnum.Progress,
            SystemCursor.Wait => WpCursorShapeDeviceV1.ShapeEnum.Wait,
            SystemCursor.Cell => WpCursorShapeDeviceV1.ShapeEnum.Cell,
            SystemCursor.Crosshair => WpCursorShapeDeviceV1.ShapeEnum.Crosshair,
            SystemCursor.Text => WpCursorShapeDeviceV1.ShapeEnum.Text,
            SystemCursor.VerticalText => WpCursorShapeDeviceV1.ShapeEnum.VerticalText,
            SystemCursor.Alias => WpCursorShapeDeviceV1.ShapeEnum.Alias,
            SystemCursor.Copy => WpCursorShapeDeviceV1.ShapeEnum.Copy,
            SystemCursor.Move => WpCursorShapeDeviceV1.ShapeEnum.Move,
            SystemCursor.NoDrop => WpCursorShapeDeviceV1.ShapeEnum.NoDrop,
            SystemCursor.NotAllowed => WpCursorShapeDeviceV1.ShapeEnum.NotAllowed,
            SystemCursor.Grab => WpCursorShapeDeviceV1.ShapeEnum.Grab,
            SystemCursor.Grabbing => WpCursorShapeDeviceV1.ShapeEnum.Grabbing,
            SystemCursor.AllScroll => WpCursorShapeDeviceV1.ShapeEnum.AllScroll,
            SystemCursor.ColResize => WpCursorShapeDeviceV1.ShapeEnum.ColResize,
            SystemCursor.RowResize => WpCursorShapeDeviceV1.ShapeEnum.RowResize,
            SystemCursor.NResize => WpCursorShapeDeviceV1.ShapeEnum.NResize,
            SystemCursor.EResize => WpCursorShapeDeviceV1.ShapeEnum.EResize,
            SystemCursor.SResize => WpCursorShapeDeviceV1.ShapeEnum.SResize,
            SystemCursor.WResize => WpCursorShapeDeviceV1.ShapeEnum.WResize,
            SystemCursor.NeResize => WpCursorShapeDeviceV1.ShapeEnum.NeResize,
            SystemCursor.NwResize => WpCursorShapeDeviceV1.ShapeEnum.NwResize,
            SystemCursor.SeResize => WpCursorShapeDeviceV1.ShapeEnum.SeResize,
            SystemCursor.SwResize => WpCursorShapeDeviceV1.ShapeEnum.SwResize,
            SystemCursor.EwResize => WpCursorShapeDeviceV1.ShapeEnum.EwResize,
            SystemCursor.NsResize => WpCursorShapeDeviceV1.ShapeEnum.NsResize,
            SystemCursor.NeswResize => WpCursorShapeDeviceV1.ShapeEnum.NeswResize,
            SystemCursor.NwseResize => WpCursorShapeDeviceV1.ShapeEnum.NwseResize,
            SystemCursor.ZoomIn => WpCursorShapeDeviceV1.ShapeEnum.ZoomIn,
            SystemCursor.ZoomOut => WpCursorShapeDeviceV1.ShapeEnum.ZoomOut,
            _ => throw new ArgumentOutOfRangeException(nameof(c)),
        };
    }

    /// <summary>
    /// The glyph of the X11 core cursor font (X11 <c>cursorfont.h</c> numbering, X Window System Protocol appendix B). It is the last
    /// resort, for a server with no cursor theme; the font has no picture for several shapes, which take the nearest glyph.
    /// </summary>
    public static uint X11FontGlyph(SystemCursor c) => c switch
    {
        SystemCursor.Default => 68, // left_ptr
        SystemCursor.ContextMenu => 68,
        SystemCursor.Help => 92, // question_arrow
        SystemCursor.PointingHand => 60, // hand2
        SystemCursor.Progress => 150, // watch (the font has no arrow with a watch)
        SystemCursor.Wait => 150, // watch
        SystemCursor.Cell => 90, // plus
        SystemCursor.Crosshair => 34, // crosshair
        SystemCursor.Text => 152, // xterm
        SystemCursor.VerticalText => 152,
        SystemCursor.Alias => 68,
        SystemCursor.Copy => 68,
        SystemCursor.Move => 52, // fleur
        SystemCursor.NoDrop => 24, // circle
        SystemCursor.NotAllowed => 24,
        SystemCursor.Grab => 58, // hand1
        SystemCursor.Grabbing => 52, // fleur
        SystemCursor.AllScroll => 52,
        SystemCursor.ColResize => 108, // sb_h_double_arrow
        SystemCursor.RowResize => 116, // sb_v_double_arrow
        SystemCursor.NResize => 138, // top_side
        SystemCursor.EResize => 96, // right_side
        SystemCursor.SResize => 16, // bottom_side
        SystemCursor.WResize => 70, // left_side
        SystemCursor.NeResize => 136, // top_right_corner
        SystemCursor.NwResize => 134, // top_left_corner
        SystemCursor.SeResize => 14, // bottom_right_corner
        SystemCursor.SwResize => 12, // bottom_left_corner
        SystemCursor.EwResize => 108,
        SystemCursor.NsResize => 116,
        SystemCursor.NeswResize => 136,
        SystemCursor.NwseResize => 134,
        SystemCursor.ZoomIn => 68,
        SystemCursor.ZoomOut => 68,
        _ => throw new ArgumentOutOfRangeException(nameof(c)),
    };

    /// <summary>
    /// The predefined cursor resource of Win32 (<c>IDC_*</c> in <c>winuser.h</c>, as documented for <c>LoadCursor</c>). Shapes with no
    /// predefined resource take the nearest one.
    /// </summary>
    public static int Win32Resource(SystemCursor c) => c switch
    {
        SystemCursor.Default => 32512, // IDC_ARROW
        SystemCursor.ContextMenu => 32512,
        SystemCursor.Help => 32651, // IDC_HELP
        SystemCursor.PointingHand => 32649, // IDC_HAND
        SystemCursor.Progress => 32650, // IDC_APPSTARTING
        SystemCursor.Wait => 32514, // IDC_WAIT
        SystemCursor.Cell => 32515, // IDC_CROSS
        SystemCursor.Crosshair => 32515,
        SystemCursor.Text => 32513, // IDC_IBEAM
        SystemCursor.VerticalText => 32513,
        SystemCursor.Alias => 32512,
        SystemCursor.Copy => 32512,
        SystemCursor.Move => 32646, // IDC_SIZEALL
        SystemCursor.NoDrop => 32648, // IDC_NO
        SystemCursor.NotAllowed => 32648,
        SystemCursor.Grab => 32649,
        SystemCursor.Grabbing => 32646,
        SystemCursor.AllScroll => 32646,
        SystemCursor.ColResize => 32644, // IDC_SIZEWE
        SystemCursor.RowResize => 32645, // IDC_SIZENS
        SystemCursor.NResize => 32645,
        SystemCursor.SResize => 32645,
        SystemCursor.NsResize => 32645,
        SystemCursor.EResize => 32644,
        SystemCursor.WResize => 32644,
        SystemCursor.EwResize => 32644,
        SystemCursor.NeResize => 32643, // IDC_SIZENESW
        SystemCursor.SwResize => 32643,
        SystemCursor.NeswResize => 32643,
        SystemCursor.NwResize => 32642, // IDC_SIZENWSE
        SystemCursor.SeResize => 32642,
        SystemCursor.NwseResize => 32642,
        SystemCursor.ZoomIn => 32512,
        SystemCursor.ZoomOut => 32512,
        _ => throw new ArgumentOutOfRangeException(nameof(c)),
    };

    /// <summary>
    /// The class method of <c>NSCursor</c> that returns the cursor (AppKit documentation). Only documented class cursors are named;
    /// shapes AppKit has no public cursor for take the nearest: there is no public busy or diagonal-resize cursor, so those fall back
    /// to the arrow and the crosshair. <see cref="MacSelectorSince15"/> names the zoom cursors that newer systems add.
    /// </summary>
    public static string MacSelector(SystemCursor c) => c switch
    {
        SystemCursor.Default => "arrowCursor",
        SystemCursor.ContextMenu => "contextualMenuCursor",
        SystemCursor.Help => "arrowCursor",
        SystemCursor.PointingHand => "pointingHandCursor",
        SystemCursor.Progress => "arrowCursor",
        SystemCursor.Wait => "arrowCursor",
        SystemCursor.Cell => "crosshairCursor",
        SystemCursor.Crosshair => "crosshairCursor",
        SystemCursor.Text => "IBeamCursor",
        SystemCursor.VerticalText => "IBeamCursorForVerticalLayout",
        SystemCursor.Alias => "dragLinkCursor",
        SystemCursor.Copy => "dragCopyCursor",
        SystemCursor.Move => "openHandCursor",
        SystemCursor.NoDrop => "operationNotAllowedCursor",
        SystemCursor.NotAllowed => "operationNotAllowedCursor",
        SystemCursor.Grab => "openHandCursor",
        SystemCursor.Grabbing => "closedHandCursor",
        SystemCursor.AllScroll => "openHandCursor",
        SystemCursor.ColResize => "resizeLeftRightCursor",
        SystemCursor.RowResize => "resizeUpDownCursor",
        SystemCursor.NResize => "resizeUpCursor",
        SystemCursor.EResize => "resizeRightCursor",
        SystemCursor.SResize => "resizeDownCursor",
        SystemCursor.WResize => "resizeLeftCursor",
        SystemCursor.EwResize => "resizeLeftRightCursor",
        SystemCursor.NsResize => "resizeUpDownCursor",
        SystemCursor.NeResize => "crosshairCursor",
        SystemCursor.NwResize => "crosshairCursor",
        SystemCursor.SeResize => "crosshairCursor",
        SystemCursor.SwResize => "crosshairCursor",
        SystemCursor.NeswResize => "crosshairCursor",
        SystemCursor.NwseResize => "crosshairCursor",
        SystemCursor.ZoomIn => "arrowCursor",
        SystemCursor.ZoomOut => "arrowCursor",
        _ => throw new ArgumentOutOfRangeException(nameof(c)),
    };

    /// <summary>The class method that supersedes <see cref="MacSelector"/> when the running system answers it (checked with respondsToSelector), or null.</summary>
    public static string? MacSelectorSince15(SystemCursor c) => c switch
    {
        SystemCursor.ZoomIn => "zoomInCursor",
        SystemCursor.ZoomOut => "zoomOutCursor",
        _ => null,
    };
}
