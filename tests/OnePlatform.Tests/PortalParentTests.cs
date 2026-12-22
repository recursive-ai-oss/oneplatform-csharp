namespace OnePlatform.Tests;

[Collection("nested compositor")]
public sealed class PortalParentTests : IClassFixture<XvfbFixture>, IClassFixture<WestonFixture>, IClassFixture<NestedKwinFixture>
{
    private readonly XvfbFixture _xvfb;
    private readonly WestonFixture _weston;
    private readonly NestedKwinFixture _kwin;

    public PortalParentTests(XvfbFixture xvfb, WestonFixture weston, NestedKwinFixture kwin)
    {
        _xvfb = xvfb;
        _weston = weston;
        _kwin = kwin;
    }

    [Fact]
    public void HeadlessWindowsHaveNoParentName()
    {
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false });
        Assert.Equal("", app.CreateWindow().GetPortalParent());
    }

    [Fact]
    public void AnX11WindowIsNamedByItsWindowIdInHex()
    {
        Assert.SkipUnless(_xvfb.Available, "Xvfb is not installed");
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.X11, DisplayName = _xvfb.Display, EnableGamepadDevices = false });
        var window = app.CreateWindow(new WindowOptions { Width = 100, Height = 80 });
        var name = window.GetPortalParent();
        Assert.Equal("x11:" + ((ulong)window.NativeHandle.Window).ToString("x", System.Globalization.CultureInfo.InvariantCulture), name);
        Assert.NotEqual("x11:0", name);
    }

    [Fact]
    public void AWaylandToplevelIsExportedThroughXdgForeign()
    {
        Assert.SkipUnless(_kwin.Socket is not null || _weston.Available, "no Wayland compositor with xdg-foreign configured");
        using var app = _kwin.Socket is not null
            ? _kwin.Connect()
            : PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Wayland, DisplayName = _weston.SocketPath, EnableGamepadDevices = false });
        var window = app.CreateWindow(new WindowOptions { Width = 100, Height = 80 });
        Pump.For(app, 200);
        Assert.SkipUnless(((WaylandBackend)app.NativeBackend).OffersXdgForeign, "this compositor offers no xdg-foreign (zxdg_exporter); Weston's kiosk shell does not");
        var name = window.GetPortalParent();
        Assert.StartsWith("wayland:", name, StringComparison.Ordinal);
        Assert.True(name.Length > "wayland:".Length);

        // The export is kept: asking again gives the same handle, and the window can still be destroyed.
        Assert.Equal(name, window.GetPortalParent());
    }
}
