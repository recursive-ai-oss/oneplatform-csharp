namespace OnePlatform.Accessibility;

/// <summary>
/// What an accessible node is. The names follow the WAI-ARIA roles, which the platform bridges map to each system's own roles (the Core-AAM
/// mapping tables are the reference). A role the app does not know is <see cref="Generic"/>.
/// </summary>
public enum AccessibleRole
{
    /// <summary>A grouping element with no meaning of its own (ARIA <c>generic</c>).</summary>
    Generic = 0,

    /// <summary>A set of related elements (<c>group</c>).</summary>
    Group,

    /// <summary>The content of a window or a large region of it (<c>document</c>).</summary>
    Document,

    /// <summary>A self-contained piece of content (<c>article</c>).</summary>
    Article,

    /// <summary>A paragraph of text (<c>paragraph</c>).</summary>
    Paragraph,

    /// <summary>A run of text. Its content is the node's <see cref="AccessibleNode.Name"/>.</summary>
    StaticText,

    /// <summary>A heading; <see cref="AccessibleNode.Level"/> gives its level.</summary>
    Heading,

    /// <summary>A link.</summary>
    Link,

    /// <summary>A picture; the name is its description.</summary>
    Image,

    /// <summary>A push button.</summary>
    Button,

    /// <summary>A button that stays pressed; <see cref="AccessibleStates.Checked"/> says whether it is.</summary>
    ToggleButton,

    /// <summary>A button that opens a menu or popup.</summary>
    MenuButton,

    /// <summary>A check box.</summary>
    CheckBox,

    /// <summary>A switch: a check box that reads as on or off.</summary>
    Switch,

    /// <summary>A radio button.</summary>
    RadioButton,

    /// <summary>A set of radio buttons.</summary>
    RadioGroup,

    /// <summary>A single-line text field.</summary>
    TextField,

    /// <summary>A multi-line text field.</summary>
    TextArea,

    /// <summary>A text field for searching.</summary>
    SearchField,

    /// <summary>A text field with a list of suggested values.</summary>
    ComboBox,

    /// <summary>A list the user picks from.</summary>
    ListBox,

    /// <summary>An option of a <see cref="ListBox"/> or <see cref="ComboBox"/>.</summary>
    Option,

    /// <summary>A plain list.</summary>
    List,

    /// <summary>An item of a <see cref="List"/>.</summary>
    ListItem,

    /// <summary>A menu.</summary>
    Menu,

    /// <summary>A menu bar.</summary>
    MenuBar,

    /// <summary>An item of a menu.</summary>
    MenuItem,

    /// <summary>A menu item that can be checked.</summary>
    MenuItemCheckBox,

    /// <summary>A menu item that is one of a set of exclusive choices.</summary>
    MenuItemRadio,

    /// <summary>A slider; its value is in <see cref="AccessibleNode.Value"/>.</summary>
    Slider,

    /// <summary>A field with arrows that raise and lower a number.</summary>
    SpinButton,

    /// <summary>Progress of a task.</summary>
    ProgressBar,

    /// <summary>A gauge of a measurement within a range.</summary>
    Meter,

    /// <summary>A tab that selects a <see cref="TabPanel"/>.</summary>
    Tab,

    /// <summary>The row of tabs.</summary>
    TabList,

    /// <summary>The content a <see cref="Tab"/> selects.</summary>
    TabPanel,

    /// <summary>A table or grid.</summary>
    Table,

    /// <summary>A row of a table.</summary>
    Row,

    /// <summary>A cell of a table.</summary>
    Cell,

    /// <summary>A cell that heads a column.</summary>
    ColumnHeader,

    /// <summary>A cell that heads a row.</summary>
    RowHeader,

    /// <summary>A tree.</summary>
    Tree,

    /// <summary>An item of a tree; it may be expandable.</summary>
    TreeItem,

    /// <summary>A bar of tool buttons.</summary>
    Toolbar,

    /// <summary>A divider between sections, or a draggable splitter if it can be focused.</summary>
    Separator,

    /// <summary>A scroll bar.</summary>
    ScrollBar,

    /// <summary>A pop-up that describes another element.</summary>
    Tooltip,

    /// <summary>A dialog window or panel.</summary>
    Dialog,

    /// <summary>A dialog that interrupts the user with an urgent message.</summary>
    AlertDialog,

    /// <summary>A message that is announced when it appears.</summary>
    Alert,

    /// <summary>A status message that is announced politely.</summary>
    Status,

    /// <summary>A landmark of navigation links.</summary>
    Navigation,

    /// <summary>The main content landmark.</summary>
    Main,

    /// <summary>A landmark for the header of the page.</summary>
    Banner,

    /// <summary>A landmark for information about the page, such as a footer.</summary>
    ContentInfo,

    /// <summary>A landmark for supporting content.</summary>
    Complementary,

    /// <summary>A landmark for a named section.</summary>
    Region,

    /// <summary>A landmark for search.</summary>
    Search,

    /// <summary>A landmark for a form.</summary>
    Form,

    /// <summary>A group of rows of a table, such as a header, body or footer section. Its rows count as rows of the table.</summary>
    RowGroup,
}