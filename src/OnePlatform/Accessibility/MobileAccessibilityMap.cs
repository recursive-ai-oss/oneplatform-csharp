using System.Linq;
using System.Globalization;
using System.Text;

namespace OnePlatform.Accessibility;

/// <summary>What an element is, as UIKit's accessibility traits say it. Each member names the <c>UIAccessibilityTrait…</c> constant it becomes.</summary>
[Flags]
internal enum MobileTraits
{
    None = 0,
    Button = 1 << 0,
    Link = 1 << 1,
    Image = 1 << 2,
    Selected = 1 << 3,
    StaticText = 1 << 4,
    NotEnabled = 1 << 5,
    SearchField = 1 << 6,
    Adjustable = 1 << 7,
    Header = 1 << 8,
    UpdatesFrequently = 1 << 9,
    ToggleButton = 1 << 10,
}

/// <summary>One entry of an iOS element's <c>accessibilityCustomActions</c>: the name VoiceOver lists and what the provider is asked when it is chosen.</summary>
/// <param name="Name">The name read out in VoiceOver's actions rotor. Unique among one node's actions.</param>
/// <param name="Action">The provider action it carries out.</param>
/// <param name="Args">Its arguments.</param>
internal readonly record struct MobileCustomAction(string Name, AccessibleAction Action, AccessibleActionArgs Args);

/// <summary>
/// How an <see cref="AccessibleNode"/> becomes what UIKit's accessibility elements and Android's <c>AccessibilityNodeInfo</c> say about it.
/// The role choices follow the Core-AAM mappings and each system's own documentation (UIAccessibilityTraits and the
/// <c>UIAccessibility</c> protocol on Apple's side, the widget class names and node properties on Android's). Free of system calls so it
/// is tested anywhere.
/// </summary>
internal static class MobileAccessibilityMap
{
    private const char FieldSeparator = '\u001f';

    // ---- shared -------------------------------------------------------------------------------------------------------------------

    /// <summary>Whether the node takes text from the keyboard.</summary>
    public static bool IsTextInput(AccessibleNode node) =>
        node.Role is AccessibleRole.TextField or AccessibleRole.TextArea or AccessibleRole.SearchField ||
        (node.Role == AccessibleRole.ComboBox && node.Text is not null);

    /// <summary>Whether a node that has a state of checked or not is read that way.</summary>
    public static bool IsCheckable(AccessibleNode node) => node.Role is AccessibleRole.CheckBox or AccessibleRole.Switch or AccessibleRole.ToggleButton
        or AccessibleRole.RadioButton or AccessibleRole.MenuItemCheckBox or AccessibleRole.MenuItemRadio;

    /// <summary>Whether the action may be asked of the node: it is one the node lists.</summary>
    public static bool Offers(AccessibleNode node, AccessibleAction action) => action switch
    {
        AccessibleAction.Press => node.Actions.HasFlag(AccessibleActions.Press),
        AccessibleAction.Focus => node.Actions.HasFlag(AccessibleActions.Focus),
        AccessibleAction.Increment => node.Actions.HasFlag(AccessibleActions.Increment),
        AccessibleAction.Decrement => node.Actions.HasFlag(AccessibleActions.Decrement),
        AccessibleAction.SetValue => node.Actions.HasFlag(AccessibleActions.SetValue),
        AccessibleAction.Expand => node.Actions.HasFlag(AccessibleActions.Expand),
        AccessibleAction.Collapse => node.Actions.HasFlag(AccessibleActions.Collapse),
        AccessibleAction.SetSelection => node.Actions.HasFlag(AccessibleActions.SetSelection),
        _ => false,
    };

    /// <summary>The current number of a ranged node, as text.</summary>
    public static string NumberText(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    /// <summary>The value read after the name: a field's text, a checkable's on/off, a slider's reading.</summary>
    public static string? ValueText(AccessibleNode node)
    {
        if (node.States.HasFlag(AccessibleStates.Password) && IsTextInput(node))
        {
            return new string('\u2022', (node.Text ?? node.Value ?? "").Length);
        }

        if (IsTextInput(node))
        {
            return node.Text ?? node.Value;
        }

        if (IsCheckable(node))
        {
            return node.States.HasFlag(AccessibleStates.Mixed) ? "mixed" : node.States.HasFlag(AccessibleStates.Checked) ? "1" : "0";
        }

        if (!string.IsNullOrEmpty(node.Value))
        {
            return node.Value;
        }

        if (IsRanged(node))
        {
            return NumberText(node.NumberValue);
        }

        if (node.States.HasFlag(AccessibleStates.Expandable))
        {
            return node.States.HasFlag(AccessibleStates.Expanded) ? "expanded" : "collapsed";
        }

        return null;
    }

    // ---- iOS ----------------------------------------------------------------------------------------------------------------------

    /// <summary>The UIKit traits of a node.</summary>
    public static MobileTraits Traits(AccessibleNode node)
    {
        var t = node.Role switch
        {
            AccessibleRole.StaticText => MobileTraits.StaticText,
            AccessibleRole.Heading => MobileTraits.Header | MobileTraits.StaticText,
            AccessibleRole.Link => MobileTraits.Link,
            AccessibleRole.Image => MobileTraits.Image,
            AccessibleRole.Button or AccessibleRole.MenuButton or AccessibleRole.MenuItem or AccessibleRole.Tab => MobileTraits.Button,
            AccessibleRole.CheckBox or AccessibleRole.RadioButton or AccessibleRole.MenuItemCheckBox or AccessibleRole.MenuItemRadio => MobileTraits.Button,
            AccessibleRole.Switch or AccessibleRole.ToggleButton => MobileTraits.Button | MobileTraits.ToggleButton,
            AccessibleRole.SearchField => MobileTraits.SearchField,
            AccessibleRole.Slider or AccessibleRole.SpinButton => MobileTraits.Adjustable,
            _ => MobileTraits.None,
        };

        if (node.States.HasFlag(AccessibleStates.Selected) || (IsCheckable(node) && node.Role is not (AccessibleRole.Switch or AccessibleRole.ToggleButton) && node.States.HasFlag(AccessibleStates.Checked)))
        {
            t |= MobileTraits.Selected;
        }

        if (node.States.HasFlag(AccessibleStates.Disabled))
        {
            t |= MobileTraits.NotEnabled;
        }

        if (node.States.HasFlag(AccessibleStates.Busy))
        {
            t |= MobileTraits.UpdatesFrequently;
        }

        if (node.Role is AccessibleRole.ProgressBar or AccessibleRole.Meter)
        {
            t |= MobileTraits.UpdatesFrequently;
        }

        return t;
    }

    /// <summary>
    /// What iOS reads as the element's <c>accessibilityValue</c>: <see cref="ValueText"/> followed by one plain word for each state UIKit has no
    /// trait for (mixed, read only, required, invalid, multiline, selectable), separated by commas. UIKit offers the value, which VoiceOver always
    /// reads after the name, and the hint, which users can turn off; the states go in the value so they are never lost. Null when there is nothing to say.
    /// </summary>
    public static string? IosValue(AccessibleNode node)
    {
        var value = ValueText(node);
        var s = node.States;
        var words = new List<string>(6);
        if (s.HasFlag(AccessibleStates.Mixed) && !IsCheckable(node))
        {
            words.Add("mixed");
        }

        if (s.HasFlag(AccessibleStates.ReadOnly))
        {
            words.Add("read only");
        }

        if (s.HasFlag(AccessibleStates.Required))
        {
            words.Add("required");
        }

        if (s.HasFlag(AccessibleStates.Invalid))
        {
            words.Add("invalid");
        }

        if (s.HasFlag(AccessibleStates.Multiline) && node.Role != AccessibleRole.TextArea)
        {
            words.Add("multiline");
        }

        if (s.HasFlag(AccessibleStates.Selectable))
        {
            words.Add("selectable");
        }

        if (words.Count == 0)
        {
            return value;
        }

        var tail = string.Join(", ", words);
        return string.IsNullOrEmpty(value) ? tail : value + ", " + tail;
    }

    /// <summary>
    /// The custom actions an iOS element offers (<c>UIAccessibilityCustomAction</c>) for the actions the node lists beyond activate, increment
    /// and decrement, which UIKit has methods for. iOS passes no argument with a custom action, so the ones that need one have a fixed argument:
    /// a ranged node's set value goes to its minimum or its maximum, a field's set value clears the text and its set selection selects all of it.
    /// </summary>
    public static List<MobileCustomAction> IosCustomActions(AccessibleNode node)
    {
        var list = new List<MobileCustomAction>();
        if (Offers(node, AccessibleAction.Focus))
        {
            list.Add(new("Focus", AccessibleAction.Focus, default));
        }

        if (Offers(node, AccessibleAction.SetValue))
        {
            if (IsRanged(node))
            {
                list.Add(new("Set value to minimum", AccessibleAction.SetValue, new AccessibleActionArgs(Number: node.Minimum)));
                list.Add(new("Set value to maximum", AccessibleAction.SetValue, new AccessibleActionArgs(Number: node.Maximum)));
            }
            else
            {
                list.Add(new("Set value to empty", AccessibleAction.SetValue, new AccessibleActionArgs(Text: "")));
            }
        }

        if (Offers(node, AccessibleAction.Expand))
        {
            list.Add(new("Expand", AccessibleAction.Expand, default));
        }

        if (Offers(node, AccessibleAction.Collapse))
        {
            list.Add(new("Collapse", AccessibleAction.Collapse, default));
        }

        if (Offers(node, AccessibleAction.SetSelection))
        {
            list.Add(new("Set selection to all text", AccessibleAction.SetSelection, new AccessibleActionArgs(Start: 0, End: (node.Text ?? node.Value ?? "").Length)));
        }

        return list;
    }

    /// <summary>
    /// The modal node that holds the screen reader: the last node in reading order with <see cref="AccessibleStates.Modal"/> that has an element
    /// at or below it, or 0. Only elements inside it are served, which is what <c>accessibilityViewIsModal</c> asks of a view's siblings.
    /// </summary>
    public static int IosModalRoot(AccessibilitySnapshot snapshot) => IosLayout(snapshot).Modal;

    // Roles whose subtree reads as one element: the children are the label, not elements of their own.
    private static bool IsLeafRole(AccessibleRole role) => role is
        AccessibleRole.Button or AccessibleRole.ToggleButton or AccessibleRole.MenuButton or AccessibleRole.CheckBox or AccessibleRole.Switch
        or AccessibleRole.RadioButton or AccessibleRole.TextField or AccessibleRole.TextArea or AccessibleRole.SearchField or AccessibleRole.ComboBox
        or AccessibleRole.Slider or AccessibleRole.SpinButton or AccessibleRole.ProgressBar or AccessibleRole.Meter or AccessibleRole.Tab
        or AccessibleRole.MenuItem or AccessibleRole.MenuItemCheckBox or AccessibleRole.MenuItemRadio or AccessibleRole.Link or AccessibleRole.Heading
        or AccessibleRole.Image or AccessibleRole.StaticText or AccessibleRole.Option or AccessibleRole.ScrollBar;

    /// <summary>What a screen reader says for a node: its name, or when it has none the text of the static text below it.</summary>
    public static string Label(AccessibilitySnapshot snapshot, AccessibleNode node)
    {
        if (!string.IsNullOrEmpty(node.Name))
        {
            return node.Name;
        }

        if (node.Role == AccessibleRole.StaticText || !IsLeafRole(node.Role))
        {
            return "";
        }

        var text = new StringBuilder();
        var stack = new Stack<int>();
        for (var i = node.Children.Count - 1; i >= 0; i--)
        {
            stack.Push(node.Children[i]);
        }

        var budget = 64;
        while (stack.Count > 0 && budget-- > 0)
        {
            if (snapshot.Get(stack.Pop()) is not { } child)
            {
                continue;
            }

            if (child.Role == AccessibleRole.StaticText && !string.IsNullOrEmpty(child.Name))
            {
                if (text.Length > 0)
                {
                    text.Append(' ');
                }

                text.Append(child.Name);
            }
            else
            {
                for (var i = child.Children.Count - 1; i >= 0; i--)
                {
                    stack.Push(child.Children[i]);
                }
            }
        }

        return text.ToString();
    }

    /// <summary>
    /// The nodes to expose as UIKit accessibility elements, in reading order: the ones with something to say or do. Containers are left out
    /// when element nodes below them carry their content (VoiceOver moves through elements in order, and the order carries the structure); a
    /// control's own parts are not separate elements. A container with a name or text and no element below it is an element itself, since
    /// its text would otherwise never be read.
    /// </summary>
    public static List<int> IosElements(AccessibilitySnapshot snapshot) => IosLayout(snapshot).Elements;

    /// <summary>The elements (as <see cref="IosElements"/>) and the modal root (as <see cref="IosModalRoot"/>) in one pass.</summary>
    internal static (List<int> Elements, int Modal) IosLayout(AccessibilitySnapshot snapshot)
    {
        // Children come after their parent in Order, so walking it backwards settles every child before its parent.
        var isElement = new Dictionary<int, bool>();
        var elementBelow = new HashSet<int>();
        for (var i = snapshot.Order.Count - 1; i >= 0; i--)
        {
            if (snapshot.Get(snapshot.Order[i]) is not { } node)
            {
                continue;
            }

            var below = false;
            foreach (var child in node.Children)
            {
                if (isElement.GetValueOrDefault(child) || elementBelow.Contains(child))
                {
                    below = true;
                    break;
                }
            }

            if (below)
            {
                elementBelow.Add(node.Id);
            }

            isElement[node.Id] = IsElement(snapshot, node, below);
        }

        var result = new List<int>();
        var stack = new Stack<int>();
        stack.Push(snapshot.RootId);
        while (stack.Count > 0)
        {
            if (snapshot.Get(stack.Pop()) is not { } node)
            {
                continue;
            }

            if (isElement.GetValueOrDefault(node.Id))
            {
                result.Add(node.Id);
                if (IsLeafRole(node.Role))
                {
                    continue;
                }
            }

            for (var i = node.Children.Count - 1; i >= 0; i--)
            {
                stack.Push(node.Children[i]);
            }
        }

        for (var i = snapshot.Order.Count - 1; i >= 0; i--)
        {
            if (snapshot.Get(snapshot.Order[i]) is not { } modal || !modal.States.HasFlag(AccessibleStates.Modal))
            {
                continue;
            }

            var inside = result.Where(id => IsAtOrBelow(snapshot, id, modal.Id)).ToList();
            if (inside.Count > 0)
            {
                return (inside, modal.Id);
            }
        }

        return (result, 0);
    }

    private static bool IsAtOrBelow(AccessibilitySnapshot snapshot, int id, int ancestor)
    {
        for (var depth = 0; id != 0 && depth < 256; depth++)
        {
            if (id == ancestor)
            {
                return true;
            }

            id = snapshot.Get(id)?.ParentId ?? 0;
        }

        return false;
    }

    private static bool IsElement(AccessibilitySnapshot snapshot, AccessibleNode node, bool elementBelow)
    {
        if (node.Bounds.Width <= 0 || node.Bounds.Height <= 0)
        {
            return false;
        }

        if (IsLeafRole(node.Role))
        {
            return IsTextInput(node) || node.Actions != AccessibleActions.None || Label(snapshot, node).Length > 0 || ValueText(node) is not null;
        }

        // A group the app named and made operable (a card that can be pressed) is an element too.
        if (node.Role is AccessibleRole.Alert or AccessibleRole.Status or AccessibleRole.Dialog or AccessibleRole.AlertDialog
            ? !string.IsNullOrEmpty(node.Name)
            : node.Actions.HasFlag(AccessibleActions.Press) && !string.IsNullOrEmpty(node.Name))
        {
            return true;
        }

        // Any other container reads as an element only when it has text of its own and nothing below it is read instead.
        return !elementBelow && (!string.IsNullOrEmpty(node.Name) || !string.IsNullOrEmpty(node.Text));
    }

    // ---- Android ------------------------------------------------------------------------------------------------------------------

    /// <summary>The widget class name Android's services key on: <c>AccessibilityNodeInfo.getClassName</c>.</summary>
    public static string AndroidClass(AccessibleNode node) => node.Role switch
    {
        AccessibleRole.Button or AccessibleRole.MenuButton or AccessibleRole.MenuItem or AccessibleRole.Tab => "android.widget.Button",
        AccessibleRole.ToggleButton => "android.widget.ToggleButton",
        AccessibleRole.CheckBox or AccessibleRole.MenuItemCheckBox => "android.widget.CheckBox",
        AccessibleRole.Switch => "android.widget.Switch",
        AccessibleRole.RadioButton or AccessibleRole.MenuItemRadio => "android.widget.RadioButton",
        AccessibleRole.RadioGroup => "android.widget.RadioGroup",
        AccessibleRole.TextField or AccessibleRole.TextArea or AccessibleRole.SearchField => "android.widget.EditText",
        AccessibleRole.ComboBox => node.Text is not null ? "android.widget.EditText" : "android.widget.Spinner",
        AccessibleRole.Slider => "android.widget.SeekBar",
        AccessibleRole.ProgressBar or AccessibleRole.Meter => "android.widget.ProgressBar",
        AccessibleRole.Image => "android.widget.ImageView",
        AccessibleRole.StaticText or AccessibleRole.Heading or AccessibleRole.Link or AccessibleRole.Paragraph or AccessibleRole.Option => "android.widget.TextView",
        AccessibleRole.List or AccessibleRole.ListBox or AccessibleRole.Menu => "android.widget.ListView",
        AccessibleRole.Table or AccessibleRole.Tree => "android.widget.GridView",
        AccessibleRole.TabList => "android.widget.TabWidget",
        AccessibleRole.ScrollBar => "android.widget.ScrollView",
        _ => "android.view.View",
    };

    /// <summary>Bits of the state word sent to the Android side (see <c>OnePlatformActivity.java</c>).</summary>
    [Flags]
    public enum AndroidFlags
    {
        None = 0,
        Checkable = 1,
        Checked = 2,
        Focusable = 4,
        Focused = 8,
        Enabled = 16,
        Selected = 32,
        Editable = 64,
        Password = 128,
        Multiline = 256,
        Clickable = 512,
        Heading = 1024,
        Expandable = 2048,
        Expanded = 4096,
        Invalid = 8192,
        Important = 16384,
        Required = 32768,
    }

    /// <summary>Bits of the action word sent to the Android side.</summary>
    [Flags]
    public enum AndroidActions
    {
        None = 0,
        Click = 1,
        Focus = 2,
        SetText = 4,
        SetSelection = 8,
        Increment = 16,
        Decrement = 32,
        Expand = 64,
        Collapse = 128,
        SetProgress = 256,
    }

    /// <summary>
    /// Whether the node really has a range to report. A provider that fills <see cref="AccessibleNode.NumberValue"/> with 0 on every node
    /// (rather than leaving it NaN) would otherwise give buttons, headings and text fields a (0, 0, 0) range, a "0" value and a progress
    /// action in place of set text. The role of a slider, spin button, progress bar, meter or scroll bar, or a minimum below the maximum,
    /// shows the range is meant.
    /// </summary>
    public static bool IsRanged(AccessibleNode node) =>
        node.HasRange
        && (node.Role is AccessibleRole.Slider or AccessibleRole.SpinButton or AccessibleRole.ProgressBar or AccessibleRole.Meter or AccessibleRole.ScrollBar
            || node.Maximum > node.Minimum);

    /// <summary>The state flags of a node on Android.</summary>
    public static AndroidFlags FlagsOf(AccessibleNode node, bool focused, bool important)
    {
        var s = node.States;
        var f = AndroidFlags.None;
        void Set(bool on, AndroidFlags flag)
        {
            if (on)
            {
                f |= flag;
            }
        }

        Set(IsCheckable(node), AndroidFlags.Checkable);
        Set(IsCheckable(node) && s.HasFlag(AccessibleStates.Checked) && !s.HasFlag(AccessibleStates.Mixed), AndroidFlags.Checked);
        Set(s.HasFlag(AccessibleStates.Focusable) || node.Actions.HasFlag(AccessibleActions.Focus), AndroidFlags.Focusable);
        Set(focused, AndroidFlags.Focused);
        Set(!s.HasFlag(AccessibleStates.Disabled), AndroidFlags.Enabled);
        Set(s.HasFlag(AccessibleStates.Selected), AndroidFlags.Selected);
        Set(IsTextInput(node) && !s.HasFlag(AccessibleStates.ReadOnly) && !s.HasFlag(AccessibleStates.Disabled), AndroidFlags.Editable);
        Set(s.HasFlag(AccessibleStates.Password), AndroidFlags.Password);
        Set(s.HasFlag(AccessibleStates.Multiline) || node.Role == AccessibleRole.TextArea, AndroidFlags.Multiline);
        Set(node.Actions.HasFlag(AccessibleActions.Press), AndroidFlags.Clickable);
        Set(node.Role == AccessibleRole.Heading, AndroidFlags.Heading);
        Set(s.HasFlag(AccessibleStates.Expandable), AndroidFlags.Expandable);
        Set(s.HasFlag(AccessibleStates.Expandable) && s.HasFlag(AccessibleStates.Expanded), AndroidFlags.Expanded);
        Set(s.HasFlag(AccessibleStates.Invalid), AndroidFlags.Invalid);
        Set(important, AndroidFlags.Important);
        Set(s.HasFlag(AccessibleStates.Required), AndroidFlags.Required);
        return f;
    }

    /// <summary>The actions of a node on Android.</summary>
    public static AndroidActions ActionsOf(AccessibleNode node)
    {
        var a = node.Actions;
        var r = AndroidActions.None;
        void Set(bool on, AndroidActions action)
        {
            if (on)
            {
                r |= action;
            }
        }

        Set(a.HasFlag(AccessibleActions.Press), AndroidActions.Click);
        Set(a.HasFlag(AccessibleActions.Focus), AndroidActions.Focus);
        Set(a.HasFlag(AccessibleActions.SetValue) && !IsRanged(node), AndroidActions.SetText);
        Set(a.HasFlag(AccessibleActions.SetValue) && IsRanged(node), AndroidActions.SetProgress);
        Set(a.HasFlag(AccessibleActions.SetSelection), AndroidActions.SetSelection);
        Set(a.HasFlag(AccessibleActions.Increment), AndroidActions.Increment);
        Set(a.HasFlag(AccessibleActions.Decrement), AndroidActions.Decrement);
        Set(a.HasFlag(AccessibleActions.Expand), AndroidActions.Expand);
        Set(a.HasFlag(AccessibleActions.Collapse), AndroidActions.Collapse);
        return r;
    }

    /// <summary>
    /// Everything the Android side needs to build an <c>AccessibilityNodeInfo</c> for a node, as one string: fields joined by U+001F, in
    /// this order — id, parent id, class name, state flags, action bits, left, top, right, bottom (window pixels), text, hint or description
    /// ("content description"), state description, range minimum, current, maximum (empty when the node has no range), selection start,
    /// selection end, heading level, children (comma separated ids). Text fields never contain U+001F.
    /// </summary>
    public static string EncodeAndroid(AccessibilitySnapshot snapshot, AccessibleNode node)
    {
        var focused = snapshot.FocusedId == node.Id;
        var important = node.Id != snapshot.RootId;
        var name = Label(snapshot, node);
        var text = name;
        var description = node.Description;
        var stateText = IsTextInput(node) || node.Role == AccessibleRole.StaticText || IsCheckable(node) ? null : ValueText(node);
        if (IsTextInput(node))
        {
            // A field's name is its hint: the text is what the user typed.
            description = string.IsNullOrEmpty(description) ? name : name + ". " + description;
            text = node.Text ?? node.Value ?? "";
        }

        var b = node.Bounds;
        var kids = string.Join(',', node.Children.Where(snapshot.Nodes.ContainsKey).Select(i => i.ToString(CultureInfo.InvariantCulture)));
        var range = IsRanged(node)
            ? new[] { NumberText(node.Minimum), NumberText(node.NumberValue), NumberText(node.Maximum) }
            : new[] { "", "", "" };
        var fields = new[]
        {
            node.Id.ToString(CultureInfo.InvariantCulture),
            node.ParentId.ToString(CultureInfo.InvariantCulture),
            AndroidClass(node),
            ((int)FlagsOf(node, focused, important)).ToString(CultureInfo.InvariantCulture),
            ((int)ActionsOf(node)).ToString(CultureInfo.InvariantCulture),
            ((int)Math.Floor(b.X)).ToString(CultureInfo.InvariantCulture),
            ((int)Math.Floor(b.Y)).ToString(CultureInfo.InvariantCulture),
            ((int)Math.Ceiling(b.X + b.Width)).ToString(CultureInfo.InvariantCulture),
            ((int)Math.Ceiling(b.Y + b.Height)).ToString(CultureInfo.InvariantCulture),
            Clean(text),
            Clean(description),
            Clean(stateText),
            range[0],
            range[1],
            range[2],
            node.SelectionStart.ToString(CultureInfo.InvariantCulture),
            node.SelectionEnd.ToString(CultureInfo.InvariantCulture),
            node.Level.ToString(CultureInfo.InvariantCulture),
            kids,
        };
        return string.Join(FieldSeparator, fields);
    }

    private static string Clean(string? s) => s is null ? "" : s.Replace(FieldSeparator, ' ');
}
