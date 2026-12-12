using OnePlatform;
using OnePlatform.Accessibility;

// A window with a button, a check box, a text field, a slider and a list, serving them to UI Automation. It changes its tree the way an app
// would when a client acts on it, and reports what it was asked on standard output.
//
//   OnePlatform.UiaProof <stop-file>    runs until the file exists (or 180 s)
var stop = args.Length > 0 ? args[0] : "stop";
// "--changes": the app changes its own tree on a timer, with no client having read it first (a client that only listens, as a screen reader
// does when it starts before the app's first query).
var selfChanges = args.Contains("--changes");
// "--live": the app changes the text of live regions on a timer, as a page does when it shows a message.
var liveChanges = args.Contains("--live");
var liveStep = 0;
var started = Environment.TickCount64;
var step = 0;
// "--table N": a text area and a table of N rows answered by arithmetic (BigTableProvider), for timing a client against big pages and for the Grid,
// Table and Text patterns. "--build-ms M" makes the first question take M milliseconds, as an app that works out its picture then.
var tableAt = Array.IndexOf(args, "--table");
if (tableAt >= 0)
{
    var buildAt = Array.IndexOf(args, "--build-ms");
    var tableRows = int.Parse(args[tableAt + 1], System.Globalization.CultureInfo.InvariantCulture);
    var buildMs = buildAt >= 0 ? int.Parse(args[buildAt + 1], System.Globalization.CultureInfo.InvariantCulture) : 0;
    var tableApp = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Win32, EnableGamepadDevices = false });
    var tableWindow = tableApp.CreateWindow(new WindowOptions { Title = "UIA table window", Width = 480, Height = 360 });
    tableWindow.FillSolid(0xFFF4F4F5);
    var provider = new OnePlatform.Tests.BigTableProvider(tableRows, buildMs, tableWindow.Accessibility, Environment.GetEnvironmentVariable("ONEPLATFORM_PROOF_SHAPED") == "1");
    tableWindow.Accessibility.Provider = provider;
    Console.WriteLine("host pid=" + Environment.ProcessId + " rows=" + tableRows);
    var tableEnd = Environment.TickCount64 + 600_000;
    while (!File.Exists(stop) && Environment.TickCount64 < tableEnd)
    {
        tableApp.PumpEvents(50);
        while (tableApp.TryGetEvent(out _))
        {
        }
    }

    Console.WriteLine("host: stopping, nodes described=" + provider.NodeCalls);
    tableWindow.Close();
    tableApp.Dispose();
    return 0;
}

var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Win32, EnableGamepadDevices = false });
var window = app.CreateWindow(new WindowOptions { Title = "UIA proof window", Width = 480, Height = 360 });
window.FillSolid(0xFFF4F4F5);
var tree = new ProofTree(window.Accessibility);
window.Accessibility.Provider = tree;
Console.WriteLine("host pid=" + Environment.ProcessId);
var end = Environment.TickCount64 + 180_000;
while (!File.Exists(stop) && Environment.TickCount64 < end)
{
    app.PumpEvents(50);
    tree.FlushIfChanged();
    if (selfChanges && Environment.TickCount64 - started > 8000 + (step * 2500) && step < 12)
    {
        tree.SelfChange(step++);
    }

    if (liveChanges && Environment.TickCount64 - started > 6000 + (liveStep * 2500) && liveStep < 12)
    {
        tree.LiveChange(liveStep++);
    }

    while (app.TryGetEvent(out _))
    {
    }
}

Console.WriteLine("host: stopping");
window.Close();
app.Dispose();
return 0;

internal sealed class ProofTree : IAccessibilityProvider
{
    // One node per role whose UI Automation mapping the client checks, named "r-<Role>", ids from 100.
    internal static readonly AccessibleRole[] Roles =
    [
        AccessibleRole.Alert, AccessibleRole.AlertDialog, AccessibleRole.Dialog, AccessibleRole.Status, AccessibleRole.RadioGroup,
        AccessibleRole.ColumnHeader, AccessibleRole.RowHeader, AccessibleRole.Row, AccessibleRole.Cell, AccessibleRole.Switch,
        AccessibleRole.Navigation, AccessibleRole.Main, AccessibleRole.Banner, AccessibleRole.ContentInfo, AccessibleRole.Complementary,
        AccessibleRole.Region, AccessibleRole.Search, AccessibleRole.Form, AccessibleRole.Heading, AccessibleRole.Meter,
    ];

    private static readonly int[] RoleIds = [.. Enumerable.Range(100, Roles.Length)];

    private static readonly string[] FileNames = ["notes.txt", "plan.md", "todo.txt"];
    private readonly Dictionary<int, AccessibleNode> _nodes = [];
    private readonly WindowAccessibility _access;
    private bool _changed;

    public ProofTree(WindowAccessibility access)
    {
        _access = access;
        Set(new AccessibleNode { Id = 1, Role = AccessibleRole.Group, Bounds = new(0, 0, 480, 360), Children = [2, 3, 4, 5, 6, 40, 60, 61, 62, 63, 64, .. RoleIds] });
        Set(new AccessibleNode { Id = 2, ParentId = 1, Role = AccessibleRole.Button, Name = "Save", Description = "Saves the file", Bounds = new(20, 20, 100, 36), Actions = AccessibleActions.Press | AccessibleActions.Focus, States = AccessibleStates.Focusable });
        Set(new AccessibleNode { Id = 3, ParentId = 1, Role = AccessibleRole.TextField, Name = "Name", Bounds = new(20, 76, 240, 32), Text = "Ada", Actions = AccessibleActions.Focus | AccessibleActions.SetValue, States = AccessibleStates.Focusable });
        Set(new AccessibleNode { Id = 4, ParentId = 1, Role = AccessibleRole.Slider, Name = "Volume", NumberValue = 3, Minimum = 0, Maximum = 10, Bounds = new(20, 128, 240, 24), Actions = AccessibleActions.Increment | AccessibleActions.Decrement | AccessibleActions.SetValue | AccessibleActions.Focus, States = AccessibleStates.Focusable });
        Set(new AccessibleNode { Id = 5, ParentId = 1, Role = AccessibleRole.CheckBox, Name = "Remember me", Bounds = new(20, 172, 160, 24), Actions = AccessibleActions.Press | AccessibleActions.Focus, States = AccessibleStates.Focusable });
        Set(new AccessibleNode { Id = 6, ParentId = 1, Role = AccessibleRole.ListBox, Name = "Files", Bounds = new(20, 212, 240, 120), Children = [7, 8, 9] });
        for (var i = 0; i < 3; i++)
        {
            Set(new AccessibleNode
            {
                Id = 7 + i, ParentId = 6, Role = AccessibleRole.Option, Name = FileNames[i], Bounds = new(20, 212 + (i * 40), 240, 40),
                Actions = AccessibleActions.Press, States = AccessibleStates.Selectable | (i == 0 ? AccessibleStates.Selected : 0),
            });
        }
        Set(new AccessibleNode { Id = 40, ParentId = 1, Role = AccessibleRole.Tree, Name = "Folders", Bounds = new(280, 20, 180, 80), Children = [41] });
        Set(new AccessibleNode
        {
            Id = 41, ParentId = 40, Role = AccessibleRole.TreeItem, Name = "Projects", Bounds = new(280, 20, 180, 24),
            Actions = AccessibleActions.Expand | AccessibleActions.Collapse | AccessibleActions.Focus, States = AccessibleStates.Expandable | AccessibleStates.Focusable,
        });
        // A password field, as a password manager meets it: it says so, never reads back, and takes a value set through the Value pattern.
        Set(new AccessibleNode { Id = 63, ParentId = 1, Role = AccessibleRole.TextField, Name = "Password", Bounds = new(280, 300, 180, 28), Text = "s3cret", Actions = AccessibleActions.Focus | AccessibleActions.SetValue, States = AccessibleStates.Focusable | AccessibleStates.Password });
        // A field with a placeholder and no description: UI Automation's help text carries the placeholder (Core-AAM).
        Set(new AccessibleNode { Id = 64, ParentId = 1, Role = AccessibleRole.TextField, Name = "Email", Placeholder = "name@example.com", Bounds = new(280, 336, 180, 24), Text = "", Actions = AccessibleActions.Focus | AccessibleActions.SetValue, States = AccessibleStates.Focusable });
        // Live regions: one that says so (aria-live), one by its role, one switched off despite its role, and a plain one.
        Set(new AccessibleNode { Id = 60, ParentId = 1, Role = AccessibleRole.Group, Name = "ticker: ready", Live = AccessibleLive.Polite, Bounds = new(280, 360, 180, 20) });
        Set(new AccessibleNode { Id = 61, ParentId = 1, Role = AccessibleRole.Alert, Name = "alert: none", Bounds = new(280, 380, 180, 20) });
        Set(new AccessibleNode { Id = 62, ParentId = 1, Role = AccessibleRole.Status, Name = "quiet: none", Live = AccessibleLive.Off, Bounds = new(280, 400, 180, 20) });
        for (var i = 0; i < Roles.Length; i++)
        {
            Set(new AccessibleNode { Id = 100 + i, ParentId = 1, Role = Roles[i], Name = "r-" + Roles[i], Bounds = new(280, 110 + (i * 12), 180, 12) });
        }
    }

    public int RootId => 1;

    public int FocusedId { get; private set; }

    public AccessibleNode? GetNode(int id) => _nodes.GetValueOrDefault(id);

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
        var a = args;
        Console.WriteLine($"host: perform {action} on {id} number={a.Number} text={(id == 63 ? "(hidden)" : a.Text)}");
        switch (action)
        {
            case AccessibleAction.Press when id == 2:
                Update(2, n => n with { Name = "Saved" });
                _access.NotifyNameChanged(2);
                Set(new AccessibleNode { Id = 10, ParentId = 6, Role = AccessibleRole.Option, Name = "new.txt", Bounds = new(20, 332, 240, 20), Actions = AccessibleActions.Press, States = AccessibleStates.Selectable });
                Update(6, n => n with { Children = [.. n.Children, 10] });
                _access.NotifyStructureChanged(6);
                _access.Announce("Saved");
                break;
            case AccessibleAction.Expand or AccessibleAction.Collapse when id == 41:
                Update(41, n => n with { States = action == AccessibleAction.Expand ? n.States | AccessibleStates.Expanded : n.States & ~AccessibleStates.Expanded });
                _access.NotifyStatesChanged(41);
                break;
            case AccessibleAction.Press when id == 5:
                Update(5, n => n with { States = n.States ^ AccessibleStates.Checked });
                _access.NotifyStatesChanged(5);
                break;
            case AccessibleAction.Press when id is 7 or 8 or 9:
                foreach (var option in new[] { 7, 8, 9 })
                {
                    Update(option, n => n with { States = option == id ? n.States | AccessibleStates.Selected : n.States & ~AccessibleStates.Selected });
                    _access.NotifySelectionChanged(option);
                }

                break;
            case AccessibleAction.SetValue when id == 3:
                Update(3, n => n with { Text = a.Text });
                _access.NotifyValueChanged(3);
                break;
            case AccessibleAction.SetValue when id == 63:
                // The log never shows the value, only that one arrived and how long it is.
                Console.WriteLine($"host: password set chars={a.Text?.Length ?? 0}");
                Update(63, n => n with { Text = a.Text });
                _access.NotifyValueChanged(63);
                break;
            case AccessibleAction.SetValue when id == 4:
                Update(4, n => n with { NumberValue = a.Number });
                _access.NotifyValueChanged(4);
                break;
            case AccessibleAction.Increment or AccessibleAction.Decrement when id == 4:
                Update(4, n => n with { NumberValue = n.NumberValue + (action == AccessibleAction.Increment ? 1 : -1) });
                _access.NotifyValueChanged(4);
                break;
            case AccessibleAction.Focus:
                FocusedId = id;
                _access.NotifyFocusChanged(id);
                break;
            default:
                return false;
        }

        _changed = true;
        return true;
    }

    /// <summary>Replaces nodes and reports the change, the way an app does between two frames; rounds alternate so a late subscriber still sees one.</summary>
    public void SelfChange(int step)
    {
        switch (step % 3)
        {
            case 0:
                Update(2, n => n with { Name = "Renamed " + step });
                _access.NotifyNameChanged(2);
                break;
            case 1:
                foreach (var option in new[] { 7, 8, 9 })
                {
                    Update(option, n => n with { States = option == 7 + (step % 3) + (step / 3 % 2) ? n.States | AccessibleStates.Selected : n.States & ~AccessibleStates.Selected });
                    _access.NotifySelectionChanged(option);
                }

                break;
            default:
                Update(41, n => n with { States = n.States.HasFlag(AccessibleStates.Expanded) ? n.States & ~AccessibleStates.Expanded : n.States | AccessibleStates.Expanded });
                _access.NotifyStatesChanged(41);
                break;
        }

        Console.WriteLine($"host: self change {step} active={_access.IsActive}");
        _access.Flush();
    }

    /// <summary>Changes the text of the polite and the assertive live regions and reports it, once per step.</summary>
    public void LiveChange(int step)
    {
        Update(60, n => n with { Name = "ticker: " + step });
        Update(61, n => n with { Name = "alert: " + step });
        _access.NotifyLiveRegionChanged(60);
        _access.NotifyLiveRegionChanged(61);
        Console.WriteLine($"host: live change {step} active={_access.IsActive}");
        _access.Flush();
    }

    /// <summary>Tells the system about the changes a client's action made, from the window's own loop as an app would after a frame.</summary>
    public void FlushIfChanged()
    {
        if (_changed)
        {
            _changed = false;
            _access.Flush();
        }
    }

    private void Set(AccessibleNode node) => _nodes[node.Id] = node;

    private void Update(int id, Func<AccessibleNode, AccessibleNode> change) => _nodes[id] = change(_nodes[id]);
}
