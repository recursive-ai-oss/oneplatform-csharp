using System.Text;

namespace OnePlatform;

/// <summary>What a pointer position on a client-side frame means.</summary>
internal enum FrameHitKind : byte { None, Move, Close, Maximize, Minimize, Resize }

internal readonly record struct FrameHit(FrameHitKind Kind, ResizeEdge Edge = ResizeEdge.None);

/// <summary>
/// The client-side window frame used where the compositor draws none: a title bar with minimize, maximize and close, and an invisible
/// resize border. It is four <c>wl_subsurface</c>s around the window's own surface (top bar, left, right, bottom), so the window's
/// content, whether CPU or GPU drawn, is never touched. Moving and resizing are handed to the compositor through
/// <c>xdg_toplevel.move</c> and <c>xdg_toplevel.resize</c> with the serial of the click, as xdg-shell requires.
/// </summary>
internal sealed unsafe class WaylandFrame
{
    /// <summary>Title bar height in logical pixels.</summary>
    public const int Bar = 32;

    private const int Border = 8, Corner = 16, ButtonWidth = 44, DoubleClickMs = 400;
    private const uint BarActive = 0xFF2E2E32, BarInactive = 0xFF3C3C41, Outline = 0xFF55555A, Ink = 0xFFEDEDED, InkDim = 0xFFA0A0A6,
        ButtonHover = 0xFF4A4A50, CloseHover = 0xFFC42B1C;

    private readonly WaylandBackend _b;
    private readonly WaylandWindow _w;
    private readonly Piece[] _pieces = new Piece[4];
    private int _width, _height;
    private double _scale = 1;
    private bool _viewport;
    private bool _maximized, _focused, _shown;
    private string _title = "";
    private FrameHit _hover;
    private long _lastClick;
    private int _pressedPiece = -1;
    private FrameHit _pressed;

    public WaylandFrame(WaylandBackend backend, WaylandWindow window)
    {
        _b = backend;
        _w = window;
        var sub = backend.Subcompositor!;
        for (var i = 0; i < 4; i++)
        {
            var surface = backend.Compositor.Create(WlCompositor.Request.CreateSurface, WlSurface.Info, backend.Compositor.Version, [0]);
            var subsurface = sub.Create(WlSubcompositor.Request.GetSubsurface, WlSubsurface.Info, sub.Version, [0, WlObject.Arg(surface), WlObject.Arg(window.Surface)]);

            // Desynchronized: the frame redraws itself (hover, focus) without waiting for the window's own commits.
            subsurface.Send(WlSubsurface.Request.SetDesync);
            WlObject? viewport = null;
            if (backend.Viewporter is { } viewporter && backend.FractionalScaleManager is not null)
            {
                viewport = viewporter.Create(WpViewporter.Request.GetViewport, WpViewport.Info, viewporter.Version, [0, WlObject.Arg(surface)]);
            }

            _pieces[i] = new Piece(surface, subsurface) { Viewport = viewport };
            backend.RegisterFrameSurface(surface.Proxy, this, i);
        }
    }

    private sealed class Piece(WlObject surface, WlObject sub)
    {
        public WlObject Surface { get; } = surface;
        public WlObject Sub { get; } = sub;
        public WlObject? Buffer { get; set; }
        public WlObject? Viewport { get; init; }
        public int W { get; set; }
        public int H { get; set; }
    }

    /// <summary>
    /// Brings the frame to a size and state, and redraws what changed. Sizes are the window's client area in logical pixels. With
    /// <paramref name="viewport"/> the pieces are drawn at <paramref name="scale"/> (which may be fractional) and shown 1:1 through
    /// <c>wp_viewport</c>, like the window's own surface; without it <paramref name="scale"/> is a whole <c>buffer_scale</c>.
    /// </summary>
    public void Update(int width, int height, double scale, bool viewport, bool maximized, bool fullscreen, bool focused, string title)
    {
        var show = !fullscreen;
        if (!show)
        {
            Hide();
            return;
        }

        if (_shown && width == _width && height == _height && scale == _scale && viewport == _viewport && maximized == _maximized && focused == _focused && title == _title)
        {
            return;
        }

        (_width, _height, _scale, _viewport, _maximized, _focused, _title) = (width, height, Math.Max(1, scale), viewport, maximized, focused, title);
        _shown = true;
        Redraw();
    }

    public void Hide()
    {
        if (!_shown)
        {
            return;
        }

        _shown = false;
        foreach (var p in _pieces)
        {
            p.Surface.Send(WlSurface.Request.Attach, [0, 0, 0]);
            p.Surface.Send(WlSurface.Request.Commit);
            p.Buffer?.Destroy(WlBuffer.Request.Destroy);
            p.Buffer = null;
        }
    }

    public void Destroy()
    {
        foreach (var p in _pieces)
        {
            _b.UnregisterFrameSurface(p.Surface.Proxy);
            p.Buffer?.Destroy(WlBuffer.Request.Destroy);
            p.Viewport?.Destroy(WpViewport.Request.Destroy);
            p.Sub.Destroy(WlSubsurface.Request.Destroy);
            p.Surface.Destroy(WlSurface.Request.Destroy);
        }
    }

    private int Edge => _maximized ? 0 : Border;

    private void Redraw()
    {
        var b = Edge;
        var w = _width;
        var h = _height;

        // Piece rectangles in logical pixels, relative to the window's surface: top bar with its resize strip, then the three borders.
        Place(0, -b, -Bar - b, w + (2 * b), Bar + b);
        Place(1, -b, -Bar, b, Bar + h);
        Place(2, w, -Bar, b, Bar + h);
        Place(3, -b, h, w + (2 * b), b);
        for (var i = 0; i < 4; i++)
        {
            var p = _pieces[i];
            if (p.W <= 0 || p.H <= 0)
            {
                p.Surface.Send(WlSurface.Request.Attach, [0, 0, 0]);
                p.Surface.Send(WlSurface.Request.Commit);
                p.Buffer?.Destroy(WlBuffer.Request.Destroy);
                p.Buffer = null;
                continue;
            }

            // The buffer is the piece's logical size times the scale, rounded. With a viewport it is shown 1:1 at that size, so lines
            // and text stay as drawn; without one the scale is a whole number and the compositor's buffer_scale does the same.
            int bw = Px(p.W), bh = Px(p.H);
            var pixels = new uint[checked(bw * bh)];
            Draw(i, pixels, bw, bh);
            var buffer = WaylandShm.CreateBuffer(_b, bw, bh, pixels);
            if (_viewport && p.Viewport is not null)
            {
                p.Surface.Send(WlSurface.Request.SetBufferScale, [WlObject.Arg(1)]);
                p.Viewport.Send(WpViewport.Request.SetDestination, [WlObject.Arg(p.W), WlObject.Arg(p.H)]);
            }
            else
            {
                p.Surface.Send(WlSurface.Request.SetBufferScale, [WlObject.Arg((int)_scale)]);
            }

            p.Surface.Send(WlSurface.Request.Attach, [WlObject.Arg(buffer), 0, 0]);
            p.Surface.Send(WlSurface.Request.DamageBuffer, [0, 0, WlObject.Arg(bw), WlObject.Arg(bh)]);
            p.Surface.Send(WlSurface.Request.Commit);
            p.Buffer?.Destroy(WlBuffer.Request.Destroy);
            p.Buffer = buffer;
        }
    }

    // A logical length in pixels at the frame's scale; a position and a length use the same rounding so neighbouring edges meet.
    private int Px(int logical) => Math.Max(1, S(logical));

    private int S(double logical) => (int)Math.Round(logical * _scale, MidpointRounding.AwayFromZero);

    private void Place(int index, int x, int y, int w, int h)
    {
        var p = _pieces[index];
        p.W = Math.Max(0, w);
        p.H = Math.Max(0, h);
        p.Sub.Send(WlSubsurface.Request.SetPosition, [WlObject.Arg(x), WlObject.Arg(y)]);
    }

    private (int X, int Y, int W, int H) ButtonRect(FrameHitKind kind)
    {
        var index = kind switch { FrameHitKind.Close => 0, FrameHitKind.Maximize => 1, _ => 2 };
        return (Edge + _width - (ButtonWidth * (index + 1)), Edge, ButtonWidth, Bar);
    }

    private void Draw(int piece, uint[] px, int pw, int ph)
    {
        void Rect(int x0, int y0, int x1, int y1, uint c)
        {
            for (var y = Math.Max(0, S(y0)); y < Math.Min(ph, S(y1)); y++)
            {
                for (var x = Math.Max(0, S(x0)); x < Math.Min(pw, S(x1)); x++)
                {
                    px[(y * pw) + x] = c;
                }
            }
        }

        var b = Edge;
        var line = _focused ? Outline : 0xFF48484D;
        switch (piece)
        {
            case 0:
                var barColor = _focused ? BarActive : BarInactive;
                Rect(b, b, b + _width, b + Bar, barColor);
                if (!_maximized)
                {
                    Rect(b - 1, b, b, b + Bar, line);
                    Rect(b + _width, b, b + _width + 1, b + Bar, line);
                    Rect(b - 1, b - 1, b + _width + 1, b, line);
                }

                Rect(b, b + Bar - 1, b + _width, b + Bar, 0xFF1A1A1D);
                DrawTitle(px, pw, ph);
                DrawButtons(px, pw, ph);
                break;
            case 1:
                Rect(Border - 1, 0, Border, _pieces[1].H, line);
                break;
            case 2:
                Rect(0, 0, 1, _pieces[2].H, line);
                break;
            case 3:
                var lw = _pieces[3].W;
                Rect(Border, 0, lw - Border, 1, line);
                Rect(Border - 1, 0, Border, 1, line);
                Rect(lw - Border, 0, lw - Border + 1, 1, line);
                break;
        }
    }

    private void DrawTitle(uint[] px, int pw, int ph)
    {
        var room = (_width - (3 * ButtonWidth) - 24) / 6;
        var text = _title.Length > room ? _title[..Math.Max(0, room)] : _title;
        TinyFont.Draw(px, pw, ph, (Edge + 12) * _scale, (Edge + 8) * _scale, 2 * _scale, text, _focused ? Ink : InkDim);
    }

    private void DrawButtons(uint[] px, int pw, int ph)
    {
        foreach (var kind in new[] { FrameHitKind.Minimize, FrameHitKind.Maximize, FrameHitKind.Close })
        {
            var (x, y, w, h) = ButtonRect(kind);
            if (_hover.Kind == kind)
            {
                Fill(px, pw, ph, S(x), S(y), S(x + w), S(y + h - 1), kind == FrameHitKind.Close ? CloseHover : ButtonHover);
            }

            var cx = S(x + (w / 2));
            var cy = S(y + (h / 2));
            var r = S(5);
            var t = Math.Max(1, S(1));
            var up = S(2);
            switch (kind)
            {
                case FrameHitKind.Minimize:
                    Fill(px, pw, ph, cx - r, cy + r - t, cx + r, cy + r, Ink);
                    break;
                case FrameHitKind.Maximize:
                    Fill(px, pw, ph, cx - r, cy - r, cx + r, cy - r + t, Ink);
                    Fill(px, pw, ph, cx - r, cy + r - t, cx + r, cy + r, Ink);
                    Fill(px, pw, ph, cx - r, cy - r, cx - r + t, cy + r, Ink);
                    Fill(px, pw, ph, cx + r - t, cy - r, cx + r, cy + r, Ink);
                    if (_maximized)
                    {
                        // A second outline offset up and right says "restore".
                        Fill(px, pw, ph, cx - r + up, cy - r - up, cx + r + up, cy - r - up + t, Ink);
                    }

                    break;
                case FrameHitKind.Close:
                    for (var i = -r; i <= r; i++)
                    {
                        Fill(px, pw, ph, cx + i, cy + i, cx + i + t, cy + i + t, Ink);
                        Fill(px, pw, ph, cx + i, cy - i, cx + i + t, cy - i + t, Ink);
                    }

                    break;
            }
        }
    }

    private static void Fill(uint[] px, int pw, int ph, int x0, int y0, int x1, int y1, uint c)
    {
        for (var y = Math.Max(0, y0); y < Math.Min(ph, y1); y++)
        {
            for (var x = Math.Max(0, x0); x < Math.Min(pw, x1); x++)
            {
                px[(y * pw) + x] = c;
            }
        }
    }

    /// <summary>Which part of the frame a point on one of its four pieces falls on. Coordinates are logical, relative to that piece.</summary>
    public FrameHit HitTest(int piece, double x, double y)
    {
        var b = Edge;
        var right = _width + (2 * b);
        switch (piece)
        {
            case 0:
                var edge = ResizeEdge.None;
                if (b > 0)
                {
                    if (y < b)
                    {
                        edge |= ResizeEdge.Top;
                    }

                    if (x < (y < b ? Corner : b))
                    {
                        edge |= ResizeEdge.Left;
                    }

                    if (x >= right - (y < b ? Corner : b))
                    {
                        edge |= ResizeEdge.Right;
                    }
                }

                if (edge != ResizeEdge.None)
                {
                    return new(FrameHitKind.Resize, edge);
                }

                foreach (var kind in new[] { FrameHitKind.Close, FrameHitKind.Maximize, FrameHitKind.Minimize })
                {
                    var (bx, by, bw, bh) = ButtonRect(kind);
                    if (x >= bx && x < bx + bw && y >= by && y < by + bh)
                    {
                        return new(kind);
                    }
                }

                return new(FrameHitKind.Move);
            case 1:
                return new(FrameHitKind.Resize, ResizeEdge.Left | (y >= Bar + _height - Corner ? ResizeEdge.Bottom : 0));
            case 2:
                return new(FrameHitKind.Resize, ResizeEdge.Right | (y >= Bar + _height - Corner ? ResizeEdge.Bottom : 0));
            default:
                return new(
                    FrameHitKind.Resize,
                    ResizeEdge.Bottom | (x < Corner ? ResizeEdge.Left : 0) | (x >= right - Corner ? ResizeEdge.Right : 0));
        }
    }

    public void OnEnter(int piece, double x, double y) => Hover(HitTest(piece, x, y));

    public void OnMotion(int piece, double x, double y) => Hover(HitTest(piece, x, y));

    public void OnLeave()
    {
        _pressedPiece = -1;
        Hover(default);
    }

    public FrameHit Current => _hover;

    private void Hover(FrameHit hit)
    {
        var before = _hover.Kind is FrameHitKind.Close or FrameHitKind.Maximize or FrameHitKind.Minimize ? _hover.Kind : FrameHitKind.None;
        var after = hit.Kind is FrameHitKind.Close or FrameHitKind.Maximize or FrameHitKind.Minimize ? hit.Kind : FrameHitKind.None;
        _hover = hit;
        _b.SetFrameCursor(hit);
        if (before != after && _shown)
        {
            Redraw();
        }
    }

    /// <summary>A pointer button on the frame. The serial is the one the compositor sent with this click.</summary>
    public void OnButton(int piece, double x, double y, uint serial, uint button, bool pressed)
    {
        var hit = HitTest(piece, x, y);
        if (pressed)
        {
            _pressed = hit;
            _pressedPiece = piece;
            if (button == 0x111 && hit.Kind == FrameHitKind.Move)
            {
                _w.ShowWindowMenuAt(serial, (int)x - Edge, (int)y - Edge - Bar);
                return;
            }

            if (button != 0x110)
            {
                return;
            }

            switch (hit.Kind)
            {
                case FrameHitKind.Resize:
                    _w.StartResizeAt(serial, hit.Edge);
                    break;
                case FrameHitKind.Move:
                    var now = Environment.TickCount64;
                    if (now - _lastClick < DoubleClickMs)
                    {
                        _lastClick = 0;
                        _w.ToggleMaximize();
                    }
                    else
                    {
                        _lastClick = now;
                        _w.StartMoveAt(serial);
                    }

                    break;
            }

            return;
        }

        // Buttons act on release over the same button they were pressed on, so a press can be cancelled by moving away.
        if (button == 0x110 && _pressedPiece == piece && hit.Kind == _pressed.Kind)
        {
            switch (hit.Kind)
            {
                case FrameHitKind.Close:
                    _w.RequestCloseFromFrame();
                    break;
                case FrameHitKind.Maximize:
                    _w.ToggleMaximize();
                    break;
                case FrameHitKind.Minimize:
                    if (_w.CanMinimize)
                    {
                        _w.Minimize();
                    }

                    break;
            }
        }

        _pressedPiece = -1;
    }
}

/// <summary>Creates shared-memory buffers from pixel arrays.</summary>
internal static unsafe class WaylandShm
{
    /// <summary>A premultiplied ARGB8888 buffer holding <paramref name="pixels"/>.</summary>
    public static WlObject CreateBuffer(WaylandBackend backend, int width, int height, ReadOnlySpan<uint> pixels)
    {
        var shm = backend.Shm ?? throw new PlatformException("The compositor offers no wl_shm, so the window frame cannot be drawn.");
        var size = checked(width * height * 4);
        int fd;
        fixed (byte* n = "oneplatform-shm\0"u8)
        {
            fd = Libc.MemfdCreate(n, 1 /* MFD_CLOEXEC */);
        }

        if (fd < 0 || Libc.Ftruncate(fd, size) < 0)
        {
            throw new PlatformException("Could not allocate shared memory for a window surface.");
        }

        var map = Libc.Mmap(null, (nuint)size, Libc.PROT_READ | Libc.PROT_WRITE, Libc.MAP_SHARED, fd, 0);
        if (map == (void*)-1)
        {
            _ = Libc.Close(fd);
            throw new PlatformException("Could not map shared memory for a window surface.");
        }

        pixels[..(size / 4)].CopyTo(new Span<uint>(map, size / 4));
        _ = Libc.Munmap(map, (nuint)size);
        var pool = shm.Create(WlShm.Request.CreatePool, WlShmPool.Info, shm.Version, [0, (ulong)fd, (ulong)size]);
        var buffer = pool.Create(
            WlShmPool.Request.CreateBuffer, WlBuffer.Info, pool.Version, [0, 0, WlObject.Arg(width), WlObject.Arg(height), WlObject.Arg(width * 4), 0]);
        pool.Destroy(WlShmPool.Request.Destroy);
        _ = Libc.Close(fd);
        return buffer;
    }
}

/// <summary>A small built-in 5x7 bitmap font (printable ASCII) for title bars, so the platform layer needs no font files.</summary>
internal static class TinyFont
{
    // Five columns per glyph from space (0x20) to '~'; bit 0 is the top row, bit 7 the descender row.
    private static ReadOnlySpan<byte> Columns =>
    [
        0x00,0x00,0x00,0x00,0x00, 0x00,0x00,0x5F,0x00,0x00, 0x00,0x07,0x00,0x07,0x00, 0x14,0x7F,0x14,0x7F,0x14,
        0x24,0x2A,0x7F,0x2A,0x12, 0x23,0x13,0x08,0x64,0x62, 0x36,0x49,0x56,0x20,0x50, 0x00,0x05,0x03,0x00,0x00,
        0x00,0x1C,0x22,0x41,0x00, 0x00,0x41,0x22,0x1C,0x00, 0x2A,0x1C,0x7F,0x1C,0x2A, 0x08,0x08,0x3E,0x08,0x08,
        0x00,0x50,0x30,0x00,0x00, 0x08,0x08,0x08,0x08,0x08, 0x00,0x60,0x60,0x00,0x00, 0x20,0x10,0x08,0x04,0x02,
        0x3E,0x51,0x49,0x45,0x3E, 0x00,0x42,0x7F,0x40,0x00, 0x72,0x49,0x49,0x49,0x46, 0x21,0x41,0x49,0x4D,0x33,
        0x18,0x14,0x12,0x7F,0x10, 0x27,0x45,0x45,0x45,0x39, 0x3C,0x4A,0x49,0x49,0x31, 0x41,0x21,0x11,0x09,0x07,
        0x36,0x49,0x49,0x49,0x36, 0x46,0x49,0x49,0x29,0x1E, 0x00,0x00,0x14,0x00,0x00, 0x00,0x40,0x34,0x00,0x00,
        0x00,0x08,0x14,0x22,0x41, 0x14,0x14,0x14,0x14,0x14, 0x00,0x41,0x22,0x14,0x08, 0x02,0x01,0x59,0x09,0x06,
        0x3E,0x41,0x5D,0x59,0x4E, 0x7C,0x12,0x11,0x12,0x7C, 0x7F,0x49,0x49,0x49,0x36, 0x3E,0x41,0x41,0x41,0x22,
        0x7F,0x41,0x41,0x41,0x3E, 0x7F,0x49,0x49,0x49,0x41, 0x7F,0x09,0x09,0x09,0x01, 0x3E,0x41,0x41,0x51,0x73,
        0x7F,0x08,0x08,0x08,0x7F, 0x00,0x41,0x7F,0x41,0x00, 0x20,0x40,0x41,0x3F,0x01, 0x7F,0x08,0x14,0x22,0x41,
        0x7F,0x40,0x40,0x40,0x40, 0x7F,0x02,0x1C,0x02,0x7F, 0x7F,0x04,0x08,0x10,0x7F, 0x3E,0x41,0x41,0x41,0x3E,
        0x7F,0x09,0x09,0x09,0x06, 0x3E,0x41,0x51,0x21,0x5E, 0x7F,0x09,0x19,0x29,0x46, 0x26,0x49,0x49,0x49,0x32,
        0x03,0x01,0x7F,0x01,0x03, 0x3F,0x40,0x40,0x40,0x3F, 0x1F,0x20,0x40,0x20,0x1F, 0x3F,0x40,0x38,0x40,0x3F,
        0x63,0x14,0x08,0x14,0x63, 0x03,0x04,0x78,0x04,0x03, 0x61,0x59,0x49,0x4D,0x43, 0x00,0x7F,0x41,0x41,0x41,
        0x02,0x04,0x08,0x10,0x20, 0x00,0x41,0x41,0x41,0x7F, 0x04,0x02,0x01,0x02,0x04, 0x40,0x40,0x40,0x40,0x40,
        0x00,0x03,0x07,0x08,0x00, 0x20,0x54,0x54,0x78,0x40, 0x7F,0x28,0x44,0x44,0x38, 0x38,0x44,0x44,0x44,0x28,
        0x38,0x44,0x44,0x28,0x7F, 0x38,0x54,0x54,0x54,0x18, 0x00,0x08,0x7E,0x09,0x02, 0x18,0xA4,0xA4,0x9C,0x78,
        0x7F,0x08,0x04,0x04,0x78, 0x00,0x44,0x7D,0x40,0x00, 0x20,0x40,0x40,0x3D,0x00, 0x7F,0x10,0x28,0x44,0x00,
        0x00,0x41,0x7F,0x40,0x00, 0x7C,0x04,0x78,0x04,0x78, 0x7C,0x08,0x04,0x04,0x78, 0x38,0x44,0x44,0x44,0x38,
        0xFC,0x18,0x24,0x24,0x18, 0x18,0x24,0x24,0x18,0xFC, 0x7C,0x08,0x04,0x04,0x08, 0x48,0x54,0x54,0x54,0x24,
        0x04,0x04,0x3F,0x44,0x24, 0x3C,0x40,0x40,0x20,0x7C, 0x1C,0x20,0x40,0x20,0x1C, 0x3C,0x40,0x30,0x40,0x3C,
        0x44,0x28,0x10,0x28,0x44, 0x4C,0x90,0x90,0x90,0x7C, 0x44,0x64,0x54,0x4C,0x44, 0x00,0x08,0x36,0x41,0x00,
        0x00,0x00,0x77,0x00,0x00, 0x00,0x41,0x36,0x08,0x00, 0x02,0x01,0x02,0x04,0x02,
    ];

    /// <summary>
    /// Draws text where each font pixel is a square of <paramref name="cell"/> pixels, which may be fractional: a cell's edges are the
    /// rounded multiples of it, so neighbouring cells meet without gaps or overlap.
    /// </summary>
    public static void Draw(uint[] px, int pw, int ph, double x, double y, double cell, string text, uint color)
    {
        foreach (var ch in text)
        {
            var g = ch is >= ' ' and <= '~' ? ch - ' ' : '?' - ' ';
            for (var col = 0; col < 5; col++)
            {
                var bits = Columns[(g * 5) + col];
                int x0 = (int)Math.Round(x + (col * cell), MidpointRounding.AwayFromZero), x1 = (int)Math.Round(x + ((col + 1) * cell), MidpointRounding.AwayFromZero);
                for (var row = 0; row < 8; row++)
                {
                    if ((bits & (1 << row)) == 0)
                    {
                        continue;
                    }

                    int y0 = (int)Math.Round(y + (row * cell), MidpointRounding.AwayFromZero), y1 = (int)Math.Round(y + ((row + 1) * cell), MidpointRounding.AwayFromZero);
                    for (var yy = Math.Max(0, y0); yy < Math.Min(ph, y1); yy++)
                    {
                        for (var xx = Math.Max(0, x0); xx < Math.Min(pw, x1); xx++)
                        {
                            px[(yy * pw) + xx] = color;
                        }
                    }
                }
            }

            x += 6 * cell;
        }
    }

    /// <summary>Draws text at a pixel position. Each font pixel becomes <paramref name="scale"/> by <paramref name="scale"/> pixels; characters outside ASCII draw as '?'.</summary>
    public static void Draw(uint[] px, int pw, int ph, int x, int y, int scale, string text, uint color)
    {
        foreach (var ch in text)
        {
            var g = ch is >= ' ' and <= '~' ? ch - ' ' : '?' - ' ';
            for (var col = 0; col < 5; col++)
            {
                var bits = Columns[(g * 5) + col];
                for (var row = 0; row < 8; row++)
                {
                    if ((bits & (1 << row)) == 0)
                    {
                        continue;
                    }

                    for (var dy = 0; dy < scale; dy++)
                    {
                        for (var dx = 0; dx < scale; dx++)
                        {
                            var xx = x + (col * scale) + dx;
                            var yy = y + (row * scale) + dy;
                            if (xx >= 0 && xx < pw && yy >= 0 && yy < ph)
                            {
                                px[(yy * pw) + xx] = color;
                            }
                        }
                    }
                }
            }

            x += 6 * scale;
        }
    }
}
