using System.Runtime.InteropServices.Marshalling;
using OnePlatform.Accessibility;

namespace OnePlatform;

// Grid, Table, GridItem and TableItem, answered from the provider's index calls (AccessibleTables) so a table of any size costs a few lookups per
// question. Written from Microsoft's UI Automation provider documentation for the four patterns.
internal unsafe partial class UiaElement : IGridProvider, IGridItemProvider, ITableProvider, ITableItemProvider
{
    /// <summary>How many row headers one question returns; see <see cref="AccessibleTables.RowHeaders"/>.</summary>
    private const int RowHeaderLimit = 2000;

    // Runs a call on the UI thread against this node as a table; anything else is "not supported".
    private int WithTable(Func<IAccessibilityProvider, AccessibleNode, int> body) => WithNode(n =>
        n.Role == AccessibleRole.Table ? body(_bridge.Provider!, n) : UiaNative.NotSupported);

    // The same against this node as a cell, with where it is.
    private int WithCell(Func<IAccessibilityProvider, AccessibleNode, CellPlace, int> body) => WithNode(n =>
        _bridge.Provider is { } p && AccessibleTables.TryPlace(p, n, out var place) ? body(p, n, place) : UiaNative.NotSupported);

    private nint ElementPointer(int id) => id == 0 ? 0 : UiaNative.Pointer<IRawElementProviderSimple>(_bridge.Element(id));

    private nint ElementArray(List<int> ids)
    {
        var pointers = new List<nint>(ids.Count);
        foreach (var id in ids)
        {
            pointers.Add(ElementPointer(id));
        }

        return UiaNative.UnknownArray(pointers);
    }

    // ---- IGridProvider ------------------------------------------------------------------------------------------------------------

    public int GetItem(int row, int column, out nint result)
    {
        var found = 0L;
        var hr = WithTable((p, table) =>
        {
            if (row < 0 || column < 0 || row >= AccessibleTables.RowCount(p, table) || column >= AccessibleTables.ColumnCount(p, table))
            {
                return UiaNative.EInvalidArg;
            }

            found = ElementPointer(AccessibleTables.CellAt(p, table, row, column));
            return UiaNative.SOk;
        });
        result = (nint)found;
        return hr;
    }

    public int GetRowCount(out int count)
    {
        var c = 0;
        var hr = WithTable((p, table) =>
        {
            c = AccessibleTables.RowCount(p, table);
            return UiaNative.SOk;
        });
        count = c;
        return hr;
    }

    public int GetColumnCount(out int count)
    {
        var c = 0;
        var hr = WithTable((p, table) =>
        {
            c = AccessibleTables.ColumnCount(p, table);
            return UiaNative.SOk;
        });
        count = c;
        return hr;
    }

    // ---- IGridItemProvider --------------------------------------------------------------------------------------------------------

    public int GetRow(out int row)
    {
        var v = 0;
        var hr = WithCell((p, n, place) =>
        {
            v = place.Row;
            return UiaNative.SOk;
        });
        row = v;
        return hr;
    }

    public int GetColumn(out int column)
    {
        var v = 0;
        var hr = WithCell((p, n, place) =>
        {
            v = place.Column;
            return UiaNative.SOk;
        });
        column = v;
        return hr;
    }

    public int GetRowSpan(out int span)
    {
        var v = 1;
        var hr = WithCell((p, n, place) =>
        {
            v = place.RowSpan;
            return UiaNative.SOk;
        });
        span = v;
        return hr;
    }

    public int GetColumnSpan(out int span)
    {
        var v = 1;
        var hr = WithCell((p, n, place) =>
        {
            v = place.ColumnSpan;
            return UiaNative.SOk;
        });
        span = v;
        return hr;
    }

    public int GetContainingGrid(out nint container)
    {
        var found = 0L;
        var hr = WithCell((p, n, place) =>
        {
            found = ElementPointer(place.TableId);
            return UiaNative.SOk;
        });
        container = (nint)found;
        return hr;
    }

    // ---- ITableProvider -----------------------------------------------------------------------------------------------------------

    public int GetRowHeaders(out nint safeArray)
    {
        var array = 0L;
        var hr = WithTable((p, table) =>
        {
            array = ElementArray(AccessibleTables.RowHeaders(p, table, RowHeaderLimit));
            return UiaNative.SOk;
        });
        safeArray = (nint)array;
        return hr;
    }

    public int GetColumnHeaders(out nint safeArray)
    {
        var array = 0L;
        var hr = WithTable((p, table) =>
        {
            array = ElementArray(AccessibleTables.ColumnHeaders(p, table));
            return UiaNative.SOk;
        });
        safeArray = (nint)array;
        return hr;
    }

    // RowOrColumnMajor_RowMajor: the cells are stored a row at a time.
    public int GetRowOrColumnMajor(out int majority)
    {
        majority = 0;
        return UiaNative.SOk;
    }

    // ---- ITableItemProvider -------------------------------------------------------------------------------------------------------

    public int GetRowHeaderItems(out nint safeArray)
    {
        var array = 0L;
        var hr = WithCell((p, n, place) =>
        {
            var headers = AccessibleTables.RowHeadersOf(p, place.RowId);
            headers.Remove(n.Id);
            array = ElementArray(headers);
            return UiaNative.SOk;
        });
        safeArray = (nint)array;
        return hr;
    }

    public int GetColumnHeaderItems(out nint safeArray)
    {
        var array = 0L;
        var hr = WithCell((p, n, place) =>
        {
            var header = AccessibleTables.ColumnHeaderOf(p, place, n);
            array = ElementArray(header == 0 ? [] : [header]);
            return UiaNative.SOk;
        });
        safeArray = (nint)array;
        return hr;
    }
}
