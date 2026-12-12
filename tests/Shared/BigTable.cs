using OnePlatform.Accessibility;

namespace OnePlatform.Tests;

/// <summary>
/// A page with a text field and a table of any number of rows, answering the provider's index calls arithmetically, so a client can be timed against
/// a hundred thousand rows without the page costing anything to build. Ids: 1 the document, 3 the field, 20 the table, row <c>r</c> (0 is the header
/// row) is <c>100 + 8r</c> and its cells are the four ids after it. Rows are 24 pixels apart from y = 140, so most of a big table is off screen.
/// </summary>
/// <remarks>
/// With <c>shaped</c> the table is built the way a page is: a caption first, then a header row group (11) holding the header row and a body row
/// group (12) holding the others, so rows are not the table's children and row <c>n</c> is not child <c>n</c>.
/// </remarks>
internal sealed class BigTableProvider(int rows, int buildMilliseconds, WindowAccessibility? access, bool shaped = false) : IAccessibilityProvider
{
    internal const int Document = 1, Field = 3, Table = 20, Columns = 4, Stride = 8, RowHeight = 24, Top = 140, Caption = 10, Head = 11, Body = 12;

    private static readonly string[] Headers = ["Item", "Qty", "Price", "Status"];
    private bool _built;
    private string _text = "Ada Lovelace wrote the first program.\nShe saw more in the engine than numbers.";
    private int _start = 4, _end = 7;

    public int RootId => Document;

    public int FocusedId => 0;

    /// <summary>How many nodes were described (the bridges should ask for few).</summary>
    public int NodeCalls { get; private set; }

    public static int RowId(int row) => 100 + (row * Stride);

    private int RowCount => rows + 1;

    public AccessibleNode? GetNode(int id)
    {
        NodeCalls++;
        if (!_built && buildMilliseconds > 0)
        {
            // What an app does the first time something asks: it works out its whole picture.
            _built = true;
            Thread.Sleep(buildMilliseconds);
        }

        _built = true;
        if (id == Document)
        {
            return new AccessibleNode { Id = Document, Role = AccessibleRole.Document, Name = "Big table", Bounds = new(0, 0, 480, 360), Children = [Field, Table] };
        }

        if (id == Field)
        {
            return new AccessibleNode
            {
                Id = Field, ParentId = Document, Role = AccessibleRole.TextArea, Name = "Notes", Bounds = new(20, 20, 440, 100), Text = _text,
                SelectionStart = _start, SelectionEnd = _end, States = AccessibleStates.Focusable | AccessibleStates.Multiline,
                Actions = AccessibleActions.Focus | AccessibleActions.SetValue | AccessibleActions.SetSelection,
            };
        }

        if (id == Table)
        {
            return new AccessibleNode { Id = Table, ParentId = Document, Role = AccessibleRole.Table, Name = "Orders", Bounds = new(20, Top, 440, RowCount * RowHeight), Children = new Ids(this, Table) };
        }

        if (shaped && id is Caption or Head or Body)
        {
            return new AccessibleNode
            {
                Id = id, ParentId = Table, Name = id == Caption ? "Orders placed" : null, Children = new Ids(this, id),
                Role = id == Caption ? AccessibleRole.Generic : AccessibleRole.RowGroup,
                Bounds = id == Caption ? new(20, Top - 20, 440, 20) : new(20, id == Head ? Top : Top + RowHeight, 440, id == Head ? RowHeight : rows * RowHeight),
            };
        }

        if (id < 100 || (id - 100) / Stride >= RowCount)
        {
            return null;
        }

        var row = (id - 100) / Stride;
        var k = (id - 100) % Stride;
        var y = Top + (row * RowHeight);
        if (k == 0)
        {
            return new AccessibleNode { Id = id, ParentId = RowParent(row), Role = AccessibleRole.Row, Bounds = new(20, y, 440, RowHeight), Children = new Ids(this, id) };
        }

        if (k > Columns)
        {
            return null;
        }

        var c = k - 1;
        return new AccessibleNode
        {
            Id = id, ParentId = RowId(row), Role = row == 0 ? AccessibleRole.ColumnHeader : AccessibleRole.Cell,
            Name = row == 0 ? Headers[c] : Headers[c] + " " + row.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Bounds = new(20 + (c * 110), y, 110, RowHeight),
        };
    }

    private int RowParent(int row) => !shaped ? Table : row == 0 ? Head : Body;

    public int GetChildCount(int id) => id switch
    {
        Document => 2,
        Table => shaped ? 3 : RowCount,
        Caption when shaped => 0,
        Head when shaped => 1,
        Body when shaped => rows,
        _ when id >= 100 && (id - 100) % Stride == 0 && (id - 100) / Stride < RowCount => Columns,
        _ => 0,
    };

    public int GetChildId(int id, int index)
    {
        if ((uint)index >= (uint)GetChildCount(id))
        {
            return 0;
        }

        return id switch
        {
            Document => index == 0 ? Field : Table,
            Table => shaped ? Caption + index : RowId(index),
            Head => RowId(0),
            Body => RowId(index + 1),
            _ => id + 1 + index,
        };
    }

    public int GetIndexInParent(int id)
    {
        if (id == Document || GetNode(id) is not { } n)
        {
            return -1;
        }

        return n.ParentId switch
        {
            Document => id == Field ? 0 : 1,
            Table => shaped ? id - Caption : (id - 100) / Stride,
            Head => 0,
            Body => (id - 100) / Stride - 1,
            _ => (id - 100) % Stride - 1,
        };
    }

    public int HitTest(float x, float y)
    {
        if (y >= 20 && y < 120 && x >= 20 && x < 460)
        {
            return Field;
        }

        var row = (int)((y - Top) / RowHeight);
        var column = (int)((x - 20) / 110);
        return y >= Top && row < RowCount && x >= 20 && column < Columns ? RowId(row) + 1 + column : 0;
    }

    public bool Perform(int id, AccessibleAction action, in AccessibleActionArgs args)
    {
        if (id != Field)
        {
            return false;
        }

        switch (action)
        {
            case AccessibleAction.SetValue when args.Text is { } text:
                _text = text;
                _start = _end = text.Length;
                access?.NotifyValueChanged(Field);
                break;
            case AccessibleAction.SetSelection:
                _start = Math.Clamp(args.Start, 0, _text.Length);
                _end = Math.Clamp(args.End, 0, _text.Length);
                access?.NotifySelectionChanged(Field);
                break;
            default:
                return false;
        }

        access?.Flush();
        return true;
    }

    // The ids of a node's children as a list that is worked out, never stored.
    private sealed class Ids(BigTableProvider owner, int parent) : IReadOnlyList<int>
    {
        public int this[int index] => owner.GetChildId(parent, index);

        public int Count => owner.GetChildCount(parent);

        public IEnumerator<int> GetEnumerator()
        {
            for (var i = 0; i < Count; i++)
            {
                yield return this[i];
            }
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
