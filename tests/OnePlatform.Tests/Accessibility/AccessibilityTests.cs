using OnePlatform.Accessibility;
using OnePlatform.Cocoa;
using Kind = OnePlatform.Accessibility.AccessibilityNotificationKind;

namespace OnePlatform.Tests;

/// <summary>The platform-neutral parts of window accessibility: the node model, change batching and the role table.</summary>
public class AccessibilityTests
{
    private sealed class Recorder : IAccessibilityPlatform
    {
        public List<IReadOnlyList<AccessibilityNotification>> Batches { get; } = [];

        public int ProviderChanges { get; private set; }

        public bool Disposed { get; private set; }

        public void ProviderChanged(IAccessibilityProvider? provider) => ProviderChanges++;

        public void Post(IReadOnlyList<AccessibilityNotification> batch) => Batches.Add(batch);

        public void Dispose() => Disposed = true;
    }

    private static (WindowAccessibility Access, Recorder Platform, TestTree Tree, PlatformApp App) Make()
    {
        var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless });
        var window = app.CreateWindow(new WindowOptions { Title = "a11y" });
        var platform = new Recorder();
        var tree = TestTree.Standard();
        var access = new WindowAccessibility(window, _ => platform) { };
        access.Provider = tree;
        return (access, platform, tree, app);
    }

    private static AccessibilityNotification N(Kind kind, int id) => new(kind, id);

    [Fact]
    public void AWindowWithoutABridgeKeepsTheProviderAndSaysItIsUnsupported()
    {
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless });
        var window = app.CreateWindow(new WindowOptions());
        var a = window.Accessibility;
        Assert.Same(a, window.Accessibility);
        Assert.False(a.IsSupported);
        var tree = TestTree.Standard();
        a.Provider = tree;
        Assert.Same(tree, a.Provider);
        Assert.False(a.IsActive);
        a.NotifyNameChanged(2);
        a.Flush();
        Assert.Equal(0, tree.NodeCalls);
    }

    [Fact]
    public void NothingIsAskedOfTheProviderUntilASystemClientAsks()
    {
        var (access, platform, tree, app) = Make();
        using (app)
        {
            Assert.Equal(1, platform.ProviderChanges);
            access.NotifyNameChanged(2);
            access.NotifyStructureChanged(1);
            access.Announce("hello");
            access.Flush();
            Assert.Empty(platform.Batches);
            Assert.Equal(0, tree.NodeCalls);
            Assert.False(access.IsActive);

            var activated = 0;
            access.Activated += () => activated++;
            access.MarkActive();
            access.MarkActive();
            Assert.True(access.IsActive);
            Assert.Equal(1, activated);

            access.NotifyNameChanged(2);
            access.Flush();
            Assert.Single(platform.Batches);

            // A new provider starts again from "not asked".
            access.Provider = TestTree.Standard();
            Assert.False(access.IsActive);
            Assert.Equal(2, platform.ProviderChanges);
        }
    }

    [Fact]
    public void FlushSendsOneMergedBatchAndEmptiesTheQueue()
    {
        var (access, platform, _, app) = Make();
        using (app)
        {
            access.MarkActive();
            access.NotifyValueChanged(3);
            access.NotifyValueChanged(3);
            access.NotifyNameChanged(2);
            access.NotifyFocusChanged(2);
            access.NotifyFocusChanged(3);
            access.Announce("one");
            access.Announce("two", AnnouncementPriority.Assertive);
            access.Flush();
            access.Flush();

            var batch = Assert.Single(platform.Batches);
            Assert.Equal(
                [N(Kind.NameChanged, 2), N(Kind.ValueChanged, 3), N(Kind.FocusChanged, 3),
                 new(Kind.Announcement, 0, "one"), new(Kind.Announcement, 0, "two", AnnouncementPriority.Assertive)],
                batch);
        }
    }

    [Fact]
    public void AStructureChangeCoversTheChangesOfNodesUnderIt()
    {
        var (access, platform, _, app) = Make();
        using (app)
        {
            access.MarkActive();
            access.NotifyNameChanged(8);       // under 7
            access.NotifyValueChanged(2);      // under the root
            access.NotifyStructureChanged(7);
            access.NotifyStructureChanged(9);  // under 7: covered by it
            access.NotifyNameChanged(7);       // 7 itself: its own change still counts
            access.Flush();

            Assert.Equal([N(Kind.StructureChanged, 7), N(Kind.NameChanged, 7), N(Kind.ValueChanged, 2)], Assert.Single(platform.Batches));

            access.NotifyStructureChanged(1);
            access.NotifyStructureChanged(7);
            access.NotifyValueChanged(2);
            access.Flush();
            Assert.Equal([N(Kind.StructureChanged, 1)], platform.Batches[1]);
        }
    }

    [Fact]
    public void ClosingTheWindowDetachesThePlatform()
    {
        var (access, platform, _, app) = Make();
        using (app)
        {
            access.MarkActive();
            access.Detach();
            Assert.True(platform.Disposed);
            Assert.Null(access.Provider);
            Assert.False(access.IsActive);
        }
    }

    [Fact]
    public void RectanglesContainTheirLeftAndTopEdgesButNotTheRightAndBottom()
    {
        var r = new AccessibleRect(10, 20, 30, 40);
        Assert.True(r.Contains(10, 20));
        Assert.True(r.Contains(39.9f, 59.9f));
        Assert.False(r.Contains(40, 30));
        Assert.False(r.Contains(20, 60));
        Assert.False(r.Contains(9, 30));
    }

    [Fact]
    public void ANodeSaysWhetherItHasARange()
    {
        Assert.False(new AccessibleNode { Id = 1 }.HasRange);
        Assert.True(new AccessibleNode { Id = 1, NumberValue = 0 }.HasRange);
    }

    [Theory]
    [InlineData(AccessibleRole.Button, "AXButton", null)]
    [InlineData(AccessibleRole.Link, "AXLink", null)]
    [InlineData(AccessibleRole.CheckBox, "AXCheckBox", null)]
    [InlineData(AccessibleRole.Switch, "AXCheckBox", "AXSwitch")]
    [InlineData(AccessibleRole.ToggleButton, "AXCheckBox", "AXToggle")]
    [InlineData(AccessibleRole.MenuButton, "AXPopUpButton", null)]
    [InlineData(AccessibleRole.RadioButton, "AXRadioButton", null)]
    [InlineData(AccessibleRole.RadioGroup, "AXRadioGroup", null)]
    [InlineData(AccessibleRole.TextField, "AXTextField", null)]
    [InlineData(AccessibleRole.TextArea, "AXTextArea", null)]
    [InlineData(AccessibleRole.SearchField, "AXTextField", "AXSearchField")]
    [InlineData(AccessibleRole.ComboBox, "AXPopUpButton", null)]
    [InlineData(AccessibleRole.ListBox, "AXList", null)]
    [InlineData(AccessibleRole.List, "AXList", "AXContentList")]
    [InlineData(AccessibleRole.Option, "AXStaticText", null)]
    [InlineData(AccessibleRole.Slider, "AXSlider", null)]
    [InlineData(AccessibleRole.SpinButton, "AXIncrementor", null)]
    [InlineData(AccessibleRole.ProgressBar, "AXProgressIndicator", null)]
    [InlineData(AccessibleRole.Meter, "AXLevelIndicator", "AXMeter")]
    [InlineData(AccessibleRole.Tab, "AXRadioButton", "AXTabButton")]
    [InlineData(AccessibleRole.TabList, "AXTabGroup", null)]
    [InlineData(AccessibleRole.TabPanel, "AXGroup", "AXTabPanel")]
    [InlineData(AccessibleRole.Table, "AXTable", null)]
    [InlineData(AccessibleRole.Row, "AXRow", null)]
    [InlineData(AccessibleRole.Cell, "AXCell", null)]
    [InlineData(AccessibleRole.Tree, "AXOutline", null)]
    [InlineData(AccessibleRole.TreeItem, "AXRow", "AXOutlineRow")]
    [InlineData(AccessibleRole.Menu, "AXMenu", null)]
    [InlineData(AccessibleRole.MenuBar, "AXMenuBar", null)]
    [InlineData(AccessibleRole.MenuItemCheckBox, "AXMenuItem", null)]
    [InlineData(AccessibleRole.Toolbar, "AXToolbar", null)]
    [InlineData(AccessibleRole.Separator, "AXSplitter", null)]
    [InlineData(AccessibleRole.ScrollBar, "AXScrollBar", null)]
    [InlineData(AccessibleRole.Heading, "AXHeading", null)]
    [InlineData(AccessibleRole.Image, "AXImage", null)]
    [InlineData(AccessibleRole.StaticText, "AXStaticText", null)]
    [InlineData(AccessibleRole.Dialog, "AXGroup", "AXApplicationDialog")]
    [InlineData(AccessibleRole.Alert, "AXGroup", "AXApplicationAlert")]
    [InlineData(AccessibleRole.Status, "AXGroup", "AXApplicationStatus")]
    [InlineData(AccessibleRole.Main, "AXGroup", "AXLandmarkMain")]
    [InlineData(AccessibleRole.Generic, "AXGroup", null)]
    [InlineData(AccessibleRole.Document, "AXGroup", "AXDocument")]
    public void RolesMapToTheAxRolesOfTheCoreMappingTable(AccessibleRole role, string ax, string? subrole)
    {
        var (r, s) = CocoaAccessibilityMap.Map(new AccessibleNode { Id = 1, Role = role });
        Assert.Equal(ax, r);
        Assert.Equal(subrole, s);
    }

    [Fact]
    public void ADropDownListIsAPopUpButtonOfMenuItemsAndAnEditableComboBoxStaysOne()
    {
        var list = new AccessibleNode { Id = 1, Role = AccessibleRole.ComboBox, Value = "Free" };
        var option = new AccessibleNode { Id = 2, ParentId = 1, Role = AccessibleRole.Option, Name = "Free" };
        Assert.Equal(("AXPopUpButton", null), CocoaAccessibilityMap.Map(list));
        Assert.Equal(("AXMenuItem", null), CocoaAccessibilityMap.Map(option, list));
        Assert.Equal(("AXStaticText", null), CocoaAccessibilityMap.Map(option, new AccessibleNode { Id = 3, Role = AccessibleRole.ListBox }));

        var editable = list with { Text = "Fr" };
        Assert.Equal(("AXComboBox", null), CocoaAccessibilityMap.Map(editable));
        Assert.Equal(("AXStaticText", null), CocoaAccessibilityMap.Map(option, editable));
    }

    [Fact]
    public void EveryRoleHasAnAxRoleAndAMultilineFieldIsATextArea()
    {
        foreach (var role in Enum.GetValues<AccessibleRole>())
        {
            Assert.StartsWith("AX", CocoaAccessibilityMap.Map(new AccessibleNode { Id = 1, Role = role }).Role);
        }

        Assert.Equal("AXTextArea", CocoaAccessibilityMap.Map(new AccessibleNode { Id = 1, Role = AccessibleRole.TextField, States = AccessibleStates.Multiline }).Role);
        Assert.Equal(2, CocoaAccessibilityMap.CheckValue(AccessibleStates.Mixed | AccessibleStates.Checked));
        Assert.Equal(1, CocoaAccessibilityMap.CheckValue(AccessibleStates.Checked));
        Assert.Equal(0, CocoaAccessibilityMap.CheckValue(AccessibleStates.Focusable));
        Assert.Equal(3, CocoaAccessibilityMap.ClassKind(AccessibleActions.Press | AccessibleActions.Increment));
        Assert.Equal(0, CocoaAccessibilityMap.ClassKind(AccessibleActions.Focus | AccessibleActions.SetValue));
    }
}
