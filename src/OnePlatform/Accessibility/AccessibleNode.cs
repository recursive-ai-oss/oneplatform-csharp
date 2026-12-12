namespace OnePlatform.Accessibility;

/// <summary>How a live region's changes are spoken (WAI-ARIA <c>aria-live</c>).</summary>
public enum AccessibleLive
{
    /// <summary>Not stated: the node's role decides (<see cref="AccessibleRole.Alert"/> assertive, <see cref="AccessibleRole.Status"/> polite, others not live; a <c>log</c> says so with <see cref="Polite"/>).</summary>
    Default,

    /// <summary>Not a live region, even where the role would make it one (<c>aria-live="off"</c>).</summary>
    Off,

    /// <summary>Changes are spoken when the screen reader is idle.</summary>
    Polite,

    /// <summary>Changes interrupt what is being spoken.</summary>
    Assertive,
}

/// <summary>What the user can see or do with an accessible node, as flags.</summary>
[Flags]
public enum AccessibleStates : uint
{
    /// <summary>No state.</summary>
    None = 0,

    /// <summary>The node can take keyboard focus.</summary>
    Focusable = 1 << 0,

    /// <summary>The node has keyboard focus.</summary>
    Focused = 1 << 1,

    /// <summary>The node is selected (an option, a tab, a row).</summary>
    Selected = 1 << 2,

    /// <summary>The node is checked, on or pressed.</summary>
    Checked = 1 << 3,

    /// <summary>The node is neither checked nor unchecked (a check box with a mixed selection). Takes precedence over <see cref="Checked"/>.</summary>
    Mixed = 1 << 4,

    /// <summary>The node can be expanded and collapsed (a tree item, a disclosure).</summary>
    Expandable = 1 << 5,

    /// <summary>The node is expanded. Only meaningful with <see cref="Expandable"/>.</summary>
    Expanded = 1 << 6,

    /// <summary>The node is visible but cannot be used right now.</summary>
    Disabled = 1 << 7,

    /// <summary>The node's value can be read but not changed.</summary>
    ReadOnly = 1 << 8,

    /// <summary>The node must be filled in.</summary>
    Required = 1 << 9,

    /// <summary>The node's value is not valid.</summary>
    Invalid = 1 << 10,

    /// <summary>The node is being updated.</summary>
    Busy = 1 << 11,

    /// <summary>The node is a multi-line text field.</summary>
    Multiline = 1 << 12,

    /// <summary>The node hides what is typed in it.</summary>
    Password = 1 << 13,

    /// <summary>The node is modal: the rest of the window is blocked while it is open.</summary>
    Modal = 1 << 14,

    /// <summary>The node can be selected.</summary>
    Selectable = 1 << 15,
}

/// <summary>What an assistive technology can ask a node to do.</summary>
[Flags]
public enum AccessibleActions : uint
{
    /// <summary>Nothing.</summary>
    None = 0,

    /// <summary>Activate the node, as a click does.</summary>
    Press = 1 << 0,

    /// <summary>Move keyboard focus to the node.</summary>
    Focus = 1 << 1,

    /// <summary>Raise the value by one step.</summary>
    Increment = 1 << 2,

    /// <summary>Lower the value by one step.</summary>
    Decrement = 1 << 3,

    /// <summary>Set the value to a number or a string.</summary>
    SetValue = 1 << 4,

    /// <summary>Expand the node.</summary>
    Expand = 1 << 5,

    /// <summary>Collapse the node.</summary>
    Collapse = 1 << 6,

    /// <summary>Set the text selection or move the caret.</summary>
    SetSelection = 1 << 7,
}

/// <summary>One action an assistive technology asks for. See <see cref="AccessibleActions"/> for the ones a node offers.</summary>
public enum AccessibleAction
{
    /// <summary>Activate the node.</summary>
    Press,

    /// <summary>Focus the node.</summary>
    Focus,

    /// <summary>Raise the value by one step.</summary>
    Increment,

    /// <summary>Lower the value by one step.</summary>
    Decrement,

    /// <summary>Set the value: <see cref="AccessibleActionArgs.Number"/> for a ranged node, else <see cref="AccessibleActionArgs.Text"/>.</summary>
    SetValue,

    /// <summary>Expand the node.</summary>
    Expand,

    /// <summary>Collapse the node.</summary>
    Collapse,

    /// <summary>Select the text from <see cref="AccessibleActionArgs.Start"/> to <see cref="AccessibleActionArgs.End"/> (equal: move the caret).</summary>
    SetSelection,
}

/// <summary>The arguments of an <see cref="AccessibleAction"/> that takes any.</summary>
/// <param name="Number">For <see cref="AccessibleAction.SetValue"/> on a node with a range: the new value.</param>
/// <param name="Text">For <see cref="AccessibleAction.SetValue"/> on any other node: the new text.</param>
/// <param name="Start">For <see cref="AccessibleAction.SetSelection"/>: the first selected UTF-16 index.</param>
/// <param name="End">For <see cref="AccessibleAction.SetSelection"/>: the index after the last selected one.</param>
public readonly record struct AccessibleActionArgs(double Number = 0, string? Text = null, int Start = 0, int End = 0);

/// <summary>A rectangle in a window's coordinates: pixels from the top left corner of the client area, as pointer positions are.</summary>
/// <param name="X">The left edge.</param>
/// <param name="Y">The top edge.</param>
/// <param name="Width">The width.</param>
/// <param name="Height">The height.</param>
public readonly record struct AccessibleRect(float X, float Y, float Width, float Height)
{
    /// <summary>Whether a point lies inside the rectangle (left and top edges in, right and bottom edges out).</summary>
    public bool Contains(float x, float y) => x >= X && y >= Y && x < X + Width && y < Y + Height;
}

/// <summary>
/// One node of a window's accessibility tree, as a picture at one moment. The app builds these when asked
/// (<see cref="IAccessibilityProvider.GetNode"/>); the platform never keeps one past the call, so a node can be a fresh object every time.
/// Ids are chosen by the app and must stay the same for the same thing across updates: the system's element for a node is found by id.
/// </summary>
public sealed record AccessibleNode
{
    /// <summary>The node's id: positive, unique in the window, stable for as long as the thing it describes exists.</summary>
    public required int Id { get; init; }

    /// <summary>The parent's id, or 0 for the root.</summary>
    public int ParentId { get; init; }

    /// <summary>What the node is.</summary>
    public AccessibleRole Role { get; init; }

    /// <summary>The name a screen reader speaks: the label of a control, the text of a <see cref="AccessibleRole.StaticText"/>. Null or empty for none.</summary>
    public string? Name { get; init; }

    /// <summary>Longer help text, spoken after the name. Null for none.</summary>
    public string? Description { get; init; }

    /// <summary>The current value as text: the contents of a field, the chosen item of a combo box or drop-down list, a slider's text such as <c>"3 of 10"</c>. Null for none.</summary>
    public string? Value { get; init; }

    /// <summary>For a slider, spin button, progress bar, meter or scroll bar: the current number. NaN for none.</summary>
    public double NumberValue { get; init; } = double.NaN;

    /// <summary>The smallest allowed <see cref="NumberValue"/>.</summary>
    public double Minimum { get; init; }

    /// <summary>The largest allowed <see cref="NumberValue"/>.</summary>
    public double Maximum { get; init; }

    /// <summary>The state flags.</summary>
    public AccessibleStates States { get; init; }

    /// <summary>The actions the node accepts.</summary>
    public AccessibleActions Actions { get; init; }

    /// <summary>Where the node is, in window pixels. Empty for a node with no place of its own.</summary>
    public AccessibleRect Bounds { get; init; }

    /// <summary>The ids of the children, in reading order.</summary>
    public IReadOnlyList<int> Children { get; init; } = [];

    /// <summary>For a heading, its level (1 and up); for a tree item, its depth. 0 for none.</summary>
    public int Level { get; init; }

    /// <summary>For a text field: the hint shown while it is empty (HTML <c>placeholder</c>, <c>aria-placeholder</c>). Null for none. Kept apart from <see cref="Name"/>, since a screen reader treats the two differently.</summary>
    public string? Placeholder { get; init; }

    /// <summary>For a text field: the whole text. Null for other nodes. Indexes into it are UTF-16 code units.</summary>
    public string? Text { get; init; }

    /// <summary>For a text field: where the selection starts. When equal to <see cref="SelectionEnd"/> it is the caret.</summary>
    public int SelectionStart { get; init; }

    /// <summary>For a text field: where the selection ends, which is where the caret is.</summary>
    public int SelectionEnd { get; init; }

    /// <summary>
    /// For a <see cref="AccessibleRole.Table"/>: the number of rows, or -1 to count its <see cref="AccessibleRole.Row"/> children. Set it when the table
    /// holds more than the rows it lists (ARIA <c>aria-rowcount</c>).
    /// </summary>
    public int RowCount { get; init; } = -1;

    /// <summary>For a <see cref="AccessibleRole.Table"/>: the number of columns, or -1 to take the cell count of its first row (ARIA <c>aria-colcount</c>).</summary>
    public int ColumnCount { get; init; } = -1;

    /// <summary>For a row or cell: its row's position in the table, from 0, or -1 to take the row's position among the table's children (ARIA <c>aria-rowindex</c>, made 0-based).</summary>
    public int RowIndex { get; init; } = -1;

    /// <summary>For a cell: its column's position in the table, from 0, or -1 to take the cell's position in its row (ARIA <c>aria-colindex</c>, made 0-based).</summary>
    public int ColumnIndex { get; init; } = -1;

    /// <summary>For a cell: how many rows it covers (ARIA <c>aria-rowspan</c>, HTML <c>rowspan</c>). 1 for the usual cell; 0 means to the end of its row group (HTML <c>rowspan="0"</c>). A span is cut at the end of the row group the cell is in, and values above 65534 count as 65534.</summary>
    public int RowSpan { get; init; } = 1;

    /// <summary>For a cell: how many columns it covers (ARIA <c>aria-colspan</c>). 1 for the usual cell.</summary>
    public int ColumnSpan { get; init; } = 1;

    /// <summary>
    /// Whether the node is a live region and how urgently its changes are spoken (WAI-ARIA <c>aria-live</c>). <see cref="AccessibleLive.Default"/>
    /// leaves it to the role: alerts are assertive, status messages and logs polite, everything else is not live.
    /// </summary>
    public AccessibleLive Live { get; init; }

    /// <summary>Whether the node has a numeric range (it is <see cref="NumberValue"/> that carries its value).</summary>
    public bool HasRange => !double.IsNaN(NumberValue);
}
