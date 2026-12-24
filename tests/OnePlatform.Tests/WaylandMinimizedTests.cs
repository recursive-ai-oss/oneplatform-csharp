namespace OnePlatform.Tests;

/// <summary>
/// <see cref="Window.IsMinimized"/> on Wayland, where the protocol has no minimized state: the window counts as minimized from the request
/// until the compositor shows it again (activation, keyboard focus or the pointer), and not at all when the compositor says it cannot minimize.
/// </summary>
public sealed class WaylandMinimizedTests
{
    private static (FakeCompositor Server, PlatformApp App, Window Window)? Start()
    {
        FakeCompositor server;
        try
        {
            server = new FakeCompositor(Path.Combine(Path.GetTempPath(), $"oneplatform-fake-{Environment.ProcessId}-{Guid.NewGuid():N}"));
        }
        catch (DllNotFoundException)
        {
            return null;
        }

        var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Wayland, DisplayName = server.SocketPath, EnableGamepadDevices = false });
        var window = app.CreateWindow(new WindowOptions { Title = "minimize", Width = 320, Height = 200, SoftwareSurface = true });
        Pump.For(app, 100);
        Assert.True(server.WaitForWindow(2000));
        return (server, app, window);
    }

    [Fact]
    public void ActivationRestoresAMinimizedWindowButADeactivatingConfigureDoesNot()
    {
        var env = Start();
        Assert.SkipUnless(env is not null, "libwayland-server is not installed");
        var (server, app, window) = env.Value;
        using var _ = app;
        using var __ = server;

        Assert.True(window.CanMinimize);
        window.Minimize();
        Pump.Until(app, _ => server.MinimizeRequests == 1 && window.IsMinimized);
        Assert.Equal(1, server.MinimizeRequests);
        Assert.True(window.IsMinimized);

        // Focus moving away as the window goes down is a configure without the activated state: still minimized.
        server.Run(() => server.ConfigureToplevel(activated: false));
        Pump.For(app, 50);
        Assert.True(window.IsMinimized);

        server.Run(() => server.ConfigureToplevel(activated: true));
        Pump.Until(app, _ => !window.IsMinimized);
        Assert.False(window.IsMinimized);
    }

    [Fact]
    public void KeyboardFocusOrThePointerEnteringShowsThatTheWindowIsBack()
    {
        var env = Start();
        Assert.SkipUnless(env is not null, "libwayland-server is not installed");
        var (server, app, window) = env.Value;
        using var _ = app;
        using var __ = server;

        window.Minimize();
        Pump.For(app, 50);
        Assert.True(window.IsMinimized);
        server.Run(() => server.KeyboardEnter());
        Pump.Until(app, _ => !window.IsMinimized);
        Assert.False(window.IsMinimized);

        window.Minimize();
        Pump.For(app, 50);
        Assert.True(window.IsMinimized);
        // Restored without activation (a "show desktop" toggle): the pointer reaching the surface is the only sign.
        server.Run(() => server.PointerEnter(10, 10));
        Pump.Until(app, _ => !window.IsMinimized);
        Assert.False(window.IsMinimized);
    }

    [Fact]
    public void ACompositorThatCannotMinimizeSaysSoWithATypedError()
    {
        var env = Start();
        Assert.SkipUnless(env is not null, "libwayland-server is not installed");
        var (server, app, window) = env.Value;
        using var _ = app;
        using var __ = server;

        // window menu, maximize, fullscreen: no minimize (xdg_toplevel.wm_capabilities).
        server.Run(() => server.SendWmCapabilities(1, 2, 3));
        Pump.Until(app, _ => !window.CanMinimize);
        Assert.False(window.CanMinimize);
        var e = Assert.Throws<MinimizeUnavailableException>(() => window.Minimize());
        Assert.Contains("minimize", e.Requirement);
        Pump.For(app, 50);
        Assert.Equal(0, server.MinimizeRequests);
        Assert.False(window.IsMinimized);
    }
}
