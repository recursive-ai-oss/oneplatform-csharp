using System.Collections.Concurrent;
using OnePlatform.Accessibility;

namespace OnePlatform.Tests;

/// <summary>The platform-neutral half of the iOS and Android accessibility bridges: the snapshot, the element and trait choices, the Android node encoding and the hand-off to the app thread.</summary>
public class MobileAccessibilityTests
{
    private sealed class Bridge : MobileAccessibilityBridge
    {
        public Bridge(WindowAccessibility owner)
            : base(owner) =>
            // These tests play the app thread themselves; a loaded machine must not make the caller give up first.
            Wait = Patience;

        public ConcurrentQueue<Action> Queue { get; } = [];

        public List<IReadOnlyList<AccessibilityNotification>> Posted { get; } = [];

        protected override void RunOnAppThread(Action work) => Queue.Enqueue(work);

        protected override void PostToSystem(IReadOnlyList<AccessibilityNotification> batch, AccessibilitySnapshot snapshot) => Posted.Add(batch);

        /// <summary>Plays the app thread: runs what the UI thread queued.</summary>
        public void RunApp()
        {
            var work = Queue.ToArray();
            Queue.Clear();
            foreach (var w in work)
            {
                w();
            }
        }
    }

    /// <summary>Long enough that only a hang runs it out.</summary>
    private const int Patience = 60_000;

    /// <summary>Makes a call as the UI thread does, plays the app thread once the call has queued its work, and returns the answer.</summary>
    private static async Task<T> Ask<T>(Bridge bridge, Func<T> call)
    {
        var task = Task.Run(call);
        Assert.True(SpinWait.SpinUntil(() => !bridge.Queue.IsEmpty, Patience), "the call never reached the app thread");
        bridge.RunApp();
        return await task;
    }

    private static (Bridge Bridge, TestTree Tree, PlatformApp App, WindowAccessibility Access) Make()
    {
        var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless });
        var window = app.CreateWindow(new WindowOptions { Title = "mobile" });
        Bridge? bridge = null;
        var access = new WindowAccessibility(window, owner => bridge = new Bridge(owner));
        var tree = TestTree.Standard();
        access.Provider = tree;
        return (bridge!, tree, app, access);
    }

    private static AccessibilitySnapshot Snap(TestTree tree) => AccessibilitySnapshot.Build(tree);

    [Fact]
    public void ASnapshotHoldsEveryReachableNodeInReadingOrder()
    {
        var snap = Snap(TestTree.Standard());
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8, 9], snap.Order);
        Assert.Equal(1, snap.RootId);
        Assert.Equal("Save", snap.Get(2)!.Name);
        Assert.Null(snap.Get(99));
    }

    [Fact]
    public void ASnapshotSkipsNodesTheProviderForgotAndLoops()
    {
        var tree = TestTree.Standard();
        tree.Update(7, n => n with { Children = [8, 9, 77, 1, 7] });
        var snap = Snap(tree);
        Assert.Equal(9, snap.Order.Count);
    }

    [Fact]
    public void IosElementsAreTheControlsAndTextNotTheContainers()
    {
        var snap = Snap(TestTree.Standard());
        // The document and the "Options" group are containers; the options are elements.
        Assert.Equal([2, 3, 4, 5, 6, 8, 9], MobileAccessibilityMap.IosElements(snap));
    }

    [Fact]
    public void AControlsOwnPartsAreNotElementsOfTheirOwn()
    {
        var tree = TestTree.Standard();
        tree.Update(2, n => n with { Name = null, Children = [10, 11] });
        tree.Set(new AccessibleNode { Id = 10, ParentId = 2, Role = AccessibleRole.Image, Name = "disk", Bounds = new(24, 24, 10, 10) });
        tree.Set(new AccessibleNode { Id = 11, ParentId = 2, Role = AccessibleRole.StaticText, Name = "Save all", Bounds = new(40, 24, 50, 10) });
        var snap = Snap(tree);
        var elements = MobileAccessibilityMap.IosElements(snap);
        Assert.Contains(2, elements);
        Assert.DoesNotContain(10, elements);
        Assert.DoesNotContain(11, elements);
        // With no name of its own the button reads the text inside it.
        Assert.Equal("Save all", MobileAccessibilityMap.Label(snap, snap.Get(2)!));
    }

    private static List<int> ElementsOf(params AccessibleNode[] nodes)
    {
        var tree = new TestTree();
        tree.Set(new AccessibleNode { Id = 1, Role = AccessibleRole.Document, Bounds = new(0, 0, 400, 300), Children = [.. nodes.Where(n => n.ParentId == 1).Select(n => n.Id)] });
        foreach (var n in nodes)
        {
            tree.Set(n);
        }

        return MobileAccessibilityMap.IosElements(Snap(tree));
    }

    [Fact]
    public void IosANamedParagraphWithNoChildrenIsAnElement()
    {
        var elements = ElementsOf(new AccessibleNode { Id = 2, ParentId = 1, Role = AccessibleRole.Paragraph, Name = "Hello there", Bounds = new(0, 0, 100, 20) });
        Assert.Equal([2], elements);
    }

    [Fact]
    public void IosAParagraphWithStaticTextExposesOnlyTheText()
    {
        var elements = ElementsOf(
            new AccessibleNode { Id = 2, ParentId = 1, Role = AccessibleRole.Paragraph, Name = "Hello there", Bounds = new(0, 0, 100, 20), Children = [3] },
            new AccessibleNode { Id = 3, ParentId = 2, Role = AccessibleRole.StaticText, Name = "Hello there", Bounds = new(0, 0, 100, 20) });
        Assert.Equal([3], elements);
    }

    [Fact]
    public void IosAnUnnamedEmptyGroupIsNotAnElement()
    {
        var elements = ElementsOf(new AccessibleNode { Id = 2, ParentId = 1, Role = AccessibleRole.Group, Bounds = new(0, 0, 100, 20) });
        Assert.Empty(elements);
    }

    [Fact]
    public void IosANamedGroupWithAButtonExposesOnlyTheButton()
    {
        var elements = ElementsOf(
            new AccessibleNode { Id = 2, ParentId = 1, Role = AccessibleRole.Group, Name = "Actions", Bounds = new(0, 0, 200, 40), Children = [3] },
            new AccessibleNode { Id = 3, ParentId = 2, Role = AccessibleRole.Button, Name = "Go", Bounds = new(0, 0, 100, 40), Actions = AccessibleActions.Press });
        Assert.Equal([3], elements);
    }

    [Fact]
    public void AnElementWithNoSizeIsLeftOut()
    {
        var tree = TestTree.Standard();
        tree.Update(2, n => n with { Bounds = new(0, 0, 0, 0) });
        Assert.DoesNotContain(2, MobileAccessibilityMap.IosElements(Snap(tree)));
    }

    [Fact]
    public void TraitsFollowTheRoleAndState()
    {
        var snap = Snap(TestTree.Standard());
        Assert.Equal(MobileTraits.Button, MobileAccessibilityMap.Traits(snap.Get(2)!));
        Assert.Equal(MobileTraits.Adjustable, MobileAccessibilityMap.Traits(snap.Get(4)!));
        Assert.Equal(MobileTraits.Button | MobileTraits.Selected, MobileAccessibilityMap.Traits(snap.Get(5)!));
        Assert.Equal(MobileTraits.Button | MobileTraits.ToggleButton, MobileAccessibilityMap.Traits(snap.Get(6)!));
        Assert.Equal(MobileTraits.Selected, MobileAccessibilityMap.Traits(snap.Get(8)!));
        var heading = new AccessibleNode { Id = 20, Role = AccessibleRole.Heading, Name = "Title", States = AccessibleStates.Disabled };
        Assert.Equal(MobileTraits.Header | MobileTraits.StaticText | MobileTraits.NotEnabled, MobileAccessibilityMap.Traits(heading));
    }

    [Fact]
    public void ValuesReadTheWayTheSystemsExpectThem()
    {
        var snap = Snap(TestTree.Standard());
        Assert.Equal("Ada Lovelace", MobileAccessibilityMap.ValueText(snap.Get(3)!));
        Assert.Equal("3", MobileAccessibilityMap.ValueText(snap.Get(4)!));
        Assert.Equal("1", MobileAccessibilityMap.ValueText(snap.Get(5)!));
        Assert.Equal("0", MobileAccessibilityMap.ValueText(snap.Get(6)!));
        Assert.Null(MobileAccessibilityMap.ValueText(snap.Get(2)!));
        var secret = snap.Get(3)! with { States = AccessibleStates.Password, Text = "abc" };
        Assert.Equal("\u2022\u2022\u2022", MobileAccessibilityMap.ValueText(secret));
        var mixed = snap.Get(5)! with { States = AccessibleStates.Mixed | AccessibleStates.Checked };
        Assert.Equal("mixed", MobileAccessibilityMap.ValueText(mixed));
    }

    [Fact]
    public void AndroidNodesCarryClassFlagsActionsBoundsAndText()
    {
        var snap = Snap(TestTree.Standard());
        var save = MobileAccessibilityMap.EncodeAndroid(snap, snap.Get(2)!).Split('\u001f');
        Assert.Equal(19, save.Length);
        Assert.Equal(["2", "1", "android.widget.Button"], save[..3]);
        var flags = (MobileAccessibilityMap.AndroidFlags)int.Parse(save[3]);
        Assert.True(flags.HasFlag(MobileAccessibilityMap.AndroidFlags.Clickable | MobileAccessibilityMap.AndroidFlags.Enabled | MobileAccessibilityMap.AndroidFlags.Focusable));
        Assert.Equal((int)(MobileAccessibilityMap.AndroidActions.Click | MobileAccessibilityMap.AndroidActions.Focus), int.Parse(save[4]));
        Assert.Equal(["20", "20", "120", "60"], save[5..9]);
        Assert.Equal("Save", save[9]);
        Assert.Equal("Saves the file", save[10]);
        Assert.Equal("", save[18]);

        var field = MobileAccessibilityMap.EncodeAndroid(snap, snap.Get(3)!).Split('\u001f');
        Assert.Equal("android.widget.EditText", field[2]);
        Assert.Equal("Ada Lovelace", field[9]);
        Assert.Equal("Name", field[10]);
        Assert.Equal(["4", "7"], field[15..17]);
        Assert.True(((MobileAccessibilityMap.AndroidFlags)int.Parse(field[3])).HasFlag(MobileAccessibilityMap.AndroidFlags.Editable));
        Assert.Equal((int)(MobileAccessibilityMap.AndroidActions.Focus | MobileAccessibilityMap.AndroidActions.SetText | MobileAccessibilityMap.AndroidActions.SetSelection), int.Parse(field[4]));

        var slider = MobileAccessibilityMap.EncodeAndroid(snap, snap.Get(4)!).Split('\u001f');
        Assert.Equal("android.widget.SeekBar", slider[2]);
        Assert.Equal(["0", "3", "10"], slider[12..15]);
        var actions = (MobileAccessibilityMap.AndroidActions)int.Parse(slider[4]);
        Assert.Equal(MobileAccessibilityMap.AndroidActions.Increment | MobileAccessibilityMap.AndroidActions.Decrement | MobileAccessibilityMap.AndroidActions.SetProgress, actions);

        var check = MobileAccessibilityMap.EncodeAndroid(snap, snap.Get(5)!).Split('\u001f');
        var cf = (MobileAccessibilityMap.AndroidFlags)int.Parse(check[3]);
        Assert.Equal("android.widget.CheckBox", check[2]);
        Assert.True(cf.HasFlag(MobileAccessibilityMap.AndroidFlags.Checkable | MobileAccessibilityMap.AndroidFlags.Checked));

        var root = MobileAccessibilityMap.EncodeAndroid(snap, snap.Get(1)!).Split('\u001f');
        Assert.Equal("2,3,4,5,6,7", root[18]);
    }

    [Fact]
    public void AProviderThatReportsZeroOnEveryNodeGivesNoFalseRangeOrState()
    {
        // A provider that fills NumberValue with 0 instead of NaN: only the slider is really ranged.
        var tree = TestTree.Standard();
        tree.Set(new AccessibleNode { Id = 10, ParentId = 1, Role = AccessibleRole.Heading, Name = "Title", NumberValue = 0, Bounds = new(0, 0, 50, 20) });
        tree.Update(1, n => n with { Children = [.. n.Children, 10] });
        foreach (var id in new[] { 2, 3, 5, 6, 8 })
        {
            tree.Update(id, n => n with { NumberValue = 0 });
        }

        var snap = Snap(tree);
        foreach (var id in new[] { 2, 10, 5, 6, 8 })
        {
            var f = MobileAccessibilityMap.EncodeAndroid(snap, snap.Get(id)!).Split('\u001f');
            Assert.Equal(["", "", ""], f[12..15]);
            var actions = (MobileAccessibilityMap.AndroidActions)int.Parse(f[4]);
            Assert.False(actions.HasFlag(MobileAccessibilityMap.AndroidActions.SetProgress));
        }

        Assert.Equal("", MobileAccessibilityMap.EncodeAndroid(snap, snap.Get(2)!).Split('\u001f')[11]);
        Assert.Equal("", MobileAccessibilityMap.EncodeAndroid(snap, snap.Get(10)!).Split('\u001f')[11]);
        Assert.Null(MobileAccessibilityMap.ValueText(snap.Get(2)!));

        var field = MobileAccessibilityMap.EncodeAndroid(snap, snap.Get(3)!).Split('\u001f');
        var fieldActions = (MobileAccessibilityMap.AndroidActions)int.Parse(field[4]);
        Assert.True(fieldActions.HasFlag(MobileAccessibilityMap.AndroidActions.SetText));
        Assert.False(fieldActions.HasFlag(MobileAccessibilityMap.AndroidActions.SetProgress));
        Assert.Equal(["", "", ""], field[12..15]);

        var slider = MobileAccessibilityMap.EncodeAndroid(snap, snap.Get(4)!).Split('\u001f');
        Assert.Equal(["0", "3", "10"], slider[12..15]);
        Assert.True(((MobileAccessibilityMap.AndroidActions)int.Parse(slider[4])).HasFlag(MobileAccessibilityMap.AndroidActions.SetProgress));
        Assert.Equal("3", slider[11]);
        var check = MobileAccessibilityMap.EncodeAndroid(snap, snap.Get(5)!).Split('\u001f');
        Assert.Equal("", check[11]);
        Assert.True(((MobileAccessibilityMap.AndroidFlags)int.Parse(check[3])).HasFlag(MobileAccessibilityMap.AndroidFlags.Checked));
    }

    [Fact]
    public void AndroidFieldsCannotBreakTheEncoding()
    {
        var tree = TestTree.Standard();
        tree.Update(2, n => n with { Name = "a\u001fb" });
        var snap = Snap(tree);
        Assert.Equal(19, MobileAccessibilityMap.EncodeAndroid(snap, snap.Get(2)!).Split('\u001f').Length);
    }

    [Fact]
    public async Task NothingIsBuiltUntilTheSystemAsksAndTheFirstRequestActivatesTheWindow()
    {
        var (bridge, tree, app, access) = Make();
        using (app)
        {
            Assert.Equal(0, tree.NodeCalls);
            Assert.False(access.IsActive);
            Assert.Null(bridge.Current);
            var activated = 0;
            access.Activated += () => activated++;

            // The UI thread asks; the app thread has not run yet, so the answer is "none" after the wait would end. Here the work is queued.
            var task = Ask(bridge, () => bridge.GetSnapshot());
            var snap = await task;
            Assert.NotNull(snap);
            Assert.Equal(9, snap!.Order.Count);
            Assert.True(access.IsActive);
            Assert.Equal(1, activated);
            Assert.Same(snap, bridge.GetSnapshot());
        }
    }

    [Fact]
    public async Task AnActionRunsOnTheAppThreadAndOnlyIfTheNodeOffersIt()
    {
        var (bridge, tree, app, _) = Make();
        using (app)
        {
            var press = Ask(bridge, () => bridge.Perform(2, AccessibleAction.Press, default));
            Assert.True(await press);
            Assert.Equal([(2, AccessibleAction.Press, default(AccessibleActionArgs))], tree.Performed);

            var refused = Ask(bridge, () => bridge.Perform(2, AccessibleAction.Increment, default));
            Assert.False(await refused);
            Assert.Single(tree.Performed);
        }
    }

    [Fact]
    public async Task ChangingTheProviderDropsTheSnapshotAndAThrowingProviderIsAnsweredWithNothing()
    {
        var (bridge, tree, app, access) = Make();
        using (app)
        {
            var first = Ask(bridge, () => bridge.GetSnapshot());
            Assert.NotNull(await first);
            access.Provider = TestTree.Standard();
            Assert.Null(bridge.Current);
            access.Provider = null;
            Assert.Null(bridge.GetSnapshot());
        }
    }

    [Fact]
    public void ASnapshotBuiltAfterTheCallerGaveUpTellsTheSystemToAskAgain()
    {
        var (bridge, _, app, _) = Make();
        using (app)
        {
            bridge.Wait = 0;
            Assert.Null(bridge.GetSnapshot());
            Assert.Empty(bridge.Posted);
            bridge.RunApp();
            var news = Assert.Single(Assert.Single(bridge.Posted));
            Assert.Equal((AccessibilityNotificationKind.StructureChanged, MobileAccessibilityBridge.HostNodeId), (news.Kind, news.NodeId));
            Assert.NotNull(bridge.GetSnapshot());
        }
    }

    [Fact]
    public async Task AFlushRebuildsTheSnapshotAndHandsTheBatchToTheSystem()
    {
        var (bridge, tree, app, access) = Make();
        using (app)
        {
            var first = Ask(bridge, () => bridge.GetSnapshot());
            Assert.NotNull(await first);
            tree.Update(2, n => n with { Name = "Store" });
            access.NotifyNameChanged(2);
            access.Announce("Stored");
            access.Flush();
            Assert.Single(bridge.Posted);
            Assert.Equal("Store", bridge.Current!.Get(2)!.Name);
            Assert.Contains(bridge.Posted[0], n => n.Kind == AccessibilityNotificationKind.Announcement && n.Text == "Stored");
        }
    }

    // ---- iOS states and actions UIKit has no trait or property for ----------------------------------------------------------------

    private static string? IosValueOf(AccessibleStates states, AccessibleRole role = AccessibleRole.Button, string? text = null) =>
        MobileAccessibilityMap.IosValue(new AccessibleNode { Id = 20, Role = role, Name = "n", States = states | AccessibleStates.Focusable, Text = text, Bounds = new(0, 0, 10, 10) });

    [Theory]
    [InlineData(AccessibleStates.Mixed, "mixed")]
    [InlineData(AccessibleStates.ReadOnly, "read only")]
    [InlineData(AccessibleStates.Required, "required")]
    [InlineData(AccessibleStates.Invalid, "invalid")]
    [InlineData(AccessibleStates.Multiline, "multiline")]
    [InlineData(AccessibleStates.Selectable, "selectable")]
    public void IosAStateWithNoTraitIsSaidInTheValue(AccessibleStates state, string word) => Assert.Equal(word, IosValueOf(state));

    [Fact]
    public void IosStateWordsJoinTheValueTheBridgeAlreadySets()
    {
        // A field's text stays first; a checkable's 1 or 0 and an expandable's word are kept; "mixed" is not said twice.
        Assert.Equal("abc, read only, required, invalid", IosValueOf(AccessibleStates.ReadOnly | AccessibleStates.Required | AccessibleStates.Invalid, AccessibleRole.TextField, "abc"));
        Assert.Equal("collapsed, selectable", IosValueOf(AccessibleStates.Expandable | AccessibleStates.Selectable));
        Assert.Equal("1, required", IosValueOf(AccessibleStates.Checked | AccessibleStates.Required, AccessibleRole.CheckBox));
        Assert.Equal("mixed", IosValueOf(AccessibleStates.Mixed | AccessibleStates.Checked, AccessibleRole.CheckBox));
        Assert.Equal("abc", IosValueOf(AccessibleStates.None, AccessibleRole.TextField, "abc"));
        Assert.Null(IosValueOf(AccessibleStates.None));
    }

    [Fact]
    public void IosASlidersValueIsItsCurrentNumber()
    {
        var snap = Snap(TestTree.Standard());
        Assert.Equal("3", MobileAccessibilityMap.IosValue(snap.Get(4)!));
        var spin = snap.Get(4)! with { Role = AccessibleRole.SpinButton, NumberValue = 2.5 };
        Assert.Equal("2.5", MobileAccessibilityMap.IosValue(spin));
    }

    private static string[] ActionNames(AccessibleNode node) => [.. MobileAccessibilityMap.IosCustomActions(node).Select(a => a.Name)];

    [Fact]
    public void IosCustomActionsAreOneForEachActionTheNodeListsBeyondActivateAndAdjust()
    {
        var snap = Snap(TestTree.Standard());
        Assert.Empty(MobileAccessibilityMap.IosCustomActions(new AccessibleNode { Id = 20, Role = AccessibleRole.Button, Actions = AccessibleActions.Press | AccessibleActions.Increment | AccessibleActions.Decrement }));
        Assert.Equal(["Focus"], ActionNames(snap.Get(2)!));
        Assert.Equal(["Focus", "Set value to empty", "Set selection to all text"], ActionNames(snap.Get(3)!));
        Assert.Equal(["Set value to minimum", "Set value to maximum"], ActionNames(snap.Get(4)!));
        var tree = new AccessibleNode { Id = 21, Role = AccessibleRole.Button, Actions = AccessibleActions.Expand | AccessibleActions.Collapse };
        Assert.Equal(["Expand", "Collapse"], ActionNames(tree));
    }

    [Fact]
    public void IosCustomActionsCarryTheArgumentsTheyCanOffer()
    {
        var snap = Snap(TestTree.Standard());
        var field = MobileAccessibilityMap.IosCustomActions(snap.Get(3)!);
        Assert.Equal(new MobileCustomAction("Set value to empty", AccessibleAction.SetValue, new AccessibleActionArgs(Text: "")), field[1]);
        Assert.Equal(new MobileCustomAction("Set selection to all text", AccessibleAction.SetSelection, new AccessibleActionArgs(Start: 0, End: 12)), field[2]);
        var slider = MobileAccessibilityMap.IosCustomActions(snap.Get(4)!);
        Assert.Equal(new AccessibleActionArgs(Number: 0), slider[0].Args);
        Assert.Equal(new AccessibleActionArgs(Number: 10), slider[1].Args);
    }

    [Fact]
    public void IosAModalNodeLimitsTheElementsToItsOwn()
    {
        var tree = TestTree.Standard();
        tree.Update(7, n => n with { Role = AccessibleRole.Dialog, States = AccessibleStates.Modal });
        var snap = Snap(tree);
        Assert.Equal(7, MobileAccessibilityMap.IosModalRoot(snap));
        Assert.Equal([7, 8, 9], MobileAccessibilityMap.IosElements(snap));
        Assert.Equal(0, MobileAccessibilityMap.IosModalRoot(Snap(TestTree.Standard())));
        // A modal node with nothing to read in or below it does not hide the rest of the window.
        tree.Update(7, n => n with { Name = null, Children = [] });
        Assert.Equal(0, MobileAccessibilityMap.IosModalRoot(Snap(tree)));
    }

    [Fact]
    public async Task IosAChosenCustomActionReachesTheProviderWithItsArguments()
    {
        var (bridge, tree, app, _) = Make();
        using (app)
        {
            var first = Ask(bridge, () => bridge.GetSnapshot());
            Assert.NotNull(await first);
            Task<bool> Choose(int id, string name) => Ask(bridge, () => bridge.PerformCustom(id, name));

            Assert.True(await Choose(4, "Set value to maximum"));
            Assert.True(await Choose(3, "Set selection to all text"));
            Assert.True(await Choose(3, "Focus"));
            Assert.Equal(
                [(4, AccessibleAction.SetValue, new AccessibleActionArgs(Number: 10)), (3, AccessibleAction.SetSelection, new AccessibleActionArgs(Start: 0, End: 12)), (3, AccessibleAction.Focus, default)],
                tree.Performed);
            // An action the node does not list never reaches the provider.
            Assert.False(bridge.PerformCustom(2, "Expand"));
            Assert.Equal(3, tree.Performed.Count);
        }
    }
}
