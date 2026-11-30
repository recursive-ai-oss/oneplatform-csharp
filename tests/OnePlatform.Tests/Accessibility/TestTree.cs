using OnePlatform.Accessibility;

namespace OnePlatform.Tests;

/// <summary>A small mutable tree that implements the provider the way an app would, and records what it is asked.</summary>
internal sealed class TestTree : IAccessibilityProvider
{
    private readonly Dictionary<int, AccessibleNode> _nodes = [];

    public int RootId => 1;

    public int FocusedId { get; set; }

    public int NodeCalls { get; private set; }

    public List<(int Id, AccessibleAction Action, AccessibleActionArgs Args)> Performed { get; } = [];

    public int Width { get; init; } = 400;

    public int Height { get; init; } = 300;

    /// <summary>
    /// Root 1 (document) with: 2 button "Save", 3 text field "Name" ("Ada Lovelace", "ace" selected), 4 slider "Volume" (3 of 0..10),
    /// 5 check box "Remember" (checked), 6 switch "Dark", 7 group "Options" holding 8 and 9, the options "One" (selected) and "Two".
    /// </summary>
    public static TestTree Standard(int width = 400, int height = 300)
    {
        var t = new TestTree { Width = width, Height = height };
        t.Set(new AccessibleNode { Id = 1, Role = AccessibleRole.Document, Name = "Test window", Bounds = new(0, 0, width, height), Children = [2, 3, 4, 5, 6, 7] });
        t.Set(new AccessibleNode { Id = 2, ParentId = 1, Role = AccessibleRole.Button, Name = "Save", Description = "Saves the file", Bounds = new(20, 20, 100, 40), Actions = AccessibleActions.Press | AccessibleActions.Focus, States = AccessibleStates.Focusable });
        t.Set(new AccessibleNode
        {
            Id = 3, ParentId = 1, Role = AccessibleRole.TextField, Name = "Name", Bounds = new(20, 80, 200, 40), Text = "Ada Lovelace", SelectionStart = 4, SelectionEnd = 7,
            Actions = AccessibleActions.Focus | AccessibleActions.SetValue | AccessibleActions.SetSelection, States = AccessibleStates.Focusable,
        });
        t.Set(new AccessibleNode { Id = 4, ParentId = 1, Role = AccessibleRole.Slider, Name = "Volume", NumberValue = 3, Minimum = 0, Maximum = 10, Bounds = new(20, 140, 200, 20), Actions = AccessibleActions.Increment | AccessibleActions.Decrement | AccessibleActions.SetValue });
        t.Set(new AccessibleNode { Id = 5, ParentId = 1, Role = AccessibleRole.CheckBox, Name = "Remember", States = AccessibleStates.Checked, Bounds = new(20, 180, 120, 20), Actions = AccessibleActions.Press });
        t.Set(new AccessibleNode { Id = 6, ParentId = 1, Role = AccessibleRole.Switch, Name = "Dark", Bounds = new(150, 180, 60, 20) });
        t.Set(new AccessibleNode { Id = 7, ParentId = 1, Role = AccessibleRole.Group, Name = "Options", Bounds = new(20, 220, 200, 60), Children = [8, 9] });
        t.Set(new AccessibleNode { Id = 8, ParentId = 7, Role = AccessibleRole.Option, Name = "One", States = AccessibleStates.Selected | AccessibleStates.Selectable, Bounds = new(20, 220, 100, 30) });
        t.Set(new AccessibleNode { Id = 9, ParentId = 7, Role = AccessibleRole.Option, Name = "Two", States = AccessibleStates.Selectable, Bounds = new(20, 250, 100, 30) });
        return t;
    }

    public void Set(AccessibleNode node) => _nodes[node.Id] = node;

    public void Update(int id, Func<AccessibleNode, AccessibleNode> change) => _nodes[id] = change(_nodes[id]);

    public void Remove(int id)
    {
        var node = _nodes[id];
        _nodes.Remove(id);
        if (_nodes.TryGetValue(node.ParentId, out var parent))
        {
            _nodes[node.ParentId] = parent with { Children = [.. parent.Children.Where(c => c != id)] };
        }
    }

    public AccessibleNode? GetNode(int id)
    {
        NodeCalls++;
        return _nodes.GetValueOrDefault(id);
    }

    public int HitTest(float x, float y)
    {
        var best = 0;
        var depth = -1;
        foreach (var n in _nodes.Values)
        {
            var d = 0;
            for (var p = n.ParentId; p != 0 && _nodes.TryGetValue(p, out var parent); p = parent.ParentId)
            {
                d++;
            }

            if (n.Bounds.Contains(x, y) && d > depth)
            {
                best = n.Id;
                depth = d;
            }
        }

        return best;
    }

    public bool Perform(int id, AccessibleAction action, in AccessibleActionArgs args)
    {
        Performed.Add((id, action, args));
        if (action == AccessibleAction.Focus)
        {
            FocusedId = id;
        }

        return true;
    }
}
