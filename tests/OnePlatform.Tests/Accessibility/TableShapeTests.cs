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

    // Table 20, three columns, three row groups, cells without column indexes (so they are placed around what the rows above hold):
    //   thead 40, row 51 (ordinal 0): a, tall (rowspan 3, but the group has one row), z
    //   tbody 50, row 52 (1): p (rowspan 2), q (rowspan 0: to the end of the group), s
    //             row 53 (2): t              row 54 (3): u, v
    //   tfoot 70, row 71 (4): x, y, w
    private static TestTree Spans()
    {
        var t = TestTree.Standard();
        t.Update(1, n => n with { Children = [.. n.Children, 20] });
        t.Set(Node(20, 1, AccessibleRole.Table, "S", [40, 50, 70]));
        t.Set(Node(40, 20, AccessibleRole.RowGroup, null, [51]));
        t.Set(Node(51, 40, AccessibleRole.Row, null, [511, 512, 513]));
        t.Set(Node(511, 51, AccessibleRole.Cell, "a"));
        t.Set(Node(512, 51, AccessibleRole.Cell, "tall") with { RowSpan = 3 });
        t.Set(Node(513, 51, AccessibleRole.Cell, "z"));
        t.Set(Node(50, 20, AccessibleRole.RowGroup, null, [52, 53, 54]));
        t.Set(Node(52, 50, AccessibleRole.Row, null, [521, 522, 523]));
        t.Set(Node(521, 52, AccessibleRole.Cell, "p") with { RowSpan = 2 });
        t.Set(Node(522, 52, AccessibleRole.Cell, "q") with { RowSpan = 0 });
        t.Set(Node(523, 52, AccessibleRole.Cell, "s"));
        t.Set(Node(53, 50, AccessibleRole.Row, null, [531]));
        t.Set(Node(531, 53, AccessibleRole.Cell, "t"));
        t.Set(Node(54, 50, AccessibleRole.Row, null, [541, 542]));
        t.Set(Node(541, 54, AccessibleRole.Cell, "u"));
        t.Set(Node(542, 54, AccessibleRole.Cell, "v"));
        t.Set(Node(70, 20, AccessibleRole.RowGroup, null, [71]));
        t.Set(Node(71, 70, AccessibleRole.Row, null, [711, 712, 713]));
        for (var c = 0; c < 3; c++)
        {
            t.Set(Node(711 + c, 71, AccessibleRole.Cell, "xyw"[c].ToString()));
        }

        return t;
    }

    private static int[] Row(TestTree t, int ordinal) => [.. Enumerable.Range(0, 3).Select(c => AccessibleTables.CellAtOrdinal(t, t.GetNode(20)!, ordinal, c))];

    [Fact]
    public void ASpanIsCutAtTheEndOfItsRowGroupAndRowSpanZeroReachesTheEnd()
    {
        var t = Spans();
        var table = t.GetNode(20)!;
        Assert.Equal(5, AccessibleTables.RowCount(t, table));
        Assert.Equal([511, 512, 513], Row(t, 0));
        // The tall cell asked for three rows but its group has one, so it does not reach the body.
        Assert.Equal([521, 522, 523], Row(t, 1));
        // p holds column 0 for two rows, q (rowspan 0) column 1 to the end of the body; t is pushed to column 2.
        Assert.Equal([521, 522, 531], Row(t, 2));
        Assert.Equal([541, 522, 542], Row(t, 3));
        // q stops at the body's end: the footer's own cells.
        Assert.Equal([711, 712, 713], Row(t, 4));
        Assert.Equal(Row(t, 3), Enumerable.Range(0, 3).Select(c => AccessibleTables.CellAt(t, table, 3, c)));
        Assert.Equal(0, AccessibleTables.CellAt(t, table, 5, 0));
    }

    [Fact]
    public void AClippedSpanIsReportedWithTheRowsItCoversAndTheCellsBesideItAreWhereTheyFall()
    {
        var t = Spans();
        Assert.True(AccessibleTables.TryPlace(t, t.GetNode(512)!, out var place));
        Assert.Equal((0, 1, 1), (place.Row, place.Column, place.RowSpan));
        Assert.True(AccessibleTables.TryPlace(t, t.GetNode(521)!, out place));
        Assert.Equal((1, 0, 2), (place.Row, place.Column, place.RowSpan));
        Assert.True(AccessibleTables.TryPlace(t, t.GetNode(522)!, out place));
        Assert.Equal((1, 1, 3), (place.Row, place.Column, place.RowSpan));
        Assert.True(AccessibleTables.TryPlace(t, t.GetNode(531)!, out place));
        Assert.Equal((2, 2), (place.Row, place.Column));
        Assert.True(AccessibleTables.TryPlace(t, t.GetNode(541)!, out place));
        Assert.Equal((3, 0), (place.Row, place.Column));
        Assert.True(AccessibleTables.TryPlace(t, t.GetNode(542)!, out place));
        Assert.Equal((3, 2), (place.Row, place.Column));
    }

    // A header row, then a column-0 cell spanning 1000 rows (rows 1 to 1000), whose rows hold two cells each, then rows of three.
    private static TestTree LongSpan(out AccessibleNode table)
    {
        const int Rows = 1500;
        var t = TestTree.Standard();
        t.Update(1, n => n with { Children = [.. n.Children, 20] });
        var ids = new int[Rows];
        for (var r = 0; r < Rows; r++)
        {
            var row = 1000 + (r * 10);
            ids[r] = row;
            var cells = r is >= 2 and <= 1000 ? 2 : 3;
            t.Set(Node(row, 20, AccessibleRole.Row, null, [.. Enumerable.Range(row + 1, cells)]));
            for (var c = 0; c < cells; c++)
            {
                var cell = Node(row + 1 + c, row, AccessibleRole.Cell, $"r{r}c{c}");
                t.Set(r == 1 && c == 0 ? cell with { RowSpan = 1000 } : cell);
            }
        }

        t.Set(Node(20, 1, AccessibleRole.Table, "L", ids));
        table = t.GetNode(20)!;
        return t;
    }

    [Fact]
    public void ASpanOfAThousandRowsIsSeenFromAnyRowItCovers()
    {
        var t = LongSpan(out var table);
        var spanning = 1000 + 10 + 1;
        Assert.Equal(spanning, AccessibleTables.CellAt(t, table, 1, 0));
        Assert.Equal(spanning, AccessibleTables.CellAt(t, table, 500, 0));
        Assert.Equal(spanning, AccessibleTables.CellAt(t, table, 1000, 0));
        Assert.Equal(1000 + (500 * 10) + 1, AccessibleTables.CellAt(t, table, 500, 1));
        Assert.Equal(1000 + (500 * 10) + 2, AccessibleTables.CellAt(t, table, 500, 2));
        // One past the span, the row's own first cell is back in column 0.
        Assert.Equal(1000 + (1001 * 10) + 1, AccessibleTables.CellAt(t, table, 1001, 0));
        Assert.True(AccessibleTables.TryPlace(t, t.GetNode(1000 + (999 * 10) + 1)!, out var place));
        Assert.Equal((999, 1), (place.Row, place.Column));
        Assert.True(AccessibleTables.TryPlace(t, t.GetNode(spanning)!, out place));
        Assert.Equal((1, 0, 1000), (place.Row, place.Column, place.RowSpan));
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

    public enum Shape { CaptionTheadDirect, TheadTbodyTfoot, DirectTfoot }

    [Theory]
    [InlineData(Shape.CaptionTheadDirect, 100)]
    [InlineData(Shape.CaptionTheadDirect, 1000)]
    [InlineData(Shape.CaptionTheadDirect, 100_000)]
    [InlineData(Shape.TheadTbodyTfoot, 100)]
    [InlineData(Shape.TheadTbodyTfoot, 1000)]
    [InlineData(Shape.TheadTbodyTfoot, 100_000)]
    [InlineData(Shape.DirectTfoot, 100)]
    [InlineData(Shape.DirectTfoot, 1000)]
    [InlineData(Shape.DirectTfoot, 100_000)]
    public void LeadingAndTrailingRowGroupsAreCountedAndFoundAtAnySize(Shape shape, int body)
    {
        var p = new ShapedTable(shape, body);
        var table = p.GetNode(ShapedTable.Table)!;
        var hasHeader = shape != Shape.DirectTfoot;
        // thead (header row) + body + tfoot row, or body + tfoot row.
        var total = (hasHeader ? 1 : 0) + body + (shape == Shape.CaptionTheadDirect ? 0 : 1);
        Assert.Equal(total, AccessibleTables.RowCount(p, table));
        Assert.Equal(total, AccessibleTables.RowRunsTotal(p, table));
        Assert.Equal(2, AccessibleTables.ColumnCount(p, table));
        var headers = AccessibleTables.ColumnHeaders(p, table);
        Assert.Equal(hasHeader ? [ShapedTable.CellId(ShapedTable.HeaderRow, 0), ShapedTable.CellId(ShapedTable.HeaderRow, 1)] : [], headers);
        var first = hasHeader ? ShapedTable.HeaderRow : ShapedTable.BodyRow(0);
        Assert.Equal(first, AccessibleTables.RowAtOrdinal(p, table, 0));
        var offset = hasHeader ? 1 : 0;
        Assert.Equal(ShapedTable.BodyRow(body - 1), AccessibleTables.RowAtOrdinal(p, table, offset + body - 1));
        Assert.Equal(ShapedTable.BodyRow(body / 2), AccessibleTables.RowAtOrdinal(p, table, offset + body / 2));
        if (shape != Shape.CaptionTheadDirect)
        {
            Assert.Equal(ShapedTable.FootRow, AccessibleTables.RowAtOrdinal(p, table, total - 1));
        }

        Assert.Equal(0, AccessibleTables.RowAtOrdinal(p, table, total));
        Assert.Equal(ShapedTable.CellId(ShapedTable.BodyRow(body / 2), 1), AccessibleTables.CellAt(p, table, offset + body / 2, 1));
        Assert.Equal(offset + body / 2, AccessibleTables.OrdinalOf(p, table, p.GetNode(ShapedTable.BodyRow(body / 2))!));
        if (hasHeader)
        {
            Assert.Equal(ShapedTable.CellId(ShapedTable.HeaderRow, 1), AccessibleTables.CellAt(p, table, 0, 1));
            Assert.True(AccessibleTables.TryPlace(p, p.GetNode(ShapedTable.CellId(ShapedTable.BodyRow(body - 1), 1))!, out var place));
            Assert.Equal((offset + body - 1, 1), (place.Row, place.Column));
            Assert.Equal(ShapedTable.CellId(ShapedTable.HeaderRow, 1), AccessibleTables.ColumnHeaderOf(p, place, p.GetNode(ShapedTable.CellId(ShapedTable.BodyRow(body - 1), 1))!));
        }

        // What macOS lists as AXRows is the same count as AXRowCount.
        Assert.Equal(AccessibleTables.RowCount(p, table), AccessibleTables.RowRunsTotal(p, table));
        if (body >= 1000)
        {
            Assert.True(p.Calls < 400, $"{p.Calls} provider calls");
        }
    }

    // A table of three shapes, built on demand. Row ids: header 4, footer 6, body 100 + n; a row's cells are two, with ids 1_000_000 + row * 10 + column.
    private sealed class ShapedTable(Shape shape, int body) : IAccessibilityProvider
    {
        public const int Table = 20, Caption = 21, Thead = 22, Tfoot = 23, Tbody = 24, HeaderRow = 4, FootRow = 6;

        public int Calls { get; private set; }

        public static int BodyRow(int n) => 100 + n;

        public static int CellId(int row, int column) => 1_000_000 + (row * 10) + column;

        public int RootId => 1;

        public int FocusedId => 0;

        // The table's children in order.
        private int[] Kinds => shape switch
        {
            Shape.CaptionTheadDirect => [Caption, Thead, -1],
            Shape.TheadTbodyTfoot => [Thead, Tbody, Tfoot],
            _ => [-1, Tfoot],
        };

        private int TableCount => shape switch
        {
            Shape.CaptionTheadDirect => 2 + body,
            Shape.TheadTbodyTfoot => 3,
            _ => body + 1,
        };

        public AccessibleNode? GetNode(int id)
        {
            Calls++;
            if (id == 1)
            {
                return new AccessibleNode { Id = 1, Role = AccessibleRole.Document, Children = [Table] };
            }

            if (id == Table)
            {
                return new AccessibleNode { Id = id, ParentId = 1, Role = AccessibleRole.Table };
            }

            if (id >= 1_000_000)
            {
                var row = (id - 1_000_000) / 10;
                return new AccessibleNode { Id = id, ParentId = row, Role = row == HeaderRow ? AccessibleRole.ColumnHeader : AccessibleRole.Cell, Name = "c" };
            }

            return id switch
            {
                Caption => new AccessibleNode { Id = id, ParentId = Table, Role = AccessibleRole.Generic },
                Thead or Tfoot or Tbody => new AccessibleNode { Id = id, ParentId = Table, Role = AccessibleRole.RowGroup },
                HeaderRow => new AccessibleNode { Id = id, ParentId = Thead, Role = AccessibleRole.Row },
                FootRow => new AccessibleNode { Id = id, ParentId = Tfoot, Role = AccessibleRole.Row },
                >= 100 => new AccessibleNode { Id = id, ParentId = shape == Shape.TheadTbodyTfoot ? Tbody : Table, Role = AccessibleRole.Row },
                _ => null,
            };
        }

        public int GetChildCount(int id) => id switch
        {
            1 => 1,
            Table => TableCount,
            Thead or Tfoot => 1,
            Tbody => body,
            _ when id >= 1_000_000 => 0,
            _ => 2,
        };

        public int GetChildId(int id, int index)
        {
            if ((uint)index >= (uint)GetChildCount(id))
            {
                return 0;
            }

            if (id == 1)
            {
                return Table;
            }

            if (id == Table)
            {
                return shape switch
                {
                    Shape.CaptionTheadDirect => index == 0 ? Caption : index == 1 ? Thead : BodyRow(index - 2),
                    Shape.TheadTbodyTfoot => Kinds[index],
                    _ => index < body ? BodyRow(index) : Tfoot,
                };
            }

            return id switch
            {
                Thead => HeaderRow,
                Tfoot => FootRow,
                Tbody => BodyRow(index),
                _ => CellId(id, index),
            };
        }

        public int GetIndexInParent(int id)
        {
            if (id == 1 || id == Table)
            {
                return 0;
            }

            if (id >= 1_000_000)
            {
                return (id - 1_000_000) % 10;
            }

            return id switch
            {
                Caption => 0,
                Thead => shape == Shape.CaptionTheadDirect ? 1 : 0,
                Tbody => 1,
                Tfoot => shape == Shape.TheadTbodyTfoot ? 2 : body,
                HeaderRow or FootRow => 0,
                _ => shape == Shape.CaptionTheadDirect ? id - 100 + 2 : id - 100,
            };
        }

        public int HitTest(float x, float y) => 0;

        public bool Perform(int id, AccessibleAction action, in AccessibleActionArgs args) => false;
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
