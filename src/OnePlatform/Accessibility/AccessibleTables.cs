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
/// the provider's index calls so a table of any size costs a few lookups: the table's rows are the <see cref="AccessibleRole.Row"/> nodes under
/// it (directly or through row groups, a caption and other children being passed over), a row's cells are its children, and a node may say
/// where it sits through <see cref="AccessibleNode.RowIndex"/> and its siblings (ARIA's <c>aria-rowindex</c> family).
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

        var rowIndex = cell.RowIndex >= 0 ? cell.RowIndex : row.RowIndex;
        RowRuns? runs = null;
        var ordinal = -1;
        if (rowIndex < 0 || cell.ColumnIndex < 0 || cell.RowSpan != 1)
        {
            runs = RowRuns.Build(provider, table);
            ordinal = runs.OrdinalOf(row.ParentId, provider.GetIndexInParent(row.Id));
        }

        if (rowIndex < 0)
        {
            rowIndex = ordinal;
        }

        var column = cell.ColumnIndex >= 0 ? cell.ColumnIndex : ColumnStartBelowSpans(provider, table, runs!, ordinal, row, cell);
        if (rowIndex < 0 || column < 0)
        {
            return false;
        }

        var rowSpan = 1;
        if (cell.RowSpan != 1 && runs is not null && ordinal >= 0)
        {
            rowSpan = CoveredRows(cell.RowSpan, ordinal, runs.GroupEnd(ordinal));
        }

        place = new CellPlace(table, row.Id, rowIndex, column, rowSpan, Math.Max(1, cell.ColumnSpan));
        return true;
    }

    /// <summary>
    /// The number of rows of a table: its own count (<c>aria-rowcount</c>), else one past the index of its last row when rows carry indexes
    /// (a table showing only a window of its rows), else the rows found under it, through row groups and past a caption or any other child that is not a row.
    /// </summary>
    public static int RowCount(IAccessibilityProvider provider, AccessibleNode table)
    {
        if (table.RowCount >= 0)
        {
            return table.RowCount;
        }

        var runs = RowRuns.Build(provider, table.Id);
        if (runs.Total > 0 && provider.GetNode(runs.IdAt(provider, runs.Total - 1)) is { RowIndex: >= 0 } last)
        {
            return last.RowIndex + 1;
        }

        return runs.Total;
    }

    /// <summary>How many rows are actually there to list, whatever the table says its row count is.</summary>
    public static int RowRunsTotal(IAccessibilityProvider provider, AccessibleNode table) => RowRuns.Build(provider, table.Id).Total;

    /// <summary>The number of columns of a table: its own count, else the extent of its first row.</summary>
    public static int ColumnCount(IAccessibilityProvider provider, AccessibleNode table)
    {
        if (table.ColumnCount >= 0)
        {
            return table.ColumnCount;
        }

        var first = FirstRow(provider, table.Id);
        return first == 0 ? 0 : RowExtent(provider, first);
    }

    private static int ColumnCount(IAccessibilityProvider provider, AccessibleNode table, RowRuns runs) =>
        table.ColumnCount >= 0 ? table.ColumnCount : runs.IdAt(provider, 0) is var first and not 0 ? RowExtent(provider, first) : 0;

    /// <summary>The id of the row at a position in the table's rows, counted from 0 in document order, or 0.</summary>
    public static int RowAtOrdinal(IAccessibilityProvider provider, AccessibleNode table, int ordinal) => RowRuns.Build(provider, table.Id).IdAt(provider, ordinal);

    /// <summary>The ordinal position (from 0) of a row among its table's rows, or -1.</summary>
    public static int OrdinalOf(IAccessibilityProvider provider, AccessibleNode table, AccessibleNode row) =>
        RowRuns.Build(provider, table.Id).OrdinalOf(row.ParentId, provider.GetIndexInParent(row.Id));

    /// <summary>
    /// The row at a row index: the row that says it has that index (<c>aria-rowindex</c>) when the table's rows carry indexes, found by
    /// a binary search since indexes ascend, else the row at that position. Row groups and a caption are not rows and do not count.
    /// </summary>
    /// <returns>The row's id, or 0 when the table has no such row.</returns>
    public static int RowAt(IAccessibilityProvider provider, AccessibleNode table, int index)
    {
        if (index < 0)
        {
            return 0;
        }

        return RowAt(provider, RowRuns.Build(provider, table.Id), index);
    }

    private static int RowAt(IAccessibilityProvider provider, RowRuns runs, int index)
    {
        if (index < 0 || runs.Total == 0)
        {
            return 0;
        }

        if (provider.GetNode(runs.IdAt(provider, 0)) is not { RowIndex: >= 0 })
        {
            return runs.IdAt(provider, index);
        }

        int lo = 0, hi = runs.Total - 1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) / 2);
            var id = runs.IdAt(provider, mid);
            var at = provider.GetNode(id) is { RowIndex: >= 0 } r ? r.RowIndex : mid;
            if (at == index)
            {
                return id;
            }

            if (at < index)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return 0;
    }

    /// <summary>The cell at a row index and column index (see <see cref="RowAt(IAccessibilityProvider, AccessibleNode, int)"/> and <see cref="CellInRow"/>), or 0.</summary>
    public static int CellAt(IAccessibilityProvider provider, AccessibleNode table, int row, int column)
    {
        var runs = RowRuns.Build(provider, table.Id);
        if (column < 0 || RowAt(provider, runs, row) is not (var rowId and not 0) || provider.GetNode(rowId) is not { } rowNode)
        {
            return 0;
        }

        var ordinal = runs.OrdinalOf(rowNode.ParentId, provider.GetIndexInParent(rowId));
        return ordinal < 0 ? CellInRow(provider, rowId, column) : CellAtOrdinal(provider, table, runs, ordinal, column);
    }

    /// <summary>The most rows a cell can span (HTML's limit for <c>rowspan</c>).</summary>
    private const int MaxRowSpan = 65534;

    // How many rows a cell that starts at a row covers: its span, cut at the end of the row group (HTML's forming-a-table algorithm), where 0 means
    // "to the end of the group". groupEnd is one past the group's last row ordinal.
    private static int CoveredRows(int rowSpan, int ordinal, int groupEnd)
    {
        var toEnd = Math.Max(1, groupEnd - ordinal);
        return rowSpan == 0 ? toEnd : Math.Min(Math.Clamp(rowSpan, 1, MaxRowSpan), toEnd);
    }

    // A cell in a row, where it starts and how far it reaches: End is one past the last row ordinal it covers.
    private readonly record struct Slot(int Id, int Start, int Width, int End);

    /// <summary>
    /// The cell of the row at an ordinal position (counted from 0 through the row groups) that covers a column: a cell of the row itself, or
    /// a cell of a row above whose <c>rowspan</c> reaches this row. Cells without a column index are placed left to right, stepping over
    /// the columns the rows above still hold (HTML's table model, ARIA's <c>aria-rowspan</c>).
    /// </summary>
    /// <returns>The cell's id, or 0 when nothing covers that column in that row.</returns>
    public static int CellAtOrdinal(IAccessibilityProvider provider, AccessibleNode table, int ordinal, int column) =>
        CellAtOrdinal(provider, table, RowRuns.Build(provider, table.Id), ordinal, column);

    private static int CellAtOrdinal(IAccessibilityProvider provider, AccessibleNode table, RowRuns runs, int ordinal, int column)
    {
        var rowId = runs.IdAt(provider, ordinal);
        if (rowId == 0)
        {
            return 0;
        }

        if (!Simulate(provider, runs, ordinal, ColumnCount(provider, table, runs), out var own, out var above))
        {
            return CellInRow(provider, rowId, column);
        }

        foreach (var slot in own)
        {
            if (column >= slot.Start && column < slot.Start + slot.Width)
            {
                return slot.Id;
            }
        }

        foreach (var slot in above)
        {
            if (column >= slot.Start && column < slot.Start + slot.Width)
            {
                return slot.Id;
            }
        }

        return 0;
    }

    private static int ColumnStartBelowSpans(IAccessibilityProvider provider, int table, RowRuns runs, int ordinal, AccessibleNode row, AccessibleNode cell)
    {
        if (ordinal >= 0 && provider.GetNode(table) is { } tableNode && Simulate(provider, runs, ordinal, ColumnCount(provider, tableNode, runs), out var own, out _))
        {
            foreach (var slot in own)
            {
                if (slot.Id == cell.Id)
                {
                    return slot.Start;
                }
            }
        }

        return ColumnStart(provider, row.Id, provider.GetIndexInParent(cell.Id));
    }

    // Lays out the row at an ordinal, and the cells of the rows above it in its row group that still reach down into it. A cell cannot reach past
    // its row group, and a row whose cells already fill every column has nothing reaching into it from above, so the rows above are read only as
    // far up as the nearest such row (or the top of the group) and laid out downward from there: a table without spans costs one or two rows,
    // and a span of any length is found, at the cost of the rows it covers. False when the target row is too wide to walk, which is then trusted
    // to have one cell per column.
    private static bool Simulate(IAccessibilityProvider provider, RowRuns runs, int ordinal, int columns, out List<Slot> own, out List<Slot> above)
    {
        above = [];
        own = [];
        var (groupStart, groupEnd) = runs.GroupBounds(ordinal);
        var targetRow = runs.IdAt(provider, ordinal);
        var active = new List<Slot>();
        if (LayoutRow(provider, targetRow, ordinal, groupEnd, active) is not { } direct)
        {
            return false;
        }

        own = direct;
        if (ordinal <= groupStart || RowWidth(provider, targetRow) >= columns)
        {
            return true;
        }

        var from = groupStart;
        for (var k = ordinal - 1; k > groupStart; k--)
        {
            if (RowWidth(provider, runs.IdAt(provider, k)) >= columns)
            {
                from = k;
                break;
            }
        }

        for (var r = from; r < ordinal; r++)
        {
            active.RemoveAll(a => a.End <= r);
            if (LayoutRow(provider, runs.IdAt(provider, r), r, groupEnd, active) is not { } slots)
            {
                continue;
            }

            foreach (var slot in slots)
            {
                if (slot.End > r + 1)
                {
                    active.Add(slot);
                }
            }
        }

        active.RemoveAll(a => a.End <= ordinal);
        above = active;
        own = LayoutRow(provider, targetRow, ordinal, groupEnd, active) ?? direct;
        return true;
    }

    // How many columns the cells of a row cover; a row too wide to walk counts as full.
    private static int RowWidth(IAccessibilityProvider provider, int rowId)
    {
        var count = rowId == 0 ? 0 : provider.GetChildCount(rowId);
        if (count > WalkLimit)
        {
            return int.MaxValue;
        }

        var width = 0;
        for (var i = 0; i < count; i++)
        {
            if (provider.GetChildId(rowId, i) is var id and not 0 && provider.GetNode(id) is { } cell && IsCell(cell.Role))
            {
                width = checked(width + Math.Max(1, cell.ColumnSpan));
            }
        }

        return width;
    }

    // The cells of a row placed left to right, stepping over the columns that cells from rows above still hold; null for a row too wide to walk.
    private static List<Slot>? LayoutRow(IAccessibilityProvider provider, int rowId, int ordinal, int groupEnd, List<Slot> active)
    {
        var count = rowId == 0 ? 0 : provider.GetChildCount(rowId);
        if (count > WalkLimit)
        {
            return null;
        }

        var slots = new List<Slot>();
        var next = 0;
        for (var i = 0; i < count; i++)
        {
            if (provider.GetChildId(rowId, i) is not (var id and not 0) || provider.GetNode(id) is not { } cell || !IsCell(cell.Role))
            {
                continue;
            }

            var start = cell.ColumnIndex;
            if (start < 0)
            {
                start = next;
                while (HoldsColumn(active, start))
                {
                    start++;
                }
            }

            var width = Math.Max(1, cell.ColumnSpan);
            next = start + width;
            slots.Add(new Slot(id, start, width, ordinal + CoveredRows(cell.RowSpan, ordinal, groupEnd)));
        }

        return slots;
    }

    private static bool HoldsColumn(List<Slot> active, int column)
    {
        foreach (var slot in active)
        {
            if (column >= slot.Start && column < slot.Start + slot.Width)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Rows with more children than this are not walked cell by cell: the cell at the index is taken to be the one at the column.</summary>
    private const int WalkLimit = 64;

    /// <summary>
    /// The cell of a row that covers a column. Cells that carry a column index sit there; the others follow the one before, a spanning cell
    /// covering its columns. A row too wide to walk is trusted to have one cell per column.
    /// </summary>
    /// <returns>The cell's id, or 0 when the row has none there.</returns>
    public static int CellInRow(IAccessibilityProvider provider, int rowId, int column)
    {
        var count = provider.GetChildCount(rowId);
        if (count > WalkLimit)
        {
            return provider.GetChildId(rowId, column);
        }

        var next = 0;
        for (var i = 0; i < count; i++)
        {
            if (provider.GetChildId(rowId, i) is var id and not 0 && provider.GetNode(id) is { } cell && IsCell(cell.Role))
            {
                var start = cell.ColumnIndex >= 0 ? cell.ColumnIndex : next;
                next = start + Math.Max(1, cell.ColumnSpan);
                if (column >= start && column < next)
                {
                    return id;
                }
            }
        }

        return 0;
    }

    // The column the cell at a child position starts at: the sum of what the cells before it cover, unless it is too far along to walk.
    private static int ColumnStart(IAccessibilityProvider provider, int rowId, int position)
    {
        if (position <= 0 || position > WalkLimit)
        {
            return position;
        }

        var next = 0;
        for (var i = 0; i < position; i++)
        {
            if (provider.GetChildId(rowId, i) is var id and not 0 && provider.GetNode(id) is { } cell && IsCell(cell.Role))
            {
                next = (cell.ColumnIndex >= 0 ? cell.ColumnIndex : next) + Math.Max(1, cell.ColumnSpan);
            }
        }

        return next;
    }

    // One past the last column a row covers.
    private static int RowExtent(IAccessibilityProvider provider, int rowId)
    {
        var count = provider.GetChildCount(rowId);
        if (count > WalkLimit)
        {
            return count;
        }

        var next = 0;
        for (var i = 0; i < count; i++)
        {
            if (provider.GetChildId(rowId, i) is var id and not 0 && provider.GetNode(id) is { } cell && IsCell(cell.Role))
            {
                next = (cell.ColumnIndex >= 0 ? cell.ColumnIndex : next) + Math.Max(1, cell.ColumnSpan);
            }
        }

        return next;
    }

    private static int FirstRow(IAccessibilityProvider provider, int tableId) => RowRuns.Build(provider, tableId).IdAt(provider, 0);

    /// <summary>The column header cells of a table: the header cells of its first row.</summary>
    public static List<int> ColumnHeaders(IAccessibilityProvider provider, AccessibleNode table)
    {
        var result = new List<int>();
        if (FirstRow(provider, table.Id) is var first and not 0)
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
        var runs = RowRuns.Build(provider, table.Id);
        var rows = Math.Min(runs.Total, limit);
        for (var r = 0; r < rows; r++)
        {
            var row = runs.IdAt(provider, r);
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

/// <summary>
/// The rows of a table as runs of consecutive child positions, so row <c>n</c> is found without listing a hundred thousand ids. A container
/// with few children is walked exactly. A big one is taken to be one run of rows between a few leading and trailing children that are not rows
/// (a caption, a footer note): the first and the last row are looked for within <see cref="Edge"/> children of each end.
/// </summary>
internal sealed class RowRuns
{
    private const int FullWalk = 256, Edge = 16, MaxGroupDepth = 3;

    private readonly List<(int Container, int Start, int Count, int First)> _runs = [];

    /// <summary>How many rows there are.</summary>
    public int Total { get; private set; }

    public static RowRuns Build(IAccessibilityProvider provider, int tableId)
    {
        var runs = new RowRuns();
        runs.Collect(provider, tableId, 0);
        return runs;
    }

    /// <summary>The id of the row at an ordinal position, or 0.</summary>
    public int IdAt(IAccessibilityProvider provider, int ordinal)
    {
        if ((uint)ordinal >= (uint)Total)
        {
            return 0;
        }

        foreach (var (container, start, count, first) in _runs)
        {
            if (ordinal < first + count)
            {
                return provider.GetChildId(container, start + (ordinal - first));
            }
        }

        return 0;
    }

    /// <summary>
    /// The rows of the same row group as the row at an ordinal: the first ordinal and one past the last. A group is a container whose rows
    /// follow one another (a caption or note between them does not split it).
    /// </summary>
    public (int Start, int End) GroupBounds(int ordinal)
    {
        for (var i = 0; i < _runs.Count; i++)
        {
            var run = _runs[i];
            if (ordinal < run.First || ordinal >= run.First + run.Count)
            {
                continue;
            }

            var first = i;
            var last = i;
            while (first > 0 && _runs[first - 1].Container == run.Container)
            {
                first--;
            }

            while (last + 1 < _runs.Count && _runs[last + 1].Container == run.Container)
            {
                last++;
            }

            return (_runs[first].First, _runs[last].First + _runs[last].Count);
        }

        return (ordinal, ordinal + 1);
    }

    /// <summary>One past the last row of the group of the row at an ordinal.</summary>
    public int GroupEnd(int ordinal) => GroupBounds(ordinal).End;

    /// <summary>The ordinal of the row at a child position of a container, or -1 when that is not in a run.</summary>
    public int OrdinalOf(int container, int position)
    {
        foreach (var run in _runs)
        {
            if (run.Container == container && position >= run.Start && position < run.Start + run.Count)
            {
                return run.First + (position - run.Start);
            }
        }

        return -1;
    }

    private static bool IsRow(IAccessibilityProvider p, int container, int index) =>
        p.GetChildId(container, index) is var id and not 0 && p.GetNode(id) is { Role: AccessibleRole.Row };

    private void Add(int container, int start, int count)
    {
        if (_runs.Count > 0 && _runs[^1] is var (c, s, n, f) && c == container && s + n == start)
        {
            _runs[^1] = (c, s, n + count, f);
        }
        else
        {
            _runs.Add((container, start, count, Total));
        }

        Total += count;
    }

    private void Collect(IAccessibilityProvider p, int container, int depth)
    {
        var count = p.GetChildCount(container);
        if (count > FullWalk)
        {
            int lo = -1, hi = -1;
            for (var i = 0; i < Math.Min(Edge, count) && lo < 0; i++)
            {
                lo = IsRow(p, container, i) ? i : -1;
            }

            for (var i = count - 1; i >= Math.Max(0, count - Edge) && hi < 0; i--)
            {
                hi = IsRow(p, container, i) ? i : -1;
            }

            if (lo >= 0 && hi >= lo)
            {
                // Row groups (a thead, a tfoot) and other children before the first and after the last direct row are walked in order.
                CollectRange(p, container, 0, lo, depth);
                Add(container, lo, hi - lo + 1);
                CollectRange(p, container, hi + 1, count, depth);
                return;
            }
        }

        CollectRange(p, container, 0, count, depth);
    }

    private void CollectRange(IAccessibilityProvider p, int container, int from, int to, int depth)
    {
        var count = to;
        for (var i = from; i < count; i++)
        {
            if (p.GetChildId(container, i) is not (var id and not 0) || p.GetNode(id) is not { } node)
            {
                continue;
            }

            if (node.Role == AccessibleRole.Row)
            {
                Add(container, i, 1);
            }
            else if (depth < MaxGroupDepth && node.Role is AccessibleRole.RowGroup or AccessibleRole.Group or AccessibleRole.Generic)
            {
                Collect(p, id, depth + 1);
            }
        }
    }
}
