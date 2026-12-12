using System.Diagnostics;
using System.Runtime.InteropServices;

namespace OnePlatform.Tests;

/// <summary>
/// <see cref="Window.PresentPixels"/> on Wayland against a real nested KWin: a toplevel and a layer-shell window show CPU pixels, real
/// pointer input changes what is drawn, a resize is followed, and nothing runs while the window sits still. Skipped unless
/// ONEPLATFORM_TEST_KWIN names the compositor's socket (see <see cref="NestedKwinFixture"/>).
/// </summary>
[Collection("nested compositor")]
public sealed class PixelPresentKwinTests : IClassFixture<NestedKwinFixture>
{
    private readonly NestedKwinFixture _kwin;

    public PixelPresentKwinTests(NestedKwinFixture kwin) => _kwin = kwin;

    // A picture that depends on the window size and the pointer: a gradient, a square under the pointer and a label with both.
    private static void Draw(Window w, string label, double? px, double? py)
    {
        int width = w.Width, height = w.Height;
        var pixels = new uint[width * height];
        for (var y = 0; y < height; y++)
        {
            var t = (float)y / Math.Max(1, height - 1);
            var c = 0xFF000000 | ((uint)(20 + (30 * t)) << 16) | ((uint)(60 + (60 * t)) << 8) | (uint)(120 - (50 * t));
            Array.Fill(pixels, c, y * width, width);
        }

        for (var i = 0; i < width; i++)
        {
            pixels[i] = pixels[((height - 1) * width) + i] = 0xFFFFFFFF;
        }

        for (var i = 0; i < height; i++)
        {
            pixels[i * width] = pixels[(i * width) + width - 1] = 0xFFFFFFFF;
        }

        if (px is { } x && py is { } y0)
        {
            for (var yy = Math.Max(0, (int)y0 - 12); yy < Math.Min(height, (int)y0 + 12); yy++)
            {
                for (var xx = Math.Max(0, (int)x - 12); xx < Math.Min(width, (int)x + 12); xx++)
                {
                    pixels[(yy * width) + xx] = 0xFFFFC107;
                }
            }
        }

        TinyFont.Draw(pixels, width, height, 12, 12, 2, $"{label} {width}x{height}", 0xFFFFFFFF);
        TinyFont.Draw(pixels, width, height, 12, 36, 2, px is null ? "pointer: none" : $"pointer: {(int)px},{(int)py!}", 0xFFFFFFFF);
        w.PresentPixels(MemoryMarshal.AsBytes(pixels.AsSpan()), width, height);
    }

    // Runs the loop the way an app would: every pointer move or size change draws again, nothing else does.
    private static void Run(PlatformApp app, Window w, string label, ref double? px, ref double? py, int milliseconds)
    {
        var events = Pump.For(app, milliseconds);
        foreach (var e in events)
        {
            if (e.WindowId != w.Id)
            {
                continue;
            }

            if (e.Kind == PlatformEventKind.PointerMoved)
            {
                (px, py) = (e.X, e.Y);
            }
        }

        if (events.Any(e => e.WindowId == w.Id && e.Kind is PlatformEventKind.PointerMoved or PlatformEventKind.WindowResized))
        {
            Draw(w, label, px, py);
            Pump.For(app, 60);
        }
    }

    private static void Snap(KwinInput input, PlatformApp app, string name)
    {
        input.MoveTo(1279, 799);
        Pump.For(app, 200);
        NestedKwinFixture.Capture(name);
    }

    [Fact]
    public void ToplevelShowsPixelsFollowsThePointerAndResizes()
    {
        Assert.SkipUnless(_kwin.Socket is not null && _kwin.Input is not null, "no nested compositor with fake input (set ONEPLATFORM_TEST_KWIN)");
        var input = _kwin.Input!;
        using var app = _kwin.Connect();
        var window = app.CreateWindow(new WindowOptions { Title = "Pixel window", AppId = "org.example.oneplatform.pixels", Width = 480, Height = 300 });
        Assert.True(window.CanPresentPixels);
        double? px = null, py = null;

        // Drawn before the compositor has configured the window: it waits and appears with the first configure.
        Draw(window, "toplevel", px, py);
        Pump.For(app, 500);
        Snap(input, app, "pixels-1-initial");

        // Find the window the way a person would, then point into it.
        (int X, int Y)? origin = null;
        for (var y = 100; y < 700 && origin is null; y += 40)
        {
            for (var x = 100; x < 1200 && origin is null; x += 40)
            {
                input.MoveTo(x, y);
                var moved = Pump.For(app, 25).LastOrDefault(e => e.Kind == PlatformEventKind.PointerMoved && e.WindowId == window.Id);
                if (moved.Kind == PlatformEventKind.PointerMoved)
                {
                    origin = (x - (int)Math.Round(moved.X), y - (int)Math.Round(moved.Y));
                    (px, py) = (moved.X, moved.Y);
                }
            }
        }

        Assert.NotNull(origin);
        input.MoveTo(origin.Value.X + 300, origin.Value.Y + 120);
        Run(app, window, "toplevel", ref px, ref py, 300);
        Assert.InRange(px!.Value, 299, 301);
        Snap(input, app, "pixels-2-after-pointer");
        input.MoveTo(origin.Value.X + 300, origin.Value.Y + 120);
        Run(app, window, "toplevel", ref px, ref py, 300);

        // A resize through the compositor (maximize) and one asked for by the program.
        window.Maximize();
        var resized = Pump.Until(app, ev => ev.Any(e => e.Kind == PlatformEventKind.WindowResized && e.WindowId == window.Id), 3000);
        Assert.Contains(resized, e => e.Kind == PlatformEventKind.WindowResized);
        Draw(window, "toplevel", px, py);
        Pump.For(app, 400);
        Snap(input, app, "pixels-3-maximized");

        window.Restore();
        Pump.Until(app, ev => ev.Any(e => e.Kind == PlatformEventKind.WindowResized && e.WindowId == window.Id), 3000);
        Draw(window, "toplevel", px, py);
        Pump.For(app, 300);
        window.RequestSize(640, 400);
        Draw(window, "toplevel", px, py);
        Pump.For(app, 400);
        Assert.Equal((640, 400), (window.Width, window.Height));
        Snap(input, app, "pixels-4-resized");

        // Many pictures in a row reuse the same few buffers: the picture on screen is always the last one drawn.
        for (var i = 0; i < 120; i++)
        {
            input.MoveTo(origin.Value.X + 20 + (i * 4), origin.Value.Y + 200);
            Run(app, window, "toplevel", ref px, ref py, 15);
        }

        Pump.For(app, 300);
        Snap(input, app, "pixels-5-after-burst");

        // With nothing happening the process does nothing: no frame callbacks, no timers, one long wait.
        if (int.TryParse(Environment.GetEnvironmentVariable("ONEPLATFORM_TEST_IDLE_SECONDS"), out var seconds) && seconds > 0)
        {
            var before = ProcessTicks();
            var end = Environment.TickCount64 + (seconds * 1000L);
            var wakes = 0;
            while (Environment.TickCount64 < end)
            {
                app.PumpEvents(5000);
                wakes++;
                while (app.TryGetEvent(out _))
                {
                }
            }

            var ticks = ProcessTicks() - before;
            if (Environment.GetEnvironmentVariable("ONEPLATFORM_TEST_CAPTURE_DIR") is { Length: > 0 } dir)
            {
                File.WriteAllText(Path.Combine(dir, "pixels-idle.txt"), $"idle {seconds} s: {ticks} ticks of 1/100 s CPU in the process, {wakes} wakes\n");
            }

            Assert.True(ticks <= 3, $"{ticks} CPU ticks while idle");
        }
    }

    [Fact]
    public void LayerShellWindowShowsPixels()
    {
        Assert.SkipUnless(_kwin.Socket is not null && _kwin.Input is not null, "no nested compositor with fake input (set ONEPLATFORM_TEST_KWIN)");
        var input = _kwin.Input!;
        using var app = _kwin.Connect();
        var overlay = app.CreateWindow(new WindowOptions
        {
            Title = "Pixel overlay",
            Width = 360,
            Height = 90,
            Overlay = new OverlayOptions
            {
                Layer = OverlayLayer.Overlay,
                Anchors = OverlayAnchors.Top | OverlayAnchors.Right,
                MarginTop = 40,
                MarginRight = 40,
                Namespace = "oneplatform-test-pixels",
            },
        });
        Assert.Equal(WindowRole.Overlay, overlay.Role);
        Assert.True(overlay.CanPresentPixels);
        Draw(overlay, "overlay", null, null);
        Pump.For(app, 500);

        double? px = null, py = null;
        input.MoveTo(1280 - 40 - 360 + 200, 40 + 45);
        Run(app, overlay, "overlay", ref px, ref py, 300);
        Assert.NotNull(px);
        Snap(input, app, "pixels-6-layer-shell");
    }

    // A menu of three items drawn from CPU pixels, the item under the pointer highlighted.
    private static void DrawMenu(Window w, int hot)
    {
        int width = w.Width, height = w.Height;
        var pixels = new uint[width * height];
        Array.Fill(pixels, 0xFFFAFAFAu);
        for (var x = 0; x < width; x++)
        {
            pixels[x] = pixels[((height - 1) * width) + x] = 0xFFB4B4B8;
        }

        for (var y = 0; y < height; y++)
        {
            pixels[y * width] = pixels[(y * width) + width - 1] = 0xFFB4B4B8;
        }

        var items = new[] { "Copy", "Paste", "Select all" };
        for (var i = 0; i < items.Length; i++)
        {
            if (i == hot)
            {
                for (var y = 4 + (i * 32); y < 4 + (i * 32) + 30; y++)
                {
                    Array.Fill(pixels, 0xFFBFDBFEu, (y * width) + 4, width - 8);
                }
            }

            TinyFont.Draw(pixels, width, height, 16, 12 + (i * 32), 2, items[i], 0xFF18181B);
        }

        w.PresentPixels(MemoryMarshal.AsBytes(pixels.AsSpan()), width, height);
    }

    [Fact]
    public void PopupShowsPixelsIsPickedAndDismissedByAClickOutside()
    {
        Assert.SkipUnless(_kwin.Socket is not null && _kwin.Input is not null, "no nested compositor with fake input (set ONEPLATFORM_TEST_KWIN)");
        var input = _kwin.Input!;
        using var app = _kwin.Connect();
        var parent = app.CreateWindow(new WindowOptions { Title = "Menu parent", AppId = "org.example.oneplatform.pixels", Width = 480, Height = 320 });
        double? px = null, py = null;
        Draw(parent, "parent", px, py);
        Pump.For(app, 400);

        (int X, int Y)? origin = null;
        for (var y = 100; y < 700 && origin is null; y += 40)
        {
            for (var x = 100; x < 1200 && origin is null; x += 40)
            {
                input.MoveTo(x, y);
                var moved = Pump.For(app, 25).LastOrDefault(e => e.Kind == PlatformEventKind.PointerMoved && e.WindowId == parent.Id);
                if (moved.Kind == PlatformEventKind.PointerMoved)
                {
                    origin = (x - (int)Math.Round(moved.X), y - (int)Math.Round(moved.Y));
                }
            }
        }

        Assert.NotNull(origin);
        var (ox, oy) = origin.Value;

        // A click in the parent gives the popup a real serial to grab with.
        input.MoveTo(ox + 300, oy + 250);
        Pump.For(app, 60);
        input.Click(0x110, true);
        Pump.For(app, 60);
        input.Click(0x110, false);
        Pump.For(app, 100);

        var popup = app.CreatePopup(parent, new PopupOptions { Width = 180, Height = 104, AnchorX = 20, AnchorY = 20, AnchorWidth = 90, AnchorHeight = 28 });
        Assert.Equal(WindowRole.Popup, popup.Role);
        Assert.True(popup.CanPresentPixels);
        DrawMenu(popup, -1);
        Pump.For(app, 400);
        Assert.Equal((20, 48), popup.PositionInParent);
        Snap(input, app, "pixels-7-popup-shown");

        // Pointing at "Paste" is what a person does; the app answers by highlighting it.
        var events = new List<PlatformEvent>();
        input.MoveTo(ox + 20 + 40, oy + 48 + 4 + 32 + 15);
        Pump.For(app, 150, events);
        var over = events.Last(e => e.Kind == PlatformEventKind.PointerMoved);
        Assert.Equal(popup.Id, over.WindowId);
        DrawMenu(popup, (int)((over.Y - 4) / 32));
        Pump.For(app, 300);
        input.MoveTo(ox + 20 + 40, oy + 48 + 4 + 32 + 15);
        Pump.For(app, 100);
        NestedKwinFixture.Capture("pixels-8-popup-hover");

        // Clicking the item picks it: the press and release reach the popup, and the app closes it.
        events.Clear();
        input.Click(0x110, true);
        Pump.For(app, 80, events);
        input.Click(0x110, false);
        Pump.For(app, 120, events);
        Assert.Contains(events, e => e.Kind == PlatformEventKind.PointerButtonUp && e.WindowId == popup.Id);
        popup.Close();
        Pump.For(app, 300);
        Assert.True(popup.IsClosed);
        Snap(input, app, "pixels-9-popup-picked");

        // A second menu is dismissed by the compositor when the click lands outside the app.
        input.MoveTo(ox + 300, oy + 250);
        Pump.For(app, 60);
        input.Click(0x110, true);
        Pump.For(app, 60);
        input.Click(0x110, false);
        Pump.For(app, 100);
        var second = app.CreatePopup(parent, new PopupOptions { Width = 180, Height = 104, AnchorX = 200, AnchorY = 100, AnchorWidth = 90, AnchorHeight = 28 });
        DrawMenu(second, -1);
        Pump.For(app, 400);
        Snap(input, app, "pixels-10-second-popup");
        events.Clear();
        input.MoveTo(60, 60);
        Pump.For(app, 60, events);
        input.Click(0x110, true);
        Pump.For(app, 60, events);
        input.Click(0x110, false);
        Pump.Until(app, _ => second.IsClosed, 2000, events);
        Assert.True(second.IsClosed);
        Assert.Contains(events, e => e.Kind == PlatformEventKind.PopupDismissed && e.WindowId == second.Id);
        Assert.False(parent.IsClosed);
        Snap(input, app, "pixels-11-popup-dismissed");
    }

    private static long ProcessTicks()
    {
        // utime and stime of the whole process, fields 14 and 15 of /proc/self/stat after the parenthesised name.
        var stat = File.ReadAllText("/proc/self/stat");
        var f = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
        return long.Parse(f[11], System.Globalization.CultureInfo.InvariantCulture) + long.Parse(f[12], System.Globalization.CultureInfo.InvariantCulture);
    }
}
