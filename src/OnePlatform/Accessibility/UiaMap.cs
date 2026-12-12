namespace OnePlatform.Accessibility;

/// <summary>The UI Automation patterns a node offers.</summary>
[Flags]
internal enum UiaPatterns
{
    None = 0,
    Invoke = 1,
    Toggle = 2,
    Value = 4,
    RangeValue = 8,
    ExpandCollapse = 16,
    SelectionItem = 32,
    Grid = 64,
    Table = 128,
    GridItem = 256,
    TableItem = 512,
    Text = 1024,
}

/// <summary>What the Windows bridge tells UI Automation about one node.</summary>
internal enum UiaOpKind
{
    /// <summary>The keyboard focus moved to the node.</summary>
    Focus,

    /// <summary>The node's children changed.</summary>
    Structure,

    /// <summary>A property of the node changed; <see cref="UiaOp.Value"/> is the new value.</summary>
    Property,

    /// <summary>The node became selected (a SelectionItem event).</summary>
    Selected,

    /// <summary>The content of a live region changed (the LiveRegionChanged event).</summary>
    LiveRegion,

    /// <summary>Speech that belongs to no node.</summary>
    Notification,

    /// <summary>The text of an editable node changed (the Text pattern's TextChanged event).</summary>
    TextChanged,

    /// <summary>The caret or selection of an editable node moved (the Text pattern's TextSelectionChanged event).</summary>
    TextSelection,
}

/// <summary>One call to raise on UI Automation. <see cref="Value"/> is a string, int, double or bool.</summary>
internal readonly record struct UiaOp(UiaOpKind Kind, int NodeId, int PropertyId = 0, object? Value = null, bool Assertive = false);

/// <summary>
/// How the platform-neutral accessibility model becomes UI Automation: control types, patterns, property values and the events a
/// batch of notifications turns into. Written from Microsoft's UI Automation provider documentation (control type, pattern and property
/// identifiers) and the UIA column of the WAI-ARIA Core Accessibility API Mappings (Core-AAM). Free of COM so it is tested anywhere.
/// </summary>
internal static class UiaMap
{
    // Control type ids (UIAutomationClient.h, UIA_*ControlTypeId).
    public const int Button = 50000, CheckBox = 50002, ComboBox = 50003, Edit = 50004, Hyperlink = 50005, Image = 50006, ListItem = 50007, List = 50008,
        Menu = 50009, MenuBar = 50010, MenuItem = 50011, ProgressBar = 50012, RadioButton = 50013, ScrollBar = 50014, Slider = 50015, Spinner = 50016,
        StatusBar = 50017, Tab = 50018, TabItem = 50019, Text = 50020, ToolBar = 50021, ToolTip = 50022, Tree = 50023, TreeItem = 50024, Custom = 50025,
        Group = 50026, DataItem = 50029, Document = 50030, Window = 50032, Pane = 50033, HeaderItem = 50035, Table = 50036, Separator = 50038;

    // Pattern ids.
    public const int InvokePattern = 10000, ValuePattern = 10002, RangeValuePattern = 10003, ExpandCollapsePattern = 10005, SelectionItemPattern = 10010, TogglePattern = 10015, GridPattern = 10006, GridItemPattern = 10007,
        TablePattern = 10012, TableItemPattern = 10013, TextPattern = 10014;

    // Property ids.
    public const int ControlTypeProperty = 30003, LocalizedControlTypeProperty = 30004, NameProperty = 30005, HasKeyboardFocusProperty = 30008,
        IsKeyboardFocusableProperty = 30009, IsEnabledProperty = 30010, AutomationIdProperty = 30011, FrameworkIdProperty = 30024, HelpTextProperty = 30013,
        IsControlElementProperty = 30016, IsContentElementProperty = 30017, IsPasswordProperty = 30019, IsOffscreenProperty = 30022, IsRequiredForFormProperty = 30025,
        ValueValueProperty = 30045, ValueIsReadOnlyProperty = 30046, RangeValueValueProperty = 30047, RangeValueIsReadOnlyProperty = 30048,
        RangeValueMaximumProperty = 30049, RangeValueMinimumProperty = 30050, RangeValueLargeChangeProperty = 30051, RangeValueSmallChangeProperty = 30052,
        ExpandCollapseStateProperty = 30070, SelectionItemIsSelectedProperty = 30079, ToggleStateProperty = 30086, LandmarkTypeProperty = 30157,
        LocalizedLandmarkTypeProperty = 30158, LiveSettingProperty = 30135, HeadingLevelProperty = 30173;

    // Event ids.
    public const int SelectionItemElementSelectedEvent = 20012, AutomationFocusChangedEvent = 20005, LiveRegionChangedEvent = 20024,
        TextSelectionChangedEvent = 20014, TextChangedEvent = 20015;

    /// <summary>
    /// The UIA <c>HelpText</c> of a node: its description, or else its placeholder (HTML-AAM and Core-AAM map <c>placeholder</c> to
    /// <c>HelpText</c> when nothing else describes the control). Null when it has neither.
    /// </summary>
    public static string? HelpText(AccessibleNode n) =>
        !string.IsNullOrEmpty(n.Description) ? n.Description : !string.IsNullOrEmpty(n.Placeholder) ? n.Placeholder : null;

    /// <summary>
    /// The UIA control type of a node, from the UIA column of Core-AAM 1.2. Alerts and status messages are groups (they are live regions, not
    /// <c>Text</c> or <c>StatusBar</c>), dialogs are panes (<c>Window</c> is for top-level windows), a radio group is a list and a column header a data item.
    /// </summary>
    public static int ControlType(AccessibleNode n) => n.Role switch
    {
        AccessibleRole.Button or AccessibleRole.ToggleButton or AccessibleRole.MenuButton or AccessibleRole.Switch => Button,
        AccessibleRole.CheckBox => CheckBox,
        AccessibleRole.RadioButton => RadioButton,
        AccessibleRole.Link => Hyperlink,
        AccessibleRole.Image => Image,
        AccessibleRole.TextField or AccessibleRole.TextArea or AccessibleRole.SearchField => Edit,
        AccessibleRole.ComboBox => ComboBox,
        AccessibleRole.ListBox or AccessibleRole.List or AccessibleRole.RadioGroup => List,
        AccessibleRole.Option or AccessibleRole.ListItem => ListItem,
        AccessibleRole.Menu => Menu,
        AccessibleRole.MenuBar => MenuBar,
        AccessibleRole.MenuItem or AccessibleRole.MenuItemCheckBox or AccessibleRole.MenuItemRadio => MenuItem,
        AccessibleRole.Slider => Slider,
        AccessibleRole.SpinButton => Spinner,
        AccessibleRole.ProgressBar or AccessibleRole.Meter => ProgressBar,
        AccessibleRole.Tab => TabItem,
        AccessibleRole.TabList => Tab,
        AccessibleRole.TabPanel => Pane,
        AccessibleRole.Table => Table,
        AccessibleRole.Row or AccessibleRole.Cell => DataItem,
        AccessibleRole.ColumnHeader => DataItem,
        AccessibleRole.RowHeader => HeaderItem,
        AccessibleRole.Tree => Tree,
        AccessibleRole.TreeItem => TreeItem,
        AccessibleRole.Toolbar => ToolBar,
        AccessibleRole.Separator => Separator,
        AccessibleRole.ScrollBar => ScrollBar,
        AccessibleRole.Tooltip => ToolTip,
        AccessibleRole.Dialog or AccessibleRole.AlertDialog => Pane,
        AccessibleRole.StaticText or AccessibleRole.Paragraph or AccessibleRole.Heading => Text,
        AccessibleRole.Document => Document,
        AccessibleRole.Navigation or AccessibleRole.Main or AccessibleRole.Banner or AccessibleRole.ContentInfo or AccessibleRole.Complementary
            or AccessibleRole.Region or AccessibleRole.Search or AccessibleRole.Form => Group,
        _ => Group,
    };

    /// <summary>
    /// A localized control type for roles that are more specific than their UIA control type, as the UIA column of Core-AAM 1.2 gives them
    /// (landmarks use the role's own name; their landmark type is a separate property). Null means "let UI Automation name the control type",
    /// which it does in the user's language; the strings here are English.
    /// </summary>
    public static string? LocalizedControlType(AccessibleNode n) => n.Role switch
    {
        AccessibleRole.Switch => "toggleswitch",
        AccessibleRole.ToggleButton => "toggle button",
        AccessibleRole.MenuButton => "menu button",
        AccessibleRole.Heading => "heading",
        AccessibleRole.Alert => "alert",
        AccessibleRole.AlertDialog => "alert dialog",
        AccessibleRole.Dialog => "dialog",
        AccessibleRole.Status => "status",
        AccessibleRole.SearchField => "search box",
        AccessibleRole.Meter => "meter",
        AccessibleRole.Article => "article",
        AccessibleRole.Row => "row",
        AccessibleRole.Cell => "item",
        AccessibleRole.ColumnHeader => "column header",
        AccessibleRole.Navigation => "navigation",
        AccessibleRole.Main => "main",
        AccessibleRole.Banner => "banner",
        AccessibleRole.ContentInfo => "content information",
        AccessibleRole.Complementary => "complementary",
        AccessibleRole.Region => "region",
        AccessibleRole.Search => "search",
        AccessibleRole.Form => "form",
        _ => null,
    };

    /// <summary>The UIA landmark type (80000 custom, 80001 form, 80002 main, 80003 navigation, 80004 search), or 0 for a node that is no landmark.</summary>
    public static int LandmarkType(AccessibleRole role) => role switch
    {
        AccessibleRole.Form => 80001,
        AccessibleRole.Main => 80002,
        AccessibleRole.Navigation => 80003,
        AccessibleRole.Search => 80004,
        AccessibleRole.Banner or AccessibleRole.ContentInfo or AccessibleRole.Complementary or AccessibleRole.Region => 80000,
        _ => 0,
    };

    /// <summary>
    /// The landmark type of a node. A form or region with no accessible name is not a landmark (Core-AAM 1.2: "do not expose the element as a
    /// landmark"), so it gets none.
    /// </summary>
    public static int LandmarkType(AccessibleNode n) => IsUnnamedFormOrRegion(n) ? 0 : LandmarkType(n.Role);

    /// <summary>The localized landmark type of a node, with the same rule as <see cref="LandmarkType(AccessibleNode)"/>.</summary>
    public static string? LocalizedLandmarkType(AccessibleNode n) => IsUnnamedFormOrRegion(n) ? null : LocalizedLandmarkType(n.Role);

    private static bool IsUnnamedFormOrRegion(AccessibleNode n) => n.Role is AccessibleRole.Form or AccessibleRole.Region && string.IsNullOrEmpty(n.Name);

    /// <summary>The landmark's name for a screen reader, for the roles that map to the custom landmark type.</summary>
    public static string? LocalizedLandmarkType(AccessibleRole role) => role switch
    {
        AccessibleRole.Banner => "banner",
        AccessibleRole.ContentInfo => "content information",
        AccessibleRole.Complementary => "complementary",
        AccessibleRole.Region => "region",
        _ => null,
    };

    /// <summary>The UIA live setting (0 off, 1 polite, 2 assertive): alerts interrupt, status messages wait their turn, anything else is not live.</summary>
    public static int LiveSetting(AccessibleRole role) => role switch
    {
        AccessibleRole.Alert => 2,
        AccessibleRole.Status => 1,
        _ => 0,
    };

    /// <summary>The UIA live setting of a node: what the node says (<c>aria-live</c>), else what its role implies.</summary>
    public static int LiveSetting(AccessibleNode n) => n.Live switch
    {
        AccessibleLive.Off => 0,
        AccessibleLive.Polite => 1,
        AccessibleLive.Assertive => 2,
        _ => LiveSetting(n.Role),
    };

    /// <summary>The UIA heading level constant (80050 none, 80051 to 80059 for levels 1 to 9) of a node.</summary>
    public static int HeadingLevel(AccessibleNode n) => n.Role == AccessibleRole.Heading ? 80050 + Math.Clamp(n.Level, 0, 9) : 80050;

    private static bool IsToggle(AccessibleRole role) =>
        role is AccessibleRole.CheckBox or AccessibleRole.Switch or AccessibleRole.ToggleButton or AccessibleRole.MenuItemCheckBox;

    private static bool IsRangeRole(AccessibleRole role) =>
        role is AccessibleRole.Slider or AccessibleRole.SpinButton or AccessibleRole.ProgressBar or AccessibleRole.Meter or AccessibleRole.ScrollBar;

    /// <summary>The patterns a node supports, chosen by role, states and the actions it lists.</summary>
    public static UiaPatterns Patterns(AccessibleNode n)
    {
        var p = UiaPatterns.None;
        var selectionRole = n.Role is AccessibleRole.RadioButton or AccessibleRole.Tab or AccessibleRole.Option or AccessibleRole.MenuItemRadio
            || (n.States.HasFlag(AccessibleStates.Selectable) && n.Role is AccessibleRole.ListItem or AccessibleRole.TreeItem or AccessibleRole.Row or AccessibleRole.Cell);
        if (IsToggle(n.Role))
        {
            p |= UiaPatterns.Toggle;
        }
        else if (selectionRole)
        {
            p |= UiaPatterns.SelectionItem;
        }

        var expandable = n.States.HasFlag(AccessibleStates.Expandable) || (n.Actions & (AccessibleActions.Expand | AccessibleActions.Collapse)) != 0;
        if (expandable)
        {
            p |= UiaPatterns.ExpandCollapse;
        }

        if ((n.Actions & AccessibleActions.Press) != 0 && (p & (UiaPatterns.Toggle | UiaPatterns.SelectionItem | UiaPatterns.ExpandCollapse)) == 0)
        {
            p |= UiaPatterns.Invoke;
        }

        if (n.HasRange || IsRangeRole(n.Role))
        {
            p |= UiaPatterns.RangeValue;
        }
        else if (n.Role is AccessibleRole.TextField or AccessibleRole.TextArea or AccessibleRole.SearchField or AccessibleRole.ComboBox
            || (n.Actions & AccessibleActions.SetValue) != 0)
        {
            p |= UiaPatterns.Value;
        }

        if (HasText(n))
        {
            p |= UiaPatterns.Text;
        }

        if (n.Role == AccessibleRole.Table)
        {
            p |= UiaPatterns.Grid | UiaPatterns.Table;
        }
        else if (AccessibleTables.IsCell(n.Role))
        {
            p |= UiaPatterns.GridItem | UiaPatterns.TableItem;
        }

        return p;
    }

    /// <summary>Whether the node offers the Text pattern: a text field that tells its text and does not hide it.</summary>
    public static bool HasText(AccessibleNode n) =>
        n.Role is AccessibleRole.TextField or AccessibleRole.TextArea or AccessibleRole.SearchField && n.Text is not null && !n.States.HasFlag(AccessibleStates.Password);

    /// <summary>The UIA pattern id of a single pattern flag.</summary>
    public static int PatternId(UiaPatterns single) => single switch
    {
        UiaPatterns.Invoke => InvokePattern,
        UiaPatterns.Toggle => TogglePattern,
        UiaPatterns.Value => ValuePattern,
        UiaPatterns.RangeValue => RangeValuePattern,
        UiaPatterns.ExpandCollapse => ExpandCollapsePattern,
        UiaPatterns.SelectionItem => SelectionItemPattern,
        UiaPatterns.Grid => GridPattern,
        UiaPatterns.Table => TablePattern,
        UiaPatterns.GridItem => GridItemPattern,
        UiaPatterns.TableItem => TableItemPattern,
        UiaPatterns.Text => TextPattern,
        _ => 0,
    };

    /// <summary>The pattern a UIA pattern id names, or <see cref="UiaPatterns.None"/> for one this bridge never offers.</summary>
    public static UiaPatterns PatternFromId(int id) => id switch
    {
        InvokePattern => UiaPatterns.Invoke,
        TogglePattern => UiaPatterns.Toggle,
        ValuePattern => UiaPatterns.Value,
        RangeValuePattern => UiaPatterns.RangeValue,
        ExpandCollapsePattern => UiaPatterns.ExpandCollapse,
        SelectionItemPattern => UiaPatterns.SelectionItem,
        GridPattern => UiaPatterns.Grid,
        TablePattern => UiaPatterns.Table,
        GridItemPattern => UiaPatterns.GridItem,
        TableItemPattern => UiaPatterns.TableItem,
        TextPattern => UiaPatterns.Text,
        _ => UiaPatterns.None,
    };

    /// <summary>ToggleState: 0 off, 1 on, 2 indeterminate.</summary>
    public static int ToggleState(AccessibleNode n) => n.States.HasFlag(AccessibleStates.Mixed) ? 2 : n.States.HasFlag(AccessibleStates.Checked) ? 1 : 0;

    /// <summary>ExpandCollapseState: 0 collapsed, 1 expanded, 3 leaf (nothing to expand).</summary>
    public static int ExpandState(AccessibleNode n) =>
        n.States.HasFlag(AccessibleStates.Expanded) ? 1 : n.States.HasFlag(AccessibleStates.Expandable) || (n.Actions & AccessibleActions.Expand) != 0 ? 0 : 3;

    /// <summary>Whether a selection item is selected: radio buttons are "checked" where options are "selected".</summary>
    public static bool IsSelected(AccessibleNode n) =>
        n.States.HasFlag(AccessibleStates.Selected) || (n.Role is AccessibleRole.RadioButton or AccessibleRole.MenuItemRadio && n.States.HasFlag(AccessibleStates.Checked));

    /// <summary>The text of a Value pattern. A password field gives nothing away.</summary>
    public static string ValueText(AccessibleNode n) =>
        n.States.HasFlag(AccessibleStates.Password) ? string.Empty : n.Text ?? n.Value ?? string.Empty;

    /// <summary>Whether the Value pattern refuses writes.</summary>
    public static bool IsValueReadOnly(AccessibleNode n) =>
        n.States.HasFlag(AccessibleStates.ReadOnly) || n.States.HasFlag(AccessibleStates.Disabled) || (n.Actions & AccessibleActions.SetValue) == 0;

    /// <summary>Whether the RangeValue pattern refuses writes.</summary>
    public static bool IsRangeReadOnly(AccessibleNode n) => IsValueReadOnly(n) && (n.Actions & (AccessibleActions.Increment | AccessibleActions.Decrement)) == 0;

    /// <summary>The range's big step: a tenth of its extent. The model has no step of its own.</summary>
    public static double LargeChange(AccessibleNode n) => (n.Maximum - n.Minimum) / 10;

    /// <summary>The range's small step: a hundredth of its extent.</summary>
    public static double SmallChange(AccessibleNode n) => (n.Maximum - n.Minimum) / 100;

    /// <summary>Whether the node is not on screen: no area, or entirely outside the window's client area.</summary>
    public static bool IsOffscreen(AccessibleNode n, float clientWidth, float clientHeight) =>
        n.Bounds.Width <= 0 || n.Bounds.Height <= 0 || n.Bounds.X >= clientWidth || n.Bounds.Y >= clientHeight || n.Bounds.X + n.Bounds.Width <= 0 || n.Bounds.Y + n.Bounds.Height <= 0;

    /// <summary>Whether the node belongs in UI Automation's control and content views. Anonymous containers do not.</summary>
    public static bool IsControl(AccessibleNode n) => n.Role is not (AccessibleRole.Generic or AccessibleRole.Paragraph) || !string.IsNullOrEmpty(n.Name);

    /// <summary>The value to hand a range pattern's SetValue, or false when it is not a number inside the range.</summary>
    public static bool TryClampRange(AccessibleNode n, double requested, out double value)
    {
        value = requested;
        if (double.IsNaN(requested) || double.IsInfinity(requested) || requested < n.Minimum || requested > n.Maximum)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// What a batch of coalesced notifications means for UI Automation. A name change raises the Name property, a value change the
    /// Value or RangeValue property, a state change every state-derived property the node has (the batch cannot say which one moved),
    /// a selection change the SelectionItem event, focus the focus-changed event and an announcement a notification event.
    /// </summary>
    public static List<UiaOp> Plan(IReadOnlyList<AccessibilityNotification> batch, IAccessibilityProvider provider)
    {
        var ops = new List<UiaOp>();
        foreach (var n in batch)
        {
            if (n.Kind == AccessibilityNotificationKind.Announcement)
            {
                ops.Add(new UiaOp(UiaOpKind.Notification, provider.RootId, Value: n.Text, Assertive: n.Priority == AnnouncementPriority.Assertive));
                continue;
            }

            var node = provider.GetNode(n.NodeId);
            if (node is null)
            {
                continue;
            }

            var patterns = Patterns(node);
            switch (n.Kind)
            {
                case AccessibilityNotificationKind.FocusChanged:
                    ops.Add(new UiaOp(UiaOpKind.Focus, node.Id));
                    break;
                case AccessibilityNotificationKind.StructureChanged:
                    ops.Add(new UiaOp(UiaOpKind.Structure, node.Id));
                    break;
                case AccessibilityNotificationKind.NameChanged:
                    ops.Add(new UiaOp(UiaOpKind.Property, node.Id, NameProperty, node.Name ?? string.Empty));
                    break;
                case AccessibilityNotificationKind.ValueChanged:
                    if ((patterns & UiaPatterns.RangeValue) != 0)
                    {
                        ops.Add(new UiaOp(UiaOpKind.Property, node.Id, RangeValueValueProperty, double.IsNaN(node.NumberValue) ? 0 : node.NumberValue));
                    }
                    else if ((patterns & UiaPatterns.Value) != 0)
                    {
                        ops.Add(new UiaOp(UiaOpKind.Property, node.Id, ValueValueProperty, ValueText(node)));
                    }

                    if ((patterns & UiaPatterns.Text) != 0)
                    {
                        ops.Add(new UiaOp(UiaOpKind.TextChanged, node.Id));
                    }

                    break;
                case AccessibilityNotificationKind.StatesChanged:
                    ops.Add(new UiaOp(UiaOpKind.Property, node.Id, IsEnabledProperty, !node.States.HasFlag(AccessibleStates.Disabled)));
                    ops.Add(new UiaOp(UiaOpKind.Property, node.Id, IsKeyboardFocusableProperty, node.States.HasFlag(AccessibleStates.Focusable)));
                    if ((patterns & UiaPatterns.Toggle) != 0)
                    {
                        ops.Add(new UiaOp(UiaOpKind.Property, node.Id, ToggleStateProperty, ToggleState(node)));
                    }

                    if ((patterns & UiaPatterns.ExpandCollapse) != 0)
                    {
                        ops.Add(new UiaOp(UiaOpKind.Property, node.Id, ExpandCollapseStateProperty, ExpandState(node)));
                    }

                    if ((patterns & UiaPatterns.SelectionItem) != 0)
                    {
                        ops.Add(new UiaOp(UiaOpKind.Property, node.Id, SelectionItemIsSelectedProperty, IsSelected(node)));
                    }

                    if ((patterns & UiaPatterns.Value) != 0)
                    {
                        ops.Add(new UiaOp(UiaOpKind.Property, node.Id, ValueIsReadOnlyProperty, IsValueReadOnly(node)));
                    }

                    if (LiveSetting(node) != 0)
                    {
                        ops.Add(new UiaOp(UiaOpKind.Property, node.Id, LiveSettingProperty, LiveSetting(node)));
                    }

                    break;
                case AccessibilityNotificationKind.LiveRegionChanged:
                    if (LiveSetting(node) != 0)
                    {
                        ops.Add(new UiaOp(UiaOpKind.LiveRegion, node.Id));
                    }

                    break;
                case AccessibilityNotificationKind.SelectionChanged:
                    if ((patterns & UiaPatterns.Text) != 0)
                    {
                        ops.Add(new UiaOp(UiaOpKind.TextSelection, node.Id));
                    }

                    if ((patterns & UiaPatterns.SelectionItem) != 0)
                    {
                        ops.Add(new UiaOp(UiaOpKind.Property, node.Id, SelectionItemIsSelectedProperty, IsSelected(node)));
                        if (IsSelected(node))
                        {
                            ops.Add(new UiaOp(UiaOpKind.Selected, node.Id));
                        }
                    }

                    break;
                default:
                    break;
            }
        }

        return ops;
    }

    /// <summary>The runtime id of a node: the "append the host's id" marker, then the node id.</summary>
    public static int[] RuntimeId(int nodeId) => [3, nodeId];
}
