using System.Diagnostics;
using System.Runtime.InteropServices;

namespace OnePlatform.Tests;

// The table half of the AXUIElement client: what a client pays to read a table with many rows.
internal static unsafe partial class AxClient
{
    [LibraryImport(AS)] private static partial int AXUIElementCopyAttributeValues(nint el, nint attr, nint index, nint maxValues, out nint values);
    [LibraryImport(AS)] private static partial int AXUIElementGetAttributeValueCount(nint el, nint attr, out nint count);
    [LibraryImport(AS)] private static partial int AXUIElementSetMessagingTimeout(nint el, float seconds);

    private static (int Status, nint Value) Copy(nint el, string name) => (AXUIElementCopyAttributeValue(el, S(name), out var v), v);

    private static string Time(Stopwatch w) => w.Elapsed.TotalMilliseconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " ms";

    private static int Count(nint el, string name, out int status)
    {
        status = AXUIElementGetAttributeValueCount(el, S(name), out var n);
        return status == 0 ? (int)n : -1;
    }

    private static List<nint> Range(nint el, string name, int index, int max, out int status)
    {
        var list = new List<nint>();
        status = AXUIElementCopyAttributeValues(el, S(name), index, max, out var a);
        if (status == 0 && a != 0 && CFGetTypeID(a) == CFArrayGetTypeID())
        {
            for (nint i = 0, n = CFArrayGetCount(a); i < n; i++)
            {
                list.Add(CFArrayGetValueAtIndex(a, i));
            }
        }

        return list;
    }

    private static nint FindRole(nint el, string role, int depth)
    {
        if (Str(Attr(el, "AXRole")) == role)
        {
            return el;
        }

        if (depth == 0)
        {
            return 0;
        }

        foreach (var k in Kids(el))
        {
            if (FindRole(k, role, depth - 1) is var found and not 0)
            {
                return found;
            }
        }

        return 0;
    }

    private static string RangeOf(nint el, string name)
    {
        var v = Attr(el, name);
        var r = stackalloc long[2];
        return v != 0 && AXValueGetValue(v, 4, (double*)r) != 0 ? $"{r[0]}+{r[1]}" : "-";
    }

    /// <summary>Times the reads a screen reader makes of a table, and prints what came back.</summary>
    public static int RunTable(int pid, int walk)
    {
        if (AXIsProcessTrusted() == 0)
        {
            Console.Error.WriteLine("This program is not allowed to use the Accessibility API.");
            return 3;
        }

        s_mode = S("kCFRunLoopDefaultMode");
        var app = AXUIElementCreateApplication(pid);
        _ = AXUIElementSetMessagingTimeout(app, 6);

        // The first look: how long until the window and its content answer, and how many tries that took.
        var first = Stopwatch.StartNew();
        nint window = 0;
        var tries = 0;
        for (; tries < 20 && window == 0; tries++)
        {
            var w = Range(app, "AXWindows", 0, 10, out var status);
            if (w.Count > 0)
            {
                window = w[0];
            }
            else
            {
                Console.WriteLine($"  AXWindows try {tries}: status {status} after {Time(first)}");
            }
        }

        var table = 0L;
        var look = Stopwatch.StartNew();
        for (var i = 0; i < 20 && table == 0; i++)
        {
            table = FindRole(window, "AXTable", 4);
            if (table == 0)
            {
                Console.WriteLine($"  table not reached on try {i} after {Time(look)}");
            }
        }

        Console.WriteLine($"FIRST-LOOK window after {tries} tries, table reached after {Time(first)}");
        if (table == 0)
        {
            Console.WriteLine("FAIL the table was not found");
            return 1;
        }

        var t = (nint)table;
        var rowCount = Count(t, "AXRows", out var rowStatus);
        var columnCount = Count(t, "AXColumns", out var columnStatus);
        var sw = Stopwatch.StartNew();
        var attrRows = Attr(t, "AXRowCount");
        Console.WriteLine($"ROWS count={rowCount} (status {rowStatus}) columns={columnCount} (status {columnStatus}) AXRowCount={Describe(attrRows)} AXColumnCount={Describe(Attr(t, "AXColumnCount"))}");

        sw.Restart();
        var visible = Range(t, "AXVisibleRows", 0, 100, out var visibleStatus);
        Console.WriteLine($"VISIBLE-ROWS {visible.Count} rows (status {visibleStatus}) in {Time(sw)}; first row index {(visible.Count > 0 ? Describe(Attr(visible[0], "AXIndex")) : "-")}");

        var columns = Range(t, "AXColumns", 0, 10, out var columnsStatus);
        Console.WriteLine($"COLUMNS {columns.Count} elements (status {columnsStatus}); first role={Str(Attr(columns.FirstOrDefault(), "AXRole"))}, its cells={Count(columns.FirstOrDefault(), "AXChildren", out _)}");

        sw.Restart();
        var whole = Kids(t);
        Console.WriteLine($"CHILDREN whole-array AXChildren: {whole.Count} elements in {Time(sw)}");

        // A cell by row and column through AXRows: the row at that index, then the cell of the column in it.
        foreach (var (row, column) in new[] { (0, 0), (5, 2), (rowCount / 2, 3), (rowCount - 1, 1) })
        {
            if (row < 0)
            {
                continue;
            }

            sw.Restart();
            var rows = Range(t, "AXRows", row, 1, out var s1);
            var cells = rows.Count == 1 ? Kids(rows[0]) : [];
            var cell = column < cells.Count ? cells[column] : 0;
            Console.WriteLine($"CELL row {row} column {column}: status {s1}, title={Describe(Attr(cell, "AXDescription"))} rowRange={RangeOf(cell, "AXRowIndexRange")} columnRange={RangeOf(cell, "AXColumnIndexRange")} in {Time(sw)}");
        }

        // The walk: every row in ranges of 500, timing the first and the last range.
        var limit = walk > 0 ? Math.Min(walk, rowCount) : rowCount;
        var total = Stopwatch.StartNew();
        double firstChunk = 0, lastChunk = 0;
        var seen = 0;
        for (var index = 0; index < limit; index += 500)
        {
            sw.Restart();
            var chunk = Range(t, "AXRows", index, Math.Min(500, limit - index), out var status);
            if (status != 0)
            {
                Console.WriteLine($"  range at {index} failed with {status}");
                break;
            }

            seen += chunk.Count;
            lastChunk = sw.Elapsed.TotalMilliseconds;
            if (index == 0)
            {
                firstChunk = lastChunk;
            }
        }

        Console.WriteLine($"WALK {seen} of {rowCount} rows in {Time(total)}; first range {firstChunk:0.0} ms, last range {lastChunk:0.0} ms");
        return seen == limit ? 0 : 1;
    }
}
