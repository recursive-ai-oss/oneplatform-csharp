namespace OnePlatform;

/// <summary>
/// The pointer shapes a window can show with <see cref="Window.SetCursor"/>: the keywords of the CSS <c>cursor</c> property
/// (CSS Basic User Interface Module Level 4, section 5.1), except <c>auto</c>, which is the app's choice, and <c>none</c>, which is
/// <see cref="Window.SetCursorHidden"/>. Each name is the keyword written in PascalCase, except that <c>pointer</c> is <see cref="PointingHand"/>.
/// </summary>
public enum SystemCursor
{
    /// <summary>The platform's normal arrow.</summary>
    Default = 0,

    /// <summary>An arrow that says a context menu is available.</summary>
    ContextMenu,

    /// <summary>Help is available: an arrow with a question mark where the platform has one.</summary>
    Help,

    /// <summary>A link or other clickable thing: the pointing hand (CSS <c>pointer</c>).</summary>
    PointingHand,

    /// <summary>The program is busy but the pointer still works: an arrow with a busy sign.</summary>
    Progress,

    /// <summary>The program is busy: a watch, hourglass or spinner.</summary>
    Wait,

    /// <summary>A cell or set of cells can be selected.</summary>
    Cell,

    /// <summary>A crosshair for precise selection.</summary>
    Crosshair,

    /// <summary>Text can be selected or edited: the I-beam.</summary>
    Text,

    /// <summary>Vertical text can be selected or edited: the I-beam turned on its side.</summary>
    VerticalText,

    /// <summary>An alias or shortcut will be created.</summary>
    Alias,

    /// <summary>Something will be copied.</summary>
    Copy,

    /// <summary>Something can be moved.</summary>
    Move,

    /// <summary>A drop is not allowed here.</summary>
    NoDrop,

    /// <summary>The requested action is not allowed.</summary>
    NotAllowed,

    /// <summary>Something can be grabbed: the open hand.</summary>
    Grab,

    /// <summary>Something is being grabbed: the closed hand.</summary>
    Grabbing,

    /// <summary>The content can be scrolled in any direction.</summary>
    AllScroll,

    /// <summary>A column can be resized horizontally.</summary>
    ColResize,

    /// <summary>A row can be resized vertically.</summary>
    RowResize,

    /// <summary>An edge can be moved up.</summary>
    NResize,

    /// <summary>An edge can be moved right.</summary>
    EResize,

    /// <summary>An edge can be moved down.</summary>
    SResize,

    /// <summary>An edge can be moved left.</summary>
    WResize,

    /// <summary>A corner can be moved up and right.</summary>
    NeResize,

    /// <summary>A corner can be moved up and left.</summary>
    NwResize,

    /// <summary>A corner can be moved down and right.</summary>
    SeResize,

    /// <summary>A corner can be moved down and left.</summary>
    SwResize,

    /// <summary>A left and right resize arrow.</summary>
    EwResize,

    /// <summary>An up and down resize arrow.</summary>
    NsResize,

    /// <summary>A resize arrow along the diagonal from upper right to lower left.</summary>
    NeswResize,

    /// <summary>A resize arrow along the diagonal from upper left to lower right.</summary>
    NwseResize,

    /// <summary>Zoom in: a magnifier with a plus.</summary>
    ZoomIn,

    /// <summary>Zoom out: a magnifier with a minus.</summary>
    ZoomOut,
}
