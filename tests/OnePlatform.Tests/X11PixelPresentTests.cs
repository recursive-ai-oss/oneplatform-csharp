using System.Text;
using OnePlatform.Shell;
using OnePlatform.SystemDesktop;

namespace OnePlatform.Tests;

/// <summary>
/// <see cref="Window.PresentPixels"/> on X11 against a private Xvfb: a known picture is read back from the server (what a viewer would see),
/// and it comes back after the window is covered and uncovered, because the server keeps no contents and sends Expose.
/// </summary>
public sealed unsafe class X11PixelPresentTests : IClassFixture<XvfbFixture>
{
    private readonly XvfbFixture _xvfb;

    public X11PixelPresentTests(XvfbFixture xvfb) => _xvfb = xvfb;

    private const int W = 90, H = 50;

    // Four quadrants of distinct colours, a one-pixel white frame and a marker in the second pixel of the last row, so a wrong stride,
    // a swapped channel order or a flipped image all fail.
    private static byte[] Picture()
    {
        var px = new byte[W * H * 4];
        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W; x++)
            {
                var (b, g, r) = (x < W / 2, y < H / 2) switch
                {
                    (true, true) => ((byte)0x10, (byte)0x20, (byte)0xE0),   // top left: red-ish
                    (false, true) => ((byte)0x20, (byte)0xE0, (byte)0x30),  // top right: green-ish
                    (true, false) => ((byte)0xE0, (byte)0x40, (byte)0x20),  // bottom left: blue-ish
                    _ => ((byte)0x30, (byte)0xC0, (byte)0xD0),              // bottom right: yellow-ish
                };
                var o = ((y * W) + x) * 4;
                if (x == 0 || y == 0 || x == W - 1 || y == H - 1)
                {
                    (b, g, r) = (255, 255, 255);
                }

                px[o] = b;
                px[o + 1] = g;
                px[o + 2] = r;
                px[o + 3] = 0;
            }
        }

        return px;
    }

    private static void AssertPicture(ScreenshotImage shot, byte[] expected)
    {
        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W; x++)
            {
                var got = shot.Pixels.Span.Slice(((y * shot.Width) + x) * 4, 3);
                var want = expected.AsSpan(((y * W) + x) * 4, 3);
                Assert.True(got.SequenceEqual(want), $"pixel {x},{y}: got {got[0]:X2}{got[1]:X2}{got[2]:X2} want {want[0]:X2}{want[1]:X2}{want[2]:X2} (BGR)");
            }
        }
    }

    [Fact]
    public void APresentedPictureIsOnTheServerAndComesBackAfterTheWindowIsUncovered()
    {
        Assert.SkipUnless(_xvfb.Available, "Xvfb is not installed");
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.X11, DisplayName = _xvfb.Display, EnableGamepadDevices = false });
        var window = app.CreateWindow(new WindowOptions { Title = "pixels", Width = W, Height = H, Resizable = false });
        Assert.True(window.CanPresentPixels);
        Pump.Until(app, _ => false, 300);
        var picture = Picture();
        window.PresentPixels(picture, W, H);

        var options = new ScreenCaptureOptions { Backend = ScreenCaptureBackend.X11, DisplayName = _xvfb.Display };
        ScreenshotImage Shoot()
        {
            Pump.Until(app, _ => false, 200);
            var full = ScreenCapture.CaptureDisplay(0, options);
            var crop = new byte[W * H * 4];
            for (var y = 0; y < H; y++)
            {
                full.Pixels.Span.Slice(y * full.Width * 4, W * 4).CopyTo(crop.AsSpan(y * W * 4));
            }

            return new ScreenshotImage(W, H, crop);
        }

        // The window sits at the screen's corner (no window manager on this server).
        AssertPicture(Shoot(), picture);

        // Another client covers the window, then goes away; the server asks our window to draw what was under it.
        var name = Encoding.ASCII.GetBytes(_xvfb.Display + "\0");
        nint other;
        fixed (byte* p = name)
        {
            other = Xlib.OpenDisplay(p);
        }

        var cover = Xlib.CreateSimpleWindow(other, Xlib.RootWindow(other, Xlib.DefaultScreen(other)), 0, 0, 200, 200, 0, 0, 0x808080);
        Xlib.MapWindow(other, cover);
        Xlib.Sync(other, 0);
        var covered = Shoot();
        Assert.Equal(new byte[] { 0x80, 0x80, 0x80 }, covered.Pixels.Span.Slice(((10 * covered.Width) + 10) * 4, 3).ToArray());
        Xlib.DestroyWindow(other, cover);
        Xlib.Sync(other, 0);
        Xlib.CloseDisplay(other);
        AssertPicture(Shoot(), picture);

        // A second picture replaces the first.
        var second = new byte[W * H * 4];
        for (var i = 0; i < second.Length; i += 4)
        {
            second[i] = 0x77;
            second[i + 1] = 0x33;
            second[i + 2] = 0x11;
        }

        window.PresentPixels(second, W, H);
        AssertPicture(Shoot(), second);
    }

    [Fact]
    public void ARectanglePresentSendsOnlyThoseRectangles()
    {
        Assert.SkipUnless(_xvfb.Available, "Xvfb is not installed");
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.X11, DisplayName = _xvfb.Display, EnableGamepadDevices = false });
        var window = app.CreateWindow(new WindowOptions { Title = "pixels", Width = W, Height = H, Resizable = false });
        Pump.Until(app, _ => false, 300);
        var first = Picture();
        window.PresentPixels(first, W, H, [new PixelRect(0, 0, 5, 5)]); // the first image goes whole whatever the rectangles say
        Assert.Equal(W * H * 4, window.PixelBytesCopied);

        // A picture that differs in two places, with only one of them named: the server shows the named change and still the old pixels in the other,
        // which proves nothing but the rectangle went out.
        var second = (byte[])first.Clone();
        void Paint(PixelRect r, byte v)
        {
            for (var y = r.Y; y < r.Bottom; y++)
            {
                for (var x = r.X; x < r.Right; x++)
                {
                    second.AsSpan(((y * W) + x) * 4, 3).Fill(v);
                }
            }
        }

        Paint(new PixelRect(10, 10, 12, 8), 0x55);
        Paint(new PixelRect(60, 30, 12, 8), 0x99);
        var before = window.PixelBytesCopied;
        window.PresentPixels(second, W, H, [new PixelRect(10, 10, 12, 8), new PixelRect(-20, -20, 10, 10), new PixelRect(1000, 1000, 4, 4)]);
        Assert.Equal(12 * 8 * 4, window.PixelBytesCopied - before);

        var options = new ScreenCaptureOptions { Backend = ScreenCaptureBackend.X11, DisplayName = _xvfb.Display };
        Pump.Until(app, _ => false, 200);
        var shot = ScreenCapture.CaptureDisplay(0, options);
        byte[] At(int x, int y) => shot.Pixels.Span.Slice(((y * shot.Width) + x) * 4, 3).ToArray();
        Assert.Equal(new byte[] { 0x55, 0x55, 0x55 }, At(12, 12));
        Assert.Equal(first.AsSpan(((35 * W) + 65) * 4, 3).ToArray(), At(65, 35));

        // Naming the other place too brings the picture whole; an empty list changes nothing; a new size is presented whole.
        window.PresentPixels(second, W, H, [new PixelRect(60, 30, 12, 8)]);
        Pump.Until(app, _ => false, 200);
        shot = ScreenCapture.CaptureDisplay(0, options);
        Assert.Equal(new byte[] { 0x99, 0x99, 0x99 }, At(65, 35));
        var copied = window.PixelBytesCopied;
        window.PresentPixels(second, W, H, []);
        Assert.Equal(copied, window.PixelBytesCopied);
    }

    [Fact]
    public void ABadPictureIsRejected()
    {
        Assert.SkipUnless(_xvfb.Available, "Xvfb is not installed");
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.X11, DisplayName = _xvfb.Display, EnableGamepadDevices = false });
        var window = app.CreateWindow(new WindowOptions { Title = "pixels", Width = 10, Height = 10 });
        Assert.Throws<ArgumentOutOfRangeException>(() => window.PresentPixels(new byte[16], 0, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => window.PresentPixels(new byte[16], 2, 3));
    }
}
