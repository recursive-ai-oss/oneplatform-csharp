using OnePlatform.Accessibility;
using OnePlatform.Cocoa;

namespace OnePlatform.Tests;

/// <summary>
/// The NSAccessibility bridge on a Mac, queried from inside the process: the tests send the protocol's messages to the window's content
/// view and to the elements it returns, as the system does for an assistive technology, so no Accessibility permission is involved.
/// Each test opens its own window and closes it again.
/// </summary>
[Collection("cocoa")]
public class CocoaAccessibilityTests
{
    private static bool OnMac => OperatingSystem.IsMacOS() && ObjC.IsSupported;

    private sealed class Rig : IDisposable
    {
        public Rig(TestTree? tree = null)
        {
            App = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Cocoa, EnableGamepadDevices = false });
            Window = (CocoaWindow)App.CreateWindow(new WindowOptions { Title = "accessibility test", Width = 480, Height = 360 });
            Tree = tree ?? TestTree.Standard(480, 360);
            Window.Accessibility.Provider = Tree;
            App.PumpEvents();
        }

        public PlatformApp App { get; }

        public CocoaWindow Window { get; }

        public TestTree Tree { get; }

        public nint View => Window.ViewObject;

        public CocoaAccessibility Bridge => Window.AccessibilityBridge!;

        public void Dispose() => App.Dispose();
    }

    private static readonly int[] RootChildIds = [2, 3, 4, 5, 6, 7];

    private static nint Send(nint o, string sel) => Msg.Obj(o, ObjC.Sel(sel));

    private static string[] Strings(nint array)
    {
        var n = array == 0 ? 0 : (int)Msg.UL(array, ObjC.Sel("count"));
        return [.. Enumerable.Range(0, n).Select(i => ObjC.ToManaged(Msg.Obj(array, ObjC.Sel("objectAtIndex:"), (nuint)i)))];
    }

    private static string Text(nint o, string sel) => ObjC.ToManaged(Send(o, sel));

    private static bool Flag(nint o, string sel) => Msg.Flag(o, ObjC.Sel(sel)) != 0;

    private static nint[] Children(nint o)
    {
        var arr = Send(o, "accessibilityChildren");
        if (arr == 0)
        {
            return [];
        }

        var n = (int)Msg.UL(arr, ObjC.Sel("count"));
        return [.. Enumerable.Range(0, n).Select(i => Msg.Obj(arr, ObjC.Sel("objectAtIndex:"), (nuint)i))];
    }

    // The independent expectation for a node's frame: where the window's content area is on screen, and flipped (AppKit's screen starts at the bottom).
    private static CGRect Expected(Rig r, AccessibleRect b)
    {
        var frame = Msg.Ret<CGRect>(r.Window.WindowObject, ObjC.Sel("frame"));
        var content = Msg.Ret<CGRect, CGRect>(r.Window.WindowObject, ObjC.Sel("contentRectForFrameRect:"), frame);
        var s = r.Window.Scale;
        return new CGRect
        {
            Origin = new CGPoint { X = content.Origin.X + b.X / s, Y = content.Origin.Y + content.Size.Height - (b.Y + b.Height) / s },
            Size = new CGSize { Width = b.Width / s, Height = b.Height / s },
        };
    }

    [Fact]
    public void HeadingLevelRequiredPlaceholderAndDropDownListsAreAnsweredAsAClientAsksForThem() => MainThread.Run(() =>
    {
        Assert.SkipUnless(OnMac && LiveDesktop.Enabled, LiveDesktop.Reason);
        var tree = new TestTree { Width = 480, Height = 360 };
        tree.Set(new AccessibleNode { Id = 1, Role = AccessibleRole.Document, Name = "Page", Bounds = new(0, 0, 480, 360), Children = [2, 3, 4] });
        tree.Set(new AccessibleNode { Id = 2, ParentId = 1, Role = AccessibleRole.Heading, Name = "Notes", Level = 2, Bounds = new(0, 0, 100, 20) });
        tree.Set(new AccessibleNode
        {
            Id = 3, ParentId = 1, Role = AccessibleRole.TextField, Name = "Email", Placeholder = "name@example.com", Text = "", States = AccessibleStates.Required,
            Bounds = new(0, 30, 200, 20),
        });
        tree.Set(new AccessibleNode { Id = 4, ParentId = 1, Role = AccessibleRole.ComboBox, Name = "Plan", Value = "Free", Bounds = new(0, 60, 100, 20), Children = [5, 6] });
        tree.Set(new AccessibleNode { Id = 5, ParentId = 4, Role = AccessibleRole.Option, Name = "Free", States = AccessibleStates.Selected, Bounds = new(0, 60, 100, 20) });
        tree.Set(new AccessibleNode { Id = 6, ParentId = 4, Role = AccessibleRole.Option, Name = "Pro", Bounds = new(0, 80, 100, 20) });
        using var r = new Rig(tree);
        using var pool = new Pool();
        Assert.True(Flag(r.View, "isAccessibilityElement"));
        var kids = Children(r.View);
        var heading = kids[0];
        var field = kids[1];
        var plan = kids[2];

        string[] Names(nint e) => Strings(Send(e, "accessibilityAttributeNames"));
        nint Attr(nint e, string name) => Msg.Obj(e, ObjC.Sel("accessibilityAttributeValue:"), ObjC.NSString(name));

        Assert.Contains("AXHeadingLevel", Names(heading));
        Assert.Contains("AXRole", Names(heading));
        Assert.Equal(2, (int)Msg.Obj(Attr(heading, "AXHeadingLevel"), ObjC.Sel("integerValue")));
        Assert.Equal(2, (int)Msg.Obj(Send(heading, "accessibilityValue"), ObjC.Sel("integerValue")));
        Assert.Equal("AXHeading", ObjC.ToManaged(Send(heading, "accessibilityRole")));

        Assert.Contains("AXRequired", Names(field));
        Assert.Contains("AXPlaceholderValue", Names(field));
        Assert.Equal(1, (int)Msg.Obj(Attr(field, "AXRequired"), ObjC.Sel("intValue")));
        Assert.Equal("name@example.com", ObjC.ToManaged(Attr(field, "AXPlaceholderValue")));
        Assert.DoesNotContain("AXRequired", Names(heading));

        Assert.Equal("AXPopUpButton", ObjC.ToManaged(Send(plan, "accessibilityRole")));
        var items = Children(plan);
        Assert.Equal(2, items.Length);
        Assert.Equal("AXMenuItem", ObjC.ToManaged(Send(items[0], "accessibilityRole")));
        Assert.True(Flag(items[0], "isAccessibilitySelected"));
        Assert.False(Flag(items[1], "isAccessibilitySelected"));
    });

    [Fact]
    public void NothingIsBuiltUntilASystemClientAsks() => MainThread.Run(() =>
    {
        Assert.SkipUnless(OnMac && LiveDesktop.Enabled, LiveDesktop.Reason);
        using var r = new Rig();
        Assert.True(r.Window.Accessibility.IsSupported);
        Assert.False(r.Window.Accessibility.IsActive);
        Assert.Empty(r.Bridge.MaterializedIds);
        Assert.Equal(0, r.Tree.NodeCalls);
        r.Bridge.Posted = [];

        r.Window.Accessibility.NotifyNameChanged(2);
        r.Window.Accessibility.Announce("not yet");
        r.Window.Accessibility.Flush();
        r.App.PumpEvents();
        Assert.Empty(r.Bridge.Posted);
        Assert.Equal(0, r.Tree.NodeCalls);

        using var pool = new Pool();
        Assert.True(Flag(r.View, "isAccessibilityElement"));
        Assert.True(r.Window.Accessibility.IsActive);
    });

    [Fact]
    public void TheContentViewShowsTheRootAndItsChildrenAsElements() => MainThread.Run(() =>
    {
        Assert.SkipUnless(OnMac && LiveDesktop.Enabled, LiveDesktop.Reason);
        using var r = new Rig();
        using var pool = new Pool();
        Assert.True(Flag(r.View, "isAccessibilityElement"));
        Assert.Equal("AXGroup", Text(r.View, "accessibilityRole"));
        Assert.Equal("AXDocument", Text(r.View, "accessibilitySubrole"));
        Assert.Equal("Test window", Text(r.View, "accessibilityLabel"));

        var kids = Children(r.View);
        Assert.Equal(6, kids.Length);
        Assert.Equal(["AXButton", "AXTextField", "AXSlider", "AXCheckBox", "AXCheckBox", "AXGroup"], kids.Select(k => Text(k, "accessibilityRole")));
        Assert.Equal([null, null, null, null, "AXSwitch", "AXApplicationGroup"], kids.Select(k => Send(k, "accessibilitySubrole") is var s and not 0 ? ObjC.ToManaged(s) : null));
        Assert.Equal(["Save", "Name", "Volume", "Remember", "Dark", "Options"], kids.Select(k => Text(k, "accessibilityLabel")));
        Assert.Equal("Saves the file", Text(kids[0], "accessibilityHelp"));

        // The group's own children, and the way back up.
        var options = Children(kids[5]);
        Assert.Equal(2, options.Length);
        Assert.Equal(["One", "Two"], options.Select(o => Text(o, "accessibilityLabel")));
        Assert.Equal(kids[5], Send(options[0], "accessibilityParent"));
        Assert.Equal(r.View, Send(kids[0], "accessibilityParent"));
        Assert.Equal(r.Window.WindowObject, Send(kids[0], "accessibilityWindow"));
        Assert.True(Flag(options[0], "isAccessibilitySelected"));
        Assert.False(Flag(options[1], "isAccessibilitySelected"));
        Assert.True(Flag(kids[0], "isAccessibilityEnabled"));
        Assert.Equal("oneplatform-2", Text(kids[0], "accessibilityIdentifier"));
        Assert.Empty(Children(kids[0]));
    });

    [Fact]
    public void APasswordFieldIsASecureTextFieldWithABulletValueThatTakesASet() => MainThread.Run(() =>
    {
        Assert.SkipUnless(OnMac && LiveDesktop.Enabled, LiveDesktop.Reason);
        using var r = new Rig();
        r.Tree.Set(new AccessibleNode { Id = 10, ParentId = 1, Role = AccessibleRole.TextField, Name = "Password", Text = "hunter2", States = AccessibleStates.Password | AccessibleStates.Focusable, Actions = AccessibleActions.SetValue | AccessibleActions.Focus, Bounds = new(20, 300, 200, 30) });
        r.Tree.Update(1, n => n with { Children = [.. n.Children, 10] });
        using var pool = new Pool();
        var pw = Children(r.View)[^1];
        Assert.Equal("AXTextField", Text(pw, "accessibilityRole"));
        Assert.Equal("AXSecureTextField", Text(pw, "accessibilitySubrole"));
        // What an assistive technology reads is bullets, never the secret, and no selected text.
        Assert.Equal(new string('\u2022', 7), Text(pw, "accessibilityValue"));
        Assert.Equal(0, Send(pw, "accessibilitySelectedText"));
        Assert.Equal(new string('\u2022', 3), ObjC.ToManaged(Msg.Obj(pw, ObjC.Sel("accessibilityStringForRange:"), (nuint)0, (nuint)3)));
        // A password manager sets the value; the app receives the text.
        Msg.Void(pw, ObjC.Sel("setAccessibilityValue:"), ObjC.NSString("correct horse"));
        Assert.Equal((10, AccessibleAction.SetValue, "correct horse"), (r.Tree.Performed[^1].Id, r.Tree.Performed[^1].Action, r.Tree.Performed[^1].Args.Text));

        // The view reports the content type of the focused field, and none while no field is active.
        Assert.Equal(0, Send(r.View, "contentType"));
        r.Window.SetTextInput(true, new TextInputOptions { Keyboard = KeyboardType.Password }, 20, 300, 2, 30);
        var type = Send(r.View, "contentType");
        Assert.NotEqual(0, type);
        Assert.Equal("password", ObjC.ToManaged(type).ToLowerInvariant());
        Assert.True(r.Window.Autofill.Supports(AutofillHint.Username));
        Assert.True(r.Window.Autofill.Support.HasFlag(AutofillSupport.Accessibility));
    });

    [Fact]
    public void ValuesAreNumbersForRangesAndChecksAndStringsForFields() => MainThread.Run(() =>
    {
        Assert.SkipUnless(OnMac && LiveDesktop.Enabled, LiveDesktop.Reason);
        using var r = new Rig();
        using var pool = new Pool();
        var kids = Children(r.View);
        var (field, slider, check, sw) = (kids[1], kids[2], kids[3], kids[4]);

        Assert.Equal("Ada Lovelace", Text(field, "accessibilityValue"));
        Assert.Equal(3.0, Msg.Dbl(Send(slider, "accessibilityValue"), ObjC.Sel("doubleValue")));
        Assert.Equal(0.0, Msg.Dbl(Send(slider, "accessibilityMinValue"), ObjC.Sel("doubleValue")));
        Assert.Equal(10.0, Msg.Dbl(Send(slider, "accessibilityMaxValue"), ObjC.Sel("doubleValue")));
        Assert.Equal(1.0, Msg.Dbl(Send(check, "accessibilityValue"), ObjC.Sel("doubleValue")));
        Assert.Equal(0.0, Msg.Dbl(Send(sw, "accessibilityValue"), ObjC.Sel("doubleValue")));

        r.Tree.Update(6, n => n with { States = AccessibleStates.Mixed | AccessibleStates.Checked });
        Assert.Equal(2.0, Msg.Dbl(Send(sw, "accessibilityValue"), ObjC.Sel("doubleValue")));

        // Text: counted and cut in UTF-16 units, the selection as a range.
        Assert.Equal(12, (int)Send(field, "accessibilityNumberOfCharacters"));
        var range = Msg.Ret<NSRange>(field, ObjC.Sel("accessibilitySelectedTextRange"));
        Assert.Equal((4UL, 3UL), ((ulong)range.Location, (ulong)range.Length));
        Assert.Equal("Lov", Text(field, "accessibilitySelectedText"));
        Assert.Equal("Lovelace", ObjC.ToManaged(Msg.Obj(field, ObjC.Sel("accessibilityStringForRange:"), (nuint)4, (nuint)100)));
        Assert.Equal(0, (int)Msg.Obj(field, ObjC.Sel("accessibilityStringForRange:"), (nuint)99, (nuint)1));
    });

    [Fact]
    public void FramesAreInScreenCoordinates() => MainThread.Run(() =>
    {
        Assert.SkipUnless(OnMac && LiveDesktop.Enabled, LiveDesktop.Reason);
        using var r = new Rig();
        using var pool = new Pool();
        foreach (var (k, id) in Children(r.View).Zip(RootChildIds))
        {
            var got = Msg.Ret<CGRect>(k, ObjC.Sel("accessibilityFrame"));
            var want = Expected(r, r.Tree.GetNode(id)!.Bounds);
            Assert.Equal(want.Origin.X, got.Origin.X, 0.5);
            Assert.Equal(want.Origin.Y, got.Origin.Y, 0.5);
            Assert.Equal(want.Size.Width, got.Size.Width, 0.5);
            Assert.Equal(want.Size.Height, got.Size.Height, 0.5);
        }

        // A lower node sits lower on the screen, which is a smaller y.
        var kids = Children(r.View);
        Assert.True(Msg.Ret<CGRect>(kids[0], ObjC.Sel("accessibilityFrame")).Origin.Y > Msg.Ret<CGRect>(kids[1], ObjC.Sel("accessibilityFrame")).Origin.Y);
    });

    [Fact]
    public void HitTestFindsTheDeepestElementAndFallsBackToTheView() => MainThread.Run(() =>
    {
        Assert.SkipUnless(OnMac && LiveDesktop.Enabled, LiveDesktop.Reason);
        using var r = new Rig();
        using var pool = new Pool();
        var kids = Children(r.View);
        var options = Children(kids[5]);

        CGPoint Centre(int id)
        {
            var f = Expected(r, r.Tree.GetNode(id)!.Bounds);
            return new CGPoint { X = f.Origin.X + f.Size.Width / 2, Y = f.Origin.Y + f.Size.Height / 2 };
        }

        Assert.Equal(kids[0], Msg.Obj(r.View, ObjC.Sel("accessibilityHitTest:"), Centre(2)));
        Assert.Equal(options[1], Msg.Obj(r.View, ObjC.Sel("accessibilityHitTest:"), Centre(9)));
        Assert.Equal(kids[2], Msg.Obj(kids[0], ObjC.Sel("accessibilityHitTest:"), Centre(4)));

        // A point in the root and no child: the root is the view itself.
        var f = Expected(r, new AccessibleRect(300, 20, 10, 10));
        Assert.Equal(r.View, Msg.Obj(r.View, ObjC.Sel("accessibilityHitTest:"), new CGPoint { X = f.Origin.X, Y = f.Origin.Y }));
    });

    [Fact]
    public void FocusIsReadAndSetThroughTheElements() => MainThread.Run(() =>
    {
        Assert.SkipUnless(OnMac && LiveDesktop.Enabled, LiveDesktop.Reason);
        using var r = new Rig();
        using var pool = new Pool();
        var kids = Children(r.View);
        Assert.Equal(r.View, Send(r.View, "accessibilityFocusedUIElement"));

        r.Tree.FocusedId = 3;
        Assert.Equal(kids[1], Send(r.View, "accessibilityFocusedUIElement"));
        Assert.True(Flag(kids[1], "isAccessibilityFocused"));
        Assert.False(Flag(kids[0], "isAccessibilityFocused"));

        Msg.Void(kids[0], ObjC.Sel("setAccessibilityFocused:"), (byte)1);
        Assert.Equal((2, AccessibleAction.Focus), (r.Tree.Performed[^1].Id, r.Tree.Performed[^1].Action));
        Assert.Equal(kids[0], Send(r.View, "accessibilityFocusedUIElement"));
    });

    [Fact]
    public void ActionsReachTheProviderAndOnlyNodesThatOfferThemAdvertiseThem() => MainThread.Run(() =>
    {
        Assert.SkipUnless(OnMac && LiveDesktop.Enabled, LiveDesktop.Reason);
        using var r = new Rig();
        using var pool = new Pool();
        var kids = Children(r.View);
        var (button, field, slider, check) = (kids[0], kids[1], kids[2], kids[3]);

        // Which actions an element advertises to a client follows from the class: only those made for press or adjust nodes override the
        // methods. (The out-of-process client run in the report shows the system's own list.)
        nint Imp(nint o, string sel) => Msg.Obj(o, ObjC.Sel("methodForSelector:"), ObjC.Sel(sel));
        Assert.Equal(Imp(button, "accessibilityPerformPress"), Imp(check, "accessibilityPerformPress"));
        Assert.NotEqual(Imp(field, "accessibilityPerformPress"), Imp(button, "accessibilityPerformPress"));
        Assert.Equal(Imp(field, "accessibilityPerformPress"), Imp(slider, "accessibilityPerformPress"));
        Assert.Equal(Imp(field, "accessibilityPerformIncrement"), Imp(button, "accessibilityPerformIncrement"));
        Assert.NotEqual(Imp(field, "accessibilityPerformIncrement"), Imp(slider, "accessibilityPerformIncrement"));
        Assert.NotEqual(Imp(field, "accessibilityPerformDecrement"), Imp(slider, "accessibilityPerformDecrement"));

        // The name-based protocol lists and performs exactly what the node offers, and nothing else reaches the provider.
        Assert.Equal(["AXPress"], Strings(Send(button, "accessibilityActionNames")));
        Assert.Equal(["AXIncrement", "AXDecrement"], Strings(Send(slider, "accessibilityActionNames")));
        Assert.Empty(Strings(Send(field, "accessibilityActionNames")));
        // A press is answered at once and runs on the app thread when the loop next turns.
        var before = r.Tree.Performed.Count;
        Msg.Void(check, ObjC.Sel("accessibilityPerformAction:"), ObjC.NSString("AXPress"));
        Assert.Equal(before, r.Tree.Performed.Count);
        r.App.PumpEvents();
        Assert.Equal((5, AccessibleAction.Press), (r.Tree.Performed[^1].Id, r.Tree.Performed[^1].Action));
        var calls = r.Tree.Performed.Count;
        Msg.Void(field, ObjC.Sel("accessibilityPerformAction:"), ObjC.NSString("AXPress"));
        Msg.Void(slider, ObjC.Sel("accessibilityPerformAction:"), ObjC.NSString("AXPress"));
        r.App.PumpEvents();
        Assert.Equal(calls, r.Tree.Performed.Count);

        Assert.True(Flag(button, "accessibilityPerformPress"));
        Assert.Equal(calls, r.Tree.Performed.Count);
        r.App.PumpEvents();
        Assert.Equal((2, AccessibleAction.Press), (r.Tree.Performed[^1].Id, r.Tree.Performed[^1].Action));
        Assert.True(Flag(slider, "accessibilityPerformIncrement"));
        Assert.Equal((4, AccessibleAction.Increment), (r.Tree.Performed[^1].Id, r.Tree.Performed[^1].Action));
        Assert.True(Flag(slider, "accessibilityPerformDecrement"));
        Assert.Equal(AccessibleAction.Decrement, r.Tree.Performed[^1].Action);

        Msg.Void(slider, ObjC.Sel("setAccessibilityValue:"), Msg.Obj(ObjC.Class("NSNumber"), ObjC.Sel("numberWithDouble:"), 7.5));
        Assert.Equal(7.5, r.Tree.Performed[^1].Args.Number);
        Msg.Void(field, ObjC.Sel("setAccessibilityValue:"), ObjC.NSString("Grace"));
        Assert.Equal((3, AccessibleAction.SetValue, "Grace"), (r.Tree.Performed[^1].Id, r.Tree.Performed[^1].Action, r.Tree.Performed[^1].Args.Text));

        // A range from outside is clamped to the text before the provider sees it.
        Msg.Void(field, ObjC.Sel("setAccessibilitySelectedTextRange:"), (nuint)5, (nuint)1000);
        Assert.Equal((AccessibleAction.SetSelection, 5, 12), (r.Tree.Performed[^1].Action, r.Tree.Performed[^1].Args.Start, r.Tree.Performed[^1].Args.End));
        Msg.Void(field, ObjC.Sel("setAccessibilitySelectedTextRange:"), (nuint)900, (nuint)1);
        Assert.Equal((12, 12), (r.Tree.Performed[^1].Args.Start, r.Tree.Performed[^1].Args.End));
    });

    [Fact]
    public void ElementsStayTheSameObjectForANodeIdAcrossUpdates() => MainThread.Run(() =>
    {
        Assert.SkipUnless(OnMac && LiveDesktop.Enabled, LiveDesktop.Reason);
        using var r = new Rig();
        using var pool = new Pool();
        var before = Children(r.View);

        r.Tree.Update(2, n => n with { Name = "Save as" });
        r.Tree.Set(new AccessibleNode { Id = 10, ParentId = 1, Role = AccessibleRole.Button, Name = "New", Bounds = new(300, 20, 50, 40) });
        r.Tree.Update(1, n => n with { Children = [.. n.Children, 10] });
        var after = Children(r.View);

        Assert.Equal(7, after.Length);
        Assert.Equal(before, after.Take(6));
        Assert.Equal("Save as", Text(after[0], "accessibilityLabel"));
        Assert.Equal("New", Text(after[6], "accessibilityLabel"));

        // A node that gains an action gets an element that advertises it; the rest are untouched.
        var plain = after[6];
        r.Tree.Update(10, n => n with { Actions = AccessibleActions.Press });
        var rebuilt = Children(r.View)[6];
        Assert.NotEqual(plain, rebuilt);
        Assert.True(Msg.Flag(rebuilt, ObjC.Sel("respondsToSelector:"), ObjC.Sel("accessibilityPerformPress")) != 0);
        Assert.Equal(before, Children(r.View).Take(6));
    });

    [Fact]
    public void NotificationsAreBatchedPostedForKnownElementsAndElementsOfRemovedNodesAreDestroyed() => MainThread.Run(() =>
    {
        Assert.SkipUnless(OnMac && LiveDesktop.Enabled, LiveDesktop.Reason);
        using var r = new Rig();
        using var pool = new Pool();
        var a = r.Window.Accessibility;
        var kids = Children(r.View);   // materialises 2..7 and activates
        Assert.Equal([2, 3, 4, 5, 6, 7], r.Bridge.MaterializedIds.Order());
        r.Bridge.Posted = [];

        a.NotifyNameChanged(2);
        a.NotifyNameChanged(2);
        a.NotifyValueChanged(4);
        a.NotifyNameChanged(8);        // never asked about: no client can know it
        a.NotifySelectionChanged(3);
        a.NotifyFocusChanged(3);
        a.Announce("Saved", AnnouncementPriority.Assertive);
        Assert.Empty(r.Bridge.Posted);
        a.Flush();

        Assert.Equal(
            [("AXTitleChanged", 2, (string?)null), ("AXValueChanged", 4, null), ("AXSelectedTextChanged", 3, null), ("AXFocusedUIElementChanged", 3, null), ("AXAnnouncementRequested", 0, "Saved")],
            r.Bridge.Posted);

        // Removing a node and telling the window posts the structure change on its parent and destroys the node's element.
        r.Bridge.Posted = [];
        r.Tree.Remove(5);
        a.NotifyStructureChanged(1);
        a.Flush();
        Assert.Contains(("AXLayoutChanged", 1, (string?)null), r.Bridge.Posted);
        Assert.Contains(("AXUIElementDestroyed", 5, (string?)null), r.Bridge.Posted);
        Assert.DoesNotContain(5, r.Bridge.MaterializedIds);
        Assert.Equal(5, Children(r.View).Length);

        r.Bridge.Posted = [];
        r.Tree.Update(6, n => n with { States = AccessibleStates.Checked });
        a.NotifyStatesChanged(6);
        a.Flush();
        Assert.Equal([("AXValueChanged", 6, (string?)null)], r.Bridge.Posted);
    });

    [Fact]
    public void AWindowWithoutAProviderAnswersLikeAPlainView() => MainThread.Run(() =>
    {
        Assert.SkipUnless(OnMac && LiveDesktop.Enabled, LiveDesktop.Reason);
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Cocoa, EnableGamepadDevices = false });
        var w = (CocoaWindow)app.CreateWindow(new WindowOptions { Width = 200, Height = 100 });
        using var pool = new Pool();
        Assert.False(Flag(w.ViewObject, "isAccessibilityElement"));
        Assert.Equal(w.ViewObject, Send(w.ViewObject, "accessibilityFocusedUIElement"));
        Assert.Equal(0, (int)Send(w.ViewObject, "accessibilityChildren"));

        // Setting and clearing a provider switches the view's answers and costs nothing in between.
        var tree = TestTree.Standard();
        w.Accessibility.Provider = tree;
        Assert.True(Flag(w.ViewObject, "isAccessibilityElement"));
        w.Accessibility.Provider = null;
        Assert.False(Flag(w.ViewObject, "isAccessibilityElement"));
    });
}
