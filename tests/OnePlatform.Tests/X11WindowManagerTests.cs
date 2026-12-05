using System.Text;
using OnePlatform.SystemDesktop;

namespace OnePlatform.Tests;

/// <summary>
/// X11 behaviour that depends on a real, reparenting window manager (a frame around each window). Skipped unless ONEPLATFORM_TEST_X11_WM names
/// an X display that runs one; the other X11 tests use a bare Xvfb, where a window has no frame.
/// </summary>
public sealed unsafe class X11WindowManagerTests : IDisposable
{
    private readonly string? _display = Environment.GetEnvironmentVariable("ONEPLATFORM_TEST_X11_WM");
    private PlatformApp? _app;

    public void Dispose() => _app?.Dispose();

    private PlatformApp App
    {
        get
        {
            Assert.SkipUnless(!string.IsNullOrEmpty(_display), "no X display with a window manager (set ONEPLATFORM_TEST_X11_WM)");
            return _app ??= PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.X11, DisplayName = _display, EnableGamepadDevices = false });
        }
    }

    // ICCCM 4.1.2.3 and EWMH: a program's position is the client area's corner, whatever frame the manager adds, so a placement read
    // back from one window and applied to another comes out at the same place.
    [Fact]
    public void ApplyingAPlacementPutsTheClientAreaAtThePosition()
    {
        var app = App;
        var window = app.CreateWindow(new WindowOptions { Title = "placement", Width = 400, Height = 300 });
        Pump.For(app, 500);
        window.ApplyPlacement(new WindowPlacement(300, 200, 400, 300));
        Pump.Until(app, _ => window.X == 300 && window.Y == 200, 3000);
        Assert.Equal((300, 200), (window.X, window.Y));

        window.ApplyPlacement(new WindowPlacement(120, 90, 500, 350));
        Pump.Until(app, _ => window.X == 120 && window.Width == 500, 3000);
        Assert.Equal((120, 90, 500, 350), (window.X, window.Y, window.Width, window.Height));
    }

    // A program that names its display and has no DISPLAY: native libraries that open the default display (a graphics driver) must find it.
    [Fact]
    public void ANamedDisplayBecomesTheDefaultOneForNativeLibraries()
    {
        Assert.SkipUnless(!string.IsNullOrEmpty(_display), "no X display with a window manager (set ONEPLATFORM_TEST_X11_WM)");
        var before = Environment.GetEnvironmentVariable("DISPLAY");
        NativeEnvironment.Set("DISPLAY", null);
        try
        {
            using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.X11, DisplayName = _display, EnableGamepadDevices = false });
            Assert.Equal(_display, Environment.GetEnvironmentVariable("DISPLAY"));
        }
        finally
        {
            NativeEnvironment.Set("DISPLAY", before);
        }
    }

    // EWMH, ConfigureRequest: asking the server to move a window puts the frame there, so the client area sits at the frame's
    // extent from it. Placements name the client area (above); a plain move must not follow them.
    [Fact]
    public void MovingAWindowPutsItsFrameAtThePosition()
    {
        var app = App;
        var window = app.CreateWindow(new WindowOptions { Title = "move", Width = 400, Height = 300 });
        Pump.For(app, 500);
        window.MoveTo(100, 120);
        Pump.Until(app, _ => window.Y > 120, 3000);
        // The client area is inside a frame of at least the title bar's height, never at the frame's own corner.
        Assert.True(window.X >= 100 && window.Y > 120, $"client at {window.X},{window.Y}");
        var (x, y) = (window.X, window.Y);
        window.ApplyPlacement(new WindowPlacement(300, 200, 400, 300));
        Pump.Until(app, _ => window.X == 300 && window.Y == 200, 3000);
        Assert.Equal((300, 200), (window.X, window.Y));
        window.MoveTo(100, 120);
        Pump.Until(app, _ => window.X == x && window.Y == y, 3000);
        Assert.Equal((x, y), (window.X, window.Y));
    }

    // A dead key then a letter, typed on the X server's own keys, comes out as one composed character. Needs the server's layout to be
    // US international (ONEPLATFORM_TEST_X11_INTL=1), which the other tests do not want.
    [Fact]
    public void ADeadKeyThenALetterTypesTheAccentedLetter()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ONEPLATFORM_TEST_X11_INTL") == "1", "the X server's layout is not US international");
        var app = App;
        var window = app.CreateWindow(new WindowOptions { Title = "dead", Width = 400, Height = 300 });
        Pump.For(app, 500);
        using var input = SystemInput.Open(new SystemInputOptions { Backend = SystemInputBackend.XTest, DisplayName = _display });
        input.KeyPress(Key.Quote);
        input.KeyPress(Key.A);
        var events = Pump.Until(app, ev => ev.Any(e => e.Kind == PlatformEventKind.TextInput), 2000);
        Assert.Equal(["á"], events.Where(e => e.Kind == PlatformEventKind.TextInput).Select(e => e.Text).ToArray());
    }

    // EWMH: the manager reports a window's state in _NET_WM_STATE; fullscreen set by the manager (a keyboard shortcut, a task bar) is
    // followed like a maximize is.
    [Fact]
    public void FullscreenSetByTheWindowManagerIsFollowed()
    {
        var app = App;
        var window = app.CreateWindow(new WindowOptions { Title = "fullscreen", Width = 400, Height = 300 });
        Pump.For(app, 500);
        Assert.False(window.IsFullscreen);

        SetStateProperty(window, "_NET_WM_STATE_FULLSCREEN");
        Pump.Until(app, _ => window.IsFullscreen, 3000);
        Assert.True(window.IsFullscreen);
        Assert.Equal(WindowState.Fullscreen, window.State);

        SetStateProperty(window, null);
        Pump.Until(app, _ => !window.IsFullscreen, 3000);
        Assert.False(window.IsFullscreen);
        Assert.Equal(WindowState.Normal, window.State);
    }

    // The window manager's own write to the property, from a second connection.
    private void SetStateProperty(Window window, string? atom)
    {
        var name = Encoding.ASCII.GetBytes(_display + "\0");
        nint d;
        fixed (byte* p = name)
        {
            d = Xlib.OpenDisplay(p);
        }

        try
        {
            nuint Atom(string s)
            {
                var b = Encoding.ASCII.GetBytes(s + "\0");
                fixed (byte* q = b)
                {
                    return Xlib.InternAtom(d, q, 0);
                }
            }

            var value = atom is null ? 0 : Atom(atom);
            Xlib.ChangeProperty(d, (nuint)window.NativeHandle.Window, Atom("_NET_WM_STATE"), 4 /* XA_ATOM */, 32, Xlib.PropModeReplace, (byte*)&value, atom is null ? 0 : 1);
            Xlib.Flush(d);
        }
        finally
        {
            Xlib.CloseDisplay(d);
        }
    }

    // OverlayOptions.ClickThrough: an empty input shape, so a click goes to the window below even when a manager frames windows.
    [Fact]
    public void AClickThroughOverlayLetsAClickReachTheWindowBelow()
    {
        var app = App;
        var below = app.CreateWindow(new WindowOptions { Title = "below", Width = 500, Height = 400, Placement = new WindowPlacement(100, 100, 500, 400) });
        Pump.For(app, 500);
        var overlay = app.CreateWindow(new WindowOptions
        {
            Title = "overlay",
            Width = 600,
            Height = 500,
            Overlay = new OverlayOptions { Anchors = OverlayAnchors.Top | OverlayAnchors.Left, Keyboard = OverlayKeyboard.None, ClickThrough = true },
        });
        Pump.For(app, 500);
        Assert.True(overlay.ClickThrough);

        using var input = SystemInput.Open(new SystemInputOptions { Backend = SystemInputBackend.XTest, DisplayName = _display });
        input.ClickAt(300, 300);
        var events = Pump.Until(app, ev => ev.Any(e => e.Kind == PlatformEventKind.PointerButtonDown), 2000);
        var down = Assert.Single(events, e => e.Kind == PlatformEventKind.PointerButtonDown);
        Assert.Equal(below.Id, down.WindowId);
        Assert.DoesNotContain(events, e => e.WindowId == overlay.Id && e.Kind is PlatformEventKind.PointerButtonDown or PlatformEventKind.PointerMoved);
    }
}
