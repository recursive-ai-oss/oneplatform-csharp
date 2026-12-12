namespace OnePlatform.Tests;

/// <summary>
/// A window whose content comes from a GPU swapchain, against a nested KWin whose output has scale 2 (ONEPLATFORM_TEST_KWIN is its socket,
/// ONEPLATFORM_TEST_KWIN_SCALE is 2). The swapchain's driver commits the surface by itself, so the test does the same with a shared-memory
/// buffer of the window's pixel size, after the call the driver's caller makes first, <see cref="Window.OnPresenting"/>.
/// </summary>
[Collection("nested compositor")]
public sealed class WaylandGpuSurfaceTests : IClassFixture<NestedKwinFixture>
{
    private readonly NestedKwinFixture _kwin;

    public WaylandGpuSurfaceTests(NestedKwinFixture kwin) => _kwin = kwin;

    private PlatformApp Connect()
    {
        Assert.SkipWhen(_kwin.Socket is null, "no nested compositor (set ONEPLATFORM_TEST_KWIN)");
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ONEPLATFORM_TEST_KWIN_SCALE") == "2", "the nested compositor's output must have scale 2 (set ONEPLATFORM_TEST_KWIN_SCALE=2)");
        return _kwin.Connect();
    }

    // Without a declared destination the compositor takes the 800 x 600 buffer as 800 x 600 logical units and configures the window to it, which
    // doubles the window's pixel size to 1600 x 1200. Whatever the content's source, a window keeps the size it asked for.
    [Theory]
    [InlineData(true, 400, 300, 800, 600)]
    [InlineData(false, 800, 600, 800, 600)]
    public void AGpuWindowKeepsTheSizeACpuWindowHasOnAScaleTwoOutput(bool logical, int askedWidth, int askedHeight, int pixelWidth, int pixelHeight)
    {
        using var app = Connect();
        var cpu = app.CreateWindow(new WindowOptions { Title = "cpu", Width = askedWidth, Height = askedHeight, SizeInLogicalUnits = logical, SoftwareSurface = true });
        cpu.FillSolid(0xFF2D5BA8);
        var gpu = (WaylandWindow)app.CreateWindow(new WindowOptions { Title = "gpu", Width = askedWidth, Height = askedHeight, SizeInLogicalUnits = logical });
        Pump.Until(app, _ => cpu.Scale > 1f && gpu.Scale > 1f && gpu.Configured, 3000);
        Pump.For(app, 300);
        Assert.Equal(2f, gpu.Scale);

        var shm = ((WaylandBackend)app.NativeBackend).Shm!;
        var buffer = ShmPixelBuffer.Create(shm, gpu.Width, gpu.Height, _ => { });
        buffer.Pixels.Fill(0x40);
        gpu.OnPresenting();
        gpu.Surface.Send(WlSurface.Request.Attach, [WlObject.Arg(buffer.Buffer), 0, 0]);
        gpu.Surface.Send(WlSurface.Request.Commit);
        Pump.For(app, 800);

        Assert.Equal((pixelWidth, pixelHeight), (cpu.Width, cpu.Height));
        Assert.Equal((pixelWidth, pixelHeight), (gpu.Width, gpu.Height));
    }

    // A layer-shell surface shares the base class: the same declaration must reach it, so its configured size does not change either.
    [Fact]
    public void AGpuOverlayKeepsItsSizeOnAScaleTwoOutput()
    {
        using var app = Connect();
        var gpu = (WaylandSurfaceWindow)app.CreateWindow(new WindowOptions
        {
            Title = "gpu overlay",
            Width = 300,
            Height = 200,
            SizeInLogicalUnits = true,
            Overlay = new OverlayOptions { Layer = OverlayLayer.Overlay, Anchors = OverlayAnchors.Top | OverlayAnchors.Left, MarginLeft = 100, MarginTop = 60, Namespace = "oneplatform-gpu-surface" },
        });
        Pump.Until(app, _ => gpu.Scale > 1f && gpu.Configured, 3000);
        Pump.For(app, 300);
        Assert.Equal(2f, gpu.Scale);
        Assert.Equal((600, 400), (gpu.Width, gpu.Height));

        var shm = ((WaylandBackend)app.NativeBackend).Shm!;
        var buffer = ShmPixelBuffer.Create(shm, gpu.Width, gpu.Height, _ => { });
        buffer.Pixels.Fill(0x40);
        gpu.OnPresenting();
        gpu.Surface.Send(WlSurface.Request.Attach, [WlObject.Arg(buffer.Buffer), 0, 0]);
        gpu.Surface.Send(WlSurface.Request.Commit);
        Pump.For(app, 800);
        Assert.Equal((600, 400), (gpu.Width, gpu.Height));
        NestedKwinFixture.Capture("gpu-overlay-scale2");
    }

    // xdg-shell maps a toplevel only when its surface has committed a buffer, so a window with no CPU surface and no swapchain yet shows a
    // blank buffer of its own; the swapchain's first present takes over and the placeholder is released.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AWindowWithNoDrawingSurfaceIsMappedAndAGpuPresentTakesOver(bool present)
    {
        Assert.SkipWhen(_kwin.Socket is null, "no nested compositor (set ONEPLATFORM_TEST_KWIN)");
        using var app = _kwin.Connect();
        var window = (WaylandWindow)app.CreateWindow(new WindowOptions { Title = "no surface", Width = 320, Height = 200 });
        Pump.Until(app, _ => window.Configured && window.HasBuffer, 3000);
        Pump.For(app, 300);
        Assert.True(window.HasBuffer);
        NestedKwinFixture.Capture("no-surface-placeholder");
        if (!present)
        {
            return;
        }

        window.OnPresenting();
        Assert.False(window.HasBuffer);
        Pump.For(app, 200);
        Assert.False(window.HasBuffer);
    }
}
