namespace OnePlatform.Accessibility;

/// <summary>Where a cell sits in its table.</summary>
/// <param name="TableId">The table's node id.</param>
/// <param name="RowId">The row's node id.</param>
/// <param name="Row">The row's position in the table, from 0.</param>
/// <param name="Column">The column's position in the table, from 0.</param>
/// <param name="RowSpan">How many rows the cell covers.</param>
/// <param name="ColumnSpan">How many columns the cell covers.</param>
internal readonly record struct CellPlace(int TableId, int RowId, int Row, int Column, int RowSpan, int ColumnSpan);

/// <summary>
/// The table model both desktop bridges need (UI Automation's Grid and Table patterns, NSAccessibility's rows and columns), worked out from
/// the provider's index calls so a table of any size costs a few lookups: the table's rows are its children, a row's cells are its children,
/// and a node may say otherwise through <see cref="AccessibleNode.RowIndex"/> and its siblings (ARIA's <c>aria-rowindex</c> family).
/// </summary>
internal static class AccessibleTables
{
    /// <summary>How far above a row the table may be (a row group, a scrolling wrapper) before the row is taken to belong to none.</summary>
    private const int MaxDepth = 4;

    public static bool IsCell(AccessibleRole role) => role is AccessibleRole.Cell or AccessibleRole.ColumnHeader or AccessibleRole.RowHeader;

    /// <summary>The table a row or cell belongs to, or 0.</summary>
    public static int TableOf(IAccessibilityProvider provider, AccessibleNode node)
    {
        var current = node;
        for (var i = 0; i < MaxDepth && current.ParentId != 0; i++)
        {
            if (provider.GetNode(current.ParentId) is not { } parent)
            {
                return 0;
            }

            if (parent.Role == AccessibleRole.Table)
            {
                return parent.Id;
            }

            current = parent;
        }

        return 0;
    }

    /// <summary>Where a cell is, or false when it is not in a row of a table.</summary>
    public static bool TryPlace(IAccessibilityProvider provider, AccessibleNode cell, out CellPlace place)
    {
        place = default;
        if (!IsCell(cell.Role) || provider.GetNode(cell.ParentId) is not { Role: AccessibleRole.Row } row)
        {
            return false;
        }

        var table = TableOf(provider, row);
        if (table == 0)
        {
            return false;
        }

        var rowIndex = cell.RowIndex >= 0 ? cell.RowIndex : row.RowIndex >= 0 ? row.RowIndex : provider.GetIndexInParent(row.Id);
        var column = cell.ColumnIndex >= 0 ? cell.ColumnIndex : provider.GetIndexInParent(cell.Id);
        if (rowIndex < 0 || column < 0)
        {
            return false;
        }

        place = new CellPlace(table, row.Id, rowIndex, column, Math.Max(1, cell.RowSpan), Math.Max(1, cell.ColumnSpan));
        return true;
    }

    /// <summary>The number of rows of a table.</summary>
    public static int RowCount(IAccessibilityProvider provider, AccessibleNode table) => table.RowCount >= 0 ? table.RowCount : provider.GetChildCount(table.Id);

    /// <summary>The number of columns of a table: its own count, else the cells of its first row.</summary>
    public static int ColumnCount(IAccessibilityProvider provider, AccessibleNode table)
    {
        if (table.ColumnCount >= 0)
        {
            return table.ColumnCount;
        }

        var first = provider.GetChildId(table.Id, 0);
        return first == 0 ? 0 : provider.GetChildCount(first);
    }

    /// <summary>
    /// The cell at a row and column. The cell at that index of the row is tried first, which is the answer unless a cell before it spans
    /// columns; then the row is searched for the cell that covers the column.
    /// </summary>
    /// <returns>The cell's id, or 0 when the table has none there.</returns>
    public static int CellAt(IAccessibilityProvider provider, AccessibleNode table, int row, int column)
    {
        var rowId = row < 0 || column < 0 ? 0 : provider.GetChildId(table.Id, row);
        if (rowId == 0)
        {
            return 0;
        }

        var id = provider.GetChildId(rowId, column);
        if (id != 0 && provider.GetNode(id) is { } direct && direct.ColumnIndex < 0 && direct.ColumnSpan <= 1 && !HasSpanBefore(provider, rowId, column))
        {
            return id;
        }

        var count = provider.GetChildCount(rowId);
        for (var i = 0; i < count; i++)
        {
            if (provider.GetChildId(rowId, i) is var candidate and not 0 && provider.GetNode(candidate) is { } cell)
            {
                var start = cell.ColumnIndex >= 0 ? cell.ColumnIndex : i;
                if (column >= start && column < start + Math.Max(1, cell.ColumnSpan))
                {
                    return candidate;
                }
            }
        }

        return 0;
    }

    // Only the cell at the index can be known to be right without a search when no earlier cell moves the columns on; checking the one before is
    // enough for tables whose cells carry no indexes, and the search handles the rest.
    private static bool HasSpanBefore(IAccessibilityProvider provider, int rowId, int column) =>
        column > 0 && provider.GetChildId(rowId, column - 1) is var before and not 0 && provider.GetNode(before) is { } b && (b.ColumnSpan > 1 || b.ColumnIndex >= 0);

    /// <summary>The column header cells of a table: the header cells of its first row.</summary>
    public static List<int> ColumnHeaders(IAccessibilityProvider provider, AccessibleNode table)
    {
        var result = new List<int>();
        if (provider.GetChildId(table.Id, 0) is var first and not 0)
        {
            var count = provider.GetChildCount(first);
            for (var i = 0; i < count; i++)
            {
                if (provider.GetChildId(first, i) is var id and not 0 && provider.GetNode(id) is { Role: AccessibleRole.ColumnHeader })
                {
                    result.Add(id);
                }
            }
        }

        return result;
    }

    /// <summary>The row header cells of a row.</summary>
    public static List<int> RowHeadersOf(IAccessibilityProvider provider, int rowId)
    {
        var result = new List<int>();
        var count = provider.GetChildCount(rowId);
        for (var i = 0; i < count; i++)
        {
            if (provider.GetChildId(rowId, i) is var id and not 0 && provider.GetNode(id) is { Role: AccessibleRole.RowHeader })
            {
                result.Add(id);
            }
        }

        return result;
    }

    /// <summary>
    /// The row header cells of a table, at most <paramref name="limit"/> of them: a table with a hundred thousand rows would otherwise make a
    /// hundred thousand elements for one question. Empty when neither of the first two rows (the first may be the column headers) has one.
    /// </summary>
    public static List<int> RowHeaders(IAccessibilityProvider provider, AccessibleNode table, int limit)
    {
        var result = new List<int>();
        var rows = Math.Min(provider.GetChildCount(table.Id), limit);
        for (var r = 0; r < rows; r++)
        {
            var row = provider.GetChildId(table.Id, r);
            if (row == 0)
            {
                continue;
            }

            var headers = RowHeadersOf(provider, row);
            if (r == 1 && result.Count == 0 && headers.Count == 0)
            {
                return result;
            }

            result.AddRange(headers);
        }

        return result;
    }

    /// <summary>The column header that stands over a cell: the one in the table's first row at the cell's column. None for a header cell itself.</summary>
    public static int ColumnHeaderOf(IAccessibilityProvider provider, in CellPlace place, AccessibleNode cell)
    {
        if (cell.Role == AccessibleRole.ColumnHeader || place.Row == 0 || provider.GetNode(place.TableId) is not { } table)
        {
            return 0;
        }

        var id = CellAt(provider, table, 0, place.Column);
        return id != 0 && provider.GetNode(id) is { Role: AccessibleRole.ColumnHeader } ? id : 0;
    }
}
