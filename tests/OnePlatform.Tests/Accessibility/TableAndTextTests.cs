using OnePlatform.Accessibility;
using Kind = OnePlatform.Accessibility.AccessibilityNotificationKind;

namespace OnePlatform.Tests;

/// <summary>The index calls of the provider, the table model and the text units the desktop bridges are built on.</summary>
public class TableAndTextTests
{
    // Table 20: a header row 21 (column headers 211, 212, 213) and two data rows 22 (row header 221, cells 222, 223) and 23.
    private static TestTree Grid()
    {
        var t = TestTree.Standard();
        t.Update(1, n => n with { Children = [.. n.Children, 20] });
        t.Set(new AccessibleNode { Id = 20, ParentId = 1, Role = AccessibleRole.Table, Name = "Fruit", Children = [21, 22, 23] });
        t.Set(new AccessibleNode { Id = 21, ParentId = 20, Role = AccessibleRole.Row, Children = [211, 212, 213] });
        t.Set(new AccessibleNode { Id = 211, ParentId = 21, Role = AccessibleRole.ColumnHeader, Name = "Name" });
        t.Set(new AccessibleNode { Id = 212, ParentId = 21, Role = AccessibleRole.ColumnHeader, Name = "Colour" });
        t.Set(new AccessibleNode { Id = 213, ParentId = 21, Role = AccessibleRole.ColumnHeader, Name = "Size" });
        t.Set(new AccessibleNode { Id = 22, ParentId = 20, Role = AccessibleRole.Row, Children = [221, 222, 223] });
        t.Set(new AccessibleNode { Id = 221, ParentId = 22, Role = AccessibleRole.RowHeader, Name = "Apple" });
        t.Set(new AccessibleNode { Id = 222, ParentId = 22, Role = AccessibleRole.Cell, Name = "Red", ColumnSpan = 2 });
        t.Set(new AccessibleNode { Id = 23, ParentId = 20, Role = AccessibleRole.Row, Children = [231, 232, 233] });
        t.Set(new AccessibleNode { Id = 231, ParentId = 23, Role = AccessibleRole.RowHeader, Name = "Plum" });
        t.Set(new AccessibleNode { Id = 232, ParentId = 23, Role = AccessibleRole.Cell, Name = "Purple" });
        t.Set(new AccessibleNode { Id = 233, ParentId = 23, Role = AccessibleRole.Cell, Name = "Small" });
        return t;
    }

    [Fact]
    public void ProviderIndexCallsAnswerFromChildren()
    {
        IAccessibilityProvider p = Grid();
        Assert.Equal(3, p.GetChildCount(20));
        Assert.Equal(0, p.GetChildCount(211));
        Assert.Equal(0, p.GetChildCount(999));
        Assert.Equal(23, p.GetChildId(20, 2));
        Assert.Equal(0, p.GetChildId(20, 3));
        Assert.Equal(0, p.GetChildId(20, -1));
        Assert.Equal(1, p.GetIndexInParent(22));
        Assert.Equal(-1, p.GetIndexInParent(1));
        Assert.Equal(-1, p.GetIndexInParent(999));
    }

    [Fact]
    public void CellPlaceComesFromTheRowAndTheCellPosition()
    {
        var t = Grid();
        Assert.True(AccessibleTables.TryPlace(t, t.GetNode(233)!, out var place));
        Assert.Equal(new CellPlace(20, 23, 2, 2, 1, 1), place);
        Assert.True(AccessibleTables.TryPlace(t, t.GetNode(222)!, out place));
        Assert.Equal((2, 1), (place.ColumnSpan, place.Row));
        Assert.False(AccessibleTables.TryPlace(t, t.GetNode(2)!, out _));
    }

    [Fact]
    public void ExplicitIndexesOverrideThePositionInTheParent()
    {
        var t = Grid();
        t.Update(233, n => n with { ColumnIndex = 7, RowIndex = 40 });
        Assert.True(AccessibleTables.TryPlace(t, t.GetNode(233)!, out var place));
        Assert.Equal((40, 7), (place.Row, place.Column));
    }

    [Fact]
    public void TableCountsAreTheRowsAndTheFirstRowsCells()
    {
        var t = Grid();
        var table = t.GetNode(20)!;
        Assert.Equal(3, AccessibleTables.RowCount(t, table));
        Assert.Equal(3, AccessibleTables.ColumnCount(t, table));
        Assert.Equal(500, AccessibleTables.RowCount(t, table with { RowCount = 500 }));
        Assert.Equal(9, AccessibleTables.ColumnCount(t, table with { ColumnCount = 9 }));
    }

    [Fact]
    public void CellAtFindsTheCellThatCoversAColumn()
    {
        var t = Grid();
        var table = t.GetNode(20)!;
        Assert.Equal(212, AccessibleTables.CellAt(t, table, 0, 1));
        Assert.Equal(232, AccessibleTables.CellAt(t, table, 2, 1));
        // Row 1 has "Red" spanning columns 1 and 2, so the third cell of the row sits at column 3 and column 2 is "Red".
        Assert.Equal(222, AccessibleTables.CellAt(t, table, 1, 1));
        Assert.Equal(222, AccessibleTables.CellAt(t, table, 1, 2));
        Assert.Equal(0, AccessibleTables.CellAt(t, table, 3, 0));
        Assert.Equal(0, AccessibleTables.CellAt(t, table, 0, 9));
    }

    [Fact]
    public void HeadersAreTheFirstRowsAndTheRowsHeaderCells()
    {
        var t = Grid();
        var table = t.GetNode(20)!;
        Assert.Equal([211, 212, 213], AccessibleTables.ColumnHeaders(t, table));
        Assert.Equal([221, 231], AccessibleTables.RowHeaders(t, table, 10));
        Assert.Empty(AccessibleTables.RowHeadersOf(t, 21));
        Assert.True(AccessibleTables.TryPlace(t, t.GetNode(233)!, out var place));
        Assert.Equal(213, AccessibleTables.ColumnHeaderOf(t, place, t.GetNode(233)!));
        Assert.True(AccessibleTables.TryPlace(t, t.GetNode(212)!, out place));
        Assert.Equal(0, AccessibleTables.ColumnHeaderOf(t, place, t.GetNode(212)!));
    }

    [Fact]
    public void TablesAndCellsOfferGridAndTablePatterns()
    {
        var t = Grid();
        var table = UiaMap.Patterns(t.GetNode(20)!);
        Assert.Equal(UiaPatterns.Grid | UiaPatterns.Table, table & (UiaPatterns.Grid | UiaPatterns.Table));
        var cell = UiaMap.Patterns(t.GetNode(232)!);
        Assert.Equal(UiaPatterns.GridItem | UiaPatterns.TableItem, cell & (UiaPatterns.GridItem | UiaPatterns.TableItem));
        Assert.Equal(UiaPatterns.None, UiaMap.Patterns(t.GetNode(2)!) & (UiaPatterns.Grid | UiaPatterns.GridItem));
        Assert.Equal(10012, UiaMap.PatternId(UiaPatterns.Table));
        Assert.Equal(UiaPatterns.GridItem, UiaMap.PatternFromId(10007));
    }

    [Fact]
    public void EditableTextOffersTheTextPatternUnlessItIsAPassword()
    {
        var t = Grid();
        var field = t.GetNode(3)!;
        Assert.True((UiaMap.Patterns(field) & UiaPatterns.Text) != 0);
        Assert.Equal(UiaMap.TextPattern, UiaMap.PatternId(UiaPatterns.Text));
        Assert.True((UiaMap.Patterns(field with { States = AccessibleStates.Password }) & UiaPatterns.Text) == 0);
        Assert.True((UiaMap.Patterns(field with { Text = null }) & UiaPatterns.Text) == 0);
    }

    [Fact]
    public void ATextEditAndACaretMoveAreHeardAsTextEvents()
    {
        var t = Grid();
        var ops = UiaMap.Plan([new(Kind.ValueChanged, 3), new(Kind.SelectionChanged, 3)], t);
        Assert.Contains(ops, o => o.Kind == UiaOpKind.TextChanged && o.NodeId == 3);
        Assert.Contains(ops, o => o.Kind == UiaOpKind.TextSelection && o.NodeId == 3);
        Assert.Contains(ops, o => o.Kind == UiaOpKind.Property && o.PropertyId == UiaMap.ValueValueProperty);
    }

    [Theory]
    [InlineData("Ada Lovelace", 0, 2, 4)]
    [InlineData("Ada Lovelace", 4, 2, 12)]
    [InlineData("Ada Lovelace", 12, 2, 12)]
    [InlineData("one, two", 0, 2, 3)]
    [InlineData("one, two", 3, 2, 5)]
    [InlineData("a\nbc\nd", 0, 3, 2)]
    [InlineData("a\nbc\nd", 2, 4, 5)]
    [InlineData("a\nbc\nd", 5, 3, 6)]
    [InlineData("e\u0301x", 0, 0, 2)]
    [InlineData("\U0001F600x", 0, 0, 2)]
    [InlineData("abc", 0, 6, 3)]
    public void NextFindsTheFollowingBoundary(string text, int from, int unit, int expected) =>
        Assert.Equal(expected, TextUnits.Next(text, from, (TextUnit)unit));

    [Theory]
    [InlineData("Ada Lovelace", 12, 2, 4)]
    [InlineData("Ada Lovelace", 4, 2, 0)]
    [InlineData("a\nbc\nd", 6, 3, 5)]
    [InlineData("a\nbc\nd", 5, 3, 2)]
    [InlineData("a\nbc\nd", 2, 3, 0)]
    [InlineData("e\u0301x", 2, 0, 0)]
    [InlineData("\U0001F600x", 2, 0, 0)]
    public void PreviousFindsTheBoundaryBefore(string text, int from, int unit, int expected) =>
        Assert.Equal(expected, TextUnits.Previous(text, from, (TextUnit)unit));

    [Fact]
    public void EnclosingGivesTheUnitAroundAnIndex()
    {
        Assert.Equal((4, 12), TextUnits.Enclosing("Ada Lovelace", 6, TextUnit.Word));
        Assert.Equal((0, 4), TextUnits.Enclosing("Ada Lovelace", 3, TextUnit.Word));
        Assert.Equal((2, 5), TextUnits.Enclosing("a\nbc\nd", 3, TextUnit.Line));
        Assert.Equal((12, 12), TextUnits.Enclosing("Ada Lovelace", 12, TextUnit.Word));
    }

    [Fact]
    public void MoveShiftsARangeByUnitsAndStopsAtTheEnds()
    {
        const string text = "Ada Lovelace wrote";
        int start = 5, end = 5;
        Assert.Equal(1, TextUnits.Move(text, ref start, ref end, TextUnit.Word, 1));
        Assert.Equal((13, 18), (start, end));
        Assert.Equal(0, TextUnits.Move(text, ref start, ref end, TextUnit.Word, 1));
        Assert.Equal(-2, TextUnits.Move(text, ref start, ref end, TextUnit.Word, -2));
        Assert.Equal((0, 4), (start, end));
        Assert.Equal(0, TextUnits.Move(text, ref start, ref end, TextUnit.Word, -1));
    }

    [Fact]
    public void MovingAnEndpointPastTheOtherCollapsesTheRange()
    {
        const string text = "Ada Lovelace wrote";
        int start = 4, end = 12;
        Assert.Equal(1, TextUnits.MoveEndpoint(text, ref start, ref end, true, TextUnit.Word, 1));
        Assert.Equal((4, 13), (start, end));
        Assert.Equal(-2, TextUnits.MoveEndpoint(text, ref start, ref end, true, TextUnit.Word, -3));
        Assert.Equal((0, 0), (start, end));
        start = 4;
        end = 12;
        Assert.Equal(2, TextUnits.MoveEndpoint(text, ref start, ref end, false, TextUnit.Word, 2));
        Assert.Equal((18, 18), (start, end));
    }

    [Fact]
    public void ADefaultIndexCallBeatsMaterialisingChildrenOnlyWhenOverridden()
    {
        // A provider that answers the index calls itself is asked them instead of building nodes: the bridges never read Children for navigation.
        var p = new IndexedProvider(1000);
        IAccessibilityProvider i = p;
        Assert.Equal(1000, i.GetChildCount(1));
        Assert.Equal(501, i.GetChildId(1, 500));
        Assert.Equal(500, i.GetIndexInParent(501));
        Assert.Equal(0, p.NodeCalls);
    }

    [Fact]
    public void ATableOfAHundredThousandRowsIsReadByIndexWithFewNodes()
    {
        var table = new BigTableProvider(100_000, 0, null);
        var node = table.GetNode(BigTableProvider.Table)!;
        Assert.Equal(100_001, AccessibleTables.RowCount(table, node));
        Assert.Equal(4, AccessibleTables.ColumnCount(table, node));
        var before = table.NodeCalls;
        var cell = AccessibleTables.CellAt(table, node, 99_999, 2);
        Assert.Equal(BigTableProvider.RowId(99_999) + 3, cell);
        Assert.True(AccessibleTables.TryPlace(table, table.GetNode(cell)!, out var place));
        Assert.Equal((99_999, 2), (place.Row, place.Column));
        Assert.Equal(1, table.GetIndexInParent(BigTableProvider.RowId(54_321)) - 54_320);
        Assert.InRange(table.NodeCalls - before, 1, 20);
        Assert.Equal(100_001, node.Children.Count);
    }

    private sealed class IndexedProvider(int children) : IAccessibilityProvider
    {
        public int NodeCalls { get; private set; }

        public int RootId => 1;

        public int FocusedId => 0;

        public AccessibleNode? GetNode(int id)
        {
            NodeCalls++;
            return null;
        }

        public int HitTest(float x, float y) => 0;

        public bool Perform(int id, AccessibleAction action, in AccessibleActionArgs args) => false;

        public int GetChildCount(int id) => id == 1 ? children : 0;

        public int GetChildId(int id, int index) => id == 1 && (uint)index < (uint)children ? index + 1 : 0;

        public int GetIndexInParent(int id) => id > 1 && id <= children ? id - 1 : -1;
    }
}
