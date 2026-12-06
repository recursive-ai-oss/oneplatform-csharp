using System.Linq;
using System.Runtime.InteropServices;
using OnePlatform.Accessibility;

namespace OnePlatform;

/// <summary>
/// The iOS side of <see cref="WindowAccessibility"/>: the app's view is an accessibility container (UIAccessibilityContainer) whose
/// elements are <c>UIAccessibilityElement</c>s made from the provider's nodes. Written against Apple's UIAccessibility documentation:
/// elements carry a label, value, hint, traits and a frame in the container's space; actions are the activate, increment and decrement
/// methods; changes are announced with <c>UIAccessibilityPostNotification</c>. Everything here runs on the main thread and answers from
/// a snapshot the app thread built, so UIKit never waits on app code except the first time it asks.
/// </summary>
internal sealed unsafe partial class IosAccessibility : MobileAccessibilityBridge
{
    private const string UIKit = "/System/Library/Frameworks/UIKit.framework/UIKit";
    private const string CustomActionSelector = "oneplatformCustomAction:";
    private const string ElementClassName = "OnePlatformAccessibilityElement";

    private static readonly object ClassLock = new();
    private static nint s_elementClass;
    private static IosAccessibility? s_current;

    private readonly Dictionary<int, nint> _byId = [];
    private readonly Dictionary<nint, int> _ids = [];
    private readonly Dictionary<MobileTraits, ulong> _traitCache = [];
    private nint _array;
    private int _textNodeId;
    private AccessibilitySnapshot? _synced;
    private readonly IosAppHost _host;

    [LibraryImport(UIKit)]
    private static partial void UIAccessibilityPostNotification(uint notification, nint argument);

    public IosAccessibility(WindowAccessibility owner, IosAppHost host)
        : base(owner)
    {
        _host = host;
        s_current = this;
    }

    /// <summary>The bridge of the app's window, for the view's methods.</summary>
    internal static IosAccessibility? Instance => s_current;

    /// <summary>When set, every notification handed to UIKit is also recorded here (kind, node id, text), for tests.</summary>
    internal List<(string Notification, int NodeId, string? Text)>? Posted { get; set; }

    /// <summary>Registers the element class. Main thread or start-up, once.</summary>
    internal static void DefineElementClass()
    {
        lock (ClassLock)
        {
            if (s_elementClass != 0)
            {
                return;
            }

            s_elementClass = IosObjc.DefineClass(ElementClassName, "UIAccessibilityElement", [],
            [
                new("accessibilityActivate", (nint)(delegate* unmanaged<nint, nint, byte>)&Activate, "B@:"),
                new("accessibilityIncrement", (nint)(delegate* unmanaged<nint, nint, void>)&Increment, "v@:"),
                new("accessibilityDecrement", (nint)(delegate* unmanaged<nint, nint, void>)&Decrement, "v@:"),
                new("accessibilityElementIsFocused", (nint)(delegate* unmanaged<nint, nint, byte>)&IsFocused, "B@:"),
                new(CustomActionSelector, (nint)(delegate* unmanaged<nint, nint, nint, byte>)&CustomAction, "B@:@"),
            ]);
        }
    }

    protected override void RunOnAppThread(Action work) => _host.Post(new IosEvent { Kind = IosEventKind.Work, Work = work });

    protected override void OnProviderChanged(IAccessibilityProvider? provider)
    {
        if (provider is null)
        {
            IosObjc.OnMain(DropElements);
        }
    }

    public override void Dispose()
    {
        base.Dispose();
        if (ReferenceEquals(s_current, this))
        {
            s_current = null;
        }

        IosObjc.OnMain(DropElements);
    }

    // ---- the container's answer ---------------------------------------------------------------------------------------------------

    /// <summary>The elements for <c>accessibilityElements</c> of the app's view, or 0 when there is no provider. Main thread.</summary>
    internal nint ElementsForSystem()
    {
        var snapshot = GetSnapshot();
        if (snapshot is null)
        {
            return 0;
        }

        if (!ReferenceEquals(snapshot, _synced))
        {
            Sync(snapshot);
        }

        return _array;
    }

    private void DropElements()
    {
        foreach (var element in _byId.Values)
        {
            IosObjc.objc_release(element);
        }

        _byId.Clear();
        _ids.Clear();
        if (_array != 0)
        {
            IosObjc.objc_release(_array);
            _array = 0;
        }

        _synced = null;
    }

    private void Sync(AccessibilitySnapshot snapshot)
    {
        var view = IosUi.View;
        if (view == 0)
        {
            return;
        }

        DefineElementClass();
        var scale = IosObjc.Dbl(view, IosObjc.Sel("contentScaleFactor"));
        if (scale < 1)
        {
            scale = 1;
        }

        var (wanted, modalRoot) = MobileAccessibilityMap.IosLayout(snapshot);
        // A modal node holds the screen reader: only its elements are served above, and the view that holds them says so for its siblings.
        IosObjc.Void(view, IosObjc.Sel("setAccessibilityViewIsModal:"), modalRoot != 0 ? (byte)1 : (byte)0);
        // The text field that has focus is represented by the view the keyboard types into. A screen reader or UI test that wants to type
        // looks for the element that has keyboard focus (the first responder), and only that view is one.
        var textNode = snapshot.Get(snapshot.FocusedId) is { } focusedNode && MobileAccessibilityMap.IsTextInput(focusedNode) && wanted.Contains(focusedNode.Id) && IosUi.TextView != 0
            ? focusedNode
            : null;
        SetTextViewElement(textNode, snapshot, scale);
        _textNodeId = textNode?.Id ?? 0;
        var array = IosObjc.Obj(IosObjc.Cls("NSMutableArray"), IosObjc.Sel("array"));
        var keep = new HashSet<int>();
        foreach (var id in wanted)
        {
            if (snapshot.Get(id) is not { } node)
            {
                continue;
            }

            if (id == _textNodeId)
            {
                IosObjc.Void(array, IosObjc.Sel("addObject:"), IosUi.TextView);
                continue;
            }

            keep.Add(id);
            if (!_byId.TryGetValue(id, out var element))
            {
                element = IosObjc.Obj(IosObjc.Alloc(s_elementClass), IosObjc.Sel("initWithAccessibilityContainer:"), view);
                _byId[id] = element;
                _ids[element] = id;
            }

            Fill(element, snapshot, node, scale);
            IosObjc.Void(array, IosObjc.Sel("addObject:"), element);
        }

        foreach (var id in _byId.Keys.Where(k => !keep.Contains(k)).ToList())
        {
            var gone = _byId[id];
            _byId.Remove(id);
            _ids.Remove(gone);
            IosObjc.objc_release(gone);
        }

        var previous = _array;
        _array = IosObjc.objc_retain(array);
        if (previous != 0)
        {
            IosObjc.objc_release(previous);
        }

        _synced = snapshot;
    }

    // Turns the keyboard's text view into the accessibility element of the focused field (or back into an invisible helper when none is).
    private void SetTextViewElement(AccessibleNode? node, AccessibilitySnapshot snapshot, double scale)
    {
        var text = IosUi.TextView;
        if (text == 0)
        {
            return;
        }

        IosObjc.Void(text, IosObjc.Sel("setIsAccessibilityElement:"), node is null ? (byte)0 : (byte)1);
        IosObjc.Void(text, IosObjc.Sel("setAlpha:"), node is null ? 0.0 : 1.0);
        if (node is null)
        {
            IosObjc.Void(text, IosObjc.Sel("setFrame:"), new CGRect { Size = new CGSize { Width = 1, Height = 1 } });
            return;
        }

        Fill(text, snapshot, node, scale);
        var b = node.Bounds;
        IosObjc.Void(text, IosObjc.Sel("setFrame:"), new CGRect
        {
            Origin = new CGPoint { X = b.X / scale, Y = b.Y / scale },
            Size = new CGSize { Width = b.Width / scale, Height = b.Height / scale },
        });
    }

    // Properties are set with UIAccessibilityElement's own setters, so UIKit answers from the element itself. Bounds are window pixels
    // and UIKit's frames are in points, hence the scale.
    private void Fill(nint element, AccessibilitySnapshot snapshot, AccessibleNode node, double scale)
    {
        static nint Text(string? s) => string.IsNullOrEmpty(s) ? 0 : IosObjc.NSString(s);
        IosObjc.Void(element, IosObjc.Sel("setAccessibilityLabel:"), Text(MobileAccessibilityMap.Label(snapshot, node)));
        IosObjc.Void(element, IosObjc.Sel("setAccessibilityValue:"), Text(MobileAccessibilityMap.IosValue(node)));
        IosObjc.Void(element, IosObjc.Sel("setAccessibilityHint:"), Text(node.Description));
        IosObjc.Void(element, IosObjc.Sel("setAccessibilityTraits:"), UiTraits(MobileAccessibilityMap.Traits(node)));
        var b = node.Bounds;
        var frame = new CGRect
        {
            Origin = new CGPoint { X = b.X / scale, Y = b.Y / scale },
            Size = new CGSize { Width = b.Width / scale, Height = b.Height / scale },
        };
        if (element != IosUi.TextView)
        {
            IosObjc.Void(element, IosObjc.Sel("setAccessibilityFrameInContainerSpace:"), frame);
            SetCustomActions(element, node);
        }
    }

    // The view the keyboard types into is UIKit's own class and cannot receive the custom action's callback, so it carries none.
    private static void SetCustomActions(nint element, AccessibleNode node)
    {
        var actions = MobileAccessibilityMap.IosCustomActions(node);
        if (actions.Count == 0)
        {
            IosObjc.Void(element, IosObjc.Sel("setAccessibilityCustomActions:"), (nint)0);
            return;
        }

        var array = IosObjc.Obj(IosObjc.Cls("NSMutableArray"), IosObjc.Sel("array"));
        foreach (var action in actions)
        {
            var custom = IosObjc.Obj(IosObjc.Alloc(IosObjc.Cls("UIAccessibilityCustomAction")), IosObjc.Sel("initWithName:target:selector:"),
                IosObjc.NSString(action.Name), element, IosObjc.Sel(CustomActionSelector));
            IosObjc.Void(array, IosObjc.Sel("addObject:"), custom);
            IosObjc.objc_release(custom);
        }

        IosObjc.Void(element, IosObjc.Sel("setAccessibilityCustomActions:"), array);
    }

    // The trait constants are UIKit globals (UIAccessibilityTraitButton and the rest); they are read by name so no number is assumed.
    private ulong UiTraits(MobileTraits traits)
    {
        if (_traitCache.TryGetValue(traits, out var cached))
        {
            return cached;
        }

        ulong value = 0;
        foreach (var flag in Enum.GetValues<MobileTraits>())
        {
            if (flag != MobileTraits.None && traits.HasFlag(flag) && TryReadGlobal64("UIAccessibilityTrait" + flag, out var bits))
            {
                value |= bits;
            }
        }

        _traitCache[traits] = value;
        return value;
    }

    private static nint s_uikit;

    private static bool TryExport(string name, out nint address)
    {
        if (s_uikit == 0 && !NativeLibrary.TryLoad(UIKit, out s_uikit))
        {
            address = 0;
            return false;
        }

        return NativeLibrary.TryGetExport(s_uikit, name, out address);
    }

    private static bool TryReadGlobal64(string name, out ulong value)
    {
        if (TryExport(name, out var p))
        {
            value = *(ulong*)p;
            return true;
        }

        value = 0;
        return false;
    }

    private static bool TryReadGlobal32(string name, out uint value)
    {
        if (TryExport(name, out var p))
        {
            value = *(uint*)p;
            return true;
        }

        value = 0;
        return false;
    }

    // ---- changes the app reports ----------------------------------------------------------------------------------------------------

    protected override void PostToSystem(IReadOnlyList<AccessibilityNotification> batch, AccessibilitySnapshot snapshot)
    {
        var list = batch.ToList();
        IosObjc.OnMain(() =>
        {
            if (!ReferenceEquals(snapshot, Current))
            {
                // A newer snapshot is coming (or the provider went away); its own batch carries the news.
                return;
            }

            Sync(snapshot);
            foreach (var n in list)
            {
                switch (n.Kind)
                {
                    case AccessibilityNotificationKind.Announcement when n.Text is not null:
                        Notify("UIAccessibilityAnnouncementNotification", 0, n.Text, IosObjc.NSString(n.Text));
                        break;
                    case AccessibilityNotificationKind.FocusChanged:
                        Notify("UIAccessibilityLayoutChangedNotification", n.NodeId, null, ElementOrAncestor(snapshot, n.NodeId));
                        break;
                    case AccessibilityNotificationKind.StructureChanged:
                        Notify("UIAccessibilityLayoutChangedNotification", n.NodeId, null, 0);
                        break;
                }
            }
        });
    }

    private nint ElementOrAncestor(AccessibilitySnapshot snapshot, int id)
    {
        for (var depth = 0; id != 0 && depth < 64; depth++)
        {
            if (id == _textNodeId)
            {
                return IosUi.TextView;
            }

            if (_byId.TryGetValue(id, out var element))
            {
                return element;
            }

            id = snapshot.Get(id)?.ParentId ?? 0;
        }

        return 0;
    }

    private void Notify(string constant, int nodeId, string? text, nint argument)
    {
        Posted?.Add((constant, nodeId, text));
        if (TryReadGlobal32(constant, out var kind))
        {
            UIAccessibilityPostNotification(kind, argument);
        }
    }

    // ---- actions the system asks of an element ------------------------------------------------------------------------------------

    private static bool Act(nint self, AccessibleAction action)
    {
        var bridge = s_current;
        if (bridge is null || !bridge._ids.TryGetValue(self, out var id))
        {
            return false;
        }

        return bridge.Perform(id, action, default);
    }

    [UnmanagedCallersOnly]
    private static byte Activate(nint self, nint cmd)
    {
        var bridge = s_current;
        if (bridge is null || !bridge._ids.TryGetValue(self, out var id) || bridge.Current?.Get(id) is not { } node)
        {
            return 0;
        }

        // Activating a text field is how a screen reader user starts typing: it takes focus (and with it the keyboard).
        var action = MobileAccessibilityMap.IsTextInput(node) && MobileAccessibilityMap.Offers(node, AccessibleAction.Focus) ? AccessibleAction.Focus : AccessibleAction.Press;
        return Act(self, action) ? (byte)1 : (byte)0;
    }

    // UIAccessibilityFocus: whether the element is the one with focus. The provider's focus is keyboard focus, which is what an app means by it.
    [UnmanagedCallersOnly]
    private static byte IsFocused(nint self, nint cmd)
    {
        var bridge = s_current;
        if (bridge is null || !bridge._ids.TryGetValue(self, out var id) || bridge.Current is not { } snapshot)
        {
            return 0;
        }

        return snapshot.FocusedId == id || snapshot.Get(id)?.States.HasFlag(AccessibleStates.Focused) == true ? (byte)1 : (byte)0;
    }

    // The target of every UIAccessibilityCustomAction: the action's name says which of the element's actions was chosen.
    [UnmanagedCallersOnly]
    private static byte CustomAction(nint self, nint cmd, nint action)
    {
        var bridge = s_current;
        if (bridge is null || !bridge._ids.TryGetValue(self, out var id))
        {
            return 0;
        }

        return bridge.PerformCustom(id, IosObjc.ToManaged(IosObjc.Obj(action, IosObjc.Sel("name")))) ? (byte)1 : (byte)0;
    }

    [UnmanagedCallersOnly]
    private static void Increment(nint self, nint cmd) => Act(self, AccessibleAction.Increment);

    [UnmanagedCallersOnly]
    private static void Decrement(nint self, nint cmd) => Act(self, AccessibleAction.Decrement);

    /// <summary>The element for a node, for tests and the probe. Main thread.</summary>
    internal nint ElementFor(int id) => _byId.GetValueOrDefault(id);
}
