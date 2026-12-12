using OnePlatform.Accessibility;

namespace OnePlatform.Cocoa;

/// <summary>
/// How an <see cref="AccessibleRole"/> becomes an NSAccessibility role and subrole. The table is the macOS column of the WAI-ARIA
/// Core Accessibility API Mappings (Core-AAM), whose AX role and subrole names are the values of the <c>NSAccessibility…Role</c> and
/// <c>…Subrole</c> constants. Kept free of Objective-C so it can be tested anywhere.
/// </summary>
internal static class CocoaAccessibilityMap
{
    /// <summary>
    /// Whether a combo box is a drop-down list (a <c>select</c>): one with no text of its own to edit. HTML-AAM maps that to a pop-up
    /// button whose items are menu items; a combo box that can be typed into stays a combo box.
    /// </summary>
    public static bool IsPopUp(AccessibleNode node) => node.Role == AccessibleRole.ComboBox && node.Text is null;

    /// <summary>The AX role and subrole (null for none) of a node, given its parent when the parent changes the answer (an option of a drop-down list is a menu item).</summary>
    public static (string Role, string? Subrole) Map(AccessibleNode node, AccessibleNode? parent) =>
        node.Role == AccessibleRole.Option && parent is not null && IsPopUp(parent) ? ("AXMenuItem", null) : Map(node);

    /// <summary>The AX role and subrole (null for none) of a node.</summary>
    public static (string Role, string? Subrole) Map(AccessibleNode node) => node.Role switch
    {
        AccessibleRole.Group => ("AXGroup", "AXApplicationGroup"),
        AccessibleRole.Document => ("AXGroup", "AXDocument"),
        AccessibleRole.Article => ("AXGroup", "AXDocumentArticle"),
        AccessibleRole.Paragraph => ("AXGroup", null),
        AccessibleRole.StaticText => ("AXStaticText", null),
        AccessibleRole.Heading => ("AXHeading", null),
        AccessibleRole.Link => ("AXLink", null),
        AccessibleRole.Image => ("AXImage", null),
        AccessibleRole.Button => ("AXButton", null),
        AccessibleRole.ToggleButton => ("AXCheckBox", "AXToggle"),
        AccessibleRole.MenuButton => ("AXPopUpButton", null),
        AccessibleRole.CheckBox => ("AXCheckBox", null),
        AccessibleRole.Switch => ("AXCheckBox", "AXSwitch"),
        AccessibleRole.RadioButton => ("AXRadioButton", null),
        AccessibleRole.RadioGroup => ("AXRadioGroup", null),
        // A password field is a secure text field: this is what the system's password AutoFill and password managers look for.
        AccessibleRole.TextField when node.States.HasFlag(AccessibleStates.Password) && !node.States.HasFlag(AccessibleStates.Multiline) => ("AXTextField", "AXSecureTextField"),
        AccessibleRole.TextField => node.States.HasFlag(AccessibleStates.Multiline) ? ("AXTextArea", null) : ("AXTextField", null),
        AccessibleRole.TextArea => ("AXTextArea", null),
        AccessibleRole.SearchField => ("AXTextField", "AXSearchField"),
        AccessibleRole.ComboBox => IsPopUp(node) ? ("AXPopUpButton", null) : ("AXComboBox", null),
        AccessibleRole.ListBox => ("AXList", null),
        AccessibleRole.Option => ("AXStaticText", null),
        AccessibleRole.List => ("AXList", "AXContentList"),
        AccessibleRole.ListItem => ("AXGroup", null),
        AccessibleRole.Menu => ("AXMenu", null),
        AccessibleRole.MenuBar => ("AXMenuBar", null),
        AccessibleRole.MenuItem or AccessibleRole.MenuItemCheckBox or AccessibleRole.MenuItemRadio => ("AXMenuItem", null),
        AccessibleRole.Slider => ("AXSlider", null),
        AccessibleRole.SpinButton => ("AXIncrementor", null),
        AccessibleRole.ProgressBar => ("AXProgressIndicator", null),
        AccessibleRole.Meter => ("AXLevelIndicator", "AXMeter"),
        AccessibleRole.Tab => ("AXRadioButton", "AXTabButton"),
        AccessibleRole.TabList => ("AXTabGroup", null),
        AccessibleRole.TabPanel => ("AXGroup", "AXTabPanel"),
        AccessibleRole.Table => ("AXTable", null),
        AccessibleRole.Row => ("AXRow", null),
        AccessibleRole.RowGroup => ("AXGroup", null),
        AccessibleRole.Cell or AccessibleRole.ColumnHeader or AccessibleRole.RowHeader => ("AXCell", null),
        AccessibleRole.Tree => ("AXOutline", null),
        AccessibleRole.TreeItem => ("AXRow", "AXOutlineRow"),
        AccessibleRole.Toolbar => ("AXToolbar", null),
        AccessibleRole.Separator => ("AXSplitter", null),
        AccessibleRole.ScrollBar => ("AXScrollBar", null),
        AccessibleRole.Tooltip => ("AXGroup", "AXUserInterfaceTooltip"),
        AccessibleRole.Dialog => ("AXGroup", "AXApplicationDialog"),
        AccessibleRole.AlertDialog => ("AXGroup", "AXApplicationAlertDialog"),
        AccessibleRole.Alert => ("AXGroup", "AXApplicationAlert"),
        AccessibleRole.Status => ("AXGroup", "AXApplicationStatus"),
        AccessibleRole.Navigation => ("AXGroup", "AXLandmarkNavigation"),
        AccessibleRole.Main => ("AXGroup", "AXLandmarkMain"),
        AccessibleRole.Banner => ("AXGroup", "AXLandmarkBanner"),
        AccessibleRole.ContentInfo => ("AXGroup", "AXLandmarkContentInfo"),
        AccessibleRole.Complementary => ("AXGroup", "AXLandmarkComplementary"),
        AccessibleRole.Region => ("AXGroup", "AXLandmarkRegion"),
        AccessibleRole.Search => ("AXGroup", "AXLandmarkSearch"),
        AccessibleRole.Form => ("AXGroup", "AXLandmarkForm"),
        _ => ("AXGroup", null),
    };

    /// <summary>Roles whose state is read as an <c>AXValue</c> of 0, 1 or 2 (Core-AAM: <c>aria-checked</c> maps to AXValue; mixed is 2).</summary>
    public static bool IsCheckable(AccessibleRole role) => role is AccessibleRole.CheckBox or AccessibleRole.Switch or AccessibleRole.ToggleButton
        or AccessibleRole.RadioButton or AccessibleRole.MenuItemCheckBox or AccessibleRole.MenuItemRadio;

    /// <summary>Roles whose text is their content rather than a label: it is read as the value, and there is no separate label.</summary>
    public static bool IsText(AccessibleRole role) => role is AccessibleRole.StaticText;

    /// <summary>0, 1 or 2 for an unchecked, checked or mixed node.</summary>
    public static int CheckValue(AccessibleStates states) =>
        states.HasFlag(AccessibleStates.Mixed) ? 2 : states.HasFlag(AccessibleStates.Checked) ? 1 : 0;

    /// <summary>The actions of the element class a node needs: bit 0 press, bit 1 increment and decrement.</summary>
    public static int ClassKind(AccessibleActions actions) =>
        (actions.HasFlag(AccessibleActions.Press) ? 1 : 0) | (actions.HasFlag(AccessibleActions.Increment) || actions.HasFlag(AccessibleActions.Decrement) ? 2 : 0);
}
