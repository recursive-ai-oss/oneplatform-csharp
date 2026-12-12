using OnePlatform.Accessibility;
using Kind = OnePlatform.Accessibility.AccessibilityNotificationKind;

namespace OnePlatform.Tests;

/// <summary>The platform-neutral half of the UI Automation bridge: control types, pattern choice, property values and event planning.</summary>
public class UiaMapTests
{
    private static AccessibleNode Node(AccessibleRole role, AccessibleActions actions = default, AccessibleStates states = default) =>
        new() { Id = 10, Role = role, Actions = actions, States = states, Bounds = new(10, 10, 50, 20) };

    [Fact]
    public void HelpTextIsTheDescriptionOrElseThePlaceholder()
    {
        var field = Node(AccessibleRole.TextField);
        Assert.Null(UiaMap.HelpText(field));
        Assert.Equal("name@example.com", UiaMap.HelpText(field with { Placeholder = "name@example.com" }));
        Assert.Equal("Your address", UiaMap.HelpText(field with { Description = "Your address", Placeholder = "name@example.com" }));
        Assert.Equal("name@example.com", UiaMap.HelpText(field with { Description = "", Placeholder = "name@example.com" }));
    }

    [Theory]
    [InlineData(AccessibleRole.Button, 50000)]
    [InlineData(AccessibleRole.Switch, 50000)]
    [InlineData(AccessibleRole.CheckBox, 50002)]
    [InlineData(AccessibleRole.RadioButton, 50013)]
    [InlineData(AccessibleRole.TextField, 50004)]
    [InlineData(AccessibleRole.ComboBox, 50003)]
    [InlineData(AccessibleRole.Slider, 50015)]
    [InlineData(AccessibleRole.SpinButton, 50016)]
    [InlineData(AccessibleRole.ListBox, 50008)]
    [InlineData(AccessibleRole.Option, 50007)]
    [InlineData(AccessibleRole.Tab, 50019)]
    [InlineData(AccessibleRole.TabList, 50018)]
    [InlineData(AccessibleRole.Link, 50005)]
    [InlineData(AccessibleRole.Heading, 50020)]
    [InlineData(AccessibleRole.Group, 50026)]
    [InlineData(AccessibleRole.Document, 50030)]
    [InlineData(AccessibleRole.Dialog, 50033)]
    [InlineData(AccessibleRole.AlertDialog, 50033)]
    [InlineData(AccessibleRole.Alert, 50026)]
    [InlineData(AccessibleRole.Status, 50026)]
    [InlineData(AccessibleRole.RadioGroup, 50008)]
    [InlineData(AccessibleRole.ColumnHeader, 50029)]
    [InlineData(AccessibleRole.RowHeader, 50035)]
    [InlineData(AccessibleRole.Row, 50029)]
    [InlineData(AccessibleRole.Tree, 50023)]
    [InlineData(AccessibleRole.TreeItem, 50024)]
    public void RolesMapToTheirControlTypes(AccessibleRole role, int expected) => Assert.Equal(expected, UiaMap.ControlType(Node(role)));

    [Fact]
    public void EveryRoleHasAControlType()
    {
        foreach (var role in Enum.GetValues<AccessibleRole>())
        {
            Assert.InRange(UiaMap.ControlType(Node(role)), 50000, 50040);
        }
    }

    [Fact]
    public void OnlySpecificRolesNameThemselves()
    {
        Assert.Null(UiaMap.LocalizedControlType(Node(AccessibleRole.Button)));
        Assert.Equal("toggleswitch", UiaMap.LocalizedControlType(Node(AccessibleRole.Switch)));
        Assert.Equal("row", UiaMap.LocalizedControlType(Node(AccessibleRole.Row)));
        Assert.Equal("column header", UiaMap.LocalizedControlType(Node(AccessibleRole.ColumnHeader)));
        Assert.Equal("status", UiaMap.LocalizedControlType(Node(AccessibleRole.Status)));
        Assert.Equal("content information", UiaMap.LocalizedControlType(Node(AccessibleRole.ContentInfo)));
        Assert.Equal("navigation", UiaMap.LocalizedControlType(Node(AccessibleRole.Navigation)));
        Assert.Equal(2, UiaMap.LiveSetting(AccessibleRole.Alert));
        Assert.Equal(1, UiaMap.LiveSetting(AccessibleRole.Status));
        Assert.Equal(0, UiaMap.LiveSetting(AccessibleRole.Button));
        Assert.Equal("heading", UiaMap.LocalizedControlType(Node(AccessibleRole.Heading)));
        Assert.Equal(80003, UiaMap.LandmarkType(AccessibleRole.Navigation));
        Assert.Equal(80000, UiaMap.LandmarkType(AccessibleRole.Banner));
        Assert.Equal(0, UiaMap.LandmarkType(AccessibleRole.Button));
        // A form or region is a landmark only with an accessible name (Core-AAM 1.2).
        Assert.Equal(0, UiaMap.LandmarkType(new AccessibleNode { Id = 1, Role = AccessibleRole.Form }));
        Assert.Equal(80001, UiaMap.LandmarkType(new AccessibleNode { Id = 1, Role = AccessibleRole.Form, Name = "Sign in" }));
        Assert.Null(UiaMap.LocalizedLandmarkType(new AccessibleNode { Id = 1, Role = AccessibleRole.Region }));
        Assert.Equal("region", UiaMap.LocalizedLandmarkType(new AccessibleNode { Id = 1, Role = AccessibleRole.Region, Name = "Results" }));
        Assert.Equal("item", UiaMap.LocalizedControlType(Node(AccessibleRole.Cell)));
        Assert.Equal(80052, UiaMap.HeadingLevel(Node(AccessibleRole.Heading) with { Level = 2 }));
    }

    [Fact]
    public void PatternsFollowTheRoleAndTheActions()
    {
        Assert.Equal(UiaPatterns.Invoke, UiaMap.Patterns(Node(AccessibleRole.Button, AccessibleActions.Press)));
        Assert.Equal(UiaPatterns.None, UiaMap.Patterns(Node(AccessibleRole.Button)));
        Assert.Equal(UiaPatterns.Toggle, UiaMap.Patterns(Node(AccessibleRole.CheckBox, AccessibleActions.Press)));
        Assert.Equal(UiaPatterns.Toggle, UiaMap.Patterns(Node(AccessibleRole.Switch)));
        Assert.Equal(UiaPatterns.SelectionItem, UiaMap.Patterns(Node(AccessibleRole.Option, AccessibleActions.Press)));
        Assert.Equal(UiaPatterns.SelectionItem, UiaMap.Patterns(Node(AccessibleRole.RadioButton)));
        Assert.Equal(UiaPatterns.Value, UiaMap.Patterns(Node(AccessibleRole.TextField, AccessibleActions.SetValue)));
        Assert.Equal(UiaPatterns.RangeValue, UiaMap.Patterns(Node(AccessibleRole.Slider)));
        Assert.Equal(UiaPatterns.ExpandCollapse, UiaMap.Patterns(Node(AccessibleRole.TreeItem, AccessibleActions.Expand)));
        Assert.Equal(UiaPatterns.ExpandCollapse | UiaPatterns.Value, UiaMap.Patterns(Node(AccessibleRole.ComboBox, AccessibleActions.Expand | AccessibleActions.Press)));
        Assert.Equal(UiaPatterns.None, UiaMap.Patterns(Node(AccessibleRole.StaticText)));
        // A list item that can be selected offers SelectionItem; one that cannot offers nothing.
        Assert.Equal(UiaPatterns.SelectionItem, UiaMap.Patterns(Node(AccessibleRole.ListItem, states: AccessibleStates.Selectable)));
        Assert.Equal(UiaPatterns.None, UiaMap.Patterns(Node(AccessibleRole.ListItem)));
    }

    [Fact]
    public void PatternIdsRoundTrip()
    {
        foreach (var flag in new[] { UiaPatterns.Invoke, UiaPatterns.Toggle, UiaPatterns.Value, UiaPatterns.RangeValue, UiaPatterns.ExpandCollapse, UiaPatterns.SelectionItem, UiaPatterns.Grid, UiaPatterns.Table, UiaPatterns.GridItem, UiaPatterns.TableItem, UiaPatterns.Text })
        {
            Assert.Equal(flag, UiaMap.PatternFromId(UiaMap.PatternId(flag)));
        }

        // Dock (10011) is one the bridge never offers.
        Assert.Equal(UiaPatterns.None, UiaMap.PatternFromId(10011));
    }

    [Fact]
    public void StateValuesFollowTheNode()
    {
        Assert.Equal(1, UiaMap.ToggleState(Node(AccessibleRole.CheckBox, states: AccessibleStates.Checked)));
        Assert.Equal(2, UiaMap.ToggleState(Node(AccessibleRole.CheckBox, states: AccessibleStates.Checked | AccessibleStates.Mixed)));
        Assert.Equal(0, UiaMap.ToggleState(Node(AccessibleRole.CheckBox)));
        Assert.Equal(1, UiaMap.ExpandState(Node(AccessibleRole.TreeItem, states: AccessibleStates.Expandable | AccessibleStates.Expanded)));
        Assert.Equal(0, UiaMap.ExpandState(Node(AccessibleRole.TreeItem, states: AccessibleStates.Expandable)));
        Assert.Equal(3, UiaMap.ExpandState(Node(AccessibleRole.TreeItem)));
        Assert.True(UiaMap.IsSelected(Node(AccessibleRole.RadioButton, states: AccessibleStates.Checked)));
        Assert.True(UiaMap.IsSelected(Node(AccessibleRole.Option, states: AccessibleStates.Selected)));
        Assert.False(UiaMap.IsSelected(Node(AccessibleRole.Option)));
    }

    [Fact]
    public void ValuesHideAPasswordAndHonourReadOnly()
    {
        var field = Node(AccessibleRole.TextField, AccessibleActions.SetValue) with { Text = "secret" };
        Assert.Equal("secret", UiaMap.ValueText(field));
        Assert.Equal(string.Empty, UiaMap.ValueText(field with { States = AccessibleStates.Password }));
        Assert.False(UiaMap.IsValueReadOnly(field));
        Assert.True(UiaMap.IsValueReadOnly(field with { States = AccessibleStates.ReadOnly }));
        Assert.True(UiaMap.IsValueReadOnly(field with { Actions = AccessibleActions.None }));
    }

    [Fact]
    public void RangeWritesMustLieInsideTheRange()
    {
        var slider = Node(AccessibleRole.Slider) with { NumberValue = 3, Minimum = 0, Maximum = 10 };
        Assert.True(UiaMap.TryClampRange(slider, 7, out var v) && v == 7);
        Assert.False(UiaMap.TryClampRange(slider, 11, out _));
        Assert.False(UiaMap.TryClampRange(slider, double.NaN, out _));
        Assert.Equal(1, UiaMap.LargeChange(slider));
        Assert.Equal(0.1, UiaMap.SmallChange(slider), 6);
    }

    [Fact]
    public void OffscreenMeansNoAreaOrOutsideTheWindow()
    {
        Assert.False(UiaMap.IsOffscreen(Node(AccessibleRole.Button), 400, 300));
        Assert.True(UiaMap.IsOffscreen(Node(AccessibleRole.Button) with { Bounds = new(0, 0, 0, 20) }, 400, 300));
        Assert.True(UiaMap.IsOffscreen(Node(AccessibleRole.Button) with { Bounds = new(500, 10, 20, 20) }, 400, 300));
        Assert.True(UiaMap.IsOffscreen(Node(AccessibleRole.Button) with { Bounds = new(-30, 10, 20, 20) }, 400, 300));
    }

    [Fact]
    public void ABatchBecomesTheEventsAClientCanUse()
    {
        var tree = TestTree.Standard();
        var ops = UiaMap.Plan(
            [
                new(Kind.StructureChanged, 7),
                new(Kind.NameChanged, 2),
                new(Kind.ValueChanged, 4),
                new(Kind.ValueChanged, 3),
                new(Kind.StatesChanged, 5),
                new(Kind.SelectionChanged, 8),
                new(Kind.FocusChanged, 3),
                new(Kind.Announcement, 0, "Saved", AnnouncementPriority.Assertive),
                new(Kind.NameChanged, 99),
            ],
            tree);

        Assert.Contains(new UiaOp(UiaOpKind.Structure, 7), ops);
        Assert.Contains(new UiaOp(UiaOpKind.Property, 2, UiaMap.NameProperty, "Save"), ops);
        Assert.Contains(new UiaOp(UiaOpKind.Property, 4, UiaMap.RangeValueValueProperty, 3.0), ops);
        Assert.Contains(new UiaOp(UiaOpKind.Property, 3, UiaMap.ValueValueProperty, "Ada Lovelace"), ops);
        Assert.Contains(new UiaOp(UiaOpKind.Property, 5, UiaMap.ToggleStateProperty, 1), ops);
        Assert.Contains(new UiaOp(UiaOpKind.Property, 5, UiaMap.IsEnabledProperty, true), ops);
        Assert.Contains(new UiaOp(UiaOpKind.Property, 8, UiaMap.SelectionItemIsSelectedProperty, true), ops);
        Assert.Contains(new UiaOp(UiaOpKind.Selected, 8), ops);
        Assert.Contains(new UiaOp(UiaOpKind.Focus, 3), ops);
        Assert.Contains(new UiaOp(UiaOpKind.Notification, 1, Value: "Saved", Assertive: true), ops);
        Assert.DoesNotContain(ops, o => o.NodeId == 99);
    }

    [Fact]
    public void AnUnselectedOptionRaisesNoSelectedEvent()
    {
        var ops = UiaMap.Plan([new(Kind.SelectionChanged, 9)], TestTree.Standard());
        Assert.DoesNotContain(ops, o => o.Kind == UiaOpKind.Selected);
        Assert.Contains(new UiaOp(UiaOpKind.Property, 9, UiaMap.SelectionItemIsSelectedProperty, false), ops);
    }

    private static readonly int[] LiveIds = [20, 21, 22, 23, 24];

    private static TestTree LiveTree()
    {
        var t = new TestTree();
        t.Set(new AccessibleNode { Id = 1, Role = AccessibleRole.Document, Children = [20, 21, 22, 23, 24] });
        t.Set(new AccessibleNode { Id = 20, ParentId = 1, Role = AccessibleRole.Group, Name = "log", Live = AccessibleLive.Polite });
        t.Set(new AccessibleNode { Id = 21, ParentId = 1, Role = AccessibleRole.Group, Name = "urgent", Live = AccessibleLive.Assertive });
        t.Set(new AccessibleNode { Id = 22, ParentId = 1, Role = AccessibleRole.Status, Name = "status" });
        t.Set(new AccessibleNode { Id = 23, ParentId = 1, Role = AccessibleRole.Status, Name = "quiet", Live = AccessibleLive.Off });
        t.Set(new AccessibleNode { Id = 24, ParentId = 1, Role = AccessibleRole.Group, Name = "plain" });
        return t;
    }

    [Fact]
    public void TheLiveSettingFollowsAriaLiveThenTheRole()
    {
        var t = LiveTree();
        Assert.Equal([1, 2, 1, 0, 0], LiveIds.Select(i => UiaMap.LiveSetting(t.GetNode(i)!)));
        Assert.Equal(2, UiaMap.LiveSetting(new AccessibleNode { Id = 5, Role = AccessibleRole.Alert }));
    }

    [Fact]
    public void ALiveRegionChangeRaisesTheEventOnlyForLiveRegions()
    {
        var ops = UiaMap.Plan([new(Kind.LiveRegionChanged, 20), new(Kind.LiveRegionChanged, 22), new(Kind.LiveRegionChanged, 23), new(Kind.LiveRegionChanged, 24)], LiveTree());
        Assert.Equal([20, 22], ops.Where(o => o.Kind == UiaOpKind.LiveRegion).Select(o => o.NodeId));
        Assert.Equal(20024, UiaMap.LiveRegionChangedEvent);
    }

    [Fact]
    public void ALiveRegionKeepsItsChangeWhenItsParentsChildrenChanged()
    {
        var batch = AccessibilityBatch.Coalesce([new(Kind.StructureChanged, 1), new(Kind.LiveRegionChanged, 20), new(Kind.LiveRegionChanged, 20), new(Kind.NameChanged, 20)], LiveTree());
        Assert.Single(batch, n => n.Kind == Kind.LiveRegionChanged);
        Assert.DoesNotContain(batch, n => n.Kind == Kind.NameChanged);
    }

    [Fact]
    public void ALiveSettingChangeIsAStatePropertyChange()
    {
        var ops = UiaMap.Plan([new(Kind.StatesChanged, 21)], LiveTree());
        Assert.Contains(new UiaOp(UiaOpKind.Property, 21, UiaMap.LiveSettingProperty, 2), ops);
    }
}
