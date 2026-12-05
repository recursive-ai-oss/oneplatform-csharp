using System.Runtime.InteropServices;
using OnePlatform.SystemDesktop;

namespace OnePlatform.Tests;

/// <summary>
/// <c>wp_fractional_scale_v1</c> with <c>wp_viewporter</c> against a nested KWin whose output has a fractional scale. Set
/// ONEPLATFORM_TEST_KWIN to its socket and ONEPLATFORM_TEST_KWIN_SCALE to the output scale it was started with (1.25, 1.5, 2); the tests
/// skip when either is missing. Pointer positions are the compositor's logical pixels, as the fake-input protocol takes them.
/// </summary>
public sealed class WaylandFractionalScaleTests : IClassFixture<NestedKwinFixture>
{
    private const int MarginX = 100, MarginY = 60;
    private readonly NestedKwinFixture _kwin;

    public WaylandFractionalScaleTests(NestedKwinFixture kwin) => _kwin = kwin;

    private static double ExpectedScale()
    {
        var text = Environment.GetEnvironmentVariable("ONEPLATFORM_TEST_KWIN_SCALE");
        Assert.SkipWhen(string.IsNullOrEmpty(text), "set ONEPLATFORM_TEST_KWIN_SCALE to the nested compositor's output scale");
        return double.Parse(text!, System.Globalization.CultureInfo.InvariantCulture);
    }

    private (PlatformApp App, double Scale) Connect()
    {
        var scale = ExpectedScale();
        Assert.SkipWhen(_kwin.Socket is null, "no nested compositor (set ONEPLATFORM_TEST_KWIN)");
        return (_kwin.Connect(), scale);
    }

    // A top-left overlay at a known logical offset: its place on the output needs no guessing, unlike a decorated toplevel.
    private static Window Overlay(PlatformApp app, int width, int height, bool logical) =>
        app.CreateWindow(new WindowOptions
        {
            Title = "fractional",
            Width = width,
            Height = height,
            SizeInLogicalUnits = logical,
            SoftwareSurface = true,
            Overlay = new OverlayOptions
            {
                Layer = OverlayLayer.Overlay,
                Anchors = OverlayAnchors.Top | OverlayAnchors.Left,
                MarginLeft = MarginX,
                MarginTop = MarginY,
                Namespace = "oneplatform-fractional",
            },
        });

    [Fact]
    public void TheWindowScaleIsTheFractionalScaleOfTheOutput()
    {
        var (app, scale) = Connect();
        using (app)
        {
            var w = Overlay(app, 300, 200, logical: false);
            w.FillSolid(0xFF2D5BA8);
            Pump.Until(app, _ => w.Scale != 1f || scale == 1, 3000);
            Pump.For(app, 200);
            Assert.Equal((float)scale, w.Scale);
            Assert.Equal((int)Math.Round(96 * scale), w.DensityDpi);
        }
    }

    [Fact]
    public void ALogicalSizeBecomesThatManyPixelsTimesTheScale()
    {
        var (app, scale) = Connect();
        using (app)
        {
            var w = Overlay(app, 400, 300, logical: true);
            w.FillSolid(0xFF2D5BA8);
            Pump.Until(app, _ => w.Scale != 1f || scale == 1, 3000);
            Pump.For(app, 300);
            Assert.Equal((int)Math.Round(400 * scale), w.Width);
            Assert.Equal((int)Math.Round(300 * scale), w.Height);
        }
    }

    [Fact]
    public void APointerAtAKnownLogicalPointArrivesAtTheMatchingPhysicalPixel()
    {
        var (app, scale) = Connect();
        Assert.SkipWhen(_kwin.Input is null, "the nested compositor gave no fake input");
        using (app)
        {
            var w = Overlay(app, 400, 300, logical: true);
            w.FillSolid(0xFF2D5BA8);
            Pump.Until(app, _ => w.Scale != 1f || scale == 1, 3000);
            Pump.For(app, 300);

            // The output's logical point (MarginX + 80, MarginY + 40) is 80 and 40 logical units into the window.
            var events = new List<PlatformEvent>();
            _kwin.Input!.MoveTo(MarginX + 20, MarginY + 20);
            Pump.For(app, 150, events);
            events.Clear();
            _kwin.Input.MoveTo(MarginX + 80, MarginY + 40);
            Pump.For(app, 200, events);
            var hit = events.Last(e => e.Kind == PlatformEventKind.PointerMoved && e.WindowId == w.Id);
            Assert.InRange(hit.X, (80 * scale) - 1, (80 * scale) + 1);
            Assert.InRange(hit.Y, (40 * scale) - 1, (40 * scale) + 1);

            // The far corner of the window: the whole width in logical units maps to its pixel width.
            events.Clear();
            _kwin.Input.MoveTo(MarginX + 399, MarginY + 299);
            Pump.For(app, 200, events);
            hit = events.Last(e => e.Kind == PlatformEventKind.PointerMoved && e.WindowId == w.Id);
            Assert.InRange(hit.X, (399 * scale) - 1, (399 * scale) + 1);
            Assert.InRange(hit.Y, (299 * scale) - 1, (299 * scale) + 1);
        }
    }

    // One-pixel lines drawn in physical pixels stay one pixel wide and unblended when the buffer is shown 1:1 through the viewport.
    [Fact]
    public void OnePixelLinesStayCrispOnAFractionalOutput()
    {
        var (app, scale) = Connect();
        using (app)
        {
            var w = Overlay(app, 400, 300, logical: true);
            w.FillSolid(0xFF2D5BA8);
            Pump.Until(app, _ => w.Scale != 1f || scale == 1, 3000);
            Pump.For(app, 300);
            int width = w.Width, height = w.Height;
            var pixels = new uint[width * height];
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    pixels[(y * width) + x] = (x & 1) == 0 ? 0xFF000000 : 0xFFFFFFFF;
                }
            }

            w.PresentPixels(MemoryMarshal.AsBytes(pixels.AsSpan()), width, height);
            Pump.For(app, 500);

            var dir = Environment.GetEnvironmentVariable("ONEPLATFORM_TEST_CAPTURE_DIR");
            Assert.SkipWhen(string.IsNullOrEmpty(dir) || Environment.GetEnvironmentVariable("ONEPLATFORM_TEST_KWIN_CAPTURE") is null, "no capture program configured");
            var name = $"fractional-lines-{scale.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
            NestedKwinFixture.Capture(name);
            var image = PngReader.Decode(File.ReadAllBytes(Path.Combine(dir!, name + ".png")));

            // Inside the window, on one row: every pixel is black or white and neighbours alternate.
            var x0 = (int)Math.Ceiling(MarginX * scale) + 8;
            var row = (int)Math.Ceiling(MarginY * scale) + 40;
            Assert.True(x0 + 120 < image.Width && row < image.Height, $"capture is {image.Width}x{image.Height}");
            var px = image.Pixels.ToArray();
            int Luma(int x) => px[(((row * image.Width) + x) * 4) + 1];
            var blended = 0;
            var runs = 0;
            for (var x = x0; x < x0 + 120; x++)
            {
                var l = Luma(x);
                if (l is > 24 and < 231)
                {
                    blended++;
                }

                if (x > x0 && Math.Abs(l - Luma(x - 1)) > 200)
                {
                    runs++;
                }
            }

            Assert.Equal(0, blended);
            Assert.True(runs >= 115, $"{runs} of 119 neighbouring pixels alternate");
        }
    }

    // Moves the pointer in logical steps and returns where the window reports it, so a decorated window's unknown place on the output
    // does not matter: only the distance between two points is compared.
    private static (double X, double Y) PointerIn(KwinInput input, PlatformApp app, Window w, double x, double y)
    {
        var events = new List<PlatformEvent>();
        input.MoveTo(x, y);
        Pump.For(app, 150, events);
        var moved = events.Last(e => e.Kind == PlatformEventKind.PointerMoved && e.WindowId == w.Id);
        return (moved.X, moved.Y);
    }

    private static (int X, int Y) FindWindow(KwinInput input, PlatformApp app, Window w)
    {
        for (var y = 200; y < 700; y += 50)
        {
            for (var x = 200; x < 900; x += 50)
            {
                input.MoveTo(x, y);
                var events = Pump.For(app, 40);
                if (events.Any(e => e.Kind == PlatformEventKind.PointerMoved && e.WindowId == w.Id))
                {
                    return (x, y);
                }
            }
        }

        throw new InvalidOperationException("the pointer never entered the window");
    }

    [Fact]
    public void ADecoratedWindowHasTheLogicalSizeTimesTheScaleAndMapsThePointerTheSameWay()
    {
        var (app, scale) = Connect();
        Assert.SkipWhen(_kwin.Input is null, "the nested compositor gave no fake input");
        using (app)
        {
            var w = app.CreateWindow(new WindowOptions { Title = "fractional toplevel", Width = 400, Height = 300, SizeInLogicalUnits = true, SoftwareSurface = true });
            w.FillSolid(0xFF2D5BA8);
            Pump.Until(app, _ => w.Scale != 1f || scale == 1, 3000);
            Pump.For(app, 400);
            Assert.Equal((float)scale, w.Scale);
            Assert.Equal((int)Math.Round(400 * scale), w.Width);
            Assert.Equal((int)Math.Round(300 * scale), w.Height);

            var (ox, oy) = FindWindow(_kwin.Input!, app, w);
            var a = PointerIn(_kwin.Input!, app, w, ox + 5, oy + 5);
            var b = PointerIn(_kwin.Input!, app, w, ox + 65, oy + 45);
            Assert.InRange(b.X - a.X, (60 * scale) - 1, (60 * scale) + 1);
            Assert.InRange(b.Y - a.Y, (40 * scale) - 1, (40 * scale) + 1);
        }
    }

    [Fact]
    public void APopupFollowsItsParentsScale()
    {
        var (app, scale) = Connect();
        Assert.SkipWhen(_kwin.Input is null, "the nested compositor gave no fake input");
        using (app)
        {
            var parent = app.CreateWindow(new WindowOptions { Title = "fractional parent", Width = 480, Height = 320, SizeInLogicalUnits = true, SoftwareSurface = true });
            parent.FillSolid(0xFF1F5F5B);
            Pump.Until(app, _ => parent.Scale != 1f || scale == 1, 3000);
            Pump.For(app, 400);
            var (ox, oy) = FindWindow(_kwin.Input!, app, parent);

            // A click inside the parent gives the popup a real serial to grab with.
            _kwin.Input!.MoveTo(ox + 20, oy + 20);
            Pump.For(app, 80);
            _kwin.Input.Click(0x110, true);
            Pump.For(app, 80);
            _kwin.Input.Click(0x110, false);
            Pump.For(app, 80);

            var popup = app.CreatePopup(parent, new PopupOptions
            {
                Width = (int)Math.Round(200 * scale),
                Height = (int)Math.Round(100 * scale),
                AnchorX = 10,
                AnchorY = 10,
                AnchorWidth = 40,
                AnchorHeight = 20,
                SoftwareSurface = true,
            });
            popup.FillSolid(0xFFFAFAFA);
            Pump.Until(app, _ => popup.Scale != 1f || scale == 1, 3000);
            Pump.For(app, 300);
            Assert.Equal((float)scale, popup.Scale);
            Assert.Equal((int)Math.Round(200 * scale), popup.Width);
            Assert.Equal((int)Math.Round(100 * scale), popup.Height);
        }
    }
}
