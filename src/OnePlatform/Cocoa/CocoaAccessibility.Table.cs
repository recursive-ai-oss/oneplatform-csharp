using System.Runtime.InteropServices;
using OnePlatform.Accessibility;

namespace OnePlatform.Cocoa;

// Big lists and tables for NSAccessibility. A client that wants the children of a table with a hundred thousand rows would otherwise be handed
// a hundred thousand elements at once and give up waiting, so the array attributes are answered in ranges (the informal protocol's
// accessibilityArrayAttributeCount: and accessibilityArrayAttributeValues:index:maxCount:, which is how AXUIElementCopyAttributeValues asks), and
// the plain whole-array answer is cut at InlineLimit. Tables also answer AXRows, AXVisibleRows, AXColumns, the row and column counts, and cells
// their row and column ranges, from the provider's index calls.
internal sealed unsafe partial class CocoaAccessibility
{
    /// <summary>The most elements a whole-array attribute (AXChildren, AXRows) hands over at once; a client wanting more asks for ranges.</summary>
    internal const int InlineLimit = 1000;

    private static readonly Dictionary<nint, (CocoaAccessibility Owner, int TableId, int Column)> ByColumn = [];
    private static nint s_columnClass;

    private readonly Dictionary<(int Table, int Column), nint> _columns = [];

    private static readonly string[] s_tableNames = ["AXRows", "AXVisibleRows", "AXColumns", "AXRowCount", "AXColumnCount"];

    // ---- what an element lists ----------------------------------------------------------------------------------------------------

    /// <summary>How many elements the array attribute of a node holds, and how to get the element at an index; false for an attribute not listed here.</summary>
    private bool TryList(AccessibleNode node, string name, out int count, out int first, out Func<int, nint> at)
    {
        var provider = Provider!;
        count = 0;
        first = 0;
        at = static _ => 0;
        switch (name)
        {
            case "AXChildren":
                count = provider.GetChildCount(node.Id);
                at = i => ElementFor(provider.GetChildId(node.Id, i));
                return true;
            case "AXRows" when node.Role == AccessibleRole.Table:
                count = AccessibleTables.RowRunsTotal(provider, node);
                var rowRuns = RowRuns.Build(provider, node.Id);
                at = i => ElementFor(rowRuns.IdAt(provider, i));
                return true;
            case "AXVisibleRows" when node.Role == AccessibleRole.Table:
                (first, count) = VisibleRows(provider, node);
                var start = first;
                var visible = RowRuns.Build(provider, node.Id);
                at = i => ElementFor(visible.IdAt(provider, start + i));
                return true;
            case "AXColumns" when node.Role == AccessibleRole.Table:
                count = AccessibleTables.ColumnCount(provider, node);
                at = i => ColumnElement(node.Id, i);
                return true;
            default:
                return false;
        }
    }

    // The rows that touch the window, found by two searches over the rows' positions (rows run top to bottom), so a hundred thousand rows cost about thirty lookups.
    private static (int First, int Count) VisibleRows(IAccessibilityProvider provider, AccessibleNode table)
    {
        var runs = RowRuns.Build(provider, table.Id);
        var rows = runs.Total;
        if (rows == 0 || provider.GetNode(provider.RootId) is not { } root)
        {
            return (0, 0);
        }

        float Top(int row) => provider.GetNode(runs.IdAt(provider, row)) is { } r ? r.Bounds.Y : 0;
        float Bottom(int row) => provider.GetNode(runs.IdAt(provider, row)) is { } r ? r.Bounds.Y + r.Bounds.Height : 0;

        // The first row whose bottom is below the window's top, and the first whose top is at or below its bottom.
        int Search(Func<int, bool> pastIt)
        {
            int lo = 0, hi = rows;
            while (lo < hi)
            {
                var mid = lo + (hi - lo) / 2;
                if (pastIt(mid))
                {
                    hi = mid;
                }
                else
                {
                    lo = mid + 1;
                }
            }

            return lo;
        }

        var first = Search(r => Bottom(r) > root.Bounds.Y);
        var end = Search(r => Top(r) >= root.Bounds.Y + root.Bounds.Height);
        return (first, Math.Max(0, end - first));
    }

    private nint ColumnElement(int tableId, int column)
    {
        if (_columns.TryGetValue((tableId, column), out var existing))
        {
            return existing;
        }

        var element = Msg.Obj(ObjC.Send(ColumnClass(), "alloc"), ObjC.Sel("init"));
        _columns[(tableId, column)] = element;
        ByColumn[element] = (this, tableId, column);
        return element;
    }

    private void DropColumns()
    {
        foreach (var element in _columns.Values)
        {
            ByColumn.Remove(element);
            ObjC.objc_release(element);
        }

        _columns.Clear();
    }

    private nint Slice(AccessibleNode node, string name, int index, int maxCount)
    {
        if (!TryList(node, name, out var count, out _, out var at))
        {
            return 0;
        }

        var list = new List<nint>(Math.Max(0, Math.Min(maxCount, count - index)));
        for (var i = Math.Max(0, index); i < count && list.Count < maxCount; i++)
        {
            if (at(i) is var e and not 0)
            {
                list.Add(e);
            }
        }

        return ObjC.NSArray(list);
    }

    // ---- the ranged protocol ------------------------------------------------------------------------------------------------------

    private static nint SuperRangedCount => ObjC.class_getMethodImplementation(ObjC.Class("NSAccessibilityElement"), ObjC.Sel("accessibilityArrayAttributeCount:"));

    [UnmanagedCallersOnly]
    private static nuint ElArrayCount(nint self, nint cmd, nint name)
    {
        try
        {
            if (FindNode(self, out var owner, out var node) && owner.TryList(node, ObjC.ToManaged(name), out var count, out _, out _))
            {
                owner._owner.MarkActive();
                return (nuint)count;
            }

            return SuperRangedCount is var imp and not 0 ? ((delegate* unmanaged<nint, nint, nint, nuint>)imp)(self, cmd, name) : 0;
        }
        catch (Exception e)
        {
            Report(e);
            return 0;
        }
    }

    [UnmanagedCallersOnly]
    private static nint ElArrayValues(nint self, nint cmd, nint name, nuint index, nuint maxCount)
    {
        try
        {
            if (FindNode(self, out var owner, out var node))
            {
                owner._owner.MarkActive();
                var i = index > int.MaxValue ? int.MaxValue : (int)index;
                var m = maxCount > int.MaxValue ? int.MaxValue : (int)maxCount;
                if (owner.Slice(node, ObjC.ToManaged(name), i, m) is var slice and not 0)
                {
                    return slice;
                }
            }

            var imp = ObjC.class_getMethodImplementation(ObjC.Class("NSAccessibilityElement"), ObjC.Sel("accessibilityArrayAttributeValues:index:maxCount:"));
            return imp == 0 ? 0 : ((delegate* unmanaged<nint, nint, nint, nuint, nuint, nint>)imp)(self, cmd, name, index, maxCount);
        }
        catch (Exception e)
        {
            Report(e);
            return 0;
        }
    }

    // ---- the whole-array answers, cut ---------------------------------------------------------------------------------------------

    /// <summary>The children of a node as one array, at most <see cref="InlineLimit"/> of them: asking a hundred thousand elements of the app at once is what made clients give up.</summary>
    private nint ChildArrayCapped(AccessibleNode node)
    {
        var provider = Provider!;
        var count = Math.Min(provider.GetChildCount(node.Id), InlineLimit);
        if (count == 0)
        {
            return 0;
        }

        var list = new List<nint>(count);
        for (var i = 0; i < count; i++)
        {
            if (ElementFor(provider.GetChildId(node.Id, i)) is var e and not 0)
            {
                list.Add(e);
            }
        }

        return list.Count == 0 ? 0 : ObjC.NSArray(list);
    }

    // ---- extra attributes ---------------------------------------------------------------------------------------------------------

    private static string[] TableAttributes(AccessibleNode n) => n.Role switch
    {
        AccessibleRole.Table => s_tableNames,
        AccessibleRole.Row => ["AXIndex"],
        AccessibleRole.Cell or AccessibleRole.ColumnHeader or AccessibleRole.RowHeader => ["AXRowIndexRange", "AXColumnIndexRange"],
        _ => [],
    };

    /// <summary>
    /// The parameterized attribute <c>AXCellForColumnAndRow</c>: the parameter is an array of the column and the row; the answer is the cell that
    /// covers them, which for a cell with a row or column span is the same element for each place it covers. Null when there is none.
    /// </summary>
    private nint CellForColumnAndRow(AccessibleNode table, nint parameter)
    {
        if (parameter == 0 || Msg.Flag(parameter, ObjC.Sel("isKindOfClass:"), ObjC.Class("NSArray")) == 0 || (int)Msg.UL(parameter, ObjC.Sel("count")) != 2)
        {
            return 0;
        }

        var column = Msg.UL(Msg.Obj(parameter, ObjC.Sel("objectAtIndex:"), (nuint)0), ObjC.Sel("unsignedIntegerValue"));
        var row = Msg.UL(Msg.Obj(parameter, ObjC.Sel("objectAtIndex:"), (nuint)1), ObjC.Sel("unsignedIntegerValue"));
        return column >= int.MaxValue || row >= int.MaxValue ? 0 : ElementFor(AccessibleTables.CellAt(Provider!, table, (int)row, (int)column));
    }

    [UnmanagedCallersOnly]
    private static nint ElParameterizedNames(nint self, nint cmd)
    {
        try
        {
            var own = ((delegate* unmanaged<nint, nint, nint>)SuperImp("accessibilityParameterizedAttributeNames"))(self, cmd);
            if (FindNode(self, out _, out var node) && node.Role == AccessibleRole.Table)
            {
                var name = ObjC.NSString("AXCellForColumnAndRow");
                return own == 0 ? ObjC.NSArray([name]) : Msg.Obj(own, ObjC.Sel("arrayByAddingObject:"), name);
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
    private static nint ElParameterizedValue(nint self, nint cmd, nint name, nint parameter)
    {
        try
        {
            if (FindNode(self, out var owner, out var node) && node.Role == AccessibleRole.Table && ObjC.ToManaged(name) == "AXCellForColumnAndRow")
            {
                return owner.CellForColumnAndRow(node, parameter);
            }

            return ((delegate* unmanaged<nint, nint, nint, nint, nint>)SuperImp("accessibilityAttributeValue:forParameter:"))(self, cmd, name, parameter);
        }
        catch (Exception e)
        {
            Report(e);
            return 0;
        }
    }

    /// <summary>The value of a table attribute, or false when the node has no such attribute.</summary>
    private bool TryTableValue(AccessibleNode node, string name, out nint value)
    {
        value = 0;
        var provider = Provider!;
        switch (name)
        {
            case "AXRows" or "AXVisibleRows" or "AXColumns" when node.Role == AccessibleRole.Table:
                if (!TryList(node, name, out var count, out _, out var at))
                {
                    return false;
                }

                var list = new List<nint>(Math.Min(count, InlineLimit));
                for (var i = 0; i < count && list.Count < InlineLimit; i++)
                {
                    if (at(i) is var e and not 0)
                    {
                        list.Add(e);
                    }
                }

                value = ObjC.NSArray(list);
                return true;
            case "AXRowCount" when node.Role == AccessibleRole.Table:
                value = Integer(AccessibleTables.RowCount(provider, node));
                return true;
            case "AXColumnCount" when node.Role == AccessibleRole.Table:
                value = Integer(AccessibleTables.ColumnCount(provider, node));
                return true;
            case "AXIndex" when node.Role == AccessibleRole.Row:
                value = Integer(node.RowIndex >= 0 ? node.RowIndex : Math.Max(0, TableRowOrdinal(provider, node)));
                return true;
            case "AXRowIndexRange" or "AXColumnIndexRange" when AccessibleTables.IsCell(node.Role):
                if (!AccessibleTables.TryPlace(provider, node, out var place))
                {
                    return false;
                }

                var range = name == "AXRowIndexRange"
                    ? new NSRange { Location = (nuint)place.Row, Length = (nuint)place.RowSpan }
                    : new NSRange { Location = (nuint)place.Column, Length = (nuint)place.ColumnSpan };
                value = Msg.Obj(ObjC.Class("NSValue"), ObjC.Sel("valueWithRange:"), range);
                return true;
            default:
                return false;
        }
    }

    // ---- the column element -------------------------------------------------------------------------------------------------------

    private static nint ColumnClass()
    {
        lock (ClassLock)
        {
            if (s_columnClass == 0)
            {
                s_columnClass = ObjC.DefineClass("OnePlatformAccessibleColumn", "NSAccessibilityElement",
                [
                    ("isAccessibilityElement", (nint)(delegate* unmanaged<nint, nint, byte>)&ElYes, "B@:"),
                    ("accessibilityRole", (nint)(delegate* unmanaged<nint, nint, nint>)&ColRole, "@@:"),
                    ("accessibilityParent", (nint)(delegate* unmanaged<nint, nint, nint>)&ColParent, "@@:"),
                    ("accessibilityChildren", (nint)(delegate* unmanaged<nint, nint, nint>)&ColChildren, "@@:"),
                    ("accessibilityWindow", (nint)(delegate* unmanaged<nint, nint, nint>)&ColWindow, "@@:"),
                    ("accessibilityFrame", (nint)(delegate* unmanaged<nint, nint, CGRect>)&ColFrame, "{CGRect={CGPoint=dd}{CGSize=dd}}@:"),
                    ("accessibilityArrayAttributeCount:", (nint)(delegate* unmanaged<nint, nint, nint, nuint>)&ColArrayCount, "Q@:@"),
                    ("accessibilityArrayAttributeValues:index:maxCount:", (nint)(delegate* unmanaged<nint, nint, nint, nuint, nuint, nint>)&ColArrayValues, "@@:@QQ"),
                ]);
            }

            return s_columnClass;
        }
    }

    private static bool FindColumn(nint self, out CocoaAccessibility owner, out AccessibleNode table, out int column)
    {
        table = null!;
        column = 0;
        owner = null!;
        if (!ByColumn.TryGetValue(self, out var c))
        {
            return false;
        }

        owner = c.Owner;
        column = c.Column;
        return owner.Provider?.GetNode(c.TableId) is { } t && (table = t) is not null;
    }

    [UnmanagedCallersOnly]
    private static nint ColRole(nint self, nint cmd) => ObjC.NSString("AXColumn");

    [UnmanagedCallersOnly]
    private static nint ColParent(nint self, nint cmd) => FindColumn(self, out var o, out var t, out _) ? o.ElementFor(t.Id) : 0;

    [UnmanagedCallersOnly]
    private static nint ColWindow(nint self, nint cmd) => FindColumn(self, out var o, out _, out _) ? o._window.WindowObject : 0;

    [UnmanagedCallersOnly]
    private static CGRect ColFrame(nint self, nint cmd) => FindColumn(self, out var o, out var t, out _) ? o.ToScreen(t.Bounds) : default;

    // A column lists one cell per row, the rows taken in order (not by row index, which a table showing a window of its rows does not start at 0).
    private static int ColumnCells(CocoaAccessibility owner, AccessibleNode table) => AccessibleTables.RowRunsTotal(owner.Provider!, table);

    private static nint ColumnCell(CocoaAccessibility owner, AccessibleNode table, int column, int row) =>
        owner.ElementFor(AccessibleTables.CellAtOrdinal(owner.Provider!, table, row, column));

    private static int TableRowOrdinal(IAccessibilityProvider provider, AccessibleNode row) =>
        AccessibleTables.TableOf(provider, row) is var t and not 0 && provider.GetNode(t) is { } table ? AccessibleTables.OrdinalOf(provider, table, row) : provider.GetIndexInParent(row.Id);

    [UnmanagedCallersOnly]
    private static nint ColChildren(nint self, nint cmd)
    {
        try
        {
            if (!FindColumn(self, out var owner, out var table, out var column))
            {
                return 0;
            }

            var list = new List<nint>();
            for (var row = 0; row < Math.Min(ColumnCells(owner, table), InlineLimit); row++)
            {
                if (ColumnCell(owner, table, column, row) is var e and not 0)
                {
                    list.Add(e);
                }
            }

            return ObjC.NSArray(list);
        }
        catch (Exception e)
        {
            Report(e);
            return 0;
        }
    }

    [UnmanagedCallersOnly]
    private static nuint ColArrayCount(nint self, nint cmd, nint name)
    {
        try
        {
            return FindColumn(self, out var owner, out var table, out _) && ObjC.ToManaged(name) is "AXChildren" or "AXRows" ? (nuint)ColumnCells(owner, table) : 0;
        }
        catch (Exception e)
        {
            Report(e);
            return 0;
        }
    }

    [UnmanagedCallersOnly]
    private static nint ColArrayValues(nint self, nint cmd, nint name, nuint index, nuint maxCount)
    {
        try
        {
            if (!FindColumn(self, out var owner, out var table, out var column) || ObjC.ToManaged(name) is not ("AXChildren" or "AXRows"))
            {
                return 0;
            }

            var count = ColumnCells(owner, table);
            var list = new List<nint>();
            for (var row = (int)Math.Min(index, (nuint)count); row < count && (nuint)list.Count < maxCount; row++)
            {
                if (ColumnCell(owner, table, column, row) is var e and not 0)
                {
                    list.Add(e);
                }
            }

            return ObjC.NSArray(list);
        }
        catch (Exception e)
        {
            Report(e);
            return 0;
        }
    }
}
