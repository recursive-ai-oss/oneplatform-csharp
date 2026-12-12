using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace OnePlatform;

// The UI Automation provider interfaces, declared from Microsoft's UI Automation provider documentation (UIAutomationCore.idl method order,
// interface ids). They are source-generated COM interfaces, so nothing here needs runtime code generation or reflection. Every method
// returns its HRESULT itself ([PreserveSig]) so a provider can answer UIA_E_ELEMENTNOTAVAILABLE and the like without exceptions; pointers
// to other COM objects travel as raw pointers that the caller obtained from ComInterfaceMarshaller and releases.

/// <summary>A VARIANT, as far as the provider needs: a type tag and one 8-byte payload. 24 bytes, the size on 64-bit Windows.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct UiaVariant
{
    public ushort Vt;
    public ushort Reserved1, Reserved2, Reserved3;
    public long Data;
    public long Data2;
}

/// <summary>A UiaRect: left, top, width, height in screen pixels.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct UiaRect
{
    public double Left, Top, Width, Height;
}

[GeneratedComInterface]
[Guid("d6dd68d1-86fd-4332-8666-9abedea2d24c")]
internal partial interface IRawElementProviderSimple
{
    [PreserveSig]
    int GetProviderOptions(out int options);

    [PreserveSig]
    int GetPatternProvider(int patternId, out nint provider);

    [PreserveSig]
    unsafe int GetPropertyValue(int propertyId, UiaVariant* value);

    [PreserveSig]
    int GetHostRawElementProvider(out nint provider);
}

[GeneratedComInterface]
[Guid("f7063da8-8359-439c-9297-bbc5299a7d87")]
internal partial interface IRawElementProviderFragment
{
    [PreserveSig]
    int Navigate(int direction, out nint result);

    [PreserveSig]
    int GetRuntimeId(out nint safeArray);

    [PreserveSig]
    int GetBoundingRectangle(out UiaRect rect);

    [PreserveSig]
    int GetEmbeddedFragmentRoots(out nint safeArray);

    [PreserveSig]
    int SetFocus();

    [PreserveSig]
    int GetFragmentRoot(out nint root);
}

[GeneratedComInterface]
[Guid("620ce2a5-ab8f-40a9-86cb-de3c75599b58")]
internal partial interface IRawElementProviderFragmentRoot
{
    [PreserveSig]
    int ElementProviderFromPoint(double x, double y, out nint result);

    [PreserveSig]
    int GetFocus(out nint result);
}

[GeneratedComInterface]
[Guid("54fcb24b-e18e-47a2-b4d3-eccbe77599a2")]
internal partial interface IInvokeProvider
{
    [PreserveSig]
    int Invoke();
}

[GeneratedComInterface]
[Guid("56d00bd0-c4f4-433c-a836-1a52a57e0892")]
internal partial interface IToggleProvider
{
    [PreserveSig]
    int Toggle();

    [PreserveSig]
    int GetToggleState(out int state);
}

[GeneratedComInterface]
[Guid("c7935180-6fb3-4201-b174-7df73adbf64a")]
internal partial interface IValueProvider
{
    [PreserveSig]
    int SetValue([MarshalAs(UnmanagedType.LPWStr)] string value);

    [PreserveSig]
    int GetValue(out nint bstr);

    [PreserveSig]
    int GetIsReadOnly(out int readOnly);
}

[GeneratedComInterface]
[Guid("36dc7aef-33e6-4691-afe1-2be7274b3d33")]
internal partial interface IRangeValueProvider
{
    [PreserveSig]
    int SetValue(double value);

    [PreserveSig]
    int GetValue(out double value);

    [PreserveSig]
    int GetIsReadOnly(out int readOnly);

    [PreserveSig]
    int GetMaximum(out double value);

    [PreserveSig]
    int GetMinimum(out double value);

    [PreserveSig]
    int GetLargeChange(out double value);

    [PreserveSig]
    int GetSmallChange(out double value);
}

[GeneratedComInterface]
[Guid("d847d3a5-cab0-4a98-8c32-ecb45c59ad24")]
internal partial interface IExpandCollapseProvider
{
    [PreserveSig]
    int Expand();

    [PreserveSig]
    int Collapse();

    [PreserveSig]
    int GetExpandCollapseState(out int state);
}

[GeneratedComInterface]
[Guid("2acad808-b2d4-452d-a407-91ff1ad167b2")]
internal partial interface ISelectionItemProvider
{
    [PreserveSig]
    int Select();

    [PreserveSig]
    int AddToSelection();

    [PreserveSig]
    int RemoveFromSelection();

    [PreserveSig]
    int GetIsSelected(out int selected);

    [PreserveSig]
    int GetSelectionContainer(out nint container);
}

/// <summary>A UiaPoint: x and y in screen pixels.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct UiaPoint
{
    public double X, Y;
}

[GeneratedComInterface]
[Guid("b17d6187-0907-464b-a168-0ef17a1572b1")]
internal partial interface IGridProvider
{
    [PreserveSig]
    int GetItem(int row, int column, out nint result);

    [PreserveSig]
    int GetRowCount(out int count);

    [PreserveSig]
    int GetColumnCount(out int count);
}

[GeneratedComInterface]
[Guid("d02541f1-fb81-4d64-ae32-f520f8a6dbd1")]
internal partial interface IGridItemProvider
{
    [PreserveSig]
    int GetRow(out int row);

    [PreserveSig]
    int GetColumn(out int column);

    [PreserveSig]
    int GetRowSpan(out int span);

    [PreserveSig]
    int GetColumnSpan(out int span);

    [PreserveSig]
    int GetContainingGrid(out nint container);
}

[GeneratedComInterface]
[Guid("9c860395-97b3-490a-b52a-858cc22af166")]
internal partial interface ITableProvider
{
    [PreserveSig]
    int GetRowHeaders(out nint safeArray);

    [PreserveSig]
    int GetColumnHeaders(out nint safeArray);

    [PreserveSig]
    int GetRowOrColumnMajor(out int majority);
}

[GeneratedComInterface]
[Guid("b9734fa6-771f-4d78-9c90-2517999349cd")]
internal partial interface ITableItemProvider
{
    [PreserveSig]
    int GetRowHeaderItems(out nint safeArray);

    [PreserveSig]
    int GetColumnHeaderItems(out nint safeArray);
}

[GeneratedComInterface]
[Guid("3589c92c-63f3-4367-99bb-ada653b77cf2")]
internal partial interface ITextProvider
{
    [PreserveSig]
    int GetSelection(out nint safeArray);

    [PreserveSig]
    int GetVisibleRanges(out nint safeArray);

    [PreserveSig]
    int RangeFromChild(nint child, out nint range);

    [PreserveSig]
    int RangeFromPoint(UiaPoint point, out nint range);

    [PreserveSig]
    int GetDocumentRange(out nint range);

    [PreserveSig]
    int GetSupportedTextSelection(out int support);
}

[GeneratedComInterface]
[Guid("5347ad7b-c355-46f8-aff5-909033582f63")]
internal partial interface ITextRangeProvider
{
    [PreserveSig]
    int Clone(out nint clone);

    [PreserveSig]
    int Compare(nint range, out int equal);

    [PreserveSig]
    int CompareEndpoints(int endpoint, nint target, int targetEndpoint, out int result);

    [PreserveSig]
    int ExpandToEnclosingUnit(int unit);

    [PreserveSig]
    int FindAttribute(int attribute, UiaVariant value, int backward, out nint found);

    [PreserveSig]
    int FindText([MarshalAs(UnmanagedType.BStr)] string text, int backward, int ignoreCase, out nint found);

    [PreserveSig]
    unsafe int GetAttributeValue(int attribute, UiaVariant* value);

    [PreserveSig]
    int GetBoundingRectangles(out nint safeArray);

    [PreserveSig]
    int GetEnclosingElement(out nint element);

    [PreserveSig]
    int GetText(int maxLength, out nint bstr);

    [PreserveSig]
    int Move(int unit, int count, out int moved);

    [PreserveSig]
    int MoveEndpointByUnit(int endpoint, int unit, int count, out int moved);

    [PreserveSig]
    int MoveEndpointByRange(int endpoint, nint target, int targetEndpoint);

    [PreserveSig]
    int Select();

    [PreserveSig]
    int AddToSelection();

    [PreserveSig]
    int RemoveFromSelection();

    [PreserveSig]
    int ScrollIntoView(int alignToTop);

    [PreserveSig]
    int GetChildren(out nint safeArray);
}

/// <summary>UIAutomationCore.dll and oleaut32.dll entry points the provider uses.</summary>
internal static unsafe partial class UiaNative
{
    public const int UiaRootObjectId = -25;
    public const int SOk = 0, EFail = unchecked((int)0x80004005), ENotImpl = unchecked((int)0x80004001), EInvalidArg = unchecked((int)0x80070057);
    public const int ElementNotAvailable = unchecked((int)0x80040201), ElementNotEnabled = unchecked((int)0x80040200), NotSupported = unchecked((int)0x80040204);
    public const ushort VtEmpty = 0, VtI4 = 3, VtR8 = 5, VtBstr = 8, VtBool = 11, VtArray = 0x2000;

    [LibraryImport("UIAutomationCore.dll")]
    public static partial nint UiaReturnRawElementProvider(nint hwnd, nuint wParam, nint lParam, nint provider);

    [LibraryImport("UIAutomationCore.dll")]
    public static partial int UiaHostProviderFromHwnd(nint hwnd, out nint provider);

    [LibraryImport("UIAutomationCore.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool UiaClientsAreListening();

    [LibraryImport("UIAutomationCore.dll")]
    public static partial int UiaRaiseAutomationEvent(nint provider, int eventId);

    [LibraryImport("UIAutomationCore.dll")]
    public static partial int UiaRaiseAutomationPropertyChangedEvent(nint provider, int propertyId, UiaVariant oldValue, UiaVariant newValue);

    [LibraryImport("UIAutomationCore.dll")]
    public static partial int UiaRaiseStructureChangedEvent(nint provider, int structureChangeType, int* runtimeId, int runtimeIdLength);

    [LibraryImport("UIAutomationCore.dll")]
    public static partial int UiaRaiseNotificationEvent(nint provider, int notificationKind, int notificationProcessing, nint displayString, nint activityId);

    [LibraryImport("UIAutomationCore.dll")]
    public static partial int UiaDisconnectProvider(nint provider);

    [LibraryImport("UIAutomationCore.dll")]
    public static partial int UiaGetReservedNotSupportedValue(out nint unknown);

    [LibraryImport("oleaut32.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint SysAllocString(string value);

    [LibraryImport("oleaut32.dll")]
    public static partial void SysFreeString(nint bstr);

    [LibraryImport("oleaut32.dll")]
    public static partial nint SafeArrayCreateVector(ushort vt, int lowerBound, uint count);

    [LibraryImport("oleaut32.dll")]
    public static partial int SafeArrayPutElement(nint array, int* index, void* value);

    [LibraryImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    public static partial nint SendMessageTimeout(nint hwnd, uint message, nuint wParam, nint lParam, uint flags, uint timeoutMilliseconds, nuint* result);

    [LibraryImport("user32.dll", EntryPoint = "ScreenToClient")]
    public static partial int ScreenToClient(nint hwnd, Win32Native.Point* point);

    /// <summary>The COM interface pointer of an object for interface <typeparamref name="T"/>, with a reference the caller releases. 0 for null.</summary>
    public static nint Pointer<T>(T? obj) where T : class => obj is null ? 0 : (nint)ComInterfaceMarshaller<T>.ConvertToUnmanaged(obj);

    /// <summary>Writes a string into a VARIANT's output slot as a BSTR the caller owns.</summary>
    public static void Set(UiaVariant* v, string s)
    {
        *v = default;
        v->Vt = VtBstr;
        v->Data = SysAllocString(s);
    }

    public static void Set(UiaVariant* v, int i)
    {
        *v = default;
        v->Vt = VtI4;
        v->Data = i;
    }

    public static void Set(UiaVariant* v, bool b)
    {
        *v = default;
        v->Vt = VtBool;
        v->Data = b ? -1 : 0;
    }

    public static void Set(UiaVariant* v, double d)
    {
        *v = default;
        v->Vt = VtR8;
        v->Data = BitConverter.DoubleToInt64Bits(d);
    }

    /// <summary>Writes a string, int, bool or double (what <c>UiaOp.Value</c> holds); anything else leaves the VARIANT empty.</summary>
    public static void SetBoxed(UiaVariant* v, object? value)
    {
        switch (value)
        {
            case string s:
                Set(v, s);
                break;
            case int i:
                Set(v, i);
                break;
            case bool b:
                Set(v, b);
                break;
            case double d:
                Set(v, d);
                break;
            default:
                *v = default;
                break;
        }
    }

    public const ushort VtUnknown = 13;

    /// <summary>A SAFEARRAY of interface pointers (what UI Automation takes for lists of elements and ranges), each with a reference of its own; 0 when it could not be made. Releases the references it was given.</summary>
    public static nint UnknownArray(IReadOnlyList<nint> pointers)
    {
        var array = SafeArrayCreateVector(VtUnknown, 0, (uint)pointers.Count);
        for (var i = 0; i < pointers.Count; i++)
        {
            var index = i;
            if (array != 0)
            {
                // The array takes its own reference to what it holds.
                _ = SafeArrayPutElement(array, &index, (void*)pointers[i]);
            }

            System.Runtime.InteropServices.Marshal.Release(pointers[i]);
        }

        return array;
    }

    /// <summary>A SAFEARRAY of doubles (bounding rectangles: left, top, width, height for each), or 0 when it could not be made.</summary>
    public static nint DoubleArray(ReadOnlySpan<double> values)
    {
        var array = SafeArrayCreateVector(VtR8, 0, (uint)values.Length);
        if (array == 0)
        {
            return 0;
        }

        for (var i = 0; i < values.Length; i++)
        {
            var index = i;
            var value = values[i];
            _ = SafeArrayPutElement(array, &index, &value);
        }

        return array;
    }

    /// <summary>A SAFEARRAY of 32-bit integers, or 0 when it could not be made.</summary>
    public static nint IntArray(ReadOnlySpan<int> values)
    {
        var array = SafeArrayCreateVector(VtI4, 0, (uint)values.Length);
        if (array == 0)
        {
            return 0;
        }

        for (var i = 0; i < values.Length; i++)
        {
            var index = i;
            var value = values[i];
            _ = SafeArrayPutElement(array, &index, &value);
        }

        return array;
    }
}
