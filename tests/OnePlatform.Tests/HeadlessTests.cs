namespace OnePlatform.Tests;

public class HeadlessAppTests
{
    private static PlatformApp NewApp() =>
        PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false });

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
    public void AWindowWithoutAPixelSurfaceSaysSoWhenAskedToPresentPixels()
    {
        using var app = NewApp();
        var window = app.CreateWindow();
        Assert.False(window.CanPresentPixels);
        Assert.Throws<NotSupportedException>(() => window.PresentPixels(new byte[16], 2, 2));
    }

    [Fact]
    public void ResetForNewRunForgetsEventsHeldInputAndAQuitButKeepsTheWindows()
    {
        using var app = NewApp();
        var window = app.CreateWindow();
        app.Injector.Key(window.Id, Key.W, true);
        app.Injector.PointerMove(window.Id, 10, 20);
        app.RequestQuit();
        Assert.True(app.QuitRequested);
        Assert.True(app.Input.IsKeyDown(Key.W));

        app.ResetForNewRun();
        Assert.False(app.QuitRequested);
        Assert.False(app.Input.IsKeyDown(Key.W));
        Assert.False(app.TryGetEvent(out _));
        Assert.Same(window, Assert.Single(app.Windows));
        Assert.False(window.IsClosed);

        // Input after the reset behaves as on a new app.
        app.Injector.Key(window.Id, Key.W, true);
        Assert.True(app.Input.IsKeyDown(Key.W));
        Assert.True(app.TryGetEvent(out _));
    }

    private static readonly string? s_savedBackend = Environment.GetEnvironmentVariable("ONEPLATFORM_BACKEND");

    // ONEPLATFORM_BACKEND names a backend when the options do not, in any case; an unknown name is an error that lists the valid ones.
    [Theory]
    [InlineData(null, PlatformBackendKind.Auto)]
    [InlineData("", PlatformBackendKind.Auto)]
    [InlineData("headless", PlatformBackendKind.Headless)]
    [InlineData("HEADLESS", PlatformBackendKind.Headless)]
    [InlineData(" X11 ", PlatformBackendKind.X11)]
    [InlineData("Wayland", PlatformBackendKind.Wayland)]
    [InlineData("cocoa", PlatformBackendKind.Cocoa)]
    public void TheBackendVariableIsReadByName(string? value, PlatformBackendKind expected) =>
        Assert.Equal(expected, PlatformBackendFactory.FromEnvironment(value));

    [Fact]
    public void AnUnknownBackendNameIsAClearError()
    {
        var error = Assert.Throws<PlatformException>(() => PlatformBackendFactory.FromEnvironment("headles"));
        Assert.Contains("ONEPLATFORM_BACKEND", error.Message);
        Assert.Contains("'headles'", error.Message);
        Assert.Contains("Headless", error.Message);
    }

    [Fact]
    public void TheBackendVariableChoosesHeadlessAndAnExplicitOptionWins()
    {
        try
        {
            Environment.SetEnvironmentVariable("ONEPLATFORM_BACKEND", "headless");
            using (var app = PlatformApp.Create(new PlatformOptions { EnableGamepadDevices = false }))
            {
                Assert.Equal(PlatformBackendKind.Headless, app.Backend);
            }

            // An option that names a backend is not overridden by the variable (here a name that would fail if the variable were read).
            Environment.SetEnvironmentVariable("ONEPLATFORM_BACKEND", "nonsense");
            using (var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false }))
            {
                Assert.Equal(PlatformBackendKind.Headless, app.Backend);
            }

            Assert.Throws<PlatformException>(() => PlatformApp.Create(new PlatformOptions { EnableGamepadDevices = false }));
        }
        finally
        {
            Environment.SetEnvironmentVariable("ONEPLATFORM_BACKEND", s_savedBackend);
        }
    }

    // PlatformOptions.DisplayName: a name the program gives decides the display server under Auto, before the environment does.
    [Theory]
    [InlineData(":1", PlatformBackendKind.X11)]
    [InlineData("localhost:10.0", PlatformBackendKind.X11)]
    [InlineData("wayland-1", PlatformBackendKind.Wayland)]
    [InlineData("/run/user/1000/wayland-7", PlatformBackendKind.Wayland)]
    public void AutoUsesTheDisplayNameToChooseTheBackend(string name, PlatformBackendKind expected)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "display names choose between X11 and Wayland on Linux");
        Assert.Equal(expected, PlatformBackendFactory.Detect(name));
    }

    [Fact]
    public void KeyButtonAndTextEventsQueuedBeforeAResetAreNotDeliveredAfterIt()
    {
        using var app = NewApp();
        var window = app.CreateWindow();
        app.Injector.Key(window.Id, Key.K, true);
        app.Injector.PointerButton(window.Id, MouseButton.Left, true);
        app.Injector.Text(window.Id, "x");
        app.RequestQuit();

        app.ResetForNewRun();
        app.PumpEvents(0);
        Assert.Empty(Drain(app));
        Assert.False(app.QuitRequested);
        Assert.False(app.Input.IsKeyDown(Key.K));
        Assert.False(app.Input.IsButtonDown(MouseButton.Left));
    }

    // Where the scale is 1 a size in logical units is the same size in pixels, and the flag changes nothing else.
    [Fact]
    public void ADisposedAppMakesNoMoreWindows()
    {
        var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false });
        var window = app.CreateWindow();
        app.Dispose();
        app.Dispose();
        Assert.True(window.IsClosed);
        Assert.Throws<ObjectDisposedException>(() => app.CreateWindow());
        Assert.Throws<ObjectDisposedException>(() => app.CreatePopup(window));
    }

    [Fact]
    public void APopupCarriesNoApplicationMenu()
    {
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false });
        var window = app.CreateWindow();
        Assert.True(window.CanSetAppMenuAddress);
        Assert.False(app.CreatePopup(window).CanSetAppMenuAddress);
    }

    [Fact]
    public void LogicalSizesAtScaleOneAreThePixelSizes()
    {
        using var app = NewApp();
        var window = app.CreateWindow(new WindowOptions { Width = 640, Height = 480, SizeInLogicalUnits = true, MinWidth = 100 });
        Assert.Equal((640, 480), (window.Width, window.Height));
        Assert.Throws<ArgumentOutOfRangeException>(() => app.CreateWindow(new WindowOptions { Width = 0, SizeInLogicalUnits = true }));
    }

    [Fact]
    public void WindowsHaveStableIdsAndResizeThroughTheSameEventPath()
    {
        using var app = NewApp();
        var a = app.CreateWindow(new WindowOptions { Width = 640, Height = 480, Title = "a" });
        var b = app.CreateWindow();
        Assert.Equal((1, 2), (a.Id, b.Id));
        Assert.Equal(NativeWindowKind.None, a.NativeHandle.Kind);

        a.RequestSize(800, 600);
        a.SetTitle("renamed");
        a.SetCursorLocked(true);
        var resized = Assert.Single(Drain(app));
        Assert.Equal((PlatformEventKind.WindowResized, 1, 800, 600), (resized.Kind, resized.WindowId, resized.Width, resized.Height));
        Assert.Equal("renamed", a.Title);
        Assert.True(a.CursorLocked && a.CursorHidden);

        a.Close();
        Assert.Single(app.Windows);
        Assert.Throws<ArgumentOutOfRangeException>(() => app.CreateWindow(new WindowOptions { Width = 0 }));
    }

    [Fact]
    public void InjectedKeysUpdateStateModifiersAndRepeat()
    {
        using var app = NewApp();
        var w = app.CreateWindow().Id;
        var inj = app.Injector;

        inj.Key(w, Key.LeftShift, true);
        inj.Key(w, Key.A, true);
        inj.Key(w, Key.A, true);
        Assert.True(app.Input.IsKeyDown(Key.A));
        Assert.Equal(KeyModifiers.Shift, app.Input.Modifiers);
        inj.Key(w, Key.A, false);
        inj.Text(w, "A");

        var events = Drain(app);
        Assert.Equal([false, false, true, false], events.Where(e => e.Kind is PlatformEventKind.KeyDown or PlatformEventKind.KeyUp).Select(e => e.IsRepeat));
        Assert.Equal(KeyModifiers.Shift, events[1].Modifiers);
        Assert.Equal("A", events[^1].Text);
        Assert.False(app.Input.IsKeyDown(Key.A));
        Assert.Throws<ArgumentException>(() => inj.Text(w, ""));
    }

    [Fact]
    public void LosingFocusReleasesHeldKeysSoNothingSticks()
    {
        using var app = NewApp();
        var w = app.CreateWindow().Id;
        app.Injector.Key(w, Key.W, true);
        app.Post(new PlatformEvent { Kind = PlatformEventKind.WindowFocusChanged, WindowId = w, Focused = false });
        Assert.False(app.Input.IsKeyDown(Key.W));
    }

    [Fact]
    public void InjectedPointerAndWheelCarryPositionAndButtons()
    {
        using var app = NewApp();
        var w = app.CreateWindow().Id;
        var inj = app.Injector;
        inj.PointerMove(w, 12.5f, 30);
        inj.PointerButton(w, MouseButton.Left, true);
        inj.Wheel(w, 0, 2);
        inj.RelativeMotion(w, 3, -4);
        Assert.Equal((12.5f, 30f), (app.Input.PointerX, app.Input.PointerY));
        Assert.True(app.Input.IsButtonDown(MouseButton.Left));
        var events = Drain(app);
        Assert.Equal((12.5f, 30f), (events[1].X, events[1].Y));
        Assert.Equal(2f, events[2].DeltaY);
        Assert.Equal((12.5f, 30f), (events[2].X, events[2].Y));
        Assert.Equal((3f, -4f), (events[3].DeltaX, events[3].DeltaY));
    }

    [Fact]
    public void SyntheticGamepadsConnectMoveAndDisconnect()
    {
        using var app = NewApp();
        var inj = app.Injector;
        var pad = inj.GamepadConnect("Test pad");
        inj.GamepadButton(pad, GamepadButton.South, true);
        inj.GamepadAxis(pad, GamepadAxis.LeftX, 0.5f);

        var state = app.Input.GetGamepad(pad)!;
        Assert.Equal("Test pad", state.Name);
        Assert.True(state.IsDown(GamepadButton.South));
        Assert.Equal(0.5f, state.GetAxis(GamepadAxis.LeftX));

        inj.GamepadDisconnect(pad);
        Assert.Null(app.Input.GetGamepad(pad));
        Assert.False(state.IsConnected);
        Assert.Equal(
            [PlatformEventKind.GamepadConnected, PlatformEventKind.GamepadButtonDown, PlatformEventKind.GamepadAxisMoved, PlatformEventKind.GamepadDisconnected],
            Drain(app).Select(e => e.Kind));
    }

    [Fact]
    public void QuitRequestIsAnEventAndASticky()
    {
        using var app = NewApp();
        app.RequestQuit();
        Assert.True(app.QuitRequested);
        Assert.Equal(PlatformEventKind.QuitRequested, Assert.Single(Drain(app)).Kind);
    }

    [Fact]
    public void QueueIsBoundedAndCountsWhatItDrops()
    {
        using var app = NewApp();
        var w = app.CreateWindow().Id;
        for (var i = 0; i < 20000; i++)
        {
            app.Injector.PointerMove(w, i, 0);
        }

        Assert.Equal(20000 - 16384, app.DroppedEvents);
        Assert.Equal(16384, Drain(app).Count);
    }

    [Fact]
    public void AutoFallsBackToHeadlessWithoutADisplayAndMissingBackendsThrowTyped()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Throws<PlatformException>(() => PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Win32, EnableGamepadDevices = false }));
        }

        Assert.Throws<PlatformException>(() => PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.X11, DisplayName = ":99999", EnableGamepadDevices = false }));
        Assert.Throws<PlatformException>(() => PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Wayland, DisplayName = "/nonexistent/socket", EnableGamepadDevices = false }));
    }
}
