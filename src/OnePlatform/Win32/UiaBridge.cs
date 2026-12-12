using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using OnePlatform.Accessibility;

namespace OnePlatform;

/// <summary>
/// The Windows side of <see cref="WindowAccessibility"/>: a UI Automation provider tree over the window's <see cref="IAccessibilityProvider"/>,
/// written from Microsoft's UI Automation provider documentation. Nothing happens until a client asks: the window answers
/// <c>WM_GETOBJECT</c> for <c>UiaRootObjectId</c> with the root element (<c>UiaReturnRawElementProvider</c>), every other element is made the
/// first time UI Automation navigates to it, and events are raised only while <c>UiaClientsAreListening</c> says someone listens.
/// UI Automation calls providers on threads of its own, so each call is carried to the window's thread with a sent message, where the
/// provider contract (UI thread only) holds.
/// </summary>
internal sealed unsafe class UiaBridge : IAccessibilityPlatform
{
    /// <summary>The private window message that carries a provider call to the UI thread (the WM_APP range is the application's).</summary>
    internal const uint CallMessage = 0x8000 + 0x0A1A;

    private readonly WindowAccessibility _owner;
    private readonly nint _hwnd;
    private readonly uint _uiThread;
    private readonly Dictionary<int, UiaElement> _elements = [];
    private bool _disposed;
    private bool _registered;
    private bool _warm;

    public UiaBridge(WindowAccessibility owner, nint hwnd)
    {
        _owner = owner;
        _hwnd = hwnd;
        _uiThread = Win32Native.GetCurrentThreadId();
    }

    internal nint Hwnd => _hwnd;

    internal IAccessibilityProvider? Provider => _disposed ? null : _owner.Provider;

    public void ProviderChanged(IAccessibilityProvider? provider) => Disconnect();

    public void Dispose()
    {
        Disconnect();
        _disposed = true;
    }

    private void Disconnect()
    {
        if (_registered)
        {
            foreach (var element in _elements.Values)
            {
                var p = UiaNative.Pointer<IRawElementProviderSimple>(element);
                _ = UiaNative.UiaDisconnectProvider(p);
                Marshal.Release(p);
            }

            _ = UiaNative.UiaReturnRawElementProvider(_hwnd, 0, 0, 0);
            _registered = false;
        }

        _elements.Clear();
    }

    /// <summary>Answers <c>WM_GETOBJECT</c> for UI Automation: true with the result when the window has a provider to show.</summary>
    internal bool TryGetObject(nuint wParam, nint lParam, out nint result)
    {
        result = 0;
        if (Provider is null || (int)lParam != UiaNative.UiaRootObjectId || Element(Provider.RootId) is not { } root)
        {
            return false;
        }

        _owner.MarkActive();
        _registered = true;
        var pointer = UiaNative.Pointer<IRawElementProviderSimple>(root);
        result = UiaNative.UiaReturnRawElementProvider(_hwnd, wParam, lParam, pointer);
        Marshal.Release(pointer);
        return true;
    }

    /// <summary>The element for a node, or null when the node is gone.</summary>
    internal UiaElement? Element(int id)
    {
        var provider = Provider;
        if (provider is null || id == 0)
        {
            return null;
        }

        // The node is not looked at here: an id comes from the provider's own answers (a child, a hit, the focus), and an element whose
        // node has gone since says so when it is used. Looking would make a page's first look build every node it passes.
        if (!_elements.TryGetValue(id, out var element))
        {
            if (_elements.Count >= MaxElements)
            {
                ForgetElements(provider.RootId);
            }

            element = id == provider.RootId ? new UiaRootElement(this, id) : new UiaElement(this, id);
            _elements[id] = element;
        }

        return element;
    }

    /// <summary>How many elements are kept by id. A client that walks a table of a hundred thousand rows would otherwise leave a hundred thousand.</summary>
    private const int MaxElements = 4096;

    // Elements UI Automation still holds stay alive through its references; one made again for the same id is the same element to it, since
    // identity is the runtime id.
    private void ForgetElements(int keep)
    {
        var root = _elements.GetValueOrDefault(keep);
        _elements.Clear();
        if (root is not null)
        {
            _elements[keep] = root;
        }
    }

    /// <summary>Runs a provider call on the UI thread and returns its HRESULT; a call that cannot get there in time fails.</summary>
    internal int Run(Func<int> call, bool action = false)
    {
        if (_disposed)
        {
            return UiaNative.ElementNotAvailable;
        }

        if (Win32Native.GetCurrentThreadId() == _uiThread)
        {
            return Guard(call);
        }

        var item = new Call(call);
        var handle = GCHandle.Alloc(item);
        nuint ignored = 0;
        // The handler frees the handle. When the window is gone before the message is delivered the handle is not freed: one small leak
        // in a case that ends the window's life anyway, preferable to a handler running on a freed handle.
        // The first question of a client can be the one that makes the app work out its whole picture, which on a big page takes longer than a
        // busy window may keep a sender waiting: Windows calls such a window hung and fails the send at once, so the first call waits plainly and
        // for longer. Once one has been answered, later calls fail fast on a window that really is stuck.
        var sent = _warm && !action
            ? UiaNative.SendMessageTimeout(_hwnd, CallMessage, 0, GCHandle.ToIntPtr(handle), 0x0002 /* SMTO_ABORTIFHUNG */, 5000, &ignored)
            : UiaNative.SendMessageTimeout(_hwnd, CallMessage, 0, GCHandle.ToIntPtr(handle), 0, 60000, &ignored);
        if (sent != 0)
        {
            _warm = true;
        }

        return sent == 0 ? UiaNative.ElementNotAvailable : item.Result;
    }

    /// <summary>Handles <see cref="CallMessage"/> on the UI thread.</summary>
    internal static nint OnCallMessage(nint lParam)
    {
        var handle = GCHandle.FromIntPtr(lParam);
        var call = (Call)handle.Target!;
        handle.Free();
        call.Result = Guard(call.Body);
        return 1;
    }

    // A provider written by an app can throw; UI Automation must hear a failure, not see an exception cross the window procedure.
    private static int Guard(Func<int> body)
    {
        try
        {
            return body();
        }
        catch (Exception)
        {
            return UiaNative.EFail;
        }
    }

    private sealed class Call(Func<int> body)
    {
        public Func<int> Body { get; } = body;

        public int Result { get; set; } = UiaNative.EFail;
    }

    // ---- events -------------------------------------------------------------------------------------------------------------------

    public void Post(IReadOnlyList<AccessibilityNotification> batch)
    {
        if (!_registered || Provider is not { } provider || !UiaNative.UiaClientsAreListening())
        {
            return;
        }

        var structureChanged = false;
        foreach (var op in UiaMap.Plan(batch, provider))
        {
            var element = Element(op.NodeId);
            if (element is null)
            {
                continue;
            }

            var p = UiaNative.Pointer<IRawElementProviderSimple>(element);
            try
            {
                Raise(p, op);
                structureChanged |= op.Kind == UiaOpKind.Structure;
            }
            finally
            {
                Marshal.Release(p);
            }
        }

        // Elements are kept by id with no look at their nodes (see Element), and one whose node has gone answers "not available"
        // when used, so a structure change has nothing to sweep.
    }

    private static void Raise(nint element, UiaOp op)
    {
        switch (op.Kind)
        {
            case UiaOpKind.Focus:
                _ = UiaNative.UiaRaiseAutomationEvent(element, UiaMap.AutomationFocusChangedEvent);
                break;
            case UiaOpKind.Selected:
                _ = UiaNative.UiaRaiseAutomationEvent(element, UiaMap.SelectionItemElementSelectedEvent);
                break;
            case UiaOpKind.LiveRegion:
                _ = UiaNative.UiaRaiseAutomationEvent(element, UiaMap.LiveRegionChangedEvent);
                break;
            case UiaOpKind.Structure:
                _ = UiaNative.UiaRaiseStructureChangedEvent(element, 2 /* StructureChangeType_ChildrenInvalidated */, null, 0);
                break;
            case UiaOpKind.Property:
                var value = default(UiaVariant);
                UiaNative.SetBoxed(&value, op.Value);
                _ = UiaNative.UiaRaiseAutomationPropertyChangedEvent(element, op.PropertyId, default, value);
                if (value.Vt == UiaNative.VtBstr)
                {
                    UiaNative.SysFreeString((nint)value.Data);
                }

                break;
            case UiaOpKind.TextChanged:
                _ = UiaNative.UiaRaiseAutomationEvent(element, UiaMap.TextChangedEvent);
                break;
            case UiaOpKind.TextSelection:
                _ = UiaNative.UiaRaiseAutomationEvent(element, UiaMap.TextSelectionChangedEvent);
                break;
            case UiaOpKind.Notification:
                var text = UiaNative.SysAllocString(op.Value as string ?? string.Empty);
                var activity = UiaNative.SysAllocString("announcement");
                // Kind "other"; assertive speech is important and replaces what is queued, polite speech waits its turn.
                _ = UiaNative.UiaRaiseNotificationEvent(element, 4, op.Assertive ? 1 : 2, text, activity);
                UiaNative.SysFreeString(text);
                UiaNative.SysFreeString(activity);
                break;
            default:
                break;
        }
    }
}

/// <summary>A node as a UI Automation element: simple and fragment provider, with the patterns its node supports behind <c>GetPatternProvider</c>.</summary>
[GeneratedComClass]
internal unsafe partial class UiaElement : IRawElementProviderSimple, IRawElementProviderFragment, IInvokeProvider, IToggleProvider, IValueProvider,
    IRangeValueProvider, IExpandCollapseProvider, ISelectionItemProvider
{
    private const int ServerSideProvider = 2;

    private readonly UiaBridge _bridge;
    private readonly int _id;

    public UiaElement(UiaBridge bridge, int id)
    {
        _bridge = bridge;
        _id = id;
    }

    private AccessibleNode? Node => _bridge.Provider?.GetNode(_id);

    // Runs a call that needs the node, on the UI thread; a vanished node is "element not available".
    private int WithNode(Func<AccessibleNode, int> body) => _bridge.Run(() => Node is { } n ? body(n) : UiaNative.ElementNotAvailable);

    // The same for a call that makes the app act: what the app does can take as long as it takes (a click on a big page relays it out), so it
    // is waited for rather than given up on, which would tell the client "not available" about an action that then happens.
    private int WithAction(Func<AccessibleNode, int> body) => _bridge.Run(() => Node is { } n ? body(n) : UiaNative.ElementNotAvailable, action: true);

    private int Act(AccessibleAction action, AccessibleActions needed, in AccessibleActionArgs args = default)
    {
        var a = args;
        return WithAction(n =>
        {
            if (n.States.HasFlag(AccessibleStates.Disabled))
            {
                return UiaNative.ElementNotEnabled;
            }

            if ((n.Actions & needed) == 0)
            {
                return UiaNative.NotSupported;
            }

            return _bridge.Provider!.Perform(_id, action, a) ? UiaNative.SOk : UiaNative.EFail;
        });
    }

    // ---- IRawElementProviderSimple ------------------------------------------------------------------------------------------------

    public int GetProviderOptions(out int options)
    {
        options = ServerSideProvider;
        return UiaNative.SOk;
    }

    public int GetPatternProvider(int patternId, out nint provider)
    {
        var result = 0L;
        var hr = WithNode(n =>
        {
            var wanted = UiaMap.PatternFromId(patternId);
            if (wanted == UiaPatterns.None || (UiaMap.Patterns(n) & wanted) == 0)
            {
                return UiaNative.SOk;
            }

            result = wanted switch
            {
                UiaPatterns.Invoke => UiaNative.Pointer<IInvokeProvider>(this),
                UiaPatterns.Toggle => UiaNative.Pointer<IToggleProvider>(this),
                UiaPatterns.Value => UiaNative.Pointer<IValueProvider>(this),
                UiaPatterns.RangeValue => UiaNative.Pointer<IRangeValueProvider>(this),
                UiaPatterns.ExpandCollapse => UiaNative.Pointer<IExpandCollapseProvider>(this),
                UiaPatterns.Grid => UiaNative.Pointer<IGridProvider>(this),
                UiaPatterns.Table => UiaNative.Pointer<ITableProvider>(this),
                UiaPatterns.GridItem => UiaNative.Pointer<IGridItemProvider>(this),
                UiaPatterns.TableItem => UiaNative.Pointer<ITableItemProvider>(this),
                UiaPatterns.Text => UiaNative.Pointer<ITextProvider>(this),
                _ => UiaNative.Pointer<ISelectionItemProvider>(this),
            };
            return UiaNative.SOk;
        });
        provider = (nint)result;
        return hr;
    }

    public int GetPropertyValue(int propertyId, UiaVariant* value)
    {
        var target = (nint)value;
        return WithNode(n =>
        {
            Fill((UiaVariant*)target, n, propertyId);
            return UiaNative.SOk;
        });
    }

    private void Fill(UiaVariant* v, AccessibleNode n, int property)
    {
        *v = default;
        var provider = _bridge.Provider!;
        switch (property)
        {
            // The root is merged with the window's own element, which is already a Window with the window's title: those two
            // properties are left to it unless the app gives the root a name of its own.
            case UiaMap.ControlTypeProperty when this is not UiaRootElement:
                UiaNative.Set(v, UiaMap.ControlType(n));
                break;
            case UiaMap.LocalizedControlTypeProperty when this is not UiaRootElement && UiaMap.LocalizedControlType(n) is { } localized:
                UiaNative.Set(v, localized);
                break;
            case UiaMap.NameProperty when n.Name is not null:
                UiaNative.Set(v, n.Name);
                break;
            case UiaMap.HelpTextProperty when UiaMap.HelpText(n) is { } help:
                UiaNative.Set(v, help);
                break;
            case UiaMap.AutomationIdProperty:
                UiaNative.Set(v, n.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
                break;
            case UiaMap.FrameworkIdProperty:
                UiaNative.Set(v, "OnePlatform");
                break;
            case UiaMap.IsEnabledProperty:
                UiaNative.Set(v, !n.States.HasFlag(AccessibleStates.Disabled));
                break;
            case UiaMap.IsKeyboardFocusableProperty:
                UiaNative.Set(v, n.States.HasFlag(AccessibleStates.Focusable));
                break;
            case UiaMap.HasKeyboardFocusProperty:
                UiaNative.Set(v, n.States.HasFlag(AccessibleStates.Focused) || provider.FocusedId == n.Id);
                break;
            case UiaMap.IsOffscreenProperty:
                Win32Native.Rect client;
                Win32Native.GetClientRect(_bridge.Hwnd, &client);
                UiaNative.Set(v, UiaMap.IsOffscreen(n, client.Right, client.Bottom));
                break;
            case UiaMap.IsPasswordProperty:
                UiaNative.Set(v, n.States.HasFlag(AccessibleStates.Password));
                break;
            case UiaMap.IsRequiredForFormProperty:
                UiaNative.Set(v, n.States.HasFlag(AccessibleStates.Required));
                break;
            case UiaMap.IsControlElementProperty or UiaMap.IsContentElementProperty:
                UiaNative.Set(v, UiaMap.IsControl(n));
                break;
            case UiaMap.LandmarkTypeProperty when UiaMap.LandmarkType(n) != 0:
                UiaNative.Set(v, UiaMap.LandmarkType(n));
                break;
            case UiaMap.LocalizedLandmarkTypeProperty when UiaMap.LocalizedLandmarkType(n) is { } landmark:
                UiaNative.Set(v, landmark);
                break;
            case UiaMap.LiveSettingProperty when UiaMap.LiveSetting(n) != 0:
                UiaNative.Set(v, UiaMap.LiveSetting(n));
                break;
            case UiaMap.HeadingLevelProperty when n.Role == AccessibleRole.Heading:
                UiaNative.Set(v, UiaMap.HeadingLevel(n));
                break;
            default:
                break;
        }
    }

    public int GetHostRawElementProvider(out nint provider)
    {
        provider = 0;
        if (this is not UiaRootElement)
        {
            return UiaNative.SOk;
        }

        return UiaNative.UiaHostProviderFromHwnd(_bridge.Hwnd, out provider);
    }

    // ---- IRawElementProviderFragment ----------------------------------------------------------------------------------------------

    public int Navigate(int direction, out nint result)
    {
        var found = 0L;
        var hr = WithNode(n =>
        {
            found = FragmentPointer(Relative(n, direction));
            return UiaNative.SOk;
        });
        result = (nint)found;
        return hr;
    }

    // Parent 0, next sibling 1, previous sibling 2, first child 3, last child 4 (NavigateDirection). The root has no parent here: the window hosts it.
    private UiaElement? Relative(AccessibleNode n, int direction)
    {
        var provider = _bridge.Provider!;
        switch (direction)
        {
            case 0:
                return n.Id == provider.RootId ? null : _bridge.Element(n.ParentId);
            case 3:
                return ChildFrom(provider, n.Id, 0, 1);
            case 4:
                return ChildFrom(provider, n.Id, provider.GetChildCount(n.Id) - 1, -1);
            case 1 or 2:
                // Constant time: the node's index in its parent, then the child beside it, never the parent's list of children.
                var index = n.Id == provider.RootId || n.ParentId == 0 ? -1 : provider.GetIndexInParent(n.Id);
                return index < 0 ? null : ChildFrom(provider, n.ParentId, direction == 1 ? index + 1 : index - 1, direction == 1 ? 1 : -1);
            default:
                return null;
        }
    }

    // The first child from an index, going the way <delta> says, whose node exists: a child the app lists but cannot describe (one it is still
    // adding or has just removed) is stepped over, as UI Automation expects of a tree that changes between two calls. Bounded, so a list of
    // such ids cannot hold the UI thread.
    private UiaElement? ChildFrom(IAccessibilityProvider provider, int parent, int index, int delta)
    {
        var count = provider.GetChildCount(parent);
        for (var steps = 0; steps < 16 && (uint)index < (uint)count; steps++, index += delta)
        {
            if (provider.GetChildId(parent, index) is var id and not 0 && provider.GetNode(id) is not null)
            {
                return _bridge.Element(id);
            }
        }

        return null;
    }

    internal static long FragmentPointer(UiaElement? element) => UiaNative.Pointer<IRawElementProviderFragment>(element);

    public int GetRuntimeId(out nint safeArray)
    {
        safeArray = UiaNative.IntArray(UiaMap.RuntimeId(_id));
        return UiaNative.SOk;
    }

    public int GetBoundingRectangle(out UiaRect rect)
    {
        var r = default(UiaRect);
        var hr = WithNode(n =>
        {
            // Bounds are in window pixels; UI Automation wants screen pixels.
            var origin = new Win32Native.Point { X = (int)Math.Round(n.Bounds.X), Y = (int)Math.Round(n.Bounds.Y) };
            Win32Native.ClientToScreen(_bridge.Hwnd, &origin);
            r = new UiaRect { Left = origin.X, Top = origin.Y, Width = n.Bounds.Width, Height = n.Bounds.Height };
            return UiaNative.SOk;
        });
        rect = r;
        return hr;
    }

    public int GetEmbeddedFragmentRoots(out nint safeArray)
    {
        safeArray = 0;
        return UiaNative.SOk;
    }

    public int SetFocus() => WithAction(n =>
        n.States.HasFlag(AccessibleStates.Disabled) ? UiaNative.ElementNotEnabled
        : (n.Actions & AccessibleActions.Focus) == 0 && !n.States.HasFlag(AccessibleStates.Focusable) ? UiaNative.NotSupported
        : _bridge.Provider!.Perform(_id, AccessibleAction.Focus, default) ? UiaNative.SOk : UiaNative.EFail);

    public int GetFragmentRoot(out nint root)
    {
        var found = 0L;
        var hr = _bridge.Run(() =>
        {
            if (_bridge.Provider is { } p)
            {
                found = UiaNative.Pointer<IRawElementProviderFragmentRoot>(_bridge.Element(p.RootId) as UiaRootElement);
            }

            return UiaNative.SOk;
        });
        root = (nint)found;
        return hr;
    }

    // ---- patterns -----------------------------------------------------------------------------------------------------------------

    public int Invoke() => Act(AccessibleAction.Press, AccessibleActions.Press);

    public int Toggle() => Act(AccessibleAction.Press, AccessibleActions.Press);

    public int GetToggleState(out int state)
    {
        var s = 0;
        var hr = WithNode(n =>
        {
            s = UiaMap.ToggleState(n);
            return UiaNative.SOk;
        });
        state = s;
        return hr;
    }

    public int SetValue(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return WithAction(n => UiaMap.IsValueReadOnly(n)
            ? (n.States.HasFlag(AccessibleStates.Disabled) ? UiaNative.ElementNotEnabled : UiaNative.NotSupported)
            : _bridge.Provider!.Perform(_id, AccessibleAction.SetValue, new AccessibleActionArgs(Text: value)) ? UiaNative.SOk : UiaNative.EFail);
    }

    public int GetValue(out nint bstr)
    {
        var s = string.Empty;
        var hr = WithNode(n =>
        {
            s = UiaMap.ValueText(n);
            return UiaNative.SOk;
        });
        bstr = hr == UiaNative.SOk ? UiaNative.SysAllocString(s) : 0;
        return hr;
    }

    int IValueProvider.GetIsReadOnly(out int readOnly)
    {
        var r = 0;
        var hr = WithNode(n =>
        {
            r = UiaMap.IsValueReadOnly(n) ? -1 : 0;
            return UiaNative.SOk;
        });
        readOnly = r;
        return hr;
    }

    public int SetValue(double value) => WithAction(n =>
    {
        if (n.States.HasFlag(AccessibleStates.Disabled))
        {
            return UiaNative.ElementNotEnabled;
        }

        if ((n.Actions & AccessibleActions.SetValue) == 0)
        {
            return UiaNative.NotSupported;
        }

        if (!UiaMap.TryClampRange(n, value, out var v))
        {
            return UiaNative.EInvalidArg;
        }

        return _bridge.Provider!.Perform(_id, AccessibleAction.SetValue, new AccessibleActionArgs(Number: v)) ? UiaNative.SOk : UiaNative.EFail;
    });

    private int Range(Func<AccessibleNode, double> read, out double value)
    {
        var d = 0.0;
        var hr = WithNode(n =>
        {
            d = read(n);
            return UiaNative.SOk;
        });
        value = d;
        return hr;
    }

    public int GetValue(out double value) => Range(n => double.IsNaN(n.NumberValue) ? 0 : n.NumberValue, out value);

    int IRangeValueProvider.GetIsReadOnly(out int readOnly)
    {
        var r = 0;
        var hr = WithNode(n =>
        {
            r = UiaMap.IsRangeReadOnly(n) ? -1 : 0;
            return UiaNative.SOk;
        });
        readOnly = r;
        return hr;
    }

    public int GetMaximum(out double value) => Range(n => n.Maximum, out value);

    public int GetMinimum(out double value) => Range(n => n.Minimum, out value);

    public int GetLargeChange(out double value) => Range(UiaMap.LargeChange, out value);

    public int GetSmallChange(out double value) => Range(UiaMap.SmallChange, out value);

    public int Expand() => Act(AccessibleAction.Expand, AccessibleActions.Expand);

    public int Collapse() => Act(AccessibleAction.Collapse, AccessibleActions.Collapse);

    public int GetExpandCollapseState(out int state)
    {
        var s = 0;
        var hr = WithNode(n =>
        {
            s = UiaMap.ExpandState(n);
            return UiaNative.SOk;
        });
        state = s;
        return hr;
    }

    public int Select() => WithAction(n =>
    {
        if (n.States.HasFlag(AccessibleStates.Disabled))
        {
            return UiaNative.ElementNotEnabled;
        }

        var action = (n.Actions & AccessibleActions.Press) != 0 ? AccessibleAction.Press
            : (n.Actions & AccessibleActions.SetSelection) != 0 ? AccessibleAction.SetSelection
            : (AccessibleAction?)null;
        return action is null ? UiaNative.NotSupported : _bridge.Provider!.Perform(_id, action.Value, default) ? UiaNative.SOk : UiaNative.EFail;
    });

    // Selection here is single: adding is selecting, and removing what is not selected is already done.
    public int AddToSelection() => UiaMap_IsSelected() ? UiaNative.SOk : Select();

    public int RemoveFromSelection() => UiaMap_IsSelected() ? UiaNative.NotSupported : UiaNative.SOk;

    private bool UiaMap_IsSelected()
    {
        var selected = false;
        _ = WithNode(n =>
        {
            selected = UiaMap.IsSelected(n);
            return UiaNative.SOk;
        });
        return selected;
    }

    public int GetIsSelected(out int selected)
    {
        selected = UiaMap_IsSelected() ? -1 : 0;
        return UiaNative.SOk;
    }

    public int GetSelectionContainer(out nint container)
    {
        // The containers (list, tab list, radio group) offer no Selection pattern yet, so there is no container to name.
        container = 0;
        return UiaNative.SOk;
    }
}

/// <summary>The window's root node: also the fragment root, so UI Automation knows where the tree starts and can ask for hits and focus.</summary>
[GeneratedComClass]
internal sealed unsafe partial class UiaRootElement : UiaElement, IRawElementProviderFragmentRoot
{
    private readonly UiaBridge _rootBridge;

    public UiaRootElement(UiaBridge bridge, int id)
        : base(bridge, id)
    {
        _rootBridge = bridge;
    }

    public int ElementProviderFromPoint(double x, double y, out nint result)
    {
        var found = 0L;
        var hr = _rootBridge.Run(() =>
        {
            if (_rootBridge.Provider is not { } provider)
            {
                return UiaNative.ElementNotAvailable;
            }

            var point = new Win32Native.Point { X = (int)Math.Round(x), Y = (int)Math.Round(y) };
            _ = UiaNative.ScreenToClient(_rootBridge.Hwnd, &point);
            var id = provider.HitTest(point.X, point.Y);
            if (id != 0 && id != provider.RootId)
            {
                found = FragmentPointer(_rootBridge.Element(id));
            }

            return UiaNative.SOk;
        });
        result = (nint)found;
        return hr;
    }

    public int GetFocus(out nint result)
    {
        var found = 0L;
        var hr = _rootBridge.Run(() =>
        {
            if (_rootBridge.Provider is { } provider && provider.FocusedId != 0)
            {
                found = FragmentPointer(_rootBridge.Element(provider.FocusedId));
            }

            return UiaNative.SOk;
        });
        result = (nint)found;
        return hr;
    }
}
