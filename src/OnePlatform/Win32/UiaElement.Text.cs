using System.Runtime.InteropServices.Marshalling;
using OnePlatform.Accessibility;

namespace OnePlatform;

// The Text pattern of an editable node: the whole text is the document range, the caret and selection come from the node, and ranges move by
// the units in TextUnits. Written from Microsoft's UI Automation provider documentation for ITextProvider and ITextRangeProvider.
internal unsafe partial class UiaElement : ITextProvider
{
    private nint RangePointer(int start, int end) => UiaNative.Pointer<ITextRangeProvider>(new UiaTextRange(_bridge, _id, start, end));

    public int GetSelection(out nint safeArray)
    {
        var array = 0L;
        var hr = WithNode(n =>
        {
            var text = n.Text ?? string.Empty;
            var a = Math.Clamp(n.SelectionStart, 0, text.Length);
            var b = Math.Clamp(n.SelectionEnd, 0, text.Length);
            array = UiaNative.UnknownArray([RangePointer(Math.Min(a, b), Math.Max(a, b))]);
            return UiaNative.SOk;
        });
        safeArray = (nint)array;
        return hr;
    }

    public int GetVisibleRanges(out nint safeArray)
    {
        var array = 0L;
        var hr = WithNode(n =>
        {
            array = UiaNative.UnknownArray([RangePointer(0, (n.Text ?? string.Empty).Length)]);
            return UiaNative.SOk;
        });
        safeArray = (nint)array;
        return hr;
    }

    // An edit has no children that hold text of their own, so a child's range is the whole text.
    public int RangeFromChild(nint child, out nint range) => GetDocumentRange(out range);

    // The text has no positions of its own to hit, so a point gives the whole text; Select and the caret are how a client moves in it.
    public int RangeFromPoint(UiaPoint point, out nint range) => GetDocumentRange(out range);

    public int GetDocumentRange(out nint range)
    {
        var found = 0L;
        var hr = WithNode(n =>
        {
            found = RangePointer(0, (n.Text ?? string.Empty).Length);
            return UiaNative.SOk;
        });
        range = (nint)found;
        return hr;
    }

    // SupportedTextSelection_Single.
    public int GetSupportedTextSelection(out int support)
    {
        support = 1;
        return UiaNative.SOk;
    }
}

/// <summary>A span of a node's text for UI Automation: two UTF-16 indexes into the text as it is when the span is used.</summary>
[GeneratedComClass]
internal sealed unsafe partial class UiaTextRange : ITextRangeProvider
{
    private const int ReadOnlyAttribute = 40015;

    private readonly UiaBridge _bridge;
    private readonly int _id;
    private int _start;
    private int _end;

    public UiaTextRange(UiaBridge bridge, int id, int start, int end)
    {
        _bridge = bridge;
        _id = id;
        _start = start;
        _end = end;
    }

    // Runs a call on the UI thread with the node and its text, and the span clamped to that text (the text may have changed since the span was made).
    private int With(Func<AccessibleNode, string, int> body, bool action = false) => _bridge.Run(() =>
    {
        if (_bridge.Provider?.GetNode(_id) is not { } n || n.Text is null)
        {
            return UiaNative.ElementNotAvailable;
        }

        _end = Math.Clamp(_end, 0, n.Text.Length);
        _start = Math.Clamp(_start, 0, _end);
        return body(n, n.Text);
    }, action);

    private static bool TryUnit(int unit, out TextUnit result)
    {
        result = (TextUnit)unit;
        return unit is >= 0 and <= 6;
    }

    private static UiaTextRange? Own(nint pointer) =>
        pointer == 0 ? null : ComInterfaceMarshaller<ITextRangeProvider>.ConvertToManaged((void*)pointer) as UiaTextRange;

    public int Clone(out nint clone)
    {
        var found = 0L;
        var hr = With((n, t) =>
        {
            found = UiaNative.Pointer<ITextRangeProvider>(new UiaTextRange(_bridge, _id, _start, _end));
            return UiaNative.SOk;
        });
        clone = (nint)found;
        return hr;
    }

    public int Compare(nint range, out int equal)
    {
        var same = 0;
        var other = Own(range);
        var hr = other is null
            ? UiaNative.EInvalidArg
            : With((n, t) =>
            {
                same = other._id == _id && other._start == _start && other._end == _end ? -1 : 0;
                return UiaNative.SOk;
            });
        equal = same;
        return hr;
    }

    public int CompareEndpoints(int endpoint, nint target, int targetEndpoint, out int result)
    {
        var r = 0;
        var other = Own(target);
        var hr = other is null || endpoint is < 0 or > 1 || targetEndpoint is < 0 or > 1
            ? UiaNative.EInvalidArg
            : With((n, t) =>
            {
                r = (endpoint == 0 ? _start : _end).CompareTo(targetEndpoint == 0 ? other._start : other._end);
                return UiaNative.SOk;
            });
        result = r;
        return hr;
    }

    public int ExpandToEnclosingUnit(int unit) => !TryUnit(unit, out var u) ? UiaNative.EInvalidArg : With((n, t) =>
    {
        if (u is TextUnit.Document or TextUnit.Format)
        {
            _start = 0;
            _end = t.Length;
            return UiaNative.SOk;
        }

        // At the very end there is no unit to the right: the one before it is the one a caret there sits in.
        var at = _start >= t.Length && t.Length > 0 ? TextUnits.Previous(t, t.Length, u) : _start;
        (_start, _end) = TextUnits.Enclosing(t, at, u);
        return UiaNative.SOk;
    });

    // No text attribute is searched for: nothing is found.
    public int FindAttribute(int attribute, UiaVariant value, int backward, out nint found)
    {
        found = 0;
        return UiaNative.SOk;
    }

    public int FindText(string text, int backward, int ignoreCase, out nint found)
    {
        var result = 0L;
        var hr = With((n, t) =>
        {
            if (text.Length == 0)
            {
                return UiaNative.EInvalidArg;
            }

            var span = t.AsSpan(_start, _end - _start);
            var comparison = ignoreCase != 0 ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var at = backward != 0 ? span.LastIndexOf(text, comparison) : span.IndexOf(text, comparison);
            if (at >= 0)
            {
                result = UiaNative.Pointer<ITextRangeProvider>(new UiaTextRange(_bridge, _id, _start + at, _start + at + text.Length));
            }

            return UiaNative.SOk;
        });
        found = (nint)result;
        return hr;
    }

    // IsReadOnly is the one attribute a node tells; every other is answered with UI Automation's "not supported" marker.
    public int GetAttributeValue(int attribute, UiaVariant* value)
    {
        var target = (nint)value;
        return With((n, t) =>
        {
            var v = (UiaVariant*)target;
            if (attribute == ReadOnlyAttribute)
            {
                UiaNative.Set(v, UiaMap.IsValueReadOnly(n));
                return UiaNative.SOk;
            }

            *v = default;
            var hr = UiaNative.UiaGetReservedNotSupportedValue(out var marker);
            v->Vt = UiaNative.VtUnknown;
            v->Data = marker;
            return hr;
        });
    }

    // The node tells where it is, not where its characters are, so a span that holds text is the node's whole box.
    public int GetBoundingRectangles(out nint safeArray)
    {
        var array = 0L;
        var hr = With((n, t) =>
        {
            if (_end == _start)
            {
                array = UiaNative.DoubleArray([]);
                return UiaNative.SOk;
            }

            var origin = new Win32Native.Point { X = (int)Math.Round(n.Bounds.X), Y = (int)Math.Round(n.Bounds.Y) };
            Win32Native.ClientToScreen(_bridge.Hwnd, &origin);
            array = UiaNative.DoubleArray([origin.X, origin.Y, n.Bounds.Width, n.Bounds.Height]);
            return UiaNative.SOk;
        });
        safeArray = (nint)array;
        return hr;
    }

    public int GetEnclosingElement(out nint element)
    {
        var found = 0L;
        var hr = With((n, t) =>
        {
            found = UiaNative.Pointer<IRawElementProviderSimple>(_bridge.Element(_id));
            return UiaNative.SOk;
        });
        element = (nint)found;
        return hr;
    }

    public int GetText(int maxLength, out nint bstr)
    {
        var s = string.Empty;
        var hr = With((n, t) =>
        {
            if (maxLength < -1)
            {
                return UiaNative.EInvalidArg;
            }

            var length = maxLength < 0 ? _end - _start : Math.Min(maxLength, _end - _start);
            s = t.Substring(_start, length);
            return UiaNative.SOk;
        });
        bstr = hr == UiaNative.SOk ? UiaNative.SysAllocString(s) : 0;
        return hr;
    }

    public int Move(int unit, int count, out int moved)
    {
        var m = 0;
        var hr = !TryUnit(unit, out var u) ? UiaNative.EInvalidArg : With((n, t) =>
        {
            m = TextUnits.Move(t, ref _start, ref _end, u, count);
            return UiaNative.SOk;
        });
        moved = m;
        return hr;
    }

    public int MoveEndpointByUnit(int endpoint, int unit, int count, out int moved)
    {
        var m = 0;
        var hr = !TryUnit(unit, out var u) || endpoint is < 0 or > 1 ? UiaNative.EInvalidArg : With((n, t) =>
        {
            m = TextUnits.MoveEndpoint(t, ref _start, ref _end, endpoint == 1, u, count);
            return UiaNative.SOk;
        });
        moved = m;
        return hr;
    }

    public int MoveEndpointByRange(int endpoint, nint target, int targetEndpoint)
    {
        var other = Own(target);
        if (other is null || endpoint is < 0 or > 1 || targetEndpoint is < 0 or > 1 || other._id != _id)
        {
            return UiaNative.EInvalidArg;
        }

        return With((n, t) =>
        {
            var position = Math.Clamp(targetEndpoint == 0 ? other._start : other._end, 0, t.Length);
            if (endpoint == 0)
            {
                _start = position;
                _end = Math.Max(_end, _start);
            }
            else
            {
                _end = position;
                _start = Math.Min(_start, _end);
            }

            return UiaNative.SOk;
        });
    }

    public int Select() => With(action: true, body: (n, t) =>
        n.States.HasFlag(AccessibleStates.Disabled) ? UiaNative.ElementNotEnabled
        : (n.Actions & AccessibleActions.SetSelection) == 0 ? UiaNative.NotSupported
        : _bridge.Provider!.Perform(_id, AccessibleAction.SetSelection, new AccessibleActionArgs(Start: _start, End: _end)) ? UiaNative.SOk : UiaNative.EFail);

    // One selection at a time: adding to it is not possible.
    public int AddToSelection() => UiaNative.NotSupported;

    public int RemoveFromSelection() => UiaNative.NotSupported;

    // The text field scrolls itself to its caret; there is no scroll position to set from here.
    public int ScrollIntoView(int alignToTop) => UiaNative.SOk;

    public int GetChildren(out nint safeArray)
    {
        safeArray = UiaNative.UnknownArray([]);
        return UiaNative.SOk;
    }
}
