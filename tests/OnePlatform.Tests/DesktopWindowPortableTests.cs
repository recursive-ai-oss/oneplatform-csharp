using System.Text;

namespace OnePlatform.Tests;

/// <summary>Popup placement is the xdg_positioner arithmetic; it is pure, so every adjustment is checked directly.</summary>
public sealed class PopupPlacementTests
{
    private static readonly (int X, int Y, int W, int H) Screen = (0, 0, 1000, 700);

    [Fact]
    public void DefaultsPutThePopupJustBelowTheAnchorWithLeftEdgesAligned()
    {
        var r = PopupPlacement.Place((100, 50, 80, 24), PopupEdge.BottomLeft, PopupEdge.BottomRight, 0, 0, 160, 100, PopupAdjustments.None, Screen);
        Assert.Equal((100, 74, 160, 100), r);
    }

    [Fact]
    public void GravityTopLeftGrowsUpAndLeftFromTheAnchorPoint()
    {
        var r = PopupPlacement.Place((300, 300, 10, 10), PopupEdge.TopRight, PopupEdge.TopLeft, 0, 0, 60, 40, PopupAdjustments.None, Screen);
        Assert.Equal((250, 260, 60, 40), r);
    }

    [Fact]
    public void NoEdgeCentresOnTheRectangle()
    {
        var r = PopupPlacement.Place((100, 100, 100, 100), PopupEdge.None, PopupEdge.None, 0, 0, 40, 20, PopupAdjustments.None, null);
        Assert.Equal((130, 140), (r.X, r.Y));
    }

    [Fact]
    public void OffsetShiftsAfterAnchoring()
    {
        var r = PopupPlacement.Place((0, 0, 10, 10), PopupEdge.BottomLeft, PopupEdge.BottomRight, 5, -3, 20, 20, PopupAdjustments.None, null);
        Assert.Equal((5, 7), (r.X, r.Y));
    }

    [Fact]
    public void FlipYMovesAPopupThatWouldLeaveTheBottomAboveTheAnchor()
    {
        var r = PopupPlacement.Place((100, 650, 80, 24), PopupEdge.BottomLeft, PopupEdge.BottomRight, 0, 0, 160, 100, PopupAdjustments.FlipY, Screen);
        Assert.Equal(650 - 100, r.Y);
        Assert.Equal(100, r.X);
    }

    [Fact]
    public void FlipIsSkippedWhenTheFlippedPlaceDoesNotFitEither()
    {
        var r = PopupPlacement.Place((100, 20, 80, 24), PopupEdge.BottomLeft, PopupEdge.BottomRight, 0, 0, 160, 800, PopupAdjustments.FlipY, Screen);
        Assert.Equal(44, r.Y);
    }

    [Fact]
    public void SlideKeepsThePopupOnScreen()
    {
        var r = PopupPlacement.Place((950, 100, 40, 24), PopupEdge.BottomLeft, PopupEdge.BottomRight, 0, 0, 160, 100, PopupAdjustments.SlideX | PopupAdjustments.SlideY, Screen);
        Assert.Equal(840, r.X);
        var low = PopupPlacement.Place((100, 690, 40, 24), PopupEdge.BottomLeft, PopupEdge.BottomRight, 0, 0, 160, 100, PopupAdjustments.SlideY, Screen);
        Assert.Equal(600, low.Y);
    }

    [Fact]
    public void ResizeShrinksAPopupThatDoesNotFit()
    {
        var r = PopupPlacement.Place((100, 650, 80, 24), PopupEdge.BottomLeft, PopupEdge.BottomRight, 0, 0, 160, 100, PopupAdjustments.ResizeY, Screen);
        Assert.Equal((674, 26), (r.Y, r.Height));
    }
}

/// <summary>The desktop window API on the headless backend: roles, parents, popups, and the errors that need no compositor.</summary>
public sealed class DesktopWindowHeadlessTests
{
    private static PlatformApp Headless() => PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false });

    [Fact]
    public void RolesParentsAndDecorationsAreReported()
    {
        using var app = Headless();
        var main = app.CreateWindow();
        var dialog = app.CreateWindow(new WindowOptions { Parent = main });
        var overlay = app.CreateWindow(new WindowOptions { Overlay = new OverlayOptions { Anchors = OverlayAnchors.Top } });
        var bare = app.CreateWindow(new WindowOptions { Decorations = DecorationPreference.None });

        Assert.Equal(WindowRole.Toplevel, main.Role);
        Assert.Equal(WindowRole.Dialog, dialog.Role);
        Assert.Same(main, dialog.Parent);
        Assert.Equal(WindowRole.Overlay, overlay.Role);
        Assert.Equal(DecorationKind.ServerSide, main.Decoration);
        Assert.Equal(DecorationKind.None, overlay.Decoration);
        Assert.Equal(DecorationKind.None, bare.Decoration);
    }

    [Fact]
    public void PopupIsPlacedByItsAnchor()
    {
        using var app = Headless();
        var main = app.CreateWindow();
        var popup = app.CreatePopup(main, new PopupOptions { AnchorX = 20, AnchorY = 20, AnchorWidth = 80, AnchorHeight = 24, Width = 160, Height = 100 });

        Assert.Equal(WindowRole.Popup, popup.Role);
        Assert.Same(main, popup.Parent);
        Assert.Equal((20, 44), popup.PositionInParent);
        Assert.Equal((160, 100), (popup.Width, popup.Height));
        popup.Close();
        Assert.DoesNotContain(popup, app.Windows);
        Assert.False(main.IsClosed);
    }

    [Fact]
    public void BadArgumentsAreRejected()
    {
        using var app = Headless();
        using var other = Headless();
        var main = app.CreateWindow();
        Assert.Throws<ArgumentOutOfRangeException>(() => app.CreatePopup(main, new PopupOptions { Width = 0 }));
        Assert.Throws<ArgumentException>(() => app.CreatePopup(other.CreateWindow()));
        Assert.Throws<ArgumentException>(() => app.CreateWindow(new WindowOptions { Parent = other.CreateWindow() }));
        main.Close();
        Assert.Throws<ArgumentException>(() => app.CreatePopup(main));
    }
}

/// <summary>A compositor with no layer-shell and no decoration manager: the typed overlay error, the fallback, and the no-frame case.</summary>
public sealed class DesktopWindowFakeCompositorTests : IDisposable
{
    private readonly FakeCompositor? _server;
    private readonly PlatformApp? _app;

    public DesktopWindowFakeCompositorTests()
    {
        try
        {
            _server = new FakeCompositor(Path.Combine(Path.GetTempPath(), $"oneplatform-fake-{Environment.ProcessId}-{Guid.NewGuid():N}"));
        }
        catch (DllNotFoundException)
        {
            return;
        }

        _app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Wayland, DisplayName = _server.SocketPath, EnableGamepadDevices = false });
    }

    public void Dispose()
    {
        _app?.Dispose();
        _server?.Dispose();
    }

    private PlatformApp App
    {
        get
        {
            Assert.SkipUnless(_app is not null, "libwayland-server is not installed");
            return _app!;
        }
    }

    [Fact]
    public void OverlayWithoutLayerShellThrowsATypedErrorThatNamesTheProtocol()
    {
        var e = Assert.Throws<OverlayUnavailableException>(() => App.CreateWindow(new WindowOptions { Overlay = new OverlayOptions() }));
        Assert.Contains("zwlr_layer_shell_v1", e.Message);
        Assert.IsAssignableFrom<PlatformException>(e);
        Assert.Empty(App.Windows);
    }

    [Fact]
    public void OverlayFallsBackToAnOrdinaryWindowOnlyWhenAsked()
    {
        var window = App.CreateWindow(new WindowOptions { Overlay = new OverlayOptions { FallbackToToplevel = true }, SoftwareSurface = true });
        Assert.Equal(WindowRole.Toplevel, window.Role);
        Assert.Single(App.Windows);
    }

    [Fact]
    public void WithNothingToDrawAFrameWithTheWindowHasNone()
    {
        // No decoration manager and no wl_subcompositor: a client-side frame cannot be built around the content, and the window says so.
        var window = App.CreateWindow(new WindowOptions { SoftwareSurface = true });
        Assert.Equal(DecorationKind.None, window.Decoration);
    }
}

/// <summary>X11 desktop windows under Xvfb, which has no window manager: the hints a window manager would read are checked, and popups and grabs run for real.</summary>
public sealed unsafe class DesktopWindowX11Tests : IClassFixture<XvfbFixture>, IDisposable
{
    private readonly PlatformApp? _app;
    private readonly nint _x;
    private readonly nuint _root;

    public DesktopWindowX11Tests(XvfbFixture xvfb)
    {
        if (!xvfb.Available)
        {
            return;
        }

        _app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.X11, DisplayName = xvfb.Display, EnableGamepadDevices = false });
        var name = Encoding.ASCII.GetBytes(xvfb.Display + "\0");
        fixed (byte* p = name)
        {
            _x = Xlib.OpenDisplay(p);
        }

        _root = Xlib.RootWindow(_x, Xlib.DefaultScreen(_x));
    }

    public void Dispose()
    {
        _app?.Dispose();
        if (_x != 0)
        {
            Xlib.CloseDisplay(_x);
        }
    }

    private PlatformApp App
    {
        get
        {
            Assert.SkipUnless(_app is not null, "Xvfb is not installed");
            return _app!;
        }
    }

    private nuint Atom(string name)
    {
        var bytes = Encoding.ASCII.GetBytes(name + "\0");
        fixed (byte* p = bytes)
        {
            return Xlib.InternAtom(_x, p, 0);
        }
    }

    private static nuint Handle(Window w) => (nuint)w.NativeHandle.Window;

    // A property's 32-bit items, or the raw bytes when the format is 8.
    private (int Format, byte[] Data, nuint Count) Prop(Window w, string property)
    {
        nuint type, count, after;
        int format;
        byte* data;
        Xlib.Sync(_x, 0);
        Assert.Equal(0, Xlib.GetWindowProperty(_x, Handle(w), Atom(property), 0, 1024, 0, 0, &type, &format, &count, &after, &data));
        if (data == null)
        {
            return (0, [], 0);
        }

        var size = format == 32 ? (int)count * 8 : format == 16 ? (int)count * 2 : (int)count;
        var copy = new ReadOnlySpan<byte>(data, size).ToArray();
        Xlib.Free(data);
        return (format, copy, count);
    }

    private static nuint[] Items(byte[] data) => Enumerable.Range(0, data.Length / 8).Select(i => (nuint)BitConverter.ToUInt64(data, i * 8)).ToArray();

    private (int X, int Y) RootPosition(Window w)
    {
        int x, y;
        nuint child;
        Xlib.Sync(_x, 0);
        Assert.NotEqual(0, Xlib.TranslateCoordinates(_x, Handle(w), _root, 0, 0, &x, &y, &child));
        return (x, y);
    }

    private void Fake(Action action)
    {
        action();
        Xlib.Sync(_x, 0);
    }

    [Fact]
    public void ApplicationIdTitleAndSizeLimitsReachTheWindowManager()
    {
        var window = App.CreateWindow(new WindowOptions { Title = "Hints", AppId = "org.example.hints", MinWidth = 200, MinHeight = 120, MaxWidth = 640, MaxHeight = 480 });
        Pump.For(App, 100);

        // ICCCM WM_CLASS: instance and class, NUL-terminated.
        Assert.Equal("org.example.hints\0org.example.hints\0", Encoding.UTF8.GetString(Prop(window, "WM_CLASS").Data));
        Assert.Equal("Hints", Encoding.UTF8.GetString(Prop(window, "_NET_WM_NAME").Data));

        // ICCCM WM_NORMAL_HINTS: flags, then the minimum and maximum sizes at their struct offsets (15 longs).
        var hints = Items(Prop(window, "WM_NORMAL_HINTS").Data);
        Assert.True((hints[0] & (1 << 4)) != 0 && (hints[0] & (1 << 5)) != 0);
        Assert.Equal(new nuint[] { 200, 120, 640, 480 }, hints[5..9]);

        window.SetSizeLimits(100, 100, 0, 0);
        var changed = Items(Prop(window, "WM_NORMAL_HINTS").Data);
        Assert.Equal(new nuint[] { 100, 100, 32767, 32767 }, changed[5..9]);
    }

    [Fact]
    public void FramelessWindowAsksTheWindowManagerForNoDecorations()
    {
        var window = App.CreateWindow(new WindowOptions { Decorations = DecorationPreference.None });
        var plain = App.CreateWindow();
        Assert.Equal(DecorationKind.None, window.Decoration);
        Assert.Equal(DecorationKind.ServerSide, plain.Decoration);

        // _MOTIF_WM_HINTS: flags = decorations (2), decorations = 0.
        var motif = Items(Prop(window, "_MOTIF_WM_HINTS").Data);
        Assert.Equal(new nuint[] { 2, 0, 0, 0, 0 }, motif);
        Assert.Equal(0, (int)Prop(plain, "_MOTIF_WM_HINTS").Count);
    }

    [Fact]
    public void DialogIsTransientForItsParent()
    {
        var parent = App.CreateWindow(new WindowOptions { Title = "Parent" });
        var dialog = App.CreateWindow(new WindowOptions { Title = "Dialog", Parent = parent });
        Pump.For(App, 100);

        Assert.Equal(WindowRole.Dialog, dialog.Role);
        Assert.Equal(new[] { Handle(parent) }, Items(Prop(dialog, "WM_TRANSIENT_FOR").Data));
        Assert.Equal(new[] { Atom("_NET_WM_WINDOW_TYPE_DIALOG") }, Items(Prop(dialog, "_NET_WM_WINDOW_TYPE").Data));
    }

    [Fact]
    public void OverlayIsADockKeptAboveAndPlacedFromItsAnchors()
    {
        var overlay = App.CreateWindow(new WindowOptions
        {
            Width = 300,
            Height = 60,
            Overlay = new OverlayOptions { Anchors = OverlayAnchors.Top | OverlayAnchors.Right, MarginTop = 10, MarginRight = 20 },
        });
        Pump.For(App, 100);

        Assert.Equal(WindowRole.Overlay, overlay.Role);
        Assert.Equal(new[] { Atom("_NET_WM_WINDOW_TYPE_DOCK") }, Items(Prop(overlay, "_NET_WM_WINDOW_TYPE").Data));
        var state = Items(Prop(overlay, "_NET_WM_STATE").Data);
        Assert.Contains(Atom("_NET_WM_STATE_ABOVE"), state);
        Assert.Contains(Atom("_NET_WM_STATE_SKIP_TASKBAR"), state);
        Assert.Equal((1024 - 20 - 300, 10), RootPosition(overlay));
    }

    [Fact]
    public void AnchoredToOppositeEdgesAnOverlayStretchesAndReservesSpace()
    {
        var bar = App.CreateWindow(new WindowOptions
        {
            Width = 100,
            Height = 40,
            Overlay = new OverlayOptions { Anchors = OverlayAnchors.Top | OverlayAnchors.Left | OverlayAnchors.Right, MarginLeft = 8, MarginRight = 8, ExclusiveZone = 40 },
        });
        Assert.Equal((1024 - 16, 40), (bar.Width, bar.Height));
        Assert.Equal((8, 0), RootPosition(bar));

        // The strut keeps maximized windows clear of the top 40 pixels, across the bar's width.
        var strut = Items(Prop(bar, "_NET_WM_STRUT_PARTIAL").Data);
        Assert.Equal((nuint)40, strut[2]);
        Assert.Equal((nuint)8, strut[8]);
        Assert.Equal((nuint)(8 + 1008 - 1), strut[9]);
    }

    [Fact]
    public void PopupIsPlacedAgainstItsParentAndDismissedByAClickOutsideTheApp()
    {
        var app = App;
        var parent = app.CreateWindow(new WindowOptions { Title = "Parent", Width = 320, Height = 200 });
        Pump.For(app, 150);
        var origin = RootPosition(parent);
        var popup = app.CreatePopup(parent, new PopupOptions { AnchorX = 20, AnchorY = 20, AnchorWidth = 80, AnchorHeight = 24, Width = 160, Height = 100 });
        Pump.For(app, 100);

        Assert.Equal(WindowRole.Popup, popup.Role);
        Assert.Equal((20, 44), popup.PositionInParent);
        Assert.Equal((origin.X + 20, origin.Y + 44), RootPosition(popup));

        // A click in the parent is the app's own input: the grab stays.
        Fake(() => XTest.FakeMotion(_x, -1, origin.X + 300, origin.Y + 180, 0));
        Fake(() => XTest.FakeButton(_x, 1, 1, 0));
        Fake(() => XTest.FakeButton(_x, 1, 0, 0));
        var events = Pump.For(app, 200);
        Assert.False(popup.IsClosed);
        Assert.Contains(events, e => e.Kind == PlatformEventKind.PointerButtonDown && e.WindowId == parent.Id);

        // A click on the bare root window, outside every window of the app, ends it.
        Fake(() => XTest.FakeMotion(_x, -1, 900, 700, 0));
        Fake(() => XTest.FakeButton(_x, 1, 1, 0));
        Fake(() => XTest.FakeButton(_x, 1, 0, 0));
        events = Pump.Until(app, _ => popup.IsClosed, 2000);
        Assert.True(popup.IsClosed);
        Assert.Contains(events, e => e.Kind == PlatformEventKind.PopupDismissed && e.WindowId == popup.Id);
        Assert.False(parent.IsClosed);
    }

    [Fact]
    public void SeveralToplevelsCloseIndependently()
    {
        var app = App;
        var a = app.CreateWindow(new WindowOptions { Title = "A" });
        var b = app.CreateWindow(new WindowOptions { Title = "B" });
        var dialog = app.CreateWindow(new WindowOptions { Title = "D", Parent = a });
        Pump.For(app, 100);
        Assert.Equal(3, new[] { a.Id, b.Id, dialog.Id }.Distinct().Count());

        dialog.Close();
        Pump.For(app, 50);
        Assert.False(a.IsClosed);
        Assert.False(b.IsClosed);

        // Input still reaches the survivors, each tagged with its own window id.
        var (bx, by) = RootPosition(b);
        Fake(() => XTest.FakeMotion(_x, -1, bx + 10, by + 10, 0));
        var events = Pump.For(app, 150);
        Assert.Contains(events, e => e.Kind == PlatformEventKind.PointerMoved && e.WindowId == b.Id);
    }
}
