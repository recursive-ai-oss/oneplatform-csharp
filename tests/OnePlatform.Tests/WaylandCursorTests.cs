namespace OnePlatform.Tests;

/// <summary>
/// <see cref="Window.SetCursor"/> on the Wayland backend against a scripted compositor that records what the client asks for: the
/// cursor-shape-v1 requests, or without that protocol the picture the client attaches with <c>wl_pointer.set_cursor</c>.
/// </summary>
[Collection("cursor environment")]
public sealed class WaylandCursorTests
{
    private static string NewSocket() => Path.Combine(Path.GetTempPath(), $"oneplatform-fake-{Environment.ProcessId}-{Guid.NewGuid():N}");

    private static (FakeCompositor Server, PlatformApp App, Window Window)? Start(bool cursorShape, bool shm)
    {
        FakeCompositor server;
        try
        {
            server = new FakeCompositor(NewSocket(), cursorShape, shm);
        }
        catch (DllNotFoundException)
        {
            return null;
        }

        var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Wayland, DisplayName = server.SocketPath, EnableGamepadDevices = false });
        var window = app.CreateWindow(new WindowOptions { Title = "wayland cursor", Width = 320, Height = 200 });
        Pump.For(app, 100);
        Assert.True(server.WaitForWindow(2000));
        return (server, app, window);
    }

    private static void Enter(FakeCompositor server, PlatformApp app)
    {
        server.Run(() => server.PointerEnter(20, 20));
        Pump.For(app, 100);
    }

    [Fact]
    public void WithCursorShapeTheShapeIsSentOnEnterOnChangeAndNotWhenUnchanged()
    {
        var env = Start(cursorShape: true, shm: false);
        Assert.SkipUnless(env is not null, "libwayland-server is not installed");
        var (server, app, window) = env.Value;
        using var _ = app;
        using var __ = server;
        Assert.True(window.CursorShapesSupported);

        // Before the pointer has entered there is no serial to answer, so nothing is sent; the shape waits.
        window.SetCursor(SystemCursor.Text);
        Pump.For(app, 50);
        Assert.Empty(server.CursorLog());

        // The enter applies the shape the window already holds: text = 9 in cursor-shape-v1.
        Enter(server, app);
        var serial = server.LastEnterSerial;
        Assert.Equal([$"shape 9 serial {serial}"], server.CursorLog());

        window.SetCursor(SystemCursor.ColResize);
        window.SetCursor(SystemCursor.ColResize);
        window.SetCursor(SystemCursor.Grab);
        Pump.For(app, 50);
        Assert.Equal([$"shape 9 serial {serial}", $"shape 30 serial {serial}", $"shape 16 serial {serial}"], server.CursorLog());

        // Hidden takes the cursor away; showing it again brings the shape back.
        window.SetCursorHidden(true);
        window.SetCursorHidden(false);
        Pump.For(app, 50);
        Assert.Equal([$"set_cursor none serial {serial}", $"shape 16 serial {serial}"], server.CursorLog()[3..]);

        // Leaving and coming back sets the shape again with the new serial.
        server.Run(server.PointerLeave);
        Enter(server, app);
        Assert.Equal($"shape 16 serial {server.LastEnterSerial}", server.CursorLog()[^1]);
    }

    [Fact]
    public void WithoutCursorShapeAThemePictureIsAttachedAndTheArrowIsTheFallback()
    {
        var root = Path.Combine(Path.GetTempPath(), "oneplatform-cursor-" + Guid.NewGuid().ToString("N"));
        var saved = (Environment.GetEnvironmentVariable("XCURSOR_PATH"), Environment.GetEnvironmentVariable("XCURSOR_THEME"), Environment.GetEnvironmentVariable("XCURSOR_SIZE"));
        try
        {
            // A theme that has only the text beam, under its old name; the picture is the test file: 16 pixels, hot spot 2,3.
            Directory.CreateDirectory(Path.Combine(root, "icons", "mine", "cursors"));
            File.Copy(Path.Combine(AppContext.BaseDirectory, "testdata", "cursor", "test-cursor.xcur"), Path.Combine(root, "icons", "mine", "cursors", "xterm"));
            Environment.SetEnvironmentVariable("XCURSOR_PATH", Path.Combine(root, "icons"));
            Environment.SetEnvironmentVariable("XCURSOR_THEME", "mine");
            Environment.SetEnvironmentVariable("XCURSOR_SIZE", "16");

            var env = Start(cursorShape: false, shm: true);
            Assert.SkipUnless(env is not null, "libwayland-server is not installed");
            var (server, app, window) = env.Value;
            using var _ = app;
            using var __ = server;
            Enter(server, app);
            var serial = server.LastEnterSerial;

            window.SetCursor(SystemCursor.Text);
            Pump.For(app, 50);
            window.SetCursor(SystemCursor.PointingHand); // the theme has no hand: it shows its own arrow, which it also lacks, so the built-in one
            Pump.For(app, 50);
            window.SetCursor(SystemCursor.Text);
            Pump.For(app, 50);
            window.SetCursorHidden(true);
            Pump.For(app, 50);

            Assert.Equal(
                [
                    $"set_cursor picture 12x17 scale 1 hot 0,0 serial {serial}", // the enter: the theme has no arrow, so the built-in one
                    $"set_cursor picture 16x16 scale 1 hot 2,3 serial {serial}",
                    $"set_cursor picture 12x17 scale 1 hot 0,0 serial {serial}",
                    $"set_cursor picture 16x16 scale 1 hot 2,3 serial {serial}",
                    $"set_cursor none serial {serial}",
                ],
                server.CursorLog());
        }
        finally
        {
            Environment.SetEnvironmentVariable("XCURSOR_PATH", saved.Item1);
            Environment.SetEnvironmentVariable("XCURSOR_THEME", saved.Item2);
            Environment.SetEnvironmentVariable("XCURSOR_SIZE", saved.Item3);
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void TheEnvironmentSwitchKeepsTheProtocolUnusedEvenWhenTheCompositorOffersIt()
    {
        var saved = Environment.GetEnvironmentVariable("ONEPLATFORM_CURSOR_SHAPE");
        try
        {
            Environment.SetEnvironmentVariable("ONEPLATFORM_CURSOR_SHAPE", "off");
            var env = Start(cursorShape: true, shm: true);
            Assert.SkipUnless(env is not null, "libwayland-server is not installed");
            var (server, app, window) = env.Value;
            using var _ = app;
            using var __ = server;
            Enter(server, app);
            window.SetCursor(SystemCursor.Wait);
            Pump.For(app, 50);
            Assert.All(server.CursorLog(), line => Assert.StartsWith("set_cursor picture", line));
            Assert.NotEmpty(server.CursorLog());
        }
        finally
        {
            Environment.SetEnvironmentVariable("ONEPLATFORM_CURSOR_SHAPE", saved);
        }
    }
}
