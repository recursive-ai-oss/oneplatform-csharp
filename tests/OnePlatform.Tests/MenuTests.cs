using OnePlatform.Shell;

namespace OnePlatform.Tests;

/// <summary>
/// The popup menu and floating text menu API, and the context-menu request events, on the headless backend. The headless window can act as if
/// the system had both menus (<see cref="HeadlessBackend.SimulatedMenus"/>) so the shared logic (validation, one menu at a time, cancellation,
/// choosing through <see cref="Window.TestHooks"/>) runs without a window system; the real Win32 and Cocoa menus have their own tests.
/// </summary>
[Collection("headless menus")]
public sealed class MenuTests : IDisposable
{
    private readonly bool _before = HeadlessBackend.SimulatedMenus;

    public void Dispose() => HeadlessBackend.SimulatedMenus = _before;

    private static PlatformApp NewApp() =>
        PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false });

    private static NativeMenuItem[] Sample() =>
    [
        new(1, "Cut") { Accelerator = "Ctrl+X" },
        new(2, "Copy") { Accelerator = "Ctrl+C" },
        new(3, "Paste") { Enabled = false },
        NativeMenuItem.Separator,
        new NativeMenuItem("Arrange", [new NativeMenuItem(10, "Left") { Checked = true }, new NativeMenuItem(11, "Right")]),
    ];

    private static void Open(Window window, IReadOnlyList<NativeMenuItem> items, float x, float y) => _ = window.ShowContextMenuAsync(items, x, y, TestContext.Current.CancellationToken);

    private static List<PlatformEvent> Drain(PlatformApp app)
    {
        var events = new List<PlatformEvent>();
        while (app.TryGetEvent(out var e))
        {
            events.Add(e);
        }

        return events;
    }

    [Fact]
    public void WithoutASystemMenuServiceBothCallsSayWhyAndNothingOpens()
    {
        HeadlessBackend.SimulatedMenus = false;
        using var app = NewApp();
        var window = app.CreateWindow();
        Assert.False(window.IsContextMenuSupported);
        Assert.False(window.IsTextEditMenuSupported);

        var menu = Assert.Throws<ContextMenuUnavailableException>(() => Open(window, Sample(), 5, 5));
        Assert.Contains("draw the menu in the app", menu.Message);
        Assert.IsAssignableFrom<ShellUnavailableException>(menu);
        var edit = Assert.Throws<TextEditMenuUnavailableException>(() => window.ShowTextEditMenu(new TextEditMenu(TextEditActions.Copy), new ScreenRect(0, 0, 10, 10)));
        Assert.Contains("Android and iOS", edit.Message);
        Assert.False(window.TextEditMenuVisible);
        window.HideTextEditMenu();
        Assert.Null(window.TestHooks.OpenContextMenu);
        Assert.False(window.TestHooks.ChooseContextMenuItem(1));
    }

    [Fact]
    public void ABadMenuIsRefusedBeforeAnythingOpens()
    {
        HeadlessBackend.SimulatedMenus = true;
        using var app = NewApp();
        var window = app.CreateWindow();
        Assert.Throws<ArgumentException>(() => Open(window, [], 0, 0));
        Assert.Throws<ArgumentException>(() => Open(window, [new NativeMenuItem(1, "a"), new NativeMenuItem(1, "b")], 0, 0));
        Assert.Throws<ArgumentException>(() => Open(window, [new NativeMenuItem(5, "a"), new NativeMenuItem("sub", [new NativeMenuItem(5, "again")])], 0, 0));
        Assert.Throws<ArgumentException>(() => Open(window, [new NativeMenuItem("sub", [])], 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new NativeMenuItem(0, "zero"));
        Assert.Throws<ArgumentOutOfRangeException>(() => Open(window, Sample(), float.NaN, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => Open(window, Sample(), 0, float.PositiveInfinity));
        Assert.Throws<ArgumentNullException>(() => Open(window, null!, 0, 0));

        var deep = new[] { new NativeMenuItem(99, "leaf") };
        for (var i = 0; i < NativeMenuItem.MaxDepth; i++)
        {
            deep = [new NativeMenuItem("level", deep)];
        }

        Assert.Throws<ArgumentException>(() => Open(window, deep, 0, 0));
        Assert.Null(window.TestHooks.OpenContextMenu);

        window.Close();
        Assert.Throws<ObjectDisposedException>(() => Open(window, Sample(), 0, 0));
    }

    [Fact]
    public async Task ChoosingAnItemCompletesTheCallWithItsIdAndClosesTheMenu()
    {
        HeadlessBackend.SimulatedMenus = true;
        using var app = NewApp();
        var window = app.CreateWindow();
        var task = window.ShowContextMenuAsync(Sample(), 12, 34, TestContext.Current.CancellationToken);
        Assert.False(task.IsCompleted);
        Assert.Equal(5, window.TestHooks.OpenContextMenu!.Count);
        Assert.Throws<InvalidOperationException>(() => Open(window, Sample(), 0, 0));

        Assert.False(window.TestHooks.ChooseContextMenuItem(3), "a disabled item cannot be picked");
        Assert.False(window.TestHooks.ChooseContextMenuItem(77), "no such id");
        Assert.False(task.IsCompleted);
        Assert.True(window.TestHooks.ChooseContextMenuItem(11), "items of a submenu can be picked");

        var result = await task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(result.IsChosen);
        Assert.Equal(11, result.Id);
        Assert.Null(window.TestHooks.OpenContextMenu);
        Assert.False(window.TestHooks.ChooseContextMenuItem(1));

        // A new menu can open once the last one ended.
        var again = window.ShowContextMenuAsync(Sample(), 0, 0, TestContext.Current.CancellationToken);
        Assert.True(window.TestHooks.DismissContextMenu());
        Assert.Equal(ContextMenuResult.Dismissed, await again.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.False(window.TestHooks.DismissContextMenu());
    }

    [Fact]
    public async Task CancellingTheTokenOrClosingTheWindowDismissesTheMenu()
    {
        HeadlessBackend.SimulatedMenus = true;
        using var app = NewApp();
        var window = app.CreateWindow();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var task = window.ShowContextMenuAsync(Sample(), 0, 0, cts.Token);
        Assert.NotNull(window.TestHooks.OpenContextMenu);
        cts.Cancel();
        Assert.Equal(ContextMenuResultKind.Dismissed, (await task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)).Kind);
        Assert.Null(window.TestHooks.OpenContextMenu);

        using var already = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        already.Cancel();
        var none = await window.ShowContextMenuAsync(Sample(), 0, 0, already.Token);
        Assert.Equal(ContextMenuResult.Dismissed, none);
        Assert.Null(window.TestHooks.OpenContextMenu);

        var last = window.ShowContextMenuAsync(Sample(), 0, 0, TestContext.Current.CancellationToken);
        window.Close();
        Assert.Equal(ContextMenuResult.Dismissed, await last.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void TheTextMenuShowsUpdatesAndReportsWhatWasPicked()
    {
        HeadlessBackend.SimulatedMenus = true;
        using var app = NewApp();
        var window = app.CreateWindow();
        var chosen = new List<TextEditChoice>();
        var dismissed = 0;
        window.TextEditMenuChosen += chosen.Add;
        window.TextEditMenuDismissed += () => dismissed++;

        var anchor = new ScreenRect(40, 60, 100, 20);
        window.ShowTextEditMenu(new TextEditMenu(TextEditActions.Cut | TextEditActions.Copy | TextEditActions.SelectAll | TextEditActions.Share, [new TextEditMenuItem(100, "Translate")]), anchor);
        Assert.True(window.TextEditMenuVisible);
        Assert.True(window.TestHooks.OpenTextEditMenu!.Value.Standard.HasFlag(TextEditActions.Share));

        Assert.False(window.TestHooks.ChooseTextEditAction(new TextEditChoice(TextEditAction.Paste)), "paste is not offered");
        Assert.False(window.TestHooks.ChooseTextEditAction(new TextEditChoice(TextEditAction.LookUp)));
        Assert.False(window.TestHooks.ChooseTextEditAction(new TextEditChoice(TextEditAction.Custom, 101)));
        Assert.Empty(chosen);

        Assert.True(window.TestHooks.ChooseTextEditAction(new TextEditChoice(TextEditAction.Copy)));
        Assert.Equal([new TextEditChoice(TextEditAction.Copy)], chosen);
        Assert.False(window.TextEditMenuVisible);
        Assert.Null(window.TestHooks.OpenTextEditMenu);
        Assert.False(window.TestHooks.ChooseTextEditAction(new TextEditChoice(TextEditAction.Copy)));

        // Showing again while up replaces what is offered; a custom item reports its own id.
        window.ShowTextEditMenu(new TextEditMenu(TextEditActions.Paste), anchor);
        window.ShowTextEditMenu(new TextEditMenu(TextEditActions.None, [new TextEditMenuItem(100, "Translate")]), anchor with { X = 80 });
        Assert.Equal(TextEditActions.None, window.TestHooks.OpenTextEditMenu!.Value.Standard);
        Assert.True(window.TestHooks.ChooseTextEditAction(new TextEditChoice(TextEditAction.Custom, 100)));
        Assert.Equal(new TextEditChoice(TextEditAction.Custom, 100), chosen[^1]);

        // The user tapping away reports a dismissal; the app hiding it does not.
        window.ShowTextEditMenu(new TextEditMenu(TextEditActions.Copy), anchor);
        Assert.True(window.TestHooks.DismissTextEditMenu());
        Assert.Equal(1, dismissed);
        window.ShowTextEditMenu(new TextEditMenu(TextEditActions.Copy), anchor);
        window.HideTextEditMenu();
        Assert.False(window.TextEditMenuVisible);
        Assert.Equal(1, dismissed);
        Assert.False(window.TestHooks.DismissTextEditMenu());
    }

    [Fact]
    public void ABadTextMenuIsRefused()
    {
        HeadlessBackend.SimulatedMenus = true;
        using var app = NewApp();
        var window = app.CreateWindow();
        var rect = new ScreenRect(0, 0, 1, 1);
        Assert.Throws<ArgumentException>(() => window.ShowTextEditMenu(new TextEditMenu(TextEditActions.None), rect));
        Assert.Throws<ArgumentException>(() => window.ShowTextEditMenu(new TextEditMenu(TextEditActions.None, [new TextEditMenuItem(5, "low")]), rect));
        Assert.Throws<ArgumentException>(() => window.ShowTextEditMenu(new TextEditMenu(TextEditActions.Copy, [new TextEditMenuItem(100, "a"), new TextEditMenuItem(100, "b")]), rect));
        Assert.False(window.TextEditMenuVisible);
    }

    [Fact]
    public void TheMenuKeyAndShiftF10AskForAMenuAtTheCaretOnEveryBackend()
    {
        using var app = NewApp();
        var window = app.CreateWindow();
        app.Injector.KeyPress(window.Id, Key.Menu);
        var events = Drain(app);
        var request = Assert.Single(events, e => e.Kind == PlatformEventKind.ContextMenuRequested);
        Assert.True(float.IsNaN(request.X) && float.IsNaN(request.Y), "a keyboard request has no position");
        Assert.Equal(window.Id, request.WindowId);
        Assert.True(events.FindIndex(e => e.Kind == PlatformEventKind.KeyDown) < events.FindIndex(e => e.Kind == PlatformEventKind.ContextMenuRequested), "the key still arrives first");

        app.Injector.Key(window.Id, Key.F10, true);
        app.Injector.Key(window.Id, Key.F10, false);
        Assert.DoesNotContain(Drain(app), e => e.Kind == PlatformEventKind.ContextMenuRequested);

        app.Injector.Key(window.Id, Key.LeftShift, true);
        app.Injector.Key(window.Id, Key.F10, true);
        app.Injector.Key(window.Id, Key.F10, true); // auto-repeat
        var shifted = Drain(app).Where(e => e.Kind == PlatformEventKind.ContextMenuRequested).ToList();
        Assert.Single(shifted);
        Assert.Equal(KeyModifiers.Shift, shifted[0].Modifiers & KeyModifiers.Shift);
    }

    [Fact]
    public void ARightClickAsksForAMenuAtThePointerButOtherButtonsDoNot()
    {
        using var app = NewApp();
        var window = app.CreateWindow();
        app.Injector.PointerMove(window.Id, 30, 40);
        app.Injector.PointerButton(window.Id, MouseButton.Left, true);
        app.Injector.PointerButton(window.Id, MouseButton.Left, false);
        Assert.DoesNotContain(Drain(app), e => e.Kind == PlatformEventKind.ContextMenuRequested);

        app.Injector.PointerButton(window.Id, MouseButton.Right, true);
        app.Injector.PointerButton(window.Id, MouseButton.Right, false);
        var request = Assert.Single(Drain(app), e => e.Kind == PlatformEventKind.ContextMenuRequested);
        Assert.Equal((30f, 40f), (request.X, request.Y));
    }

    [Fact]
    public void TouchAndPointerEventsCarryAMonotonicTimestampForTimingALongPress()
    {
        using var app = NewApp();
        var window = app.CreateWindow();
        app.Injector.TouchDown(window.Id, 0, 10, 10);
        Thread.Sleep(30);
        app.Injector.TouchUp(window.Id, 0, 10, 10);
        var touches = Drain(app).Where(e => e.Kind is PlatformEventKind.TouchDown or PlatformEventKind.TouchUp).ToList();
        Assert.All(touches, e => Assert.True(e.TimestampMs > 0));
        Assert.InRange(touches[1].TimestampMs - touches[0].TimestampMs, 25, 2000);
        app.Injector.KeyPress(window.Id, Key.A);
        Assert.All(Drain(app), e => Assert.Equal(0, e.TimestampMs));
    }

    [Fact]
    public void LongPressTimeoutDefaultsToHalfASecondAndSelectionFeedbackIsLogged()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(500), PlatformInput.LongPressTimeout);
        Haptics.ClearLog();
        Haptics.Play(HapticKind.SelectionChanged);
        Assert.Contains(Haptics.GetLog(), h => h.Kind == HapticKind.SelectionChanged);
    }
}
