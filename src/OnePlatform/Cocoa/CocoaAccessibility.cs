using System.Linq;
using System.Runtime.InteropServices;
using OnePlatform.Accessibility;

namespace OnePlatform.Cocoa;

/// <summary>
/// The macOS side of <see cref="WindowAccessibility"/>: the NSAccessibility protocol on a window's content view and on elements made for the
/// provider's nodes. Written against Apple's NSAccessibility documentation (the protocol's methods, the AX role, subrole and notification
/// names). Everything is pulled: the view answers from the provider when the system asks, an element is made the first time a node is asked
/// for and stays the same object for that node id until the node goes away, and nothing runs while the app is idle.
/// </summary>
internal sealed unsafe partial class CocoaAccessibility : IAccessibilityPlatform
{
    private const string AppKit = "/System/Library/Frameworks/AppKit.framework/AppKit";

    private static readonly Dictionary<nint, (CocoaAccessibility Owner, int Id)> ByElement = [];
    private static readonly object ClassLock = new();
    private static readonly nint[] s_classes = new nint[4];

    private readonly WindowAccessibility _owner;
    private readonly CocoaWindow _window;
    private readonly Dictionary<int, (nint Element, int Kind)> _elements = [];
    private bool _disposed;

    [LibraryImport(AppKit)]
    private static partial void NSAccessibilityPostNotification(nint element, nint name);

    [LibraryImport(AppKit)]
    private static partial void NSAccessibilityPostNotificationWithUserInfo(nint element, nint name, nint userInfo);

    public CocoaAccessibility(WindowAccessibility owner, CocoaWindow window)
    {
        _owner = owner;
        _window = window;
    }

    /// <summary>When set, every notification handed to the system is also recorded here, for tests: macOS delivers them only to out-of-process clients.</summary>
    internal List<(string Notification, int NodeId, string? Text)>? Posted { get; set; }

    /// <summary>The ids that have an element right now.</summary>
    internal IReadOnlyCollection<int> MaterializedIds => _elements.Keys;

    private IAccessibilityProvider? Provider => _disposed ? null : _owner.Provider;

    public void ProviderChanged(IAccessibilityProvider? provider) => DropElements(post: false);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        DropElements(post: false);
        _disposed = true;
    }

    private void DropElements(bool post)
    {
        DropColumns();
        foreach (var (id, (element, _)) in _elements)
        {
            ByElement.Remove(element);
            if (post)
            {
                NSAccessibilityPostNotification(element, ObjC.NSString("AXUIElementDestroyed"));
            }

            ObjC.objc_release(element);
        }

        _elements.Clear();
    }

    // ---- elements -----------------------------------------------------------------------------------------------------------------

    /// <summary>The element for a node: the content view for the root, otherwise a long-lived element made on first use. Null when the node does not exist.</summary>
    internal nint ElementFor(int id)
    {
        var provider = Provider;
        if (provider is null || id == 0)
        {
            return 0;
        }

        if (id == provider.RootId)
        {
            return _window.ViewObject;
        }

        if (provider.GetNode(id) is not { } node)
        {
            return 0;
        }

        var kind = CocoaAccessibilityMap.ClassKind(node.Actions);
        if (_elements.TryGetValue(id, out var existing))
        {
            if (existing.Kind == kind)
            {
                return existing.Element;
            }

            // The node gained or lost an action: AppKit decides which actions an element offers from its class, so it needs another one.
            ByElement.Remove(existing.Element);
            ObjC.objc_release(existing.Element);
        }

        var element = Msg.Obj(ObjC.Send(ElementClass(kind), "alloc"), ObjC.Sel("init"));
        _elements[id] = (element, kind);
        ByElement[element] = (this, id);
        return element;
    }

    private static nint ElementClass(int kind)
    {
        lock (ClassLock)
        {
            if (s_classes[kind] != 0)
            {
                return s_classes[kind];
            }

            if (s_classes[0] == 0)
            {
                s_classes[0] = ObjC.DefineClass("OnePlatformAccessible", "NSAccessibilityElement", BaseMethods());
            }

            if (kind != 0)
            {
                ReadOnlySpan<(string, nint, string)> press = [("accessibilityPerformPress", (nint)(delegate* unmanaged<nint, nint, byte>)&PerformPress, "B@:")];
                ReadOnlySpan<(string, nint, string)> adjust =
                [
                    ("accessibilityPerformIncrement", (nint)(delegate* unmanaged<nint, nint, byte>)&PerformIncrement, "B@:"),
                    ("accessibilityPerformDecrement", (nint)(delegate* unmanaged<nint, nint, byte>)&PerformDecrement, "B@:"),
                ];
                s_classes[kind] = ObjC.DefineClass("OnePlatformAccessible" + kind, "OnePlatformAccessible", kind switch { 1 => press, 2 => adjust, _ => [.. press, .. adjust] });
            }

            return s_classes[kind];
        }
    }

    private static (string, nint, string)[] BaseMethods() =>
    [
        ("isAccessibilityElement", (nint)(delegate* unmanaged<nint, nint, byte>)&ElYes, "B@:"),
        ("accessibilityRole", (nint)(delegate* unmanaged<nint, nint, nint>)&ElRole, "@@:"),
        ("accessibilitySubrole", (nint)(delegate* unmanaged<nint, nint, nint>)&ElSubrole, "@@:"),
        ("accessibilityLabel", (nint)(delegate* unmanaged<nint, nint, nint>)&ElLabel, "@@:"),
        ("accessibilityHelp", (nint)(delegate* unmanaged<nint, nint, nint>)&ElHelp, "@@:"),
        ("accessibilityValue", (nint)(delegate* unmanaged<nint, nint, nint>)&ElValue, "@@:"),
        ("setAccessibilityValue:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&ElSetValue, "v@:@"),
        ("accessibilityMinValue", (nint)(delegate* unmanaged<nint, nint, nint>)&ElMin, "@@:"),
        ("accessibilityMaxValue", (nint)(delegate* unmanaged<nint, nint, nint>)&ElMax, "@@:"),
        ("accessibilityIdentifier", (nint)(delegate* unmanaged<nint, nint, nint>)&ElIdentifier, "@@:"),
        ("accessibilityFrame", (nint)(delegate* unmanaged<nint, nint, CGRect>)&ElFrame, "{CGRect={CGPoint=dd}{CGSize=dd}}@:"),
        ("accessibilityParent", (nint)(delegate* unmanaged<nint, nint, nint>)&ElParent, "@@:"),
        ("accessibilityChildren", (nint)(delegate* unmanaged<nint, nint, nint>)&ElChildren, "@@:"),
        ("accessibilityWindow", (nint)(delegate* unmanaged<nint, nint, nint>)&ElWindow, "@@:"),
        ("accessibilityTopLevelUIElement", (nint)(delegate* unmanaged<nint, nint, nint>)&ElWindow, "@@:"),
        ("isAccessibilityEnabled", (nint)(delegate* unmanaged<nint, nint, byte>)&ElEnabled, "B@:"),
        ("isAccessibilityFocused", (nint)(delegate* unmanaged<nint, nint, byte>)&ElFocused, "B@:"),
        ("setAccessibilityFocused:", (nint)(delegate* unmanaged<nint, nint, byte, void>)&ElSetFocused, "v@:B"),
        ("isAccessibilitySelected", (nint)(delegate* unmanaged<nint, nint, byte>)&ElSelected, "B@:"),
        ("isAccessibilityExpanded", (nint)(delegate* unmanaged<nint, nint, byte>)&ElExpanded, "B@:"),
        ("setAccessibilityExpanded:", (nint)(delegate* unmanaged<nint, nint, byte, void>)&ElSetExpanded, "v@:B"),
        ("accessibilityFocusedUIElement", (nint)(delegate* unmanaged<nint, nint, nint>)&ElFocusedElement, "@@:"),
        ("accessibilityHitTest:", (nint)(delegate* unmanaged<nint, nint, CGPoint, nint>)&ElHitTest, "@@:{CGPoint=dd}"),
        ("accessibilityNumberOfCharacters", (nint)(delegate* unmanaged<nint, nint, nint>)&ElCharCount, "q@:"),
        ("accessibilitySelectedText", (nint)(delegate* unmanaged<nint, nint, nint>)&ElSelectedText, "@@:"),
        ("accessibilitySelectedTextRange", (nint)(delegate* unmanaged<nint, nint, NSRange>)&ElSelectedRange, "{_NSRange=QQ}@:"),
        ("setAccessibilitySelectedTextRange:", (nint)(delegate* unmanaged<nint, nint, nuint, nuint, void>)&ElSetSelectedRange, "v@:{_NSRange=QQ}"),
        ("accessibilityVisibleCharacterRange", (nint)(delegate* unmanaged<nint, nint, NSRange>)&ElVisibleRange, "{_NSRange=QQ}@:"),
        ("accessibilityStringForRange:", (nint)(delegate* unmanaged<nint, nint, nuint, nuint, nint>)&ElStringForRange, "@@:{_NSRange=QQ}"),
        ("accessibilityInsertionPointLineNumber", (nint)(delegate* unmanaged<nint, nint, nint>)&ElLine, "q@:"),

        // The older, name-based protocol. AppKit's accessibilityPerformPress and its siblings hand over to accessibilityPerformAction:, which
        // NSAccessibilityElement does not implement, so it is answered here, and only for actions the node offers. Which actions an element
        // advertises is decided by AppKit from which of the modern methods its class overrides (see ElementClass).
        // The attributes the modern methods cannot say: AppKit's element answers its own list, and these are added to it for the nodes that have them.
        ("accessibilityAttributeNames", (nint)(delegate* unmanaged<nint, nint, nint>)&ElAttributeNames, "@@:"),
        ("accessibilityAttributeValue:", (nint)(delegate* unmanaged<nint, nint, nint, nint>)&ElAttributeValue, "@@:@"),
        ("accessibilityArrayAttributeCount:", (nint)(delegate* unmanaged<nint, nint, nint, nuint>)&ElArrayCount, "Q@:@"),
        ("accessibilityArrayAttributeValues:index:maxCount:", (nint)(delegate* unmanaged<nint, nint, nint, nuint, nuint, nint>)&ElArrayValues, "@@:@QQ"),
        ("accessibilityParameterizedAttributeNames", (nint)(delegate* unmanaged<nint, nint, nint>)&ElParameterizedNames, "@@:"),
        ("accessibilityAttributeValue:forParameter:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint>)&ElParameterizedValue, "@@:@@"),
        ("accessibilityActionNames", (nint)(delegate* unmanaged<nint, nint, nint>)&ElActionNames, "@@:"),
        ("accessibilityPerformAction:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&ElPerformAction, "v@:@"),
    ];

    // ---- what the callbacks need --------------------------------------------------------------------------------------------------

    private static bool Find(nint self, out CocoaAccessibility owner, out int id)
    {
        if (ByElement.TryGetValue(self, out var e))
        {
            (owner, id) = e;
            return true;
        }

        owner = null!;
        id = 0;
        return false;
    }

    private static bool FindNode(nint self, out CocoaAccessibility owner, out AccessibleNode node)
    {
        node = null!;
        return Find(self, out owner, out var id) && owner.Provider?.GetNode(id) is { } n && (node = n) is not null;
    }

    // The view of a window, when it has a provider.
    private static CocoaAccessibility? OfView(nint view)
    {
        if (CocoaBackend.ByView.TryGetValue(view, out var w) && w.AccessibilityBridge is { Provider: not null } bridge)
        {
            bridge._owner.MarkActive();
            return bridge;
        }

        return null;
    }

    private static nint Str(string? s) => string.IsNullOrEmpty(s) ? 0 : ObjC.NSString(s);

    private static nint Number(double d) => Msg.Obj(ObjC.Class("NSNumber"), ObjC.Sel("numberWithDouble:"), d);

    private static nint Integer(nint i) => Msg.Obj(ObjC.Class("NSNumber"), ObjC.Sel("numberWithInteger:"), i);

    private nint ChildArray(AccessibleNode node) => ChildArrayCapped(node);

    private AccessibleNode? ParentNode(AccessibleNode node) => node.ParentId == 0 ? null : Provider?.GetNode(node.ParentId);

    private nint ParentElement(AccessibleNode node) =>
        node.ParentId == 0 || node.ParentId == Provider!.RootId ? _window.ViewObject : ElementFor(node.ParentId);

    private nint Focused()
    {
        var id = Provider!.FocusedId;
        return id == 0 ? 0 : ElementFor(id);
    }

    /// <summary>Window pixels to a rectangle in screen points (AppKit's screen has its origin at the bottom left).</summary>
    internal CGRect ToScreen(AccessibleRect r)
    {
        var scale = _window.Scale > 0 ? _window.Scale : 1;
        var inView = new CGRect { Origin = new CGPoint { X = r.X / scale, Y = r.Y / scale }, Size = new CGSize { Width = r.Width / scale, Height = r.Height / scale } };
        var inWindow = Msg.Ret<CGRect, CGRect, nint>(_window.ViewObject, ObjC.Sel("convertRect:toView:"), inView, 0);
        return Msg.Ret<CGRect, CGRect>(_window.WindowObject, ObjC.Sel("convertRectToScreen:"), inWindow);
    }

    private nint HitTest(CGPoint screen)
    {
        var scale = _window.Scale > 0 ? _window.Scale : 1;
        var inWindow = Msg.Ret<CGPoint, CGPoint>(_window.WindowObject, ObjC.Sel("convertPointFromScreen:"), screen);
        var inView = Msg.Ret<CGPoint, CGPoint, nint>(_window.ViewObject, ObjC.Sel("convertPoint:fromView:"), inWindow, 0);
        var id = Provider!.HitTest((float)(inView.X * scale), (float)(inView.Y * scale));
        return id == 0 ? 0 : ElementFor(id);
    }

    private static void Report(Exception e) => CocoaBackend.Fail(e);

    // ---- the content view ---------------------------------------------------------------------------------------------------------

    [UnmanagedCallersOnly]
    internal static byte ViewIsElement(nint self, nint cmd) => (byte)(OfView(self) is null ? 0 : 1);

    [UnmanagedCallersOnly]
    internal static nint ViewRole(nint self, nint cmd) => View(self, (b, n) => ObjC.NSString(CocoaAccessibilityMap.Map(n).Role), "AXUnknown");

    [UnmanagedCallersOnly]
    internal static nint ViewSubrole(nint self, nint cmd) => View(self, (b, n) => Str(CocoaAccessibilityMap.Map(n).Subrole), null);

    [UnmanagedCallersOnly]
    internal static nint ViewLabel(nint self, nint cmd) => View(self, (b, n) => Str(n.Name), null);

    [UnmanagedCallersOnly]
    internal static nint ViewHelp(nint self, nint cmd) => View(self, (b, n) => Str(n.Description), null);

    [UnmanagedCallersOnly]
    internal static nint ViewChildren(nint self, nint cmd) => View(self, (b, n) => b.ChildArray(n), null);

    [UnmanagedCallersOnly]
    internal static nint ViewFocused(nint self, nint cmd)
    {
        try
        {
            return OfView(self) is { } b && b.Focused() is var f and not 0 ? f : self;
        }
        catch (Exception e)
        {
            Report(e);
            return self;
        }
    }

    [UnmanagedCallersOnly]
    internal static nint ViewHitTest(nint self, nint cmd, CGPoint screen)
    {
        try
        {
            return OfView(self) is { } b && b.HitTest(screen) is var h and not 0 ? h : self;
        }
        catch (Exception e)
        {
            Report(e);
            return self;
        }
    }

    private static nint View(nint view, Func<CocoaAccessibility, AccessibleNode, nint> read, string? fallback)
    {
        try
        {
            if (OfView(view) is { } b && b.Provider!.GetNode(b.Provider.RootId) is { } root)
            {
                return read(b, root);
            }
        }
        catch (Exception e)
        {
            Report(e);
        }

        return Str(fallback);
    }

    // ---- elements -----------------------------------------------------------------------------------------------------------------

    private static nint Read(nint self, Func<CocoaAccessibility, AccessibleNode, nint> read)
    {
        try
        {
            if (FindNode(self, out var owner, out var node))
            {
                owner._owner.MarkActive();
                return read(owner, node);
            }
        }
        catch (Exception e)
        {
            Report(e);
        }

        return 0;
    }

    private static byte Flag(nint self, Func<AccessibleNode, bool> read) => (byte)(Read(self, (_, n) => read(n) ? 1 : 0) != 0 ? 1 : 0);

    private static void Do(nint self, AccessibleAction action, AccessibleActionArgs args = default)
    {
        try
        {
            if (Find(self, out var owner, out var id))
            {
                owner.Provider?.Perform(id, action, args);
            }
        }
        catch (Exception e)
        {
            Report(e);
        }
    }

    [UnmanagedCallersOnly]
    private static byte ElYes(nint self, nint cmd) => 1;

    [UnmanagedCallersOnly]
    private static nint ElRole(nint self, nint cmd) => Read(self, (o, n) => ObjC.NSString(CocoaAccessibilityMap.Map(n, o.ParentNode(n)).Role));

    [UnmanagedCallersOnly]
    private static nint ElSubrole(nint self, nint cmd) => Read(self, (o, n) => Str(CocoaAccessibilityMap.Map(n, o.ParentNode(n)).Subrole));

    // Core-AAM maps the name to AXTitle; AppKit's custom elements carry it as the label (AXDescription), which VoiceOver reads the same.
    // The text of a static text is its value, so it has no label of its own.
    [UnmanagedCallersOnly]
    private static nint ElLabel(nint self, nint cmd) => Read(self, (_, n) => CocoaAccessibilityMap.IsText(n.Role) ? 0 : Str(n.Name));

    [UnmanagedCallersOnly]
    private static nint ElHelp(nint self, nint cmd) => Read(self, (_, n) => Str(n.Description));

    [UnmanagedCallersOnly]
    private static nint ElValue(nint self, nint cmd) => Read(self, (o, n) =>
    {
        if (CocoaAccessibilityMap.IsCheckable(n.Role))
        {
            return Integer(CocoaAccessibilityMap.CheckValue(n.States));
        }

        if (n.HasRange)
        {
            return Number(n.NumberValue);
        }

        if (n.Role == AccessibleRole.Heading && n.Level > 0)
        {
            // HTML-AAM: a heading's AXValue is its level.
            return Integer(n.Level);
        }

        if (n.Role == AccessibleRole.Option && n.Value is null && o.ParentNode(n) is { } parent && CocoaAccessibilityMap.IsPopUp(parent))
        {
            // A menu item of a drop-down list reads as its own text.
            return Str(n.Name);
        }

        if (n.States.HasFlag(AccessibleStates.Password) && n.Role == AccessibleRole.TextField)
        {
            // A secure field's value is bullets, never the secret, as for a system password field.
            return ObjC.NSString(new string('\u2022', (n.Text ?? n.Value)?.Length ?? 0));
        }

        if (n.Text is not null)
        {
            return ObjC.NSString(n.Text);
        }

        return CocoaAccessibilityMap.IsText(n.Role) ? Str(n.Value ?? n.Name) : Str(n.Value);
    });

    [UnmanagedCallersOnly]
    private static void ElSetValue(nint self, nint cmd, nint value)
    {
        if (value == 0)
        {
            return;
        }

        var number = Msg.Flag(value, ObjC.Sel("isKindOfClass:"), ObjC.Class("NSNumber")) != 0;
        Do(self, AccessibleAction.SetValue, number ? new AccessibleActionArgs(Number: Msg.Dbl(value, ObjC.Sel("doubleValue"))) : new AccessibleActionArgs(Text: ObjC.ToManaged(value)));
    }

    [UnmanagedCallersOnly]
    private static nint ElMin(nint self, nint cmd) => Read(self, (_, n) => n.HasRange ? Number(n.Minimum) : 0);

    [UnmanagedCallersOnly]
    private static nint ElMax(nint self, nint cmd) => Read(self, (_, n) => n.HasRange ? Number(n.Maximum) : 0);

    [UnmanagedCallersOnly]
    private static nint ElIdentifier(nint self, nint cmd) => Read(self, (_, n) => ObjC.NSString("oneplatform-" + n.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    [UnmanagedCallersOnly]
    private static CGRect ElFrame(nint self, nint cmd)
    {
        try
        {
            if (FindNode(self, out var owner, out var node))
            {
                return owner.ToScreen(node.Bounds);
            }
        }
        catch (Exception e)
        {
            Report(e);
        }

        return default;
    }

    [UnmanagedCallersOnly]
    private static nint ElParent(nint self, nint cmd) => Read(self, (o, n) => o.ParentElement(n));

    [UnmanagedCallersOnly]
    private static nint ElChildren(nint self, nint cmd) => Read(self, (o, n) => o.ChildArray(n));

    [UnmanagedCallersOnly]
    private static nint ElWindow(nint self, nint cmd) => Read(self, (o, _) => o._window.WindowObject);

    [UnmanagedCallersOnly]
    private static byte ElEnabled(nint self, nint cmd) => Flag(self, n => !n.States.HasFlag(AccessibleStates.Disabled));

    [UnmanagedCallersOnly]
    private static byte ElFocused(nint self, nint cmd) => (byte)(Read(self, (o, n) => o.Provider!.FocusedId == n.Id ? 1 : 0) != 0 ? 1 : 0);

    [UnmanagedCallersOnly]
    private static void ElSetFocused(nint self, nint cmd, byte focused)
    {
        if (focused != 0)
        {
            Do(self, AccessibleAction.Focus);
        }
    }

    [UnmanagedCallersOnly]
    private static byte ElSelected(nint self, nint cmd) => Flag(self, n => n.States.HasFlag(AccessibleStates.Selected));

    [UnmanagedCallersOnly]
    private static byte ElExpanded(nint self, nint cmd) => Flag(self, n => n.States.HasFlag(AccessibleStates.Expanded));

    [UnmanagedCallersOnly]
    private static void ElSetExpanded(nint self, nint cmd, byte expanded) => Do(self, expanded != 0 ? AccessibleAction.Expand : AccessibleAction.Collapse);

    [UnmanagedCallersOnly]
    private static nint ElFocusedElement(nint self, nint cmd) => Read(self, (o, _) => o.Focused());

    [UnmanagedCallersOnly]
    private static nint ElHitTest(nint self, nint cmd, CGPoint screen) => Read(self, (o, _) => o.HitTest(screen) is var h and not 0 ? h : self);

    // AXHeadingLevel (HTML-AAM: the heading's level), AXRequired (aria-required, the required attribute) and AXPlaceholderValue are attributes
    // with no modern method to override, so they are added to the element's own list and answered here; every other name goes to AppKit's own.
    private static string[] ExtraAttributes(AccessibleNode n)
    {
        var list = new List<string>(3);
        if (n.Role == AccessibleRole.Heading && n.Level > 0)
        {
            list.Add("AXHeadingLevel");
        }

        if (n.States.HasFlag(AccessibleStates.Required))
        {
            list.Add("AXRequired");
        }

        if (!string.IsNullOrEmpty(n.Placeholder))
        {
            list.Add("AXPlaceholderValue");
        }

        list.AddRange(TableAttributes(n));
        return [.. list];
    }

    private static nint SuperImp(string selector) => ObjC.class_getMethodImplementation(ObjC.Class("NSAccessibilityElement"), ObjC.Sel(selector));

    [UnmanagedCallersOnly]
    private static nint ElAttributeNames(nint self, nint cmd)
    {
        try
        {
            var own = ((delegate* unmanaged<nint, nint, nint>)SuperImp("accessibilityAttributeNames"))(self, cmd);
            if (FindNode(self, out _, out var node) && ExtraAttributes(node) is { Length: > 0 } extra)
            {
                // Names AppKit already lists for the role are not listed twice.
                var more = ObjC.NSArray([.. extra.Where(x => own == 0 || Msg.Flag(own, ObjC.Sel("containsObject:"), ObjC.NSString(x)) == 0).Select(ObjC.NSString)]);
                return own == 0 ? more : Msg.Obj(own, ObjC.Sel("arrayByAddingObjectsFromArray:"), more);
            }

            return own;
        }
        catch (Exception e)
        {
            Report(e);
            return 0;
        }
    }

    [UnmanagedCallersOnly]
    private static nint ElAttributeValue(nint self, nint cmd, nint name)
    {
        try
        {
            if (FindNode(self, out var owner, out var node))
            {
                var attribute = ObjC.ToManaged(name);
                if (owner.TryTableValue(node, attribute, out var tableValue))
                {
                    return tableValue;
                }

                switch (attribute)
                {
                    case "AXHeadingLevel" when node.Role == AccessibleRole.Heading && node.Level > 0:
                        return Integer(node.Level);
                    case "AXRequired" when node.States.HasFlag(AccessibleStates.Required):
                        return Msg.Obj(ObjC.Class("NSNumber"), ObjC.Sel("numberWithBool:"), (nint)1);
                    case "AXPlaceholderValue" when !string.IsNullOrEmpty(node.Placeholder):
                        return ObjC.NSString(node.Placeholder);
                }
            }

            return ((delegate* unmanaged<nint, nint, nint, nint>)SuperImp("accessibilityAttributeValue:"))(self, cmd, name);
        }
        catch (Exception e)
        {
            Report(e);
            return 0;
        }
    }

    [UnmanagedCallersOnly]
    private static nint ElActionNames(nint self, nint cmd) => Read(self, (_, n) =>
    {
        var names = new List<nint>();
        if (n.Actions.HasFlag(AccessibleActions.Press))
        {
            names.Add(ObjC.NSString("AXPress"));
        }

        if (n.Actions.HasFlag(AccessibleActions.Increment))
        {
            names.Add(ObjC.NSString("AXIncrement"));
        }

        if (n.Actions.HasFlag(AccessibleActions.Decrement))
        {
            names.Add(ObjC.NSString("AXDecrement"));
        }

        return ObjC.NSArray(names);
    });

    [UnmanagedCallersOnly]
    private static void ElPerformAction(nint self, nint cmd, nint name)
    {
        var action = ObjC.ToManaged(name) switch
        {
            "AXPress" => (AccessibleAction?)AccessibleAction.Press,
            "AXIncrement" => AccessibleAction.Increment,
            "AXDecrement" => AccessibleAction.Decrement,
            _ => null,
        };
        if (action is { } a && FindNode(self, out var owner, out var node) && node.Actions.HasFlag(a switch { AccessibleAction.Press => AccessibleActions.Press, AccessibleAction.Increment => AccessibleActions.Increment, _ => AccessibleActions.Decrement }))
        {
            if (a == AccessibleAction.Press)
            {
                try
                {
                    PressNow(owner, node.Id);
                }
                catch (Exception e)
                {
                    Report(e);
                }
            }
            else
            {
                Do(self, a);
            }
        }
    }

    // A press runs the app's own click handler, which can take longer than the system waits for an answer (about a second and a half,
    // after which the client is told the action failed although it then runs). So a node that offers a press is answered at once and the
    // press runs on the app thread right after, outside the callback, as the user's click would. Nodes that do not offer one are asked
    // synchronously, as before.
    [UnmanagedCallersOnly]
    private static byte PerformPress(nint self, nint cmd)
    {
        try
        {
            return (byte)(Find(self, out var owner, out var id) && PressNow(owner, id) ? 1 : 0);
        }
        catch (Exception e)
        {
            Report(e);
            return 0;
        }
    }

    private static bool PressNow(CocoaAccessibility owner, int id)
    {
        if (owner.Provider is not { } p)
        {
            return false;
        }

        if (p.GetNode(id) is { } node && node.Actions.HasFlag(AccessibleActions.Press) && CocoaBackend.Current is { } backend)
        {
            backend.Defer(() =>
            {
                try
                {
                    // The tree may have changed while the press waited; only a node that is still there and still offers it is pressed.
                    if (owner.Provider is { } now && now.GetNode(id) is { } still && still.Actions.HasFlag(AccessibleActions.Press))
                    {
                        now.Perform(id, AccessibleAction.Press, default);
                    }
                }
                catch (Exception e)
                {
                    Report(e);
                }
            });
            return true;
        }

        return p.Perform(id, AccessibleAction.Press, default);
    }

    [UnmanagedCallersOnly]
    private static byte PerformIncrement(nint self, nint cmd) => Adjust(self, AccessibleAction.Increment);

    [UnmanagedCallersOnly]
    private static byte PerformDecrement(nint self, nint cmd) => Adjust(self, AccessibleAction.Decrement);

    private static byte Adjust(nint self, AccessibleAction action)
    {
        try
        {
            return (byte)(Find(self, out var owner, out var id) && owner.Provider is { } p && p.Perform(id, action, default) ? 1 : 0);
        }
        catch (Exception e)
        {
            Report(e);
            return 0;
        }
    }

    // Text: indexes are UTF-16 code units, which is what NSString and .NET strings both count.
    [UnmanagedCallersOnly]
    private static nint ElCharCount(nint self, nint cmd) => Read(self, (_, n) => (nint)(n.Text?.Length ?? 0));

    [UnmanagedCallersOnly]
    private static nint ElSelectedText(nint self, nint cmd) => Read(self, (_, n) =>
    {
        var (start, end) = Selection(n);
        return n.Text is null || n.States.HasFlag(AccessibleStates.Password) ? 0 : ObjC.NSString(n.Text[start..end]);
    });

    [UnmanagedCallersOnly]
    private static NSRange ElSelectedRange(nint self, nint cmd)
    {
        NSRange range = default;
        Read(self, (_, n) =>
        {
            var (start, end) = Selection(n);
            range = new NSRange { Location = (nuint)start, Length = (nuint)(end - start) };
            return 0;
        });
        return range;
    }

    [UnmanagedCallersOnly]
    private static void ElSetSelectedRange(nint self, nint cmd, nuint location, nuint length)
    {
        // A range from the system is untrusted: it is clamped by the provider's text length before it is passed on.
        Read(self, (o, n) =>
        {
            var len = n.Text?.Length ?? 0;
            var start = (int)Math.Min(location, (nuint)len);
            var end = (int)Math.Min((nuint)start + length, (nuint)len);
            Do(self, AccessibleAction.SetSelection, new AccessibleActionArgs(Start: start, End: end));
            return 0;
        });
    }

    [UnmanagedCallersOnly]
    private static NSRange ElVisibleRange(nint self, nint cmd)
    {
        NSRange range = default;
        Read(self, (_, n) =>
        {
            range = new NSRange { Location = 0, Length = (nuint)(n.Text?.Length ?? 0) };
            return 0;
        });
        return range;
    }

    [UnmanagedCallersOnly]
    private static nint ElStringForRange(nint self, nint cmd, nuint location, nuint length) => Read(self, (_, n) =>
    {
        var text = n.Text ?? "";
        if (n.States.HasFlag(AccessibleStates.Password))
        {
            text = new string('\u2022', text.Length);
        }

        if (location > (nuint)text.Length)
        {
            return 0;
        }

        var start = (int)location;
        var end = (int)Math.Min((nuint)start + length, (nuint)text.Length);
        return ObjC.NSString(text[start..end]);
    });

    [UnmanagedCallersOnly]
    private static nint ElLine(nint self, nint cmd) => Read(self, (_, n) =>
    {
        var (_, end) = Selection(n);
        var line = 0;
        for (var i = 0; i < end && n.Text is not null && i < n.Text.Length; i++)
        {
            if (n.Text[i] == '\n')
            {
                line++;
            }
        }

        return line;
    });

    private static (int Start, int End) Selection(AccessibleNode n)
    {
        var len = n.Text?.Length ?? 0;
        var a = Math.Clamp(n.SelectionStart, 0, len);
        var b = Math.Clamp(n.SelectionEnd, 0, len);
        return (Math.Min(a, b), Math.Max(a, b));
    }

    // ---- notifications ------------------------------------------------------------------------------------------------------------

    public void Post(IReadOnlyList<AccessibilityNotification> batch)
    {
        var provider = Provider;
        if (provider is null)
        {
            return;
        }

        using var pool = new Pool();
        foreach (var n in batch)
        {
            try
            {
                PostOne(provider, n);
            }
            catch (Exception e)
            {
                Report(e);
            }
        }

        // Elements of nodes that no longer exist are told to their clients and released.
        foreach (var id in _elements.Keys.ToArray())
        {
            if (provider.GetNode(id) is null)
            {
                var (element, _) = _elements[id];
                Send(element, "AXUIElementDestroyed", id, null);
                _elements.Remove(id);
                ByElement.Remove(element);
                ObjC.objc_release(element);
            }
        }
    }

    private void PostOne(IAccessibilityProvider provider, AccessibilityNotification n)
    {
        switch (n.Kind)
        {
            case AccessibilityNotificationKind.Announcement:
                var keys = ObjC.NSArray([ObjC.NSString("AXAnnouncement"), ObjC.NSString("AXPriority")]);
                var values = ObjC.NSArray([ObjC.NSString(n.Text ?? ""), Integer(n.Priority == AnnouncementPriority.Assertive ? 90 : 50)]);
                var info = Msg.Obj(ObjC.Class("NSDictionary"), ObjC.Sel("dictionaryWithObjects:forKeys:"), values, keys);
                Send(_window.ViewObject, "AXAnnouncementRequested", 0, n.Text, info);
                return;
            case AccessibilityNotificationKind.FocusChanged:
                Send(n.NodeId == 0 ? _window.ViewObject : ElementFor(n.NodeId), "AXFocusedUIElementChanged", n.NodeId, null);
                return;
        }

        // Anything else concerns a node a client can only know if an element exists for it.
        var element = n.NodeId == provider.RootId ? _window.ViewObject : _elements.TryGetValue(n.NodeId, out var e) ? e.Element : 0;
        if (element == 0)
        {
            return;
        }

        var node = provider.GetNode(n.NodeId);
        switch (n.Kind)
        {
            case AccessibilityNotificationKind.StructureChanged:
                Send(element, "AXLayoutChanged", n.NodeId, null);
                break;
            case AccessibilityNotificationKind.NameChanged:
                Send(element, "AXTitleChanged", n.NodeId, null);
                break;
            case AccessibilityNotificationKind.ValueChanged:
                Send(element, "AXValueChanged", n.NodeId, null);
                break;
            case AccessibilityNotificationKind.SelectionChanged:
                Send(element, "AXSelectedTextChanged", n.NodeId, null);
                break;
            case AccessibilityNotificationKind.StatesChanged when node is not null:
                if (CocoaAccessibilityMap.IsCheckable(node.Role))
                {
                    Send(element, "AXValueChanged", n.NodeId, null);
                }

                if (node.States.HasFlag(AccessibleStates.Expandable))
                {
                    Send(element, node.States.HasFlag(AccessibleStates.Expanded) ? "AXRowExpanded" : "AXRowCollapsed", n.NodeId, null);
                }

                if (node.States.HasFlag(AccessibleStates.Selectable) && node.ParentId != 0 && node.ParentId != provider.RootId && _elements.TryGetValue(node.ParentId, out var parent))
                {
                    Send(parent.Element, "AXSelectedChildrenChanged", node.ParentId, null);
                }

                break;
        }
    }

    private void Send(nint element, string notification, int nodeId, string? text, nint userInfo = 0)
    {
        if (element == 0)
        {
            return;
        }

        Posted?.Add((notification, nodeId, text));
        if (userInfo != 0)
        {
            NSAccessibilityPostNotificationWithUserInfo(element, ObjC.NSString(notification), userInfo);
        }
        else
        {
            NSAccessibilityPostNotification(element, ObjC.NSString(notification));
        }
    }
}
