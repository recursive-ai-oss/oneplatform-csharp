namespace OnePlatform.Tests;

/// <summary>
/// Desktop windowing on Wayland against a real nested KWin: server-side decorations, the client-side frame, layer-shell overlays,
/// popups, and several windows in one app. Input goes into the compositor as if from a device, so serials and grabs are real. Skipped
/// unless ONEPLATFORM_TEST_KWIN names the compositor's socket (see <see cref="NestedKwinFixture"/>).
/// </summary>
[Collection("nested compositor")]
public sealed class DesktopWindowKwinTests : IClassFixture<NestedKwinFixture>
{
    private const uint Left = 0x110, Right = 0x111;
    private readonly NestedKwinFixture _kwin;

    // Everything the helpers that press, release and drag saw, for tests that look for an event those steps caused.
    private readonly List<PlatformEvent> _seen = [];

    public DesktopWindowKwinTests(NestedKwinFixture kwin) => _kwin = kwin;

    private KwinInput Input
    {
        get
        {
            Assert.SkipUnless(_kwin.Socket is not null, "no nested compositor (set ONEPLATFORM_TEST_KWIN)");
            Assert.SkipUnless(_kwin.Input is not null, "the nested compositor offers no fake input to this program");
            return _kwin.Input!;
        }
    }

    // Paints something recognisable into a CPU-drawn window: a vertical gradient and a label, so a capture shows which window is which.
    private static void Paint(Window w, string label, uint top, uint bottom)
    {
        ((WaylandSurfaceWindow)w).Painter = (px, width, height) =>
        {
            for (var y = 0; y < height; y++)
            {
                var t = (float)y / Math.Max(1, height - 1);
                uint Mix(int shift)
                {
                    var from = (int)((top >> shift) & 0xFF);
                    var to = (int)((bottom >> shift) & 0xFF);
                    return (uint)(from + (int)((to - from) * t));
                }

                var c = 0xFF000000 | (Mix(16) << 16) | (Mix(8) << 8) | Mix(0);
                Array.Fill(px, c, y * width, width);
            }

            TinyFont.Draw(px, width, height, 16, 16, 3, label, 0xFFFFFFFF);
        };
        w.FillSolid(top);
    }

    // The window's content corner on the compositor's output, found the way a person would: sweep the pointer until the window says it entered.
    private (int X, int Y) Locate(PlatformApp app, Window w)
    {
        var points = new List<(int X, int Y)>();
        for (var y = 20; y < 800; y += 40)
        {
            for (var x = 20; x < 1280; x += 40)
            {
                points.Add((x, y));
            }
        }

        foreach (var (x, y) in points.OrderBy(p => Math.Abs(p.X - 640) + Math.Abs(p.Y - 400)))
        {
            Input.MoveTo(x, y);
            var events = Pump.For(app, 25);
            var moved = events.LastOrDefault(e => e.Kind == PlatformEventKind.PointerMoved && e.WindowId == w.Id);
            if (moved.Kind == PlatformEventKind.PointerMoved)
            {
                return (x - (int)Math.Round(moved.X), y - (int)Math.Round(moved.Y));
            }
        }

        throw new InvalidOperationException("the pointer never entered the window");
    }

    // Captures the output with the pointer parked in a corner, so the compositor's cursor does not cover the scene.
    private void Snap(PlatformApp app, string name)
    {
        Input.MoveTo(1279, 799);
        Pump.For(app, 150);
        NestedKwinFixture.Capture(name);
    }

    private void Press(PlatformApp app, double x, double y, uint button = Left)
    {
        Input.MoveTo(x, y);
        Pump.For(app, 60, _seen);
        Input.Click(button, true);
        Pump.For(app, 60, _seen);
    }

    private void Release(PlatformApp app, uint button = Left)
    {
        Input.Click(button, false);
        Pump.For(app, 120, _seen);
    }

    private void Drag(PlatformApp app, double fromX, double fromY, double toX, double toY)
    {
        Press(app, fromX, fromY);
        for (var i = 1; i <= 8; i++)
        {
            Input.MoveTo(fromX + ((toX - fromX) * i / 8), fromY + ((toY - fromY) * i / 8));
            Pump.For(app, 30, _seen);
        }

        Release(app);
        Pump.For(app, 200, _seen);
    }

    [Fact]
    public void ServerSideDecorationsAreNegotiated()
    {
        _ = Input;
        using var app = _kwin.Connect();
        var window = app.CreateWindow(new WindowOptions { Title = "Server-side frame", AppId = "org.example.oneplatform", Width = 480, Height = 300, SoftwareSurface = true });
        Paint(window, "Server-side decorations", 0xFF2D5BA8, 0xFF16294D);
        Pump.For(app, 400);

        Assert.Equal(DecorationKind.ServerSide, window.Decoration);
        Assert.Equal(WindowRole.Toplevel, window.Role);
        Assert.Equal((480, 300), (window.Width, window.Height));
        Snap(app, "a-decorated-window");
    }

    [Fact]
    public void ClientSideFrameIsDrawnWhenTheDecorationManagerIsNotBound()
    {
        _ = Input;
        using var app = _kwin.Connect(serverDecorations: false);
        var window = app.CreateWindow(new WindowOptions { Title = "Client-side frame", Width = 480, Height = 300, SoftwareSurface = true });
        Paint(window, "Client-side frame", 0xFF8A4F1D, 0xFF3D220C);
        Pump.For(app, 400);

        Assert.Equal(DecorationKind.ClientSide, window.Decoration);
        Assert.Equal((480, 300), (window.Width, window.Height));
        Snap(app, "b-csd-fallback");
    }

    [Fact]
    public void ClientSideFrameMovesResizesMaximizesAndCloses()
    {
        _ = Input;
        using var app = _kwin.Connect(serverDecorations: false);
        var window = app.CreateWindow(new WindowOptions { Title = "Frame actions", Width = 400, Height = 260, SoftwareSurface = true });
        Paint(window, "Frame actions", 0xFF3B6E3B, 0xFF17301A);
        Pump.For(app, 300);
        Assert.Equal(DecorationKind.ClientSide, window.Decoration);

        // Move: grab the title bar and drag. The compositor does the move (xdg_toplevel.move with the click's serial), so the proof is
        // that the content corner ends up where the drag took it.
        var (ox, oy) = Locate(app, window);
        Drag(app, ox + 150, oy - 16, ox + 250, oy + 44);
        var (mx, my) = Locate(app, window);
        Assert.InRange(mx - ox, 96, 104);
        Assert.InRange(my - oy, 56, 64);

        // Resize: the bottom-right corner of the border.
        var width = window.Width;
        var height = window.Height;
        Drag(app, mx + window.Width + 2, my + window.Height + 3, mx + window.Width + 82, my + window.Height + 63);
        Assert.InRange(window.Width - width, 70, 90);
        Assert.InRange(window.Height - height, 50, 70);

        // Maximize button, then again to restore.
        (mx, my) = Locate(app, window);
        Press(app, mx + window.Width - 66, my - 16);
        Release(app);
        Pump.Until(app, _ => window.IsMaximized, 2000);
        Assert.True(window.IsMaximized);
        Assert.True(window.Width >= 1200, $"maximized width {window.Width}");
        Snap(app, "b2-csd-maximized");
        Press(app, window.Width - 66, 16);
        Release(app);
        Pump.Until(app, _ => !window.IsMaximized, 2000);
        Assert.False(window.IsMaximized);

        // Close button: the window is asked to close; it stays until the program closes it.
        (mx, my) = Locate(app, window);
        _seen.Clear();
        Press(app, mx + window.Width - 22, my - 16);
        Release(app);
        Pump.For(app, 200, _seen);
        Assert.Contains(_seen, e => e.Kind == PlatformEventKind.WindowCloseRequested && e.WindowId == window.Id);
        Assert.False(window.IsClosed);
    }

    [Fact]
    public void OverlayIsPlacedByTheLayerShellAndStaysAboveWindows()
    {
        _ = Input;
        using var app = _kwin.Connect();
        var normal = app.CreateWindow(new WindowOptions { Title = "Below", Width = 640, Height = 400, SoftwareSurface = true });
        Paint(normal, "Normal window", 0xFF4B3A78, 0xFF221B38);
        normal.Maximize();
        Pump.Until(app, _ => normal.IsMaximized, 2000);

        var overlay = app.CreateWindow(new WindowOptions
        {
            Title = "Overlay",
            Width = 300,
            Height = 60,
            SoftwareSurface = true,
            Overlay = new OverlayOptions
            {
                Layer = OverlayLayer.Overlay,
                Anchors = OverlayAnchors.Top | OverlayAnchors.Right,
                MarginTop = 10,
                MarginRight = 20,
                Namespace = "oneplatform-test",
            },
        });
        Paint(overlay, "Overlay (top, right)", 0xFFC2410C, 0xFF7C2D12);
        Pump.For(app, 400);

        Assert.Equal(WindowRole.Overlay, overlay.Role);
        Assert.Equal((300, 60), (overlay.Width, overlay.Height));

        // Anchored top-right with margins 10 and 20: its corner is at (1280 - 20 - 300, 10), and the pointer there lands on it rather
        // than on the maximized window underneath.
        var events = new List<PlatformEvent>();
        Input.MoveTo(1280 - 20 - 300 + 150, 10 + 30);
        Pump.For(app, 150, events);
        var hit = events.Last(e => e.Kind == PlatformEventKind.PointerMoved);
        Assert.Equal(overlay.Id, hit.WindowId);
        Assert.InRange(hit.X, 149, 151);
        Assert.InRange(hit.Y, 29, 31);

        Input.MoveTo(400, 400);
        events.Clear();
        Pump.For(app, 150, events);
        Assert.Equal(normal.Id, events.Last(e => e.Kind == PlatformEventKind.PointerMoved).WindowId);
        Snap(app, "c-overlay-above-window");
    }

    [Fact]
    public void PopupIsPlacedByThePositionerAndDismissedByAClickOutside()
    {
        _ = Input;
        using var app = _kwin.Connect();
        var parent = app.CreateWindow(new WindowOptions { Title = "Menu parent", Width = 480, Height = 320, SoftwareSurface = true });
        Paint(parent, "Menu parent", 0xFF1F5F5B, 0xFF0D2C2A);
        Pump.For(app, 300);
        var (ox, oy) = Locate(app, parent);

        // A click in the parent gives the popup a real serial to grab with.
        Press(app, ox + 300, oy + 250);
        Release(app);

        var popup = app.CreatePopup(parent, new PopupOptions
        {
            Width = 180,
            Height = 104,
            AnchorX = 20,
            AnchorY = 20,
            AnchorWidth = 90,
            AnchorHeight = 28,
            SoftwareSurface = true,
        });
        ((WaylandSurfaceWindow)popup).Painter = (px, w, h) =>
        {
            Array.Fill(px, 0xFFFAFAFA);
            for (var x = 0; x < w; x++)
            {
                px[x] = px[((h - 1) * w) + x] = 0xFFB4B4B8;
            }

            for (var y = 0; y < h; y++)
            {
                px[y * w] = px[(y * w) + w - 1] = 0xFFB4B4B8;
            }

            var items = new[] { "Copy", "Paste", "Select all" };
            for (var i = 0; i < items.Length; i++)
            {
                if (i == 1)
                {
                    for (var y = 4 + (i * 32); y < 4 + (i * 32) + 30; y++)
                    {
                        Array.Fill(px, 0xFFE4E4E7, (y * w) + 4, w - 8);
                    }
                }

                TinyFont.Draw(px, w, h, 16, 12 + (i * 32), 2, items[i], 0xFF18181B);
            }
        };
        popup.FillSolid(0xFFFAFAFA);
        Pump.For(app, 400);

        Assert.Equal(WindowRole.Popup, popup.Role);
        Assert.Same(parent, popup.Parent);
        Assert.Equal((20, 20 + 28), popup.PositionInParent); // Just below the anchor rectangle, left edges aligned.
        Assert.Equal((180, 104), (popup.Width, popup.Height));

        var events = new List<PlatformEvent>();
        Input.MoveTo(ox + 20 + 40, oy + 48 + 40);
        Pump.For(app, 150, events);
        Assert.Equal(popup.Id, events.Last(e => e.Kind == PlatformEventKind.PointerMoved).WindowId);
        Snap(app, "d-popup-menu");

        // A click inside the parent is the same client's own input and leaves the grab alone; a click on the empty desktop, outside
        // every window of the app, ends it with popup_done.
        Press(app, ox + 400, oy + 280);
        Release(app);
        Assert.False(popup.IsClosed);
        _seen.Clear();
        Press(app, 60, 60);
        Release(app);
        Pump.Until(app, _ => popup.IsClosed, 2000, _seen);
        Assert.True(popup.IsClosed);
        Assert.Contains(_seen, e => e.Kind == PlatformEventKind.PopupDismissed && e.WindowId == popup.Id);
        Assert.False(parent.IsClosed);
        Assert.DoesNotContain(popup, app.Windows);
    }

    [Fact]
    public void TwoToplevelsAndADialogLiveSideBySide()
    {
        _ = Input;
        using var app = _kwin.Connect();
        var a = app.CreateWindow(new WindowOptions { Title = "First", Width = 360, Height = 240, SoftwareSurface = true });
        Paint(a, "First", 0xFF2D5BA8, 0xFF16294D);
        var b = app.CreateWindow(new WindowOptions { Title = "Second", Width = 520, Height = 360, SoftwareSurface = true });
        Paint(b, "Second", 0xFF8A4F1D, 0xFF3D220C);
        var dialog = app.CreateWindow(new WindowOptions { Title = "Dialog of first", Width = 240, Height = 140, SoftwareSurface = true, Parent = a });
        Paint(dialog, "Dialog", 0xFF3B6E3B, 0xFF17301A);
        Pump.For(app, 400);

        Assert.Equal(3, app.Windows.Count);
        Assert.Equal(3, new[] { a.Id, b.Id, dialog.Id }.Distinct().Count());
        Assert.Equal(WindowRole.Dialog, dialog.Role);
        Assert.Same(a, dialog.Parent);
        Assert.Equal(WindowRole.Toplevel, b.Role);

        // Each window gets its own input: the pointer finds all three.
        foreach (var w in new[] { a, b, dialog })
        {
            _ = Locate(app, w);
        }

        Snap(app, "e-two-toplevels-and-dialog");

        // Closing the dialog leaves the others working.
        dialog.Close();
        Pump.For(app, 200);
        Assert.True(dialog.IsClosed);
        Assert.False(a.IsClosed);
        Assert.False(b.IsClosed);
        Assert.Equal(2, app.Windows.Count);
        _ = Locate(app, a);
        _ = Locate(app, b);
        b.Close();
        Pump.For(app, 200);
        Assert.False(a.IsClosed);
        _ = Locate(app, a);
    }

    // xdg_toplevel.resize: the edge named follows the pointer and the opposite edge stays where it was, so a drag from the left or top
    // moves the window's corner by as much as it changes the size.
    [Theory]
    [InlineData(ResizeEdge.Left, -60, 0)]
    [InlineData(ResizeEdge.Top, 0, -40)]
    [InlineData(ResizeEdge.Left | ResizeEdge.Top, -60, -40)]
    [InlineData(ResizeEdge.Right | ResizeEdge.Top, 60, -40)]
    [InlineData(ResizeEdge.Left | ResizeEdge.Bottom, -60, 40)]
    public void ResizingFromTheLeftOrTopKeepsTheOppositeEdgeInPlace(ResizeEdge edge, int dx, int dy)
    {
        _ = Input;
        using var app = _kwin.Connect();
        var window = app.CreateWindow(new WindowOptions { Title = "Edge resize", Width = 400, Height = 300, SoftwareSurface = true });
        Paint(window, "Edge resize", 0xFF2D5BA8, 0xFF16294D);
        Pump.For(app, 300);
        var (ox, oy) = Locate(app, window);
        var (px, py) = (ox + 200, oy + 150);

        Press(app, px, py);
        window.StartResize(edge);
        Pump.For(app, 300); // the compositor takes the grab's start from where the pointer is once the resize has begun
        for (var i = 1; i <= 4; i++)
        {
            Input.MoveTo(px + (dx * i / 4), py + (dy * i / 4));
            if (i < 4)
            {
                Pump.For(app, 60);
            }
        }

        // The button goes up straight after the last step, as a quick drag ends.
        Release(app);
        Pump.For(app, 400);
        var (nx, ny) = Locate(app, window);
        var growX = edge.HasFlag(ResizeEdge.Left) ? -dx : dx;
        var growY = edge.HasFlag(ResizeEdge.Top) ? -dy : dy;
        Assert.Equal((400 + growX, 300 + growY), (window.Width, window.Height));
        Assert.Equal(edge.HasFlag(ResizeEdge.Left) ? ox + dx : ox, nx);
        Assert.Equal(edge.HasFlag(ResizeEdge.Top) ? oy + dy : oy, ny);
    }

    // The same drag for a program that draws its own pixels (PresentPixels) and draws again whenever it learns of a new size. A configure
    // is answered with the picture it already has until the program's new one arrives; the compositor must still end up with the opposite edge
    // where it was.
    [Theory]
    [InlineData(ResizeEdge.Left, -60, 0)]
    [InlineData(ResizeEdge.Top, 0, -40)]
    [InlineData(ResizeEdge.Left | ResizeEdge.Top, -60, -40)]
    [InlineData(ResizeEdge.Right | ResizeEdge.Top, 60, -40)]
    [InlineData(ResizeEdge.Left | ResizeEdge.Bottom, -60, 40)]
    public void ResizingAProgramDrawnWindowFromTheLeftOrTopKeepsTheOppositeEdgeInPlace(ResizeEdge edge, int dx, int dy)
    {
        _ = Input;
        using var app = _kwin.Connect();
        var window = app.CreateWindow(new WindowOptions { Title = "Edge resize pixels", Width = 400, Height = 300 });
        static void Draw(Window w) => w.PresentPixels(System.Runtime.InteropServices.MemoryMarshal.AsBytes(Enumerable.Repeat(0xFF00FF00u, w.Width * w.Height).ToArray().AsSpan()), w.Width, w.Height);
        void Redraw(int ms)
        {
            var end = Environment.TickCount64 + ms;
            do
            {
                app.PumpEvents(20);
                while (app.TryGetEvent(out var e))
                {
                    if (e.Kind == PlatformEventKind.WindowResized && e.WindowId == window.Id)
                    {
                        Draw(window);
                    }
                }
            }
            while (Environment.TickCount64 < end);
        }

        Draw(window);
        Redraw(300);
        var (ox, oy) = Locate(app, window);
        var (px, py) = (ox + 200, oy + 150);
        Input.MoveTo(px, py);
        Redraw(60);
        Input.Click(Left, true);
        Redraw(60);
        window.StartResize(edge);
        Redraw(1500);
        for (var i = 1; i <= 4; i++)
        {
            Input.MoveTo(px + (dx * i / 4), py + (dy * i / 4));
            Redraw(60);
        }

        Input.Click(Left, false);
        Redraw(600);
        var (nx, ny) = Locate(app, window);
        var growX = edge.HasFlag(ResizeEdge.Left) ? -dx : dx;
        var growY = edge.HasFlag(ResizeEdge.Top) ? -dy : dy;
        Assert.Equal((400 + growX, 300 + growY), (window.Width, window.Height));
        Assert.Equal(edge.HasFlag(ResizeEdge.Left) ? ox + dx : ox, nx);
        Assert.Equal(edge.HasFlag(ResizeEdge.Top) ? oy + dy : oy, ny);
    }

    // wlr-layer-shell: a size of 0 on an axis anchored at both ends is stretched by the compositor to the output.
    [Theory]
    [InlineData(OverlayAnchors.Top | OverlayAnchors.Left | OverlayAnchors.Right, 1280, 60)]
    [InlineData(OverlayAnchors.Top | OverlayAnchors.Left | OverlayAnchors.Bottom, 300, 800)]
    public void AnOverlayAnchoredAtBothEndsOfAnAxisStretchesAlongIt(OverlayAnchors anchors, int expectedWidth, int expectedHeight)
    {
        _ = Input;
        using var app = _kwin.Connect();
        var overlay = app.CreateWindow(new WindowOptions
        {
            Title = "stretch",
            Width = 300,
            Height = 60,
            SoftwareSurface = true,
            Overlay = new OverlayOptions { Anchors = anchors, Keyboard = OverlayKeyboard.None, Namespace = "oneplatform-test" },
        });
        overlay.FillSolid(0xFFC2410C);
        Pump.For(app, 500);
        Assert.Equal((expectedWidth, expectedHeight), (overlay.Width, overlay.Height));
        Snap(app, "overlay-stretch-" + (int)anchors);
    }

    // wl_pointer.axis alone, as a virtual device sends it with no source and no steps: a unit is a notch (a finger or continuous source is ten units to a notch).
    [Fact]
    public void AWheelThatSendsOnlyTheAxisScrolls()
    {
        _ = Input;
        using var app = _kwin.Connect();
        var window = app.CreateWindow(new WindowOptions { Title = "wheel", Width = 400, Height = 300, SoftwareSurface = true });
        Paint(window, "wheel", 0xFF2D5BA8, 0xFF16294D);
        Pump.For(app, 300);
        var (ox, oy) = Locate(app, window);
        Input.MoveTo(ox + 200, oy + 150);
        Pump.For(app, 100);
        var events = new List<PlatformEvent>();
        Input.Wheel(0, 3);
        Pump.For(app, 200, events);
        Assert.Equal(-3f, events.Where(e => e.Kind == PlatformEventKind.PointerWheel).Sum(e => e.DeltaY));
    }

    // wl_touch: a finger on the window is TouchDown, TouchMove and TouchUp with a small id, in window pixels.
    [Fact]
    public void AFingerOnTheWindowIsReportedAsTouchEvents()
    {
        _ = Input;
        using var app = _kwin.Connect();
        var window = app.CreateWindow(new WindowOptions { Title = "touch", Width = 400, Height = 300, SoftwareSurface = true });
        Paint(window, "touch", 0xFF2D5BA8, 0xFF16294D);
        Pump.For(app, 300);
        var (ox, oy) = Locate(app, window);
        var events = new List<PlatformEvent>();
        Input.Touch(0, 7, ox + 100, oy + 50);
        Input.Touch(1, 7, ox + 120, oy + 60);
        Input.Touch(2, 7, 0, 0);
        Pump.For(app, 200, events);
        var touch = events.Where(e => e.Kind is PlatformEventKind.TouchDown or PlatformEventKind.TouchMove or PlatformEventKind.TouchUp).ToArray();
        Assert.Equal([PlatformEventKind.TouchDown, PlatformEventKind.TouchMove, PlatformEventKind.TouchUp], touch.Select(e => e.Kind).ToArray());
        Assert.All(touch, e => Assert.Equal((window.Id, 0), (e.WindowId, e.TouchId)));
        Assert.Equal(100f * window.Scale, touch[0].X);
        Assert.Equal(60f * window.Scale, touch[1].Y);
    }

    // pointer-constraints: a compositor may announce its pointer only with the first pointer input (a nested one with no mouse does), and
    // a program that asks for the lock before the announcement arrives still gets it once the pointer is there.
    [Fact]
    public void LockingTheCursorBeforeTheSeatAnnouncesItsPointerStillLocks()
    {
        _ = Input;
        using var app = _kwin.Connect();
        var window = app.CreateWindow(new WindowOptions { Title = "lock", Width = 400, Height = 300, SoftwareSurface = true });
        Paint(window, "lock", 0xFF2D5BA8, 0xFF16294D);
        Pump.For(app, 300);

        // The program is not reading its connection while the pointer moves and the lock is asked for.
        Input.MoveTo(640, 400);
        Input.Click(Left, true);
        Input.Click(Left, false);
        window.SetCursorLocked(true);
        Assert.True(window.CursorLocked);
        Assert.True(window.CursorHidden);
        Pump.For(app, 400);
        Assert.True(window.CursorLocked);

        var events = new List<PlatformEvent>();
        Input.MoveBy(40, 20);
        Pump.For(app, 300, events);
        Assert.Contains(events, e => e.Kind == PlatformEventKind.PointerRelativeMotion);

        window.SetCursorLocked(false);
        Assert.False(window.CursorLocked);
    }

    [Fact]
    public void SizeLimitsAreHonouredByTheCompositor()
    {
        _ = Input;
        using var app = _kwin.Connect();
        var window = app.CreateWindow(new WindowOptions { Title = "Limits", Width = 400, Height = 300, MinWidth = 300, MinHeight = 200, MaxWidth = 500, MaxHeight = 350, SoftwareSurface = true });
        Pump.For(app, 300);
        var (ox, oy) = Locate(app, window);

        // Dragging the bottom-right corner far out stops at the maximum. (KWin draws the frame, so the resize starts from its border: the
        // window menu route is used instead, by asking the compositor to start the resize.)
        Press(app, ox + 200, oy + 150);
        window.StartResize(ResizeEdge.Right | ResizeEdge.Bottom);
        for (var i = 1; i <= 8; i++)
        {
            Input.MoveTo(ox + 200 + (i * 60), oy + 150 + (i * 40));
            Pump.For(app, 30);
        }

        Release(app);
        Pump.For(app, 300);
        Assert.Equal(500, window.Width);
        Assert.Equal(350, window.Height);
    }

    // Click-through overlays: a real click into the compositor lands on the window below, or on the overlay when it is not click-through.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AClickThroughOverlayPassesARealClickToTheWindowBelow(bool clickThrough)
    {
        Assert.SkipUnless(_kwin.Socket is not null, "no nested compositor (set ONEPLATFORM_TEST_KWIN)");
        using var app = _kwin.Connect();
        var below = app.CreateWindow(new WindowOptions { Title = "below", Fullscreen = true, SoftwareSurface = true });
        below.FillSolid(0xFF2D5BA8);
        Pump.Until(app, _ => below.IsFocused, 3000);
        var overlay = app.CreateWindow(new WindowOptions
        {
            Title = "overlay",
            Width = 400,
            Height = 240,
            SoftwareSurface = true,
            Overlay = new OverlayOptions { Keyboard = OverlayKeyboard.None, ClickThrough = clickThrough, Namespace = "oneplatform-test" },
        });
        overlay.FillSolid(0xFFC2410C);
        Pump.For(app, 500);
        Assert.Equal(clickThrough, overlay.ClickThrough);

        var input = Input;
        input.MoveTo(1279, 799);
        Pump.For(app, 100);
        NestedKwinFixture.Capture(clickThrough ? "click-through-on" : "click-through-off");

        // The overlay is centred on the 1280x800 output; its middle is (640, 400).
        var events = new List<PlatformEvent>();
        input.MoveTo(640, 400);
        Pump.For(app, 100, events);
        input.Click(Left, true);
        Pump.For(app, 100, events);
        input.Click(Left, false);
        Pump.Until(app, ev => ev.Any(e => e.Kind == PlatformEventKind.PointerButtonUp), 1500, events);

        var down = Assert.Single(events, e => e.Kind == PlatformEventKind.PointerButtonDown);
        Assert.Equal(clickThrough ? below.Id : overlay.Id, down.WindowId);
        Assert.Equal(clickThrough, !events.Any(e => e.WindowId == overlay.Id && e.Kind is PlatformEventKind.PointerMoved or PlatformEventKind.PointerButtonDown));
    }
}
