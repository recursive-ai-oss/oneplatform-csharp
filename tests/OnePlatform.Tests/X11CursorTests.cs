using System.Runtime.InteropServices;
using System.Text;

namespace OnePlatform.Tests;

/// <summary>
/// <see cref="Window.SetCursor"/> on X11 against a private Xvfb, read back the way any client could: with the XFixes extension's
/// <c>XFixesGetCursorImage</c>, which returns the picture of the cursor the server shows under the pointer.
/// </summary>
public sealed unsafe partial class X11CursorTests : IClassFixture<XvfbFixture>
{
    private readonly XvfbFixture _xvfb;

    public X11CursorTests(XvfbFixture xvfb) => _xvfb = xvfb;

    [LibraryImport("libXfixes.so.3", EntryPoint = "XFixesGetCursorImage")]
    private static partial nint XFixesGetCursorImage(nint display);

    [LibraryImport("libX11.so.6", EntryPoint = "XFree")]
    private static partial int XFree(nint data);

    // XFixesCursorImage: short x, y; ushort width, height, xhot, yhot; ulong cursor_serial; ulong* pixels; Atom atom; char* name.
    private static string Fingerprint(nint display)
    {
        var image = XFixesGetCursorImage(display);
        Assert.NotEqual(0, image);
        try
        {
            var width = *(ushort*)(image + 4);
            var height = *(ushort*)(image + 6);
            var hotX = *(ushort*)(image + 8);
            var hotY = *(ushort*)(image + 10);
            var pixels = *(ulong**)(image + 24);
            ulong h = 1469598103934665603UL;
            var opaque = 0;
            for (var i = 0; i < width * height; i++)
            {
                h = (h ^ pixels[i]) * 1099511628211UL;
                if ((pixels[i] >> 24) != 0)
                {
                    opaque++;
                }
            }

            return $"{width}x{height}@{hotX},{hotY}#{h:X16}/{opaque}";
        }
        finally
        {
            _ = XFree(image);
        }
    }

    [Fact]
    public void EachShapeChangesTheServersCursorOverTheWindowAndHidingBlanksIt()
    {
        Assert.SkipUnless(_xvfb.Available, "Xvfb is not installed");
        Assert.SkipUnless(NativeLibrary.TryLoad("libXfixes.so.3", out _), "libXfixes is not installed");
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.X11, DisplayName = _xvfb.Display, EnableGamepadDevices = false });
        var window = app.CreateWindow(new WindowOptions { Title = "cursor", Width = 200, Height = 150, Resizable = false });
        Assert.True(window.CursorShapesSupported);
        Pump.Until(app, _ => false, 300);

        nint reader;
        fixed (byte* p = Encoding.ASCII.GetBytes(_xvfb.Display + "\0"))
        {
            reader = Xlib.OpenDisplay(p);
        }

        try
        {
            // No window manager on this server, so the window is at the screen's corner; park the pointer inside it.
            Xlib.WarpPointer(reader, 0, Xlib.RootWindow(reader, Xlib.DefaultScreen(reader)), 0, 0, 0, 0, 100, 75);
            Xlib.Sync(reader, 0);

            string Shown(SystemCursor shape)
            {
                window.SetCursor(shape);
                Pump.Until(app, _ => false, 100);
                Xlib.Sync(reader, 0);
                return Fingerprint(reader);
            }

            var arrow = Shown(SystemCursor.Default);
            var beam = Shown(SystemCursor.Text);
            var hand = Shown(SystemCursor.PointingHand);
            var grab = Shown(SystemCursor.Grab);
            var sideways = Shown(SystemCursor.ColResize);
            var watch = Shown(SystemCursor.Wait);
            Console.WriteLine($"x11 cursors: default {arrow}; text {beam}; pointing-hand {hand}; grab {grab}; col-resize {sideways}; wait {watch}");

            var shapes = new[] { arrow, beam, hand, sideways, watch };
            Assert.Equal(shapes.Length, shapes.Distinct().Count());

            // Back to the default gives the default picture again: the cursor is replaced, not stacked.
            Assert.Equal(arrow, Shown(SystemCursor.Default));
            Assert.Equal(beam, Shown(SystemCursor.Text));

            // Hidden shows nothing whatever the shape; showing again brings the shape back.
            window.SetCursorHidden(true);
            Pump.Until(app, _ => false, 100);
            Xlib.Sync(reader, 0);
            Assert.EndsWith("/0", Fingerprint(reader));
            window.SetCursorHidden(false);
            Pump.Until(app, _ => false, 100);
            Xlib.Sync(reader, 0);
            Assert.Equal(beam, Fingerprint(reader));
        }
        finally
        {
            Xlib.CloseDisplay(reader);
        }
    }
}
