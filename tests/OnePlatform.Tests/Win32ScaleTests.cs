using System.Globalization;
using OnePlatform.Shell;
using OnePlatform.SystemDesktop;

namespace OnePlatform.Tests;

/// <summary>
/// <see cref="WindowOptions.SizeInLogicalUnits"/> on Win32: a window opens at <c>round(logical x dpi / 96)</c> client pixels, its size limits
/// scale the same way, and a dialog uses its parent's DPI. At 100% scale the multiplier is 1, so the test only proves the scaling where the
/// primary monitor is above 96 dpi; it writes what it measured to the capture directory (ONEPLATFORM_TEST_CAPTURE_DIR) either way.
/// No input is needed, so a locked desktop is enough.
/// </summary>
[Collection("windows desktop")]
public sealed unsafe class Win32ScaleTests : IDisposable
{
    private readonly PlatformApp? _app;

    public Win32ScaleTests()
    {
        if (OperatingSystem.IsWindows())
        {
            _app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Win32, EnableGamepadDevices = false });
        }
    }

    public void Dispose() => _app?.Dispose();

    private PlatformApp App
    {
        get
        {
            Assert.SkipUnless(_app is not null, "needs Windows");
            return _app!;
        }
    }

    private static double PrimaryDpi()
    {
        var monitor = Win32Native.MonitorFromPoint(default, 1 /* MONITOR_DEFAULTTOPRIMARY */);
        Assert.Equal(0, Win32Native.GetDpiForMonitor(monitor, 0 /* MDT_EFFECTIVE_DPI */, out var dpi, out _));
        return dpi;
    }

    private static (int W, int H) Client(Window w)
    {
        Win32Native.Rect r;
        Win32Native.GetClientRect(w.NativeHandle.Window, &r);
        return (r.Right - r.Left, r.Bottom - r.Top);
    }

    private static (int X, int Y) MinTrack(Window w)
    {
        var info = new Win32Native.MinMaxInfo();
        Win32Test.SendMessage(w.NativeHandle.Window, 0x24 /* WM_GETMINMAXINFO */, 0, (nint)(&info));
        return (info.MinTrackSize.X, info.MinTrackSize.Y);
    }

    [Fact]
    public void ALogicalSizeIsTheMonitorDpiTimesThatManyPixelsAndADialogFollowsItsParent()
    {
        var app = App;
        var dpi = PrimaryDpi();
        var factor = dpi / 96.0;
        int Px(int logical) => (int)Math.Round(logical * factor);

        var logical = app.CreateWindow(new WindowOptions { Title = "logical size", Width = 400, Height = 300, MinWidth = 250, MinHeight = 180, SizeInLogicalUnits = true });
        var pixels = app.CreateWindow(new WindowOptions { Title = "pixel size", Width = Px(400), Height = Px(300), MinWidth = Px(250), MinHeight = Px(180) });
        Pump.For(app, 200);

        Assert.Equal((float)factor, logical.Scale);
        Assert.Equal((Px(400), Px(300)), (logical.Width, logical.Height));
        Assert.Equal((Px(400), Px(300)), Client(logical));
        Assert.Equal(Client(pixels), Client(logical));
        Assert.Equal(MinTrack(pixels), MinTrack(logical));

        var dialog = app.CreateWindow(new WindowOptions { Title = "dialog", Parent = logical, Width = 200, Height = 120, SizeInLogicalUnits = true });
        Pump.For(app, 200);
        Assert.Equal((Px(200), Px(120)), (dialog.Width, dialog.Height));
        Assert.Equal((Px(200), Px(120)), Client(dialog));

        var dir = Environment.GetEnvironmentVariable("ONEPLATFORM_TEST_CAPTURE_DIR");
        if (string.IsNullOrEmpty(dir))
        {
            return;
        }

        Directory.CreateDirectory(dir);
        File.WriteAllText(
            Path.Combine(dir, "win32-logical-size.txt"),
            string.Create(
                CultureInfo.InvariantCulture,
                $"primary monitor dpi {dpi} (scale {factor})\nlogical 400x300 -> client {Client(logical).W}x{Client(logical).H}\nlogical min 250x180 -> min track {MinTrack(logical)}; the same limits in pixels -> {MinTrack(pixels)}\ndialog logical 200x120 -> client {Client(dialog).W}x{Client(dialog).H}\n"));

        // A picture the size of the client area, so the capture shows the window filled exactly.
        var bgra = new byte[logical.Width * logical.Height * 4];
        for (var y = 0; y < logical.Height; y++)
        {
            for (var x = 0; x < logical.Width; x++)
            {
                var i = ((y * logical.Width) + x) * 4;
                var edge = x < 2 || y < 2 || x >= logical.Width - 2 || y >= logical.Height - 2;
                bgra[i] = edge ? (byte)0 : (byte)(0xA8 - (y * 60 / logical.Height));
                bgra[i + 1] = edge ? (byte)0 : (byte)0x5B;
                bgra[i + 2] = edge ? (byte)0xFF : (byte)0x2D;
                bgra[i + 3] = 0xFF;
            }
        }

        // Another program may be on top; a screen capture shows what is on the screen, so bring the window forward first.
        logical.SetKeepAbove(true);
        logical.Activate();
        logical.PresentPixels(bgra, logical.Width, logical.Height);
        Pump.For(app, 400);
        try
        {
            var shot = ScreenCapture.CaptureDisplay(ScreenCapture.GetDisplays().First(d => d.IsPrimary).Id);
            Win32Native.Rect r;
            Win32Native.GetWindowRect(logical.NativeHandle.Window, &r);
            int x0 = Math.Max(0, r.Left), y0 = Math.Max(0, r.Top), x1 = Math.Min(shot.Width, r.Right), y1 = Math.Min(shot.Height, r.Bottom);
            var crop = new byte[(x1 - x0) * (y1 - y0) * 4];
            for (var y = y0; y < y1; y++)
            {
                shot.Pixels.Span.Slice(((y * shot.Width) + x0) * 4, (x1 - x0) * 4).CopyTo(crop.AsSpan(((y - y0) * (x1 - x0)) * 4));
            }

            File.WriteAllBytes(Path.Combine(dir, "win32-logical-size.png"), new ScreenshotImage(x1 - x0, y1 - y0, crop).ToPng());
        }
        catch (ShellUnavailableException e)
        {
            File.AppendAllText(Path.Combine(dir, "win32-logical-size.txt"), "no capture: " + e.Message + "\n");
        }
    }
    // Windows sizes the frame from the DPI, so the outer rectangle of a window at 144 or 192 dpi is not the 96 dpi one plus a ratio.
    // The monitor may be at 96 dpi, so the DPI-dependent arithmetic is checked in-process at 96, 144 and 192 with the same call the
    // window uses: the client area a window reports is what its outer rectangle leaves after the frame for the window's own DPI.
    [Fact]
    public void TheOuterRectangleIsTheClientSizePlusTheFrameForTheWindowsDpi()
    {
        var app = App;
        var window = app.CreateWindow(new WindowOptions { Title = "frame math", Width = 400, Height = 300, SizeInLogicalUnits = true });
        Pump.For(app, 200);
        var hwnd = window.NativeHandle.Window;
        var dpi = Win32Native.GetDpiForWindow(hwnd);
        Assert.True(dpi >= 96);
        Assert.Equal(dpi / 96f, window.Scale);

        var style = (uint)Win32Test.GetWindowLongPtr(hwnd, Win32Test.GwlStyle);
        var exStyle = (uint)Win32Test.GetWindowLongPtr(hwnd, Win32Test.GwlExStyle);
        Win32Native.Rect outer;
        Win32Native.GetWindowRect(hwnd, &outer);
        var (clientW, clientH) = Client(window);

        var lines = new List<string>();
        foreach (var d in new uint[] { 96, 144, 192, dpi })
        {
            var r = new Win32Native.Rect { Right = clientW, Bottom = clientH };
            Assert.NotEqual(0, Win32Native.AdjustWindowRectExForDpi(&r, style, 0, exStyle, d));
            var (w, h) = (r.Right - r.Left, r.Bottom - r.Top);
            lines.Add($"client {clientW}x{clientH} -> outer {w}x{h} at {d} dpi (frame {w - clientW}x{h - clientH})");
            if (d == dpi)
            {
                Assert.Equal((outer.Right - outer.Left, outer.Bottom - outer.Top), (w, h));
            }
        }

        // A higher DPI never gives a thinner frame.
        var at96 = new Win32Native.Rect { Right = 400, Bottom = 300 };
        var at192 = new Win32Native.Rect { Right = 400, Bottom = 300 };
        Assert.NotEqual(0, Win32Native.AdjustWindowRectExForDpi(&at96, style, 0, exStyle, 96));
        Assert.NotEqual(0, Win32Native.AdjustWindowRectExForDpi(&at192, style, 0, exStyle, 192));
        Assert.True(at192.Right - at192.Left > at96.Right - at96.Left);

        if (Environment.GetEnvironmentVariable("ONEPLATFORM_TEST_CAPTURE_DIR") is { Length: > 0 } dir)
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "win32-frame-math.txt"), $"window dpi {dpi}\n" + string.Join("\n", lines) + "\n");
        }
    }
}
