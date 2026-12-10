using OnePlatform.Shell;

namespace OnePlatform;

/// <summary>One entry of a popup menu shown with <see cref="Window.ShowContextMenuAsync"/>: an action, a separator, a check item or a submenu.</summary>
public sealed record NativeMenuItem
{
    /// <summary>The deepest a submenu may nest.</summary>
    public const int MaxDepth = 8;

    private readonly string _label = "";

    /// <summary>Creates an action item.</summary>
    /// <param name="id">What <see cref="ContextMenuResult.Id"/> reports when the user picks it: greater than 0 and unique within the whole menu, submenus included.</param>
    /// <param name="label">The text shown, taken literally (an ampersand is not a mnemonic marker).</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="id"/> is not greater than 0.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="label"/> is null.</exception>
    public NativeMenuItem(int id, string label)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(id);
        ArgumentNullException.ThrowIfNull(label);
        Id = id;
        _label = label;
    }

    /// <summary>Creates an item that opens a submenu. It has no id: only the items inside report one.</summary>
    /// <param name="label">The text shown, taken literally.</param>
    /// <param name="submenu">The submenu's items, at least one.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public NativeMenuItem(string label, IReadOnlyList<NativeMenuItem> submenu)
    {
        ArgumentNullException.ThrowIfNull(label);
        ArgumentNullException.ThrowIfNull(submenu);
        _label = label;
        Submenu = submenu;
    }

    private NativeMenuItem()
    {
        IsSeparator = true;
    }

    /// <summary>A horizontal rule between groups of items.</summary>
    public static NativeMenuItem Separator { get; } = new();

    /// <summary>What a pick reports; 0 for a separator. For an item that only opens a <see cref="Submenu"/> it is never reported.</summary>
    public int Id { get; init; }

    /// <summary>The text shown.</summary>
    public string Label
    {
        get => _label;
        init => _label = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>False greys the item out; it cannot be picked. True by default.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>True draws the system's check mark beside the item.</summary>
    public bool Checked { get; init; }

    /// <summary>
    /// The shortcut text shown at the item's right edge, such as <c>Ctrl+C</c>. It is only text: the menu does not listen for the keys, and the
    /// text is shown as given, so write it the way the platform writes shortcuts (<c>⌘C</c> on macOS, <c>Ctrl+C</c> on Windows).
    /// </summary>
    public string? Accelerator { get; init; }

    /// <summary>Items of a submenu that opens from this one; null for a plain item.</summary>
    public IReadOnlyList<NativeMenuItem>? Submenu { get; init; }

    /// <summary>True for <see cref="Separator"/>.</summary>
    public bool IsSeparator { get; }

    /// <summary>Checks a whole menu: not empty, ids unique and above 0, nesting within <see cref="MaxDepth"/>.</summary>
    internal static void Validate(IReadOnlyList<NativeMenuItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0)
        {
            throw new ArgumentException("A menu needs at least one item.", nameof(items));
        }

        var seen = new HashSet<int>();
        Walk(items, 1, seen);
    }

    private static void Walk(IReadOnlyList<NativeMenuItem> items, int depth, HashSet<int> seen)
    {
        if (depth > MaxDepth)
        {
            throw new ArgumentException($"Submenus nest at most {MaxDepth} deep.", nameof(items));
        }

        foreach (var item in items)
        {
            ArgumentNullException.ThrowIfNull(item, nameof(items));
            if (item.IsSeparator)
            {
                continue;
            }

            if (item.Submenu is { } sub)
            {
                if (sub.Count == 0)
                {
                    throw new ArgumentException($"The submenu of '{item.Label}' is empty.", nameof(items));
                }

                Walk(sub, depth + 1, seen);
                continue;
            }

            if (item.Id <= 0)
            {
                throw new ArgumentException($"The item '{item.Label}' needs an id above 0.", nameof(items));
            }

            if (!seen.Add(item.Id))
            {
                throw new ArgumentException($"The id {item.Id} is used by more than one item.", nameof(items));
            }
        }
    }

    /// <summary>Finds an enabled action item by id, searching submenus.</summary>
    internal static NativeMenuItem? Find(IReadOnlyList<NativeMenuItem> items, int id)
    {
        foreach (var item in items)
        {
            if (item.Submenu is { } sub)
            {
                if (Find(sub, id) is { } found)
                {
                    return found;
                }
            }
            else if (!item.IsSeparator && item.Id == id)
            {
                return item;
            }
        }

        return null;
    }
}

/// <summary>How a popup menu ended.</summary>
public enum ContextMenuResultKind : byte
{
    /// <summary>The user picked an item; <see cref="ContextMenuResult.Id"/> says which.</summary>
    Chosen,

    /// <summary>The menu closed without a pick: Escape, a click outside, the window lost focus, the window closed or the call was cancelled.</summary>
    Dismissed,
}

/// <summary>The outcome of <see cref="Window.ShowContextMenuAsync"/>.</summary>
/// <param name="Kind">Whether an item was picked.</param>
/// <param name="Id">The picked item's <see cref="NativeMenuItem.Id"/>; 0 when dismissed.</param>
public readonly record struct ContextMenuResult(ContextMenuResultKind Kind, int Id)
{
    /// <summary>The menu closed without a pick.</summary>
    public static ContextMenuResult Dismissed { get; } = new(ContextMenuResultKind.Dismissed, 0);

    /// <summary>True when an item was picked.</summary>
    public bool IsChosen => Kind == ContextMenuResultKind.Chosen;
}

/// <summary>The window system has no popup menu service the app can use, so the app draws its own menu. Ask first with <see cref="Window.IsContextMenuSupported"/>.</summary>
public sealed class ContextMenuUnavailableException : ShellUnavailableException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="reason">Why there is no menu on this platform, in words for the developer.</param>
    /// <exception cref="ArgumentNullException"><paramref name="reason"/> is null.</exception>
    public ContextMenuUnavailableException(string reason)
        : base("Native context menu", reason)
    {
    }
}

/// <summary>Standard actions of the floating text menu on a phone. Share and Look Up are left out silently where the platform has none.</summary>
[Flags]
public enum TextEditActions
{
    /// <summary>None of the standard actions.</summary>
    None = 0,

    /// <summary>Cut the selection.</summary>
    Cut = 1,

    /// <summary>Copy the selection.</summary>
    Copy = 2,

    /// <summary>Paste the clipboard.</summary>
    Paste = 4,

    /// <summary>Select all the text of the field.</summary>
    SelectAll = 8,

    /// <summary>Share the selection through the system's share sheet (Android, iOS).</summary>
    Share = 16,

    /// <summary>Look the selection up in the system dictionary (iOS).</summary>
    LookUp = 32,
}

/// <summary>An app-defined entry of the floating text menu.</summary>
/// <param name="Id">What <see cref="TextEditChoice.CustomId"/> reports: 100 or more.</param>
/// <param name="Label">The text shown.</param>
public readonly record struct TextEditMenuItem(int Id, string Label)
{
    /// <summary>The smallest custom id.</summary>
    public const int MinId = 100;
}

/// <summary>What the floating text menu offers.</summary>
/// <param name="Standard">The standard actions to show; the others are left out.</param>
/// <param name="Extra">Further items after the standard ones; null for none. Ids are 100 or more and unique.</param>
public readonly record struct TextEditMenu(TextEditActions Standard, IReadOnlyList<TextEditMenuItem>? Extra = null);

/// <summary>Which action of the floating text menu was picked.</summary>
public enum TextEditAction : byte
{
    /// <summary>Cut.</summary>
    Cut,

    /// <summary>Copy.</summary>
    Copy,

    /// <summary>Paste.</summary>
    Paste,

    /// <summary>Select all.</summary>
    SelectAll,

    /// <summary>Share.</summary>
    Share,

    /// <summary>Look up.</summary>
    LookUp,

    /// <summary>An app-defined item; see <see cref="TextEditChoice.CustomId"/>.</summary>
    Custom,
}

/// <summary>The pick the floating text menu reports.</summary>
/// <param name="Action">What was picked.</param>
/// <param name="CustomId">The <see cref="TextEditMenuItem.Id"/> when <paramref name="Action"/> is <see cref="TextEditAction.Custom"/>; otherwise 0.</param>
public readonly record struct TextEditChoice(TextEditAction Action, int CustomId = 0);

/// <summary>The floating text menu is not available here; desktop apps use <see cref="Window.ShowContextMenuAsync"/> or their own menu.</summary>
public sealed class TextEditMenuUnavailableException : ShellUnavailableException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="reason">Why there is no such menu on this platform.</param>
    /// <exception cref="ArgumentNullException"><paramref name="reason"/> is null.</exception>
    public TextEditMenuUnavailableException(string reason)
        : base("Floating text edit menu", reason)
    {
    }
}

/// <summary>
/// Reads and drives the menus a window has open without a real click or touch, for automated tests and an app's test harness. Real code
/// has no use for it. Every member works on the app's UI thread, except <see cref="ChooseContextMenuItem"/> and
/// <see cref="DismissContextMenu"/>, which may be called from any thread (Windows keeps the thread that opened the menu inside its own message
/// loop while the menu is open).
/// </summary>
public sealed class WindowTestHooks
{
    private readonly Window _window;

    internal WindowTestHooks(Window window) => _window = window;

    /// <summary>How many times the app completed and cancelled an autofill form on this window (<see cref="Window.CompleteAutofill"/>, <see cref="Window.CancelAutofill"/>).</summary>
    public (int Completed, int Cancelled) AutofillEnds => _window.AutofillEnds;

    /// <summary>The items of the context menu that is open, or null when none is.</summary>
    public IReadOnlyList<NativeMenuItem>? OpenContextMenu => _window.OpenContextMenuItems;

    /// <summary>Picks an item of the open context menu as if the user had. Returns false when no menu is open or no enabled item has that id.</summary>
    /// <param name="id">The item's <see cref="NativeMenuItem.Id"/>.</param>
    public bool ChooseContextMenuItem(int id) => _window.TestChooseContextMenuItem(id);

    /// <summary>Closes the open context menu as if the user pressed Escape. Returns false when none is open.</summary>
    public bool DismissContextMenu() => _window.TestDismissContextMenu();

    /// <summary>What the floating text menu is showing, or null when it is hidden.</summary>
    public TextEditMenu? OpenTextEditMenu => _window.OpenTextEditMenuState;

    /// <summary>Picks an action of the floating text menu as if the user had. Returns false when the menu is hidden or does not offer it.</summary>
    /// <param name="choice">The action; for <see cref="TextEditAction.Custom"/> the item id.</param>
    public bool ChooseTextEditAction(TextEditChoice choice) => _window.TestChooseTextEditAction(choice);

    /// <summary>Hides the floating text menu as if the user tapped away. Returns false when it was hidden.</summary>
    public bool DismissTextEditMenu() => _window.TestDismissTextEditMenu();

    /// <summary>Starts a drag from another program over the window, as if the pointer had just brought it in. Raises <see cref="PlatformEventKind.DragEnter"/>. Returns false when the window does not accept drops or the data is empty.</summary>
    /// <param name="data">What the other program offers.</param>
    /// <param name="allowed">The actions its source allows.</param>
    /// <param name="x">Window pixels.</param>
    /// <param name="y">Window pixels.</param>
    /// <param name="modifiers">Keys held.</param>
    public bool DragEnter(DragData data, DragActions allowed, float x, float y, KeyModifiers modifiers = KeyModifiers.None)
    {
        ArgumentNullException.ThrowIfNull(data);
        return _window.TestDragEnter(data, allowed, x, y, modifiers);
    }

    /// <summary>Moves the injected drag. Raises <see cref="PlatformEventKind.DragOver"/>; false when no injected drag is in progress.</summary>
    public bool DragOver(float x, float y, KeyModifiers modifiers = KeyModifiers.None) => _window.TestDragOver(x, y, modifiers);

    /// <summary>Takes the injected drag out of the window. Raises <see cref="PlatformEventKind.DragLeave"/>; false when none is in progress.</summary>
    public bool DragLeave() => _window.TestDragLeave();

    /// <summary>Releases the injected drag over the window. Raises <see cref="PlatformEventKind.Drop"/>; false when none is in progress.</summary>
    public bool Drop(float x, float y, KeyModifiers modifiers = KeyModifiers.None) => _window.TestDrop(x, y, modifiers);

    /// <summary>What the app last answered the injected drag with through <see cref="DragOffer.Accept"/>.</summary>
    public DragActions DragAnswer => _window.TestDragAnswer();

    /// <summary>What the app told <see cref="DragOffer.Finish"/> after the injected drop, or null before it did.</summary>
    public DragActions? DropResult => _window.TestDropResult;

    /// <summary>The data of the drag the app started with <see cref="Window.StartDragAsync"/> and that has not ended, or null. Only the headless backend keeps it for a test to read.</summary>
    public DragData? StartedDrag => _window.TestStartedDrag;

    /// <summary>The actions the app allowed for <see cref="StartedDrag"/>.</summary>
    public DragActions StartedDragAllowed => _window.TestStartedDragAllowed;

    /// <summary>Ends <see cref="StartedDrag"/> as if a target took <paramref name="result"/> (or the user cancelled, for <see cref="DragActions.None"/>). False when no drag is running.</summary>
    public bool CompleteDrag(DragActions result) => _window.TestCompleteDrag(result);
}
