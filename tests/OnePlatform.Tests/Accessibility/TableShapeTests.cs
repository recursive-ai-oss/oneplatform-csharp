using OnePlatform.Accessibility;

namespace OnePlatform.Tests;

/// <summary>Tables shaped like real pages: a caption first, header, body and footer row groups, nested groups, spans and rows that are not all there.</summary>
public class TableShapeTests
{
    private static AccessibleNode Node(int id, int parent, AccessibleRole role, string? name = null, int[]? children = null) =>
        new() { Id = id, ParentId = parent, Role = role, Name = name, Children = children ?? [] };

    // Table 20: caption 30, thead 40 (row 41: A B C), tbody 50 (rows 51, 52; 52 holds a cell spanning two columns), nested group 60 inside it (row 61), tfoot 70 (row 71),
    // and a trailing note 80.
    private static TestTree Page()
    {
        var t = TestTree.Standard();
        t.Update(1, n => n with { Children = [.. n.Children, 20] });
        t.Set(Node(20, 1, AccessibleRole.Table, "T", [30, 40, 50, 70, 80]));
        t.Set(Node(30, 20, AccessibleRole.Generic, "Caption"));
        t.Set(Node(40, 20, AccessibleRole.RowGroup, null, [41]));
        t.Set(Node(41, 40, AccessibleRole.Row, null, [411, 412, 413]));
        for (var c = 0; c < 3; c++)
        {
            t.Set(Node(411 + c, 41, AccessibleRole.ColumnHeader, "ABC"[c].ToString()));
        }

        t.Set(Node(50, 20, AccessibleRole.RowGroup, null, [51, 52, 60]));
        t.Set(Node(51, 50, AccessibleRole.Row, null, [511, 512, 513]));
        for (var c = 0; c < 3; c++)
        {
            t.Set(Node(511 + c, 51, AccessibleRole.Cell, "r1c" + c));
        }

        t.Set(Node(52, 50, AccessibleRole.Row, null, [521, 522]));
        t.Set(Node(521, 52, AccessibleRole.Cell, "wide") with { ColumnSpan = 2 });
        t.Set(Node(522, 52, AccessibleRole.Cell, "r2c2"));
        t.Set(Node(60, 50, AccessibleRole.RowGroup, null, [61]));
        t.Set(Node(61, 60, AccessibleRole.Row, null, [611, 612, 613]));
        for (var c = 0; c < 3; c++)
        {
            t.Set(Node(611 + c, 61, AccessibleRole.Cell, "r3c" + c));
        }

        t.Set(Node(70, 20, AccessibleRole.RowGroup, null, [71]));
        t.Set(Node(71, 70, AccessibleRole.Row, null, [711, 712, 713]));
        for (var c = 0; c < 3; c++)
        {
            t.Set(Node(711 + c, 71, AccessibleRole.Cell, "f" + c));
        }

        t.Set(Node(80, 20, AccessibleRole.Generic, "Note"));
        return t;
    }

    [Fact]
    public void RowsAreFoundThroughGroupsPastACaptionAndANote()
    {
        var t = Page();
        var table = t.GetNode(20)!;
        Assert.Equal(5, AccessibleTables.RowCount(t, table));
        Assert.Equal(3, AccessibleTables.ColumnCount(t, table));
        Assert.Equal([41, 51, 52, 61, 71], Enumerable.Range(0, 5).Select(i => AccessibleTables.RowAtOrdinal(t, table, i)));
        Assert.Equal(0, AccessibleTables.RowAtOrdinal(t, table, 5));
        Assert.Equal(512, AccessibleTables.CellAt(t, table, 1, 1));
        Assert.Equal(612, AccessibleTables.CellAt(t, table, 3, 1));
        Assert.Equal(713, AccessibleTables.CellAt(t, table, 4, 2));
        Assert.Equal(0, AccessibleTables.CellAt(t, table, 5, 0));
        Assert.Equal([411, 412, 413], AccessibleTables.ColumnHeaders(t, table));
    }

    [Fact]
    public void ASpanningCellCoversItsColumnsAndTheNextCellFollowsIt()
    {
        var t = Page();
        var table = t.GetNode(20)!;
        Assert.Equal(521, AccessibleTables.CellAt(t, table, 2, 0));
        Assert.Equal(521, AccessibleTables.CellAt(t, table, 2, 1));
        Assert.Equal(522, AccessibleTables.CellAt(t, table, 2, 2));
        Assert.True(AccessibleTables.TryPlace(t, t.GetNode(522)!, out var place));
        Assert.Equal((2, 2), (place.Row, place.Column));
    }

    [Fact]
    public void ACellPlaceCountsRowsAcrossGroups()
    {
        var t = Page();
        Assert.True(AccessibleTables.TryPlace(t, t.GetNode(612)!, out var place));
        Assert.Equal(new CellPlace(20, 61, 3, 1, 1, 1), place);
        Assert.True(AccessibleTables.TryPlace(t, t.GetNode(711)!, out place));
        Assert.Equal((4, 0), (place.Row, place.Column));
        Assert.True(AccessibleTables.TryPlace(t, t.GetNode(412)!, out place));
        Assert.Equal((0, 1), (place.Row, place.Column));
        Assert.Equal(0, AccessibleTables.ColumnHeaderOf(t, place, t.GetNode(412)!));
        Assert.True(AccessibleTables.TryPlace(t, t.GetNode(613)!, out place));
        Assert.Equal(413, AccessibleTables.ColumnHeaderOf(t, place, t.GetNode(613)!));
    }

    [Fact]
    public void RowIndexesPickTheRowEvenWhenRowsAreMissing()
    {
        var t = Page();
        // A window of a long table: rows 10, 11 and 40 are there, the table says it has 100.
        t.Update(41, n => n with { RowIndex = 10 });
        t.Update(51, n => n with { RowIndex = 11 });
        t.Update(52, n => n with { RowIndex = 40 });
        t.Update(61, n => n with { RowIndex = 41 });
        t.Update(71, n => n with { RowIndex = 99 });
        var table = t.GetNode(20)!;
        Assert.Equal(100, AccessibleTables.RowCount(t, table));
        Assert.Equal(522, AccessibleTables.CellAt(t, table, 40, 2));
        Assert.Equal(612, AccessibleTables.CellAt(t, table, 41, 1));
        Assert.Equal(711, AccessibleTables.CellAt(t, table, 99, 0));
        Assert.Equal(0, AccessibleTables.CellAt(t, table, 12, 0));
        Assert.Equal(0, AccessibleTables.CellAt(t, table, 0, 0));
        Assert.True(AccessibleTables.TryPlace(t, t.GetNode(512)!, out var place));
        Assert.Equal(11, place.Row);
        Assert.Equal(5, AccessibleTables.RowRunsTotal(t, table));
    }

    [Fact]
    public void ABigBodyBetweenACaptionAndAFooterNoteIsStillReadByIndex()
    {
        var table = new BigTableProvider(100_000, 0, null);
        // The table's own children are all rows here; the point is that a non-row at either end does not shift the rows.
        var wrapped = new CaptionedProvider(table);
        var node = wrapped.GetNode(BigTableProvider.Table)!;
        Assert.Equal(100_001, AccessibleTables.RowCount(wrapped, node));
        Assert.Equal(BigTableProvider.RowId(77_777) + 2, AccessibleTables.CellAt(wrapped, node, 77_777, 1));
        Assert.Equal(BigTableProvider.RowId(0) + 1, AccessibleTables.CellAt(wrapped, node, 0, 0));
        Assert.True(wrapped.Nodes < 60, $"{wrapped.Nodes} nodes");
    }

    [Fact]
    public void AShapedBigTableWithGroupsGivesTheSameCellsAsTheFlatOne()
    {
        var table = new BigTableProvider(100_000, 0, null, shaped: true);
        var node = table.GetNode(BigTableProvider.Table)!;
        Assert.Equal(3, table.GetChildCount(BigTableProvider.Table));
        Assert.Equal(100_001, AccessibleTables.RowCount(table, node));
        Assert.Equal(4, AccessibleTables.ColumnCount(table, node));
        var before = table.NodeCalls;
        var cell = AccessibleTables.CellAt(table, node, 99_999, 2);
        Assert.Equal(BigTableProvider.RowId(99_999) + 3, cell);
        Assert.Equal(BigTableProvider.RowId(0) + 1, AccessibleTables.CellAt(table, node, 0, 0));
        Assert.True(AccessibleTables.TryPlace(table, table.GetNode(cell)!, out var place));
        Assert.Equal((99_999, 2), (place.Row, place.Column));
        Assert.InRange(table.NodeCalls - before, 1, 80);
        Assert.Equal(4, AccessibleTables.ColumnHeaders(table, node).Count);
    }

    // Table 20, three columns, rows in two groups. Row 0 (51): "a", "tall" (rowspan 3, column 1), "z". Row 1 (52, first row of the body group 50):
    // "p" (rowspan 2), then the cells after the tall one: "q". Row 2 (61, in the group 60): "r". Row 3 (71, in the footer group 70): "s", "t", "u".
    // The tall cell crosses from the first group into the next and the one after, as ARIA's rowspan allows; the cells of rows 1 and 2 hold no column
    // index, so they have to be placed around what the rows above still cover.
    private static TestTree Spans()
    {
        var t = TestTree.Standard();
        t.Update(1, n => n with { Children = [.. n.Children, 20] });
        t.Set(Node(20, 1, AccessibleRole.Table, "S", [40, 50, 60, 70]));
        t.Set(Node(40, 20, AccessibleRole.RowGroup, null, [51]));
        t.Set(Node(51, 40, AccessibleRole.Row, null, [511, 512, 513]));
        t.Set(Node(511, 51, AccessibleRole.Cell, "a"));
        t.Set(Node(512, 51, AccessibleRole.Cell, "tall") with { RowSpan = 3 });
        t.Set(Node(513, 51, AccessibleRole.Cell, "z"));
        t.Set(Node(50, 20, AccessibleRole.RowGroup, null, [52]));
        t.Set(Node(52, 50, AccessibleRole.Row, null, [521, 522]));
        t.Set(Node(521, 52, AccessibleRole.Cell, "p") with { RowSpan = 2 });
        t.Set(Node(522, 52, AccessibleRole.Cell, "q"));
        t.Set(Node(60, 20, AccessibleRole.RowGroup, null, [61]));
        t.Set(Node(61, 60, AccessibleRole.Row, null, [611]));
        t.Set(Node(611, 61, AccessibleRole.Cell, "r"));
        t.Set(Node(70, 20, AccessibleRole.RowGroup, null, [71]));
        t.Set(Node(71, 70, AccessibleRole.Row, null, [711, 712, 713]));
        for (var c = 0; c < 3; c++)
        {
            t.Set(Node(711 + c, 71, AccessibleRole.Cell, "stu"[c].ToString()));
        }

        return t;
    }

    [Fact]
    public void ACellWithARowSpanAnswersForEveryRowItCoversAcrossGroups()
    {
        var t = Spans();
        var table = t.GetNode(20)!;
        Assert.Equal(4, AccessibleTables.RowCount(t, table));
        Assert.Equal(3, AccessibleTables.ColumnCount(t, table));
        // Row 0, the top: its own cells.
        Assert.Equal([511, 512, 513], Enumerable.Range(0, 3).Select(c => AccessibleTables.CellAt(t, table, 0, c)));
        // Row 1, in the middle: "p" holds column 0 for two rows, the tall cell column 1, and "q" is pushed to column 2.
        Assert.Equal([521, 512, 522], Enumerable.Range(0, 3).Select(c => AccessibleTables.CellAt(t, table, 1, c)));
        // Row 2, in another group: "p" and the tall cell still cover, "r" lands after them.
        Assert.Equal([521, 512, 611], Enumerable.Range(0, 3).Select(c => AccessibleTables.CellAt(t, table, 2, c)));
        // Row 3, the last: nothing reaches it any more.
        Assert.Equal([711, 712, 713], Enumerable.Range(0, 3).Select(c => AccessibleTables.CellAt(t, table, 3, c)));
        Assert.Equal(0, AccessibleTables.CellAt(t, table, 4, 0));
        Assert.Equal(0, AccessibleTables.CellAt(t, table, 2, 3));
    }

    [Fact]
    public void TheCellsAreFoundByRowOrdinalAsTheMacOsColumnsAskForThem()
    {
        var t = Spans();
        var table = t.GetNode(20)!;
        Assert.Equal([511, 521, 521, 711], Enumerable.Range(0, 4).Select(r => AccessibleTables.CellAtOrdinal(t, table, r, 0)));
        Assert.Equal([512, 512, 512, 712], Enumerable.Range(0, 4).Select(r => AccessibleTables.CellAtOrdinal(t, table, r, 1)));
        Assert.Equal([513, 522, 611, 713], Enumerable.Range(0, 4).Select(r => AccessibleTables.CellAtOrdinal(t, table, r, 2)));
    }

    [Fact]
    public void ACellAfterASpanIsPlacedPastItWithTheSpansItCarries()
    {
        var t = Spans();
        Assert.True(AccessibleTables.TryPlace(t, t.GetNode(512)!, out var place));
        Assert.Equal((0, 1, 3, 1), (place.Row, place.Column, place.RowSpan, place.ColumnSpan));
        Assert.True(AccessibleTables.TryPlace(t, t.GetNode(522)!, out place));
        Assert.Equal((1, 2), (place.Row, place.Column));
        Assert.True(AccessibleTables.TryPlace(t, t.GetNode(521)!, out place));
        Assert.Equal((1, 0, 2), (place.Row, place.Column, place.RowSpan));
        Assert.True(AccessibleTables.TryPlace(t, t.GetNode(611)!, out place));
        Assert.Equal((2, 2), (place.Row, place.Column));
    }

    [Fact]
    public void ASpanInABigTableCostsAFewLookups()
    {
        var table = new BigTableProvider(100_000, 0, null, shaped: true);
        var node = table.GetNode(BigTableProvider.Table)!;
        var before = table.NodeCalls;
        Assert.Equal(BigTableProvider.RowId(90_000) + 2, AccessibleTables.CellAt(table, node, 90_000, 1));
        Assert.InRange(table.NodeCalls - before, 1, 40);
    }

    // The big table with a caption as its first child and a note as its last: child n is row n - 1.
    private sealed class CaptionedProvider(BigTableProvider inner) : IAccessibilityProvider
    {
        private const int Caption = 5, Note = 6;

        public int Nodes { get; private set; }

        public int RootId => inner.RootId;

        public int FocusedId => 0;

        public AccessibleNode? GetNode(int id)
        {
            Nodes++;
            return id switch
            {
                Caption or Note => new AccessibleNode { Id = id, ParentId = BigTableProvider.Table, Role = AccessibleRole.Generic },
                _ => inner.GetNode(id),
            };
        }

        public int GetChildCount(int id) => id == BigTableProvider.Table ? inner.GetChildCount(id) + 2 : inner.GetChildCount(id);

        public int GetChildId(int id, int index)
        {
            if (id != BigTableProvider.Table)
            {
                return inner.GetChildId(id, index);
            }

            var rows = inner.GetChildCount(id);
            return index == 0 ? Caption : index == rows + 1 ? Note : index > 0 && index <= rows ? inner.GetChildId(id, index - 1) : 0;
        }

        public int GetIndexInParent(int id) => id is Caption ? 0 : id is Note ? inner.GetChildCount(BigTableProvider.Table) + 1 : inner.GetNode(id) is { ParentId: BigTableProvider.Table } ? inner.GetIndexInParent(id) + 1 : inner.GetIndexInParent(id);

        public int HitTest(float x, float y) => inner.HitTest(x, y);

        public bool Perform(int id, AccessibleAction action, in AccessibleActionArgs args) => false;
    }
}
