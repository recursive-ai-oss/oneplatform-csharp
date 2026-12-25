using OnePlatform.SystemDesktop;
using OnePlatform.Shell;

namespace OnePlatform.Tests;

/// <summary>System-wide input, display capture and click-through overlays against a private Xvfb: the app's own X11 windows stand in for "another program's window".</summary>
public sealed unsafe class SystemDesktopX11Tests : IClassFixture<XvfbFixture>, IDisposable
{
    private readonly XvfbFixture _xvfb;
    private readonly PlatformApp? _app;

    public SystemDesktopX11Tests(XvfbFixture xvfb)
    {
        _xvfb = xvfb;
        if (xvfb.Available)
        {
            _app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.X11, DisplayName = xvfb.Display, EnableGamepadDevices = false });
        }
    }

    public void Dispose() => _app?.Dispose();

    private PlatformApp App
    {
        get
        {
            Assert.SkipUnless(_app is not null, "Xvfb is not installed");
            return _app!;
        }
    }

    private SystemInput Open() => SystemInput.Open(new SystemInputOptions { Backend = SystemInputBackend.XTest, DisplayName = _xvfb.Display });

    private Window Focused(WindowOptions o)
    {
        var w = App.CreateWindow(o);
        Pump.Until(App, _ => w.IsFocused);
        Pump.For(App, 50);
        return w;
    }

    private static void Drain(PlatformApp app)
    {
        Pump.For(app, 50);
        while (app.TryGetEvent(out _))
        {
        }
    }

    [Fact]
    public void AClickMovesTheWheelAndTypedTextReachTheWindowUnderThePointer()
    {
        var app = App;
        var w = Focused(new WindowOptions { Title = "target", Width = 300, Height = 200, Placement = new WindowPlacement(100, 100, 300, 200) });
        Drain(app);
        using var input = Open();
        Assert.Equal(SystemInputBackend.XTest, input.Backend);

        input.ClickAt(150, 160);
        input.Scroll(0, 3); // down: the app sees a negative wheel delta, as it does for a real wheel rolled towards the user
        input.TypeText("Hi ~}\n");
        input.KeyPress(Key.ArrowLeft);

        var events = Pump.Until(app, ev => ev.Any(e => e.Kind == PlatformEventKind.KeyUp && e.Key == Key.ArrowLeft));
        Assert.Contains(events, e => e is { Kind: PlatformEventKind.PointerButtonDown, Button: MouseButton.Left, X: 50, Y: 60 } && e.WindowId == w.Id);
        Assert.Contains(events, e => e is { Kind: PlatformEventKind.PointerButtonUp, Button: MouseButton.Left });
        Assert.Equal(-3f, events.Where(e => e.Kind == PlatformEventKind.PointerWheel).Sum(e => e.DeltaY));
        var typed = string.Concat(events.Where(e => e.Kind == PlatformEventKind.TextInput).Select(e => e.Text));
        Assert.Equal("Hi ~}", typed);
        Assert.Contains(events, e => e is { Kind: PlatformEventKind.KeyDown, Key: Key.Enter }); // a newline is the Return key, not a character
        Assert.Contains(events, e => e is { Kind: PlatformEventKind.KeyDown, Key: Key.ArrowLeft });
        Assert.False(app.Input.IsKeyDown(Key.ArrowLeft));
    }

    [Fact]
    public void CharactersThatNoKeyMakesAreTypedThroughATemporaryKeyBinding()
    {
        _ = App;
        var name = System.Text.Encoding.ASCII.GetBytes(_xvfb.Display + "\0");
        nint x;
        fixed (byte* p = name)
        {
            x = Xlib.OpenDisplay(p);
        }

        var root = Xlib.RootWindow(x, Xlib.DefaultScreen(x));
        var win = Xlib.CreateSimpleWindow(x, root, 0, 0, 50, 50, 0, 0, 0);
        Xlib.SelectInput(x, win, (nint)Xlib.KeyPressMask);
        Xlib.MapWindow(x, win);
        Xlib.SetInputFocus(x, win, 1, 0);
        Xlib.Sync(x, 0);
        try
        {
            using var input = Open();
            input.MoveTo(10, 10);
            input.TypeText("é€");
            Xlib.Sync(x, 0);
            Thread.Sleep(200);
            var presses = new List<int>();
            var ev = new Xlib.XEvent();
            while (Xlib.Pending(x) > 0)
            {
                Xlib.NextEvent(x, &ev);
                if (ev.Type == Xlib.KeyPress)
                {
                    presses.Add((int)Xlib.At<uint>(&ev, 84)); // XKeyEvent.keycode
                }
            }

            Assert.Equal(2, presses.Count);
            Assert.All(presses, c => Assert.InRange(c, 8, 255));
            // The borrowed key code is given back: the map has no keysym for it any more.
            Assert.All(presses, c => Assert.Equal(0u, (uint)XSystemNative.KeycodeToKeysym(x, (byte)c, 0)));
        }
        finally
        {
            Xlib.DestroyWindow(x, win);
            Xlib.CloseDisplay(x);
        }
    }

    [Fact]
    public void AShortcutIsHeldWithModifierKeys()
    {
        var app = App;
        Focused(new WindowOptions { Title = "target", Width = 300, Height = 200 });
        Drain(app);
        using var input = Open();
        input.MoveTo(10, 10);
        input.Key(Key.LeftControl, true);
        input.KeyPress(Key.S);
        input.Key(Key.LeftControl, false);
        var events = Pump.Until(app, ev => ev.Any(e => e.Kind == PlatformEventKind.KeyUp && e.Key == Key.LeftControl));
        Assert.Contains(events, e => e is { Kind: PlatformEventKind.KeyDown, Key: Key.S } && e.Modifiers.HasFlag(KeyModifiers.Control));
    }

    [Fact]
    public void RelativeMovesAreRelative()
    {
        var app = App;
        var w = Focused(new WindowOptions { Title = "target", Width = 300, Height = 200, Placement = new WindowPlacement(0, 0, 300, 200) });
        using var input = Open();
        input.MoveTo(100, 100);
        Drain(app);
        input.MoveBy(15, -5);
        var events = Pump.Until(app, ev => ev.Any(e => e is { Kind: PlatformEventKind.PointerMoved, X: 115, Y: 95 }));
        Assert.Contains(events, e => e is { Kind: PlatformEventKind.PointerMoved, X: 115, Y: 95 } && e.WindowId == w.Id);
    }

    [Fact]
    public void BadArgumentsAreTypedErrors()
    {
        _ = App;
        using var input = Open();
        Assert.Throws<ArgumentException>(() => input.Key(Key.Unknown, true));
        Assert.Throws<ArgumentException>(() => input.TypeText(""));
        Assert.Throws<ArgumentException>(() => input.TypeText("lone \ud83d surrogate"));
        Assert.Throws<ArgumentException>(() => input.TypeText("tab\u0001"));
        Assert.Throws<ArgumentOutOfRangeException>(() => input.Button((MouseButton)9, true));
        var gone = Open();
        gone.Dispose();
        Assert.Throws<ObjectDisposedException>(() => gone.Click());
    }

    [Fact]
    public void ANamedDisplayThatIsNotThereIsAShellError()
    {
        _ = App;
        var e = Assert.Throws<ShellUnavailableException>(() => SystemInput.Open(new SystemInputOptions { Backend = SystemInputBackend.XTest, DisplayName = ":59999" }));
        Assert.Contains(":59999", e.Message);
    }

    [Fact]
    public void ADisplayCaptureHasTheScreenSizeAndTheColoursOfWhatIsOnIt()
    {
        _ = App;
        var options = new ScreenCaptureOptions { Backend = ScreenCaptureBackend.X11, DisplayName = _xvfb.Display };
        var displays = ScreenCapture.GetDisplays(options);
        var d = Assert.Single(displays);
        Assert.Equal((0, 0, 1024, 768), (d.Bounds.X, d.Bounds.Y, d.Bounds.Width, d.Bounds.Height));
        Assert.True(d.IsPrimary);

        // A window of known colours, made by a second connection the way another program would.
        var name = System.Text.Encoding.ASCII.GetBytes(_xvfb.Display + "\0");
        nint x;
        fixed (byte* p = name)
        {
            x = Xlib.OpenDisplay(p);
        }

        var root = Xlib.RootWindow(x, Xlib.DefaultScreen(x));
        var win = Xlib.CreateSimpleWindow(x, root, 200, 100, 120, 80, 0, 0, 0x336699);
        var inner = Xlib.CreateSimpleWindow(x, win, 10, 10, 20, 20, 0, 0, 0xCC2200);
        Xlib.MapWindow(x, win);
        Xlib.MapWindow(x, inner);
        Xlib.Sync(x, 0);
        try
        {
            Thread.Sleep(100);
            var shot = ScreenCapture.CaptureDisplay(d.Id, options);
            Assert.Equal((1024, 768), (shot.Width, shot.Height));
            byte[] At(int px, int py) => shot.Pixels.Span.Slice((py * shot.Width + px) * 4, 4).ToArray();
            Assert.Equal(new byte[] { 0x99, 0x66, 0x33, 255 }, At(300, 170)); // BGRA of 0x336699
            Assert.Equal(new byte[] { 0x00, 0x22, 0xCC, 255 }, At(215, 115)); // the inner square
            Assert.Equal(new byte[] { 0, 0, 0, 255 }, At(10, 10)); // the bare root window of Xvfb is black
        }
        finally
        {
            Xlib.DestroyWindow(x, win);
            Xlib.CloseDisplay(x);
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => ScreenCapture.CaptureDisplay(4, options));
    }

    // A window below and an overlay above it, both under one point; a person clicks there.
    private (Window Below, Window Overlay) Stack(bool clickThrough)
    {
        var below = Focused(new WindowOptions { Title = "below", Width = 500, Height = 400, Placement = new WindowPlacement(300, 250, 500, 400) });
        var overlay = App.CreateWindow(new WindowOptions
        {
            Title = "overlay",
            Width = 300,
            Height = 200,
            Overlay = new OverlayOptions { Keyboard = OverlayKeyboard.None, ClickThrough = clickThrough },
        });
        Pump.For(App, 200);
        Drain(App);
        return (below, overlay);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AClickThroughOverlayLetsTheClickReachTheWindowBelow(bool clickThrough)
    {
        var app = App;
        var (below, overlay) = Stack(clickThrough);
        Assert.Equal(clickThrough, overlay.ClickThrough);
        Assert.Equal(WindowRole.Overlay, overlay.Role);

        // The overlay is centred on the 1024x768 screen: (362, 284)-(662, 484), which lies inside the window below.
        using var input = Open();
        input.ClickAt(500, 380);
        var events = Pump.Until(app, ev => ev.Any(e => e.Kind == PlatformEventKind.PointerButtonDown), 2000);
        var down = Assert.Single(events, e => e.Kind == PlatformEventKind.PointerButtonDown);
        Assert.Equal(clickThrough ? below.Id : overlay.Id, down.WindowId);
        Assert.Equal(clickThrough, !events.Any(e => e.WindowId == overlay.Id && e.Kind is PlatformEventKind.PointerButtonDown or PlatformEventKind.PointerMoved));
    }

    [Fact]
    public void AnOverlayOutsideTheOverlayRegionStillGetsNothingExtra()
    {
        var app = App;
        var (_, overlay) = Stack(true);
        using var input = Open();
        input.MoveTo(1000, 700); // off both windows
        input.MoveTo(500, 380);
        input.Scroll(0, 1);
        var events = Pump.Until(app, ev => ev.Any(e => e.Kind == PlatformEventKind.PointerWheel), 2000);
        Assert.DoesNotContain(events, e => e.WindowId == overlay.Id && e.Kind is PlatformEventKind.PointerWheel or PlatformEventKind.PointerMoved);
    }
}
